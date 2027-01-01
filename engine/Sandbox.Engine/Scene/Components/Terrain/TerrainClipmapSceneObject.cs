using GpuDevice = Borealis.Vulkan.Device;
using Sandbox.Rendering;
using static Sandbox.TerrainClipmap;

namespace Sandbox;

/// <summary>
/// Renders the terrain's quadtree nodes (<see cref="TerrainLodSelection"/>) as instanced meshlets, picked per camera by
/// screen-space error and frustum culled on the CPU.
/// </summary>
internal sealed class TerrainClipmapSceneObject : SceneCustomObject
{
	public bool InProbeVolume;

	// A queued normal bake, run on the render thread before we draw so every pass this frame samples fresh data
	public void QueueBake( CommandList bake, RectInt region = default )
	{
		lock ( _bakeLock )
		{
			_pendingBake = bake;
			_pendingBakeRegion = region;
			_pendingBakeEpoch = RenderSync.Overlapping && !RenderSync.OnRenderThread ? RenderSync.Epoch : -1;
		}
	}

	// The bake, and the hand-over it was queued after while a frame handed over could be drawing (else -1): that frame's
	// drawing leaves it to the next frame, whose height map updates it reads are written once the frame is drawn
	private CommandList _pendingBake;
	private RectInt _pendingBakeRegion;
	private long _pendingBakeEpoch = -1;
	private readonly System.Threading.Lock _bakeLock = new();

	/// <summary>Drop a queued bake that no frame has run: the region it would have baked, or null if there's none.</summary>
	internal RectInt? CancelBake()
	{
		lock ( _bakeLock )
		{
			if ( _pendingBake is null ) return null;
			_pendingBake = null;
			return _pendingBakeRegion;
		}
	}

	/// <summary>The queued bake the frame drawing on this thread runs, taken once; null if none, or it's the next frame's.</summary>
	internal CommandList TakeBake()
	{
		lock ( _bakeLock )
		{
			if ( _pendingBake is null ) return null;
			if ( _pendingBakeEpoch >= 0 && _pendingBakeEpoch == RenderSync.Epoch && RenderSync.OnRenderThread ) return null;

			var bake = _pendingBake;
			_pendingBake = null;
			return bake;
		}
	}

	/// <summary>
	/// Run the queued bake this frame takes, if any. It's one-off work inside a draw redrawn every frame, so it waits for its
	/// compute pipeline: a dispatch skipped while a worker made it would leave the normal map empty for good, the terrain
	/// and what reads its normals lit edge-on.
	/// </summary>
	internal void RunQueuedBake()
	{
		if ( TakeBake() is not { } bake ) return;
		using ( Borealis.RedrawnEveryFrame.OneOff() ) bake.ExecuteOnRenderThread();
	}

	/// <summary>What nodes are picked and culled by, besides the view.</summary>
	public readonly record struct LodInputs()
	{
		/// <summary>The heightmap's tile heights, which bound the nodes. Nothing draws without them.</summary>
		public TerrainHeightBounds Bounds { get; init; }

		/// <summary>The nodes' errors. Without it nodes are judged by their height range.</summary>
		public TerrainLodTree Tree { get; init; }

		public TerrainHoles Holes { get; init; }

		/// <summary>A texel region edited on the GPU that the CPU doesn't have yet: drawn in full detail, unculled by height.</summary>
		public RectInt? Dirty { get; init; }

		/// <summary>A texel region whose heights changed since <see cref="Tree"/> was built.</summary>
		public RectInt? Stale { get; init; }

		/// <summary>From the space of the terrain's maps to the world.</summary>
		public Transform Transform { get; init; } = Transform.Zero;
		public float UnitsPerTexel { get; init; }
		public float HeightScale { get; init; }

		/// <summary>How far vertex displacement can move the surface off the heightmap: node bounds grow by it, and nodes within
		/// <see cref="DisplacementDistance"/> count it as error.</summary>
		public float HeightMargin { get; init; }
		public float DisplacementDistance { get; init; }

		/// <summary>The main camera in the space of the terrain's maps, which shadow passes pick nodes for. A camera pass uses its own camera.</summary>
		public Vector3 Camera { get; init; }

		/// <summary>The main camera's (<see cref="TerrainLodSelection.View"/>), for shadow passes too.</summary>
		public float ProjectionScale { get; init; } = 1000.0f;
		public bool Orthographic { get; init; }

		/// <summary>How many pixels of error a node may show before it's split.</summary>
		public float PixelError { get; init; } = 1.0f;

		/// <summary>Roughly how many nodes a camera may have, seen or not. The error grows to keep to it.</summary>
		public int MaxNodes { get; init; } = int.MaxValue;

		/// <summary>Which frame this is (<see cref="NextFrame"/>).</summary>
		public int Frame { get; init; }
	}

