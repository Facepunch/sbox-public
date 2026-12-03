using Nav;
using Sandbox.Compression;
using Sandbox.Engine.Resources;
using System.Buffers;

namespace Sandbox.Navigation;

/// <summary>
/// Navigation Mesh - allowing AI to navigate a world
/// </summary>
[Expose]
public sealed partial class NavMesh : IDisposable
{
	// The library mesh queries read, on any thread. Written on the main thread only.
	internal Nav.NavMesh mesh;
	internal Nav.NavMesh meshAside => next?.Mesh;

	internal NavigationSimulation Simulation;

	// The scene this is the navmesh of, which holds the generated link components. Null for a navmesh of its own.
	internal Scene scene;

	internal long Generation;
	private bool disposed;

	// Making this only work from Scene.NavMesh for now. There's no real reason we can't let
	// then create these and manage them themselves. But for now, early days, I want to lock
	// it down to only required functionality.
	internal NavMesh()
	{
		UpdateAreaIds();
	}

	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		Clear();
	}

	internal void Reset()
	{
		Clear();
		IsLoaded = false;
		IsGenerating = false;
		IsDirty = false;
		boundsKnown = false;
		_bakedDataPath = null;
		bakeMissing = false;
		editorBake?.Cancel();
		editorBake = null;
	}

	void Clear()
	{
		Generation++;
		Simulation?.Invalidate();
		Simulation = null;
		IsEnabled = false;
		mesh = null;
		live = next = null;
		bakedTiles = null;
		queryPool.Clear();
		ReadLinkEnds();
		DestroyGeneratedLinks();
		ReleaseBuilders();
	}

	/// <summary>
	/// Determines wether the navigation mesh is enabled and should be generated
	/// </summary>
	public bool IsEnabled
	{
		get; set
		{
			field = value;
			if ( field )
			{
				Init();
			}
		}
	} = false;

	/// <summary>
	/// The navigation mesh is generating
	/// </summary>
	[Hide]
	public bool IsGenerating { get; private set; } = false;

	/// <summary>
	/// The navigation mesh is dirty and needs a complete rebuild
	/// </summary>
	[Hide]
	public bool IsDirty { get; private set; } = false;

	// Initial load or generation completed
	internal bool IsLoaded = false;


	/// <summary>
	/// Should the generator include static bodies
	/// </summary>
	[Header( "Generation Input" )]
	public bool IncludeStaticBodies { get; set; } = true;

	/// <summary>
	/// Should the generator include keyframed bodies
	/// </summary>
	public bool IncludeKeyframedBodies { get; set; } = true;

	/// <summary>
	/// Don't include these bodies in the generation. Bodies tagged nonav are left out by default.
	/// </summary>
	public TagSet ExcludedBodies { get; set; } = new( ["nonav"] );

	/// <summary>
	/// If any, we'll only include bodies with this tag
	/// </summary>
	public TagSet IncludedBodies { get; set; } = new();

	/// <summary>
	/// Skip tile generation during scene load. Tiles can then be generated on demand
	/// via <see cref="GenerateTile"/>, <see cref="RequestTileGeneration"/>, etc.
	/// </summary>
	public bool DeferGeneration { get; set; } = false;

	/// <summary>
	/// By Default , the navmesh will calculate bounds based on the world geometry, but if you want to override that, you can set custom bounds here.
	/// </summary>
	[Header( "Bounds" )]
	public bool CustomBounds { get; set; } = false;

	/// <summary>
	/// The bounds to generate the navmesh within.
	/// Won't take effect until regenerated or reloaded.
	/// </summary>
	[HideIf( nameof( CustomBounds ), false ), WideMode]
	public BBox Bounds { get; set; } = default;

	/// <summary>
	/// Constantly update the navigation mesh in the editor
	/// </summary>
	[Header( "Editor" )]
	public bool EditorAutoUpdate { get; set; } = false;

	/// <summary>
	/// Draw the navigation mesh in the editor
	/// </summary>
	public bool DrawMesh { get; set; }

	/// <summary>
	/// Height of the agent
	/// </summary>
	[Header( "Agent" )]
	public float AgentHeight { get; set; } = 64.0f;

	/// <summary>
	/// The radius of the agent. This will change how much gap is left on the edges of surfaces, so they don't clip into walls.
	/// </summary>
	public float AgentRadius { get; set; } = 16.0f;

	/// <summary>
	/// The maximum height an agent can climb (step)
	/// </summary>
	public float AgentStepSize { get; set; } = 18.0f;

	/// <summary>
	/// The maximum slope an agent can walk up (in degrees)
	/// </summary>
	public float AgentMaxSlope { get; set; } = 40.0f;

	/// <summary>
	/// Generate links for drops, jumps and box triggers tagged "ladder". These <see cref="NavMeshLink"/> components are not saved with the scene.
	/// </summary>
	[Header( "Generated Links" )]
	public bool GenerateLinks { get; set; } = false;

	/// <summary>
	/// The highest ledge an agent drops off.
	/// </summary>
	[ShowIf( nameof( GenerateLinks ), true )]
	public float AgentMaxDrop { get; set; } = 192.0f;

	/// <summary>
	/// The widest gap an agent jumps across.
	/// </summary>
	[ShowIf( nameof( GenerateLinks ), true )]
	public float AgentMaxJumpDistance { get; set; } = 250.0f;

	/// <summary>
	/// The highest an agent jumps up, onto a ledge or across a gap.
	/// </summary>
	[ShowIf( nameof( GenerateLinks ), true )]
	public float AgentMaxJumpHeight { get; set; } = 80.0f;

	// Tiling props not exposed until we are sure we want to expose them
	private const float CellSize = 4.0f;
	private const float CellHeight = 4.0f;
	private const int TileSizeXYVoxels = 256;
	private const float TileSizeXYWorldSpace = TileSizeXYVoxels * CellSize;

	// How far off the mesh a path end, an agent or its target may be: sideways, and in agent heights up or down
	internal const float SnapDistance = 256f;
	internal const float SnapHeights = 1.51f;

	// The least radius and height an agent is given: the library refuses 0, the engine allows it
	internal const float LeastAgentSize = CellSize / 400f;

	internal Action OnInit;

	/// <summary>
	/// Set the navgiation a dirty, so it will rebuild over the next few frames.
	/// If you need an immediate rebuild, call <see cref="Generate(PhysicsWorld)"/> instead.
	/// </summary>
	public void SetDirty()
	{
		IsDirty = true;
	}

	internal void Init()
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( disposed, this );
		if ( live is null ) SetMesh( CreateMesh() );
	}

	// A loaded mesh brings the generated links of its bake, by tile
	private void SetMesh( Nav.NavMesh loaded, Dictionary<(int X, int Y), List<NavLink>> bakedLinks = null )
	{
		live = new MeshWork( loaded );
		next = null;
		bakedTiles = null;
		TakeOverLinks( bakedLinks ?? new() );
		Publish();
		if ( scene is not null ) UpdateLadderLinks( scene.PhysicsWorld );
	}

	// The first mesh brings the crowd, and with it the agents that waited for one
	private void Publish()
	{
		mesh = live.Mesh;
		queryPool.Clear();
		if ( Simulation is not null )
		{
			Simulation.SetMesh( mesh );
			return;
		}

		Simulation = new NavigationSimulation( this, mesh );
		OnInit?.Invoke();
	}

	// Agent and link settings are fixed per library mesh, so changed ones are built into a second mesh aside
	private void Retarget()
	{
		if ( IsCurrent( live.Mesh ) ) next = null;
		else if ( next is null || !IsCurrent( next.Mesh ) ) next = new MeshWork( CreateMesh() );
		if ( next is not null ) next.Abandoned = false;
	}

	private Nav.NavMesh CreateMesh()
	{
		var settings = CreateSettings();
		return new Nav.NavMesh( settings, CreateMeshOptions( settings ) );
	}

	// The rebuild cache is compressed with the engine's LZ4
	private NavMeshOptions CreateMeshOptions( in NavSettings settings ) => NavMeshOptions.Create( settings ) with { Links = CreateLinkSettings( settings ), Codec = cacheCodec };

	private bool IsCurrent( Nav.NavMesh mesh )
	{
		var settings = CreateSettings();
		return mesh.Settings.Equals( settings ) && mesh.LinkSettings.Equals( CreateLinkSettings( settings ) );
	}

	// Clamped to what the library can build with
	private NavSettings CreateSettings()
	{
		static float Clamp( float value, float min, float max ) => value >= min ? MathF.Min( value, max ) : min;

		// No step higher than the agent
		float height = Clamp( AgentHeight, CellHeight, 32767 * CellHeight );
		return NavSettings.Create( new NavSettingsDesc
		{
			AgentHeight = height,
			AgentRadius = Clamp( AgentRadius, 0, 127 * CellSize ),
			AgentClimb = Clamp( AgentStepSize, 0, height ),
			AgentMaxSlope = Clamp( AgentMaxSlope, 0, 90 ),
			CellSize = CellSize,
			CellHeight = CellHeight,
			TileSize = TileSizeXYVoxels
		} );
	}

	// Off unless asked for. The library refuses a link reach that does not fit in a tile with two agent diameters,
	// and links spaced closer than a cell.
	private NavLinkSettings CreateLinkSettings( in NavSettings settings )
	{
		var none = NavLinkSettings.Create( settings );
		float room = TileSizeXYWorldSpace - 4 * settings.AgentRadius - CellSize;
		if ( !GenerateLinks || room < 2 * settings.AgentRadius + (2 * settings.MaxEdgeError + 2) * CellSize ) return none;

		static float Clamp( float value, float max ) => value > 0 ? MathF.Min( value, max ) : 0;

		return none with
		{
			MaxDrop = Clamp( AgentMaxDrop, 32767 * CellHeight ),
			MaxJumpDistance = Clamp( AgentMaxJumpDistance, room ),
			MaxJumpUp = Clamp( AgentMaxJumpHeight, 32767 * CellHeight ),
			Spacing = MathF.Max( none.Spacing, CellSize ),
			DropType = (byte)LinkTypeToId( NavMeshLinkType.Drop ),
			JumpType = (byte)LinkTypeToId( NavMeshLinkType.Jump )
		};
	}

	// LZ4 throws without room for the worst case, where the library expects 0 for "did not fit"
	private static readonly NavCodec cacheCodec = new( static ( source, target ) =>
	{
		var buffer = ArrayPool<byte>.Shared.Rent( LZ4.MaxCompressedSize( source.Length ) );
		int written = LZ4.CompressBlock( source, buffer );
		bool fits = written <= target.Length;
		if ( fits ) buffer.AsSpan( 0, written ).CopyTo( target );
		ArrayPool<byte>.Shared.Return( buffer );
		return fits ? written : 0;
	}, LZ4.DecompressBlock );

	internal void InvalidateAllTiles( PhysicsWorld world )
	{
		if ( IsGenerating || live is null ) return;

		// Settings that change every update start a mesh aside per batch of tiles, not per update
		if ( next is not null && next.Builds.Count > 0 && !IsCurrent( next.Mesh ) )
		{
			next.Abandoned = true;
			return;
		}

		Retarget();
		UpdateBounds( world );
		var tiles = CalculateMinMaxTileCoords( Bounds );
		UnloadOutside( Target, tiles );
		MarkDirty( tiles );

		IsDirty = false;
	}

	// Scene load: the bake if there is one, then every tile of the bounds the bake does not cover
	internal async Task<bool> Load( PhysicsWorld world )
	{
		if ( IsGenerating )
		{
			Log.Warning( "NavMesh is already generating" );
			return false;
		}

		long generation = Generation;
		try
		{
			IsEnabled = true;
			IsGenerating = true;

			await LoadFromBake();
			if ( generation != Generation || disposed ) return false;
			bakeMissing = !string.IsNullOrEmpty( _bakedDataPath ) && bakedTiles is null;

			Retarget();
			UpdateBounds( world );

			// Tiles the bake covers are finished, the ones it left empty on purpose included
			var waiting = new List<(int X, int Y)>();
			if ( !DeferGeneration ) MarkDirty( CalculateMinMaxTileCoords( Bounds ), waiting, bakedTiles, world );
			await BuildTiles( world, waiting );
		}
		finally
		{
			if ( generation == Generation && !disposed )
			{
				IsGenerating = false;
				IsDirty = false;
				IsLoaded = true;
			}
		}

		return true;
	}

	/// <summary>
	/// Builds every tile in the bounds from the geometry of the world. False when a tile failed to build
	/// or the navmesh is already generating.
	/// </summary>
	public async Task<bool> Generate( PhysicsWorld world )
	{
		if ( IsGenerating )
		{
			Log.Warning( "NavMesh is already generating" );
			return false;
		}

		long generation = Generation;
		int failed = failedBuilds;
		try
		{
			IsEnabled = true;
			IsGenerating = true;

			Retarget();
			bakedTiles = null;
			UpdateBounds( world );

			var tiles = CalculateMinMaxTileCoords( Bounds );
			UnloadOutside( Target, tiles );
			var waiting = new List<(int X, int Y)>();
			MarkDirty( tiles, waiting, world: world );
			await BuildTiles( world, waiting );
		}
		finally
		{
			if ( generation == Generation && !disposed )
			{
				IsGenerating = false;
				IsDirty = false;
				IsLoaded = true;
			}
		}

		return failedBuilds == failed;
	}

	// Calls that take a box clamp to Bounds once those are custom or have been computed
	private bool boundsKnown;

	void UpdateBounds( PhysicsWorld world )
	{
		if ( !CustomBounds ) Bounds = CalculateWorldBounds( world );
		boundsKnown = true;
	}

	private BBox CalculateWorldBounds( PhysicsWorld world )
	{
		// Iterate over all bodies and create world bounds
		BBox? result = null;
		foreach ( var body in world.Bodies )
		{
			if ( !IsBodyRelevantForNavmesh( body ) )
			{
				continue;
			}

			result = result == null ? body.GetBounds() : result.Value.AddBBox( body.GetBounds() );
		}

		// Grow the bounds a bit to make sure we don't have any precission issues with the edges
		return result?.Grow( CellSize * 2.0f ) ?? new BBox( Vector3.Zero, Vector3.Zero );
	}

	internal bool IsBodyRelevantForNavmesh( PhysicsBody body )
	{
		var navmeshBodyType = body.NavmeshBodyTypeOverride ?? body.BodyType;
		if ( body.ShapeCount == 0 ) return false;
		if ( navmeshBodyType == PhysicsBodyType.Dynamic ) return false; // never include dynamic bodies
		if ( navmeshBodyType == PhysicsBodyType.Static && !IncludeStaticBodies ) return false;
		if ( navmeshBodyType == PhysicsBodyType.Keyframed && !IncludeKeyframedBodies ) return false;

		// Grounded characters use keyframed bodies, but are still actors rather than level geometry.
		// Check the body's owner: child colliders sharing that body are actors too, but a separate
		// body parented under a character can still be level geometry, such as a carried platform.
		if ( body.GameObject is { } go && (go.GetComponent<Npcs.BaseNpc>( true ) is not null || go.GetComponent<PlayerController>( true ) is not null) )
			return false;

		// Excluded by tags
		if ( ExcludedBodies is not null && !ExcludedBodies.IsEmpty && body.Shapes.Any( shape => shape.Tags.HasAny( ExcludedBodies ) ) )
			return false;

		// Inlcuded by tags
		if ( IncludedBodies is not null && !IncludedBodies.IsEmpty && !body.Shapes.Any( shape => shape.Tags.HasAny( IncludedBodies ) ) )
			return false;

		return true;
	}

	/// <summary>
	/// Implement this interface to receive navmesh editor events.
	/// </summary>
	public interface IEventListener
	{
		/// <summary>
		/// Called when an area definition has changed or loaded/created.
		/// </summary>
		void OnAreaDefinitionChanged() { }
	}
}