	// What's set, and what was before the first change since the hand-over in _lodEpoch, which the frame handed over draws with:
	// the height map and terrain buffer it reads are written once it's drawn, and its passes have to pick the same nodes
	private LodInputs _lod = new(), _lodBefore = new();
	private long _lodEpoch = -1;

	public LodInputs Lod
	{
		set
		{
			lock ( _cullLock )
			{
				if ( !RenderSync.Overlapping || RenderSync.OnRenderThread )
				{
					_lodEpoch = -1;
				}
				else if ( _lodEpoch != RenderSync.Epoch )
				{
					_lodBefore = _lod;
					_lodEpoch = RenderSync.Epoch;
				}

				_lod = value with { Frame = _frame };
			}
		}
	}

	/// <summary>What the frame drawing on this thread draws with. The caller holds the cull lock.</summary>
	internal ref readonly LodInputs Drawn =>
		ref (_lodEpoch >= 0 && _lodEpoch == RenderSync.Epoch && RenderSync.OnRenderThread ? ref _lodBefore : ref _lod);

	// The view's frustum in terrain-local space, refreshed whenever the view is culled
	private readonly Plane[] _cullPlanes = new Plane[6];

	// The nodes picked for a camera, and those its frustum sees
	private sealed class CameraNodes
	{
		public readonly TerrainLodSelection Selection = new();
		public (TerrainLodSelection.View View, TerrainHeightBounds Bounds, TerrainLodTree Tree, TerrainHoles Holes)? SelectedFor;
		public (Frustum Frustum, Transform Transform)? CulledFor;
		public long LastUsed;

		// By tier
		public readonly Meshlet[][] Visible = [new Meshlet[MinCapacity], new Meshlet[MinCapacity]];
		public readonly int[] Counts = new int[2];
	}

	// A view's passes - its prepass, then its opaque pass - reuse its nodes, and so do the next frame's while it's still.
	// Several, so views drawn in turn (editor viewports, reflections) don't pick again for each other
	private readonly CameraNodes[] _cameras = [new(), new(), new(), new()];
	private CameraNodes _camera;
	private long _cameraUses;

	/// <summary>How many times nodes were picked for a camera, for the tests.</summary>
	internal int CameraSelections { get; private set; }

	private readonly TerrainLodSelection _shadowSelection = new();
	private (TerrainLodSelection.View View, TerrainHeightBounds Bounds, TerrainLodTree Tree, TerrainHoles Holes)? _shadowSelectedFor;

	// Held to draw, and to change what drawing reads: the main thread runs the next frame while the render thread draws
	private readonly System.Threading.Lock _cullLock = new();

	private Material _material;
	private ShadowFrame[] _shadowFrames;

	// Buffers outgrown on the render thread, disposed on the main thread (ReleaseRetired)
	private readonly List<GpuBuffer<Meshlet>> _retired = new();

	// Nodes finer than this level can draw the subdivided mesh
	private int _tierLevel, _density;

	private struct ShadowFrame
	{
		public ulong Number;
		public int Used;
		public List<GpuBuffer<Meshlet>[]> Views;
	}

	// Fine (subdivided, null without subdivision), then coarse
	private Tier[] _tiers = [];

	private struct Tier
	{
		public Model Mesh;
		public GpuBuffer<Meshlet> VisibleBuffer; // camera culls, grown to fit
		public GpuBuffer<Meshlet> AllBuffer;     // shadow passes that draw every node, grown to fit
		public Meshlet[] ShadowVisible;          // a shadow view's cull, uploaded at once
	}

	public TerrainClipmapSceneObject( SceneWorld world ) : base( world ) { }

	/// <summary>
	/// Make the block meshes. Nodes finer than <paramref name="displacedLevels"/> get a mesh subdivided
	/// <paramref name="density"/> times where displacement shows. Lists and buffers grow to what selections need.
	/// </summary>
	public void Build( int density, int displacedLevels, Material material )
	{
		DisposeBuffers();
		_material = material;
		_tierLevel = displacedLevels;
		_density = Math.Max( density, 1 );

		Tier Make( int meshDensity ) => new()
		{
			Mesh = Model.Builder.AddMesh( BuildBlockMesh( TerrainLodSelection.Cells, meshDensity, material ) ).Create(),
			ShadowVisible = new Meshlet[MinCapacity],
		};

		_tiers = [displacedLevels > 0 ? Make( density ) : default, Make( 1 )];
		lock ( _cullLock )
		{
			_shadowSelectedFor = null;
			_camera = null;
			foreach ( var camera in _cameras )
			{
				camera.SelectedFor = null;
				camera.CulledFor = null;
			}
		}
	}

	// Built-in terrain shaders keep their vertices in the nodes' bounds, and skip displacement in shadow passes. Others may not.
	internal bool HasKnownShader => IsKnownShader( _material );

	internal static bool IsKnownShader( Material m ) => m is { anonymousShader: null } material
		&& (material.ShaderNameFromCode ?? material.ShaderName) is "shaders/terrain.shader" or "shaders/terrain_surface.shader";

	private TerrainLodSelection.View ViewFor( in LodInputs lod, Vector3 cameraLocal, float projectionScale, bool orthographic ) =>
		new( cameraLocal, lod.UnitsPerTexel, lod.HeightScale, lod.HeightMargin, lod.Transform.Scale, projectionScale, lod.PixelError, lod.DisplacementDistance,
			lod.Dirty, lod.Stale, orthographic, LooseBounds: _material is not null && !HasKnownShader, _tierLevel, _density, lod.MaxNodes );

	private const int MinCapacity = 256;

	// Make a tier's list hold count nodes. The fine tier has no lists without subdivision: nothing goes to it then.
	private static void Grow( ref Meshlet[] list, int count )
	{
		if ( list is not null && list.Length < count ) list = new Meshlet[System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)count )];
	}

	// Upload into a buffer, replacing it when it's too small. The caller holds the cull lock.
	private void Upload( ref GpuBuffer<Meshlet> buffer, ReadOnlySpan<Meshlet> data, string name )
	{
		if ( buffer is null || buffer.ElementCount < data.Length )
		{
			if ( buffer is not null ) _retired.Add( buffer );
			int capacity = (int)System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)Math.Max( data.Length, MinCapacity ) );
			buffer = new GpuBuffer<Meshlet>( capacity, GpuBuffer.UsageFlags.Structured, name );
		}

		buffer.SetData( data );
	}

	/// <summary>Dispose the buffers drawing outgrew. Main thread: a frame still drawing with one keeps it until it's done.</summary>
	public void ReleaseRetired()
	{
		lock ( _cullLock )
		{
			foreach ( var buffer in _retired ) buffer.Dispose();
			_retired.Clear();
		}
	}

	/// <summary>The most views the maps stream for.</summary>
	public const int MaxViews = 8;

	// Frames a view counts for after it was drawn. One that isn't drawn every frame keeps its detail in between
	private const int ViewFrames = 30;

	// The views drawn lately, and the frame each was last drawn in
	private readonly (TerrainTilePool.View View, int Frame)[] _views = new (TerrainTilePool.View, int)[MaxViews];
	private int _viewCount, _frame;

	/// <summary>Main thread, once a frame: the views drawn lately. Returns how many.</summary>
	public int NextFrame( Span<TerrainTilePool.View> views )
	{
		lock ( _cullLock )
		{
			_frame++;

			int count = 0;
			for ( int i = 0; i < _viewCount; i++ )
			{
				if ( _frame - _views[i].Frame > ViewFrames ) continue;

				views[count] = _views[i].View;
				_views[count++] = _views[i];
			}

			return _viewCount = count;
		}
	}

	// Note a view that's drawing, in place of the one its camera had in a frame before: the nearest. The caller holds the cull lock.
	private void NoteView( in TerrainTilePool.View view, in LodInputs lod )
	{
		int camera = -1, oldest = 0;
		float nearest = TerrainTiles.Texels * lod.UnitsPerTexel;
		for ( int i = 0; i < _viewCount; i++ )
		{
			ref var other = ref _views[i];
			if ( other.View == view )
			{
				other.Frame = lod.Frame;
				return;
			}

			if ( other.Frame < _views[oldest].Frame ) oldest = i;
			if ( other.Frame == lod.Frame ) continue;

			float distance = other.View.Camera.Distance( view.Camera );
			if ( distance >= nearest ) continue;

			nearest = distance;
			camera = i;
		}

		if ( camera < 0 ) camera = _viewCount < MaxViews ? _viewCount++ : oldest;
		_views[camera] = (view, lod.Frame);
	}

	internal static TerrainTilePool.View TileView( in Frustum frustum, in Transform transform, Vector3 cameraLocal, float projectionScale, bool orthographic )
	{
		Span<Plane> planes = stackalloc Plane[4];
		TerrainLodSelection.ToLocalPlanes( frustum, transform, planes );
		return new( cameraLocal, transform.Scale, projectionScale, orthographic, planes[0], planes[1], planes[2], planes[3] );
	}

	/// <summary>
	/// A view's pixels per unit at unit distance (screen height over 2 tan(fov/2)), from its frustum's top and bottom planes
	/// and its height in pixels. Orthographic (parallel planes): pixels per unit at any distance.
	/// </summary>
	internal static (float Scale, bool Orthographic) Projection( in Frustum frustum, float heightPixels )
	{
		var top = frustum.TopPlane;
		var bottom = frustum.BottomPlane;
		float lt = MathF.Max( top.Normal.Length, 1e-6f ), lb = MathF.Max( bottom.Normal.Length, 1e-6f );
		float dot = (top.Normal / lt).Dot( bottom.Normal / lb );

		if ( dot < -0.99999f )
			return (heightPixels / MathF.Max( MathF.Abs( top.Distance / lt + bottom.Distance / lb ), 1e-3f ), true);

		// The planes' inward normals are pi - fov apart
		float tanHalf = MathF.Sqrt( MathF.Max( 1.0f + dot, 1e-8f ) / MathF.Max( 1.0f - dot, 1e-8f ) );
		return (heightPixels / (2.0f * tanHalf), false);
	}

	// The nodes for a view: those picked for it before, else picked now over the ones unused longest. The caller holds the cull lock.
	private CameraNodes SelectCamera( in LodInputs lod, in TerrainLodSelection.View view )
	{
		var key = (view, lod.Bounds, lod.Tree, lod.Holes);
		var camera = _cameras[0];
		foreach ( var c in _cameras )
		{
			if ( c.SelectedFor == key )
			{
				camera = c;
				break;
			}

			if ( c.LastUsed < camera.LastUsed ) camera = c;
		}

		camera.LastUsed = ++_cameraUses;
		if ( camera.SelectedFor != key )
		{
			camera.Selection.Select( lod.Bounds, lod.Tree, view, lod.Holes );
			camera.SelectedFor = key;
			camera.CulledFor = null;
			CameraSelections++;
		}

		return camera;
	}

	/// <summary>
	/// The camera pass's nodes: picked for its camera and culled by its frustum, once for all its passes. Without a
	/// projection scale, nodes are picked for the main camera's.
	/// </summary>
	internal Vector2 UpdateView( Frustum frustum, Vector3 cameraWorld, Span<int> counts, float? projectionScale = null, bool orthographic = false )
	{
		lock ( _cullLock )
		{
			ref readonly var lod = ref Drawn;
			var cameraLocal = lod.Transform.PointToLocal( cameraWorld );
			var clipCamera = new Vector2( cameraLocal.x, cameraLocal.y );

			counts.Clear();
			if ( lod.Bounds is null || _tiers.Length == 0 ) return clipCamera;

			var camera = _camera = SelectCamera( lod, ViewFor( lod, cameraLocal, projectionScale ?? lod.ProjectionScale, orthographic ) );
			NoteView( TileView( frustum, lod.Transform, cameraLocal, projectionScale ?? lod.ProjectionScale, orthographic ), lod );

			var key = (frustum, lod.Transform);
			if ( camera.CulledFor != key )
			{
				var nodes = camera.Selection.Nodes;
				Grow( ref camera.Visible[0], nodes.Count );
				Grow( ref camera.Visible[1], nodes.Count );

				TerrainLodSelection.ToLocalPlanes( frustum, lod.Transform, _cullPlanes );
				(camera.Counts[0], camera.Counts[1]) = TerrainLodSelection.Cull( nodes, _cullPlanes, camera.Visible[0], camera.Visible[1] );
				camera.CulledFor = key;
			}

			// Every pass uploads the list itself. An upload runs where its pass does on the GPU, so one recorded by a
			// later pass comes too late for an earlier pass, which then draws the list of the view before
			for ( int i = 0; i < _tiers.Length; i++ )
			{
				ref var tier = ref _tiers[i];
				counts[i] = camera.Counts[i];

				if ( counts[i] > 0 )
					Upload( ref tier.VisibleBuffer, camera.Visible[i].AsSpan( 0, counts[i] ), "TerrainMeshlets" );
			}

			return clipCamera;
		}
	}

	public override void RenderSceneObject()
	{
		base.RenderSceneObject();

		// Run a queued normal bake once, before anything draws this frame
		RunQueuedBake();

		// Graphics.Attributes belongs to this pass. Use the same clipmap centre for both its cull and its shader.
		bool shadow = Graphics.LayerType == SceneLayerType.Shadow;

		Span<int> counts = stackalloc int[2];
		Vector2 clipCamera;

		// Until the draws are recorded: another pass's upload may replace the buffers this one's nodes are in
		using var held = _cullLock.EnterScope();
		if ( shadow )
		{
			clipCamera = new Vector2( Drawn.Camera.x, Drawn.Camera.y );
		}
		else
		{
			// Nodes are picked for this view's own projection: a zoomed or orthographic view needs other detail than the main camera
			var frustum = Graphics.Frustum;
			var (scale, orthographic) = Projection( frustum, Graphics.Viewport.Height );
			clipCamera = UpdateView(
				frustum.Scaled( Terrain.MeshletFrustumScale, Graphics.CameraPosition, Graphics.FieldOfView > 0.0f ),
				Graphics.CameraPosition, counts, scale, orthographic );
		}

		Attributes.MergeTo( Graphics.Attributes );
		if ( !shadow && InProbeVolume ) Graphics.SetupLighting( this );
		Graphics.Attributes.Set( "TerrainCameraLocal", clipCamera );
		Graphics.Attributes.Set( "TerrainShadowPass", shadow );

		if ( shadow )
		{
			DrawShadow( Graphics.Backend is BorealisVulkanRenderBackend backend ? backend.Device : null );
			return;
		}

		for ( int i = 0; i < _tiers.Length; i++ )
		{
			if ( counts[i] > 0 )
				DrawTier( _tiers[i].Mesh, _tiers[i].VisibleBuffer, counts[i] );
		}
	}

	// A shadow view's nodes: the main camera's, culled by the view's side planes when there's a device to upload them with.
	// The caller holds the cull lock.
	private void DrawShadow( GpuDevice device )
	{
		// Shadow depth may be clamped. Only the clip-space side planes can rule out a caster.
		Span<Plane> planes = stackalloc Plane[4];
		TerrainLodSelection.ToLocalPlanes( Graphics.Frustum, Drawn.Transform, planes );

		Span<int> counts = stackalloc int[2];
		GpuBuffer<Meshlet>[] buffers = null;
		if ( CullShadow( device is null ? default : planes, counts ) == 0 ) return;

		for ( int i = 0; i < _tiers.Length; ++i )
		{
			if ( counts[i] == 0 ) continue;
			ref var tier = ref _tiers[i];
			var data = tier.ShadowVisible.AsSpan( 0, counts[i] );

			GpuBuffer<Meshlet> buffer;
			if ( device is null )
			{
				// Every shadow pass draws the same nodes, so they can share one buffer
				Upload( ref tier.AllBuffer, data, "TerrainShadowMeshlets" );
				buffer = tier.AllBuffer;
			}
			else
			{
				// A draw has exclusive buffers until the GPU completes its frame slot. Even identical frusta can't
				// share a fresh upload: their command lists may execute in a different order than they were recorded.
				buffers ??= AcquireShadowBuffers( device );
				Upload( ref buffers[i], data, "TerrainShadowMeshlets" );
				buffer = buffers[i];
			}

			DrawTier( tier.Mesh, buffer, counts[i] );
		}
	}

	/// <summary>
	/// A shadow view's cull, of the main camera's nodes by <paramref name="planes"/> (none keeps them all), into each tier's
	/// shadow scratch list (reused once the upload has copied it). Never into the camera's list: a view's later passes upload
	/// that again without culling, and a shadow pass recorded between its prepass and its opaque pass would leave them the
	/// shadow view's nodes. The caller holds the cull lock. Returns how many nodes in all.
	/// </summary>
	internal int CullShadow( ReadOnlySpan<Plane> planes, Span<int> counts )
	{
		counts.Clear();
		ref readonly var lod = ref Drawn;
		if ( lod.Bounds is null || _tiers.Length == 0 ) return 0;

		var key = (ViewFor( lod, lod.Camera, lod.ProjectionScale, lod.Orthographic ), lod.Bounds, lod.Tree, lod.Holes);
		if ( _shadowSelectedFor != key )
		{
			_shadowSelection.Select( lod.Bounds, lod.Tree, key.Item1, lod.Holes );
			_shadowSelectedFor = key;
		}

		int nodes = _shadowSelection.Nodes.Count;
		Grow( ref _tiers[0].ShadowVisible, nodes );
		Grow( ref _tiers[1].ShadowVisible, nodes );

		// Our shaders don't displace a shadow's vertices
		var (fine, coarse) = TerrainLodSelection.Cull( _shadowSelection.Nodes, planes, _tiers[0].ShadowVisible, _tiers[1].ShadowVisible, plain: !key.Item1.LooseBounds );
		counts[0] = fine;
		counts[1] = coarse;
		return fine + coarse;
	}

	/// <summary>The last camera cull's nodes of a tier (0 fine, 1 coarse), as a view's passes upload them.</summary>
	internal ReadOnlySpan<Meshlet> CameraMeshlets( int tier ) => _camera.Visible[tier].AsSpan( 0, _camera.Counts[tier] );

	/// <summary>A tier's shadow scratch list after <see cref="CullShadow"/>.</summary>
	internal ReadOnlySpan<Meshlet> ShadowMeshlets( int tier, int count ) => _tiers[tier].ShadowVisible.AsSpan( 0, count );

	private GpuBuffer<Meshlet>[] AcquireShadowBuffers( GpuDevice device )
	{
		_shadowFrames ??= new ShadowFrame[device.FramesInFlight];
		ulong number = device.FrameNumber;
		ref var frame = ref _shadowFrames[(int)(number % (ulong)_shadowFrames.Length)];
		if ( frame.Number != number )
		{
			frame.Number = number;
			frame.Used = 0;
		}

		frame.Views ??= new();
		if ( frame.Used == frame.Views.Count )
			frame.Views.Add( new GpuBuffer<Meshlet>[_tiers.Length] );

		return frame.Views[frame.Used++];
	}

	private static void DrawTier( Model mesh, GpuBuffer<Meshlet> buffer, int count )
	{
		Graphics.Attributes.Set( "TerrainMeshlets", buffer );
		Graphics.DrawModelInstanced( mesh, count );
	}

	private void DisposeBuffers()
	{
		ReleaseRetired();

		foreach ( var tier in _tiers )
		{
			tier.VisibleBuffer?.Dispose();
			tier.AllBuffer?.Dispose();
		}

		if ( _shadowFrames is not null )
		{
			foreach ( var frame in _shadowFrames )
			{
				if ( frame.Views is null ) continue;
				foreach ( var buffers in frame.Views )
				{
					foreach ( var buffer in buffers )
						buffer?.Dispose();
				}
			}

			_shadowFrames = null;
		}

		_tiers = [];
	}
}
