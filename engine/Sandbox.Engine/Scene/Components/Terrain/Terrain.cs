using NativeEngine;

namespace Sandbox;

/// <summary>
/// Terrain renders heightmap based terrain.
/// </summary>
[Expose]
[Category( "World" )]
public sealed partial class Terrain : Collider, Component.ExecuteInEditor
{
	[ConVar( "r_terrain_displacement", ConVarFlags.Cheat )]
	internal static bool UseVertexDisplacement { get; set; } = true;

	/// <summary>
	/// Scales the FOV of the frustum used to cull terrain meshlets.
	/// </summary>
	[ConVar( "r_terrain_meshlet_frustum_scale", ConVarFlags.Cheat )]
	internal static float MeshletFrustumScale { get; set; } = 1.0f;

	public override bool IsConcave => true;

	protected override void OnEnabled()
	{
		// Enabling the collider has just built the physics shape from this storage - building
		// the heightfield again is the slowest part of loading a scene with a big terrain
		Create( rebuildCollider: false );
		Transform.OnTransformChanged += OnTerrainChanged;
		Storage?.MaterialSettings?.OnChanged += OnTerrainChanged;
	}

	protected override void OnDisabled()
	{
		DestroyInternal();
	}

	protected override void OnDestroy()
	{
		DestroyInternal();
	}

	void DestroyInternal()
	{
		Transform.OnTransformChanged -= OnTerrainChanged;
		Storage?.MaterialSettings?.OnChanged -= OnTerrainChanged;

		DisposeRenderResources();

		TerrainBuffer?.Dispose();
		TerrainBuffer = null;

		MaterialsBuffer?.Dispose();
		MaterialsBuffer = null;

		_mapsBuffer?.Dispose();
		_mapsBuffer = null;

		// Shaders outside the terrain read one terrain's buffers, which may have been this one's
		var other = Scene.GetAllComponents<Terrain>().LastOrDefault( t => t != this && t.Active && t.TerrainBuffer is not null );
		if ( other is not null ) other.SetSceneAttributes();
		else Scene.RenderAttributes.Set( "TerrainCount", 0 );
	}

	// Tear down the scene object and the GPU textures. Shared by DestroyInternal and Create (which rebuilds them).
	void DisposeRenderResources()
	{
		BackupRenderAttributes( _so?.Attributes );
		_so?.Delete();
		_so = null;

		DisposeMaps();
		_edit?.Dispose();
		_edit = null;
		_pagesBuffer?.Dispose();
		_pagesBuffer = null;
		_pages = [];
		_normalBakeCs = null;
		_normalBakeRegion = null;

		_heightBounds = null;
		_lodTree = null;
		_lodTreeBuild = null;
		_staleErrors = null;
		_unread.Clear();
		_changedElsewhere = null;
	}

	void OnTerrainChanged()
	{
		if ( !_so.IsValid() ) return;
		_so.Transform = WorldTransform;
		UpdateTerrainBuffer();
	}

	protected override void OnPreRender()
	{
		if ( !_so.IsValid() )
			return;

		CatchUp();
		_so.ReleaseRetired();
		ApplyLodTree();
		if ( Storage is not null ) UpdateStream();

		if ( _normalBakeRegion is { } region && _normalBakeCs is not null )
		{
			_normalBakeRegion = null;

			// This replaces a bake no frame has run yet, so it covers that one's region too
			if ( _so.CancelBake() is { } unrun ) region.Add( unrun );
			_so.QueueBake( RecordNormalBake( region ), region );
		}

		_so.Attributes.Set( "VertexDisplacement", UseVertexDisplacement );

		if ( Storage is null )
			return;

		_so.Lod = GetLodInputs();

		if ( Graphics.IsAvailable && MaterialTextures() != _materialTextures ) UpdateMaterialsBuffer();

		foreach ( var material in Storage.Materials )
		{
			// Tell texture streaming we want at least 4k textures if they have them
			// We could make this way way smarter, if materials are further away from us we can request a lower mip
			// if we're not using them at all, simply don't mark them as used

			material?.BCRTexture?.MarkUsed( 4096 );
			material?.NHOTexture?.MarkUsed( 4096 );
		}
	}

	protected override void OnTagsChanged()
	{
		base.OnTagsChanged(); // Collider
		_so?.Tags.SetFrom( Tags );
	}

	/// <summary>
	/// Call on enable or storage change
	/// </summary>
	public void Create()
	{
		Create( rebuildCollider: true );
		TellOthers( SyncFlags.Height | SyncFlags.Control, null );
	}

	internal void Create( bool rebuildCollider )
	{
		// Not before OnEnabled, which builds it: a storage set while loading would otherwise leave a scene object that
		// OnDisabled never removes, when something disables the terrain before it's enabled
		if ( !Active || !IsEnabledDispatched )
			return;

		DisposeRenderResources();

		// Before the materials buffer, which would rebuild it again if the old collider's surfaces differ
		if ( rebuildCollider )
			Rebuild();

		if ( Storage is null )
			return;

		if ( Graphics.IsAvailable )
		{
			CreateTextureMaps();
			CreateClipmapSceneObject();

			UpdateTerrainBuffer();
			UpdateMaterialsBuffer();
		}

		if ( rebuildCollider )
			OnTerrainModified?.Invoke( SyncFlags.Height | SyncFlags.Control, WholeMap );
	}

	protected override void DrawGizmos()
	{
		base.DrawGizmos();

		if ( !Gizmo.Settings.Selection )
			return;

		if ( Gizmo.IsSelected )
		{
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.4f );
			if ( Storage is null )
				return;

			foreach ( var region in Storage.Regions )
				Gizmo.Draw.LineBBox( RegionBounds( region ) );
		}
	}

	/// <summary>Which of the storage's regions a world position is in, or would be in if there was one there.</summary>
	public Vector2Int RegionAt( Vector3 worldPosition )
	{
		var local = WorldTransform.PointToLocal( worldPosition ) / RegionLength;
		return new Vector2Int( (int)MathF.Floor( local.x ), (int)MathF.Floor( local.y ) );
	}

	/// <summary>Where a region is or would be, in the terrain's space, from the bottom of the terrain's height range to the top.</summary>
	public BBox RegionBounds( Vector2Int region )
	{
		var corner = new Vector3( region.x, region.y ) * RegionLength;
		return new BBox( corner, corner + new Vector3( RegionLength, RegionLength, TerrainHeight ) );
	}

	private float RegionLength => TerrainRegion.Size * UnitsPerTexel;

	// Where the maps start, in the terrain's space: at its object unless there are regions before that
	private Vector3 MapOrigin => new Vector3( Storage.Origin.x, Storage.Origin.y ) * RegionLength;

	// The maps' own space, which drawing is in. Everything outside this class has positions in the object's
	internal Transform MapTransform => WorldTransform.ToWorld( new Transform( MapOrigin ) );

	/// <summary>
	/// Given a world ray, finds out the LOCAL position it intersects with this terrain.
	/// </summary>
	public bool RayIntersects( Ray ray, float distance, out Vector3 position )
	{
		return RayIntersects( ray, distance, out position, out _, out _ );
	}

	/// <summary>
	/// Given a world ray, finds out the LOCAL position it intersects with this terrain.
	/// </summary>
	public bool RayIntersects( Ray ray, float distance, out Vector3 position, out Vector3 normal )
	{
		return RayIntersects( ray, distance, out position, out normal, out _ );
	}

	internal bool RayIntersects( Ray ray, float distance, out Vector3 position, out Vector3 normal, out float fraction )
	{
		if ( !CastHeights( ray, distance, out position, out normal, out fraction ) )
			return false;

		if ( !Storage.HasGaps )
			return true;

		// The cast can hit where there's no region. It carries on from just behind that
		float travelled = fraction * distance;
		for ( int i = 0; i < 1024 && !IsGround( position ); i++ )
		{
			travelled += UnitsPerTexel * 0.01f;
			if ( travelled >= distance || !CastHeights( new Ray( ray.Position + ray.Forward * travelled, ray.Forward ), distance - travelled, out position, out normal, out var part ) )
			{
				fraction = 1f;
				return false;
			}

			travelled += part * (distance - travelled);
			fraction = travelled / distance;
		}

		return IsGround( position );
	}

	private bool CastHeights( Ray ray, float distance, out Vector3 position, out Vector3 normal, out float fraction )
	{
		position = default;
		normal = WorldTransform.Rotation.Up;
		fraction = 1f;

		var storage = Storage;
		if ( storage is null )
			return false;

		// Read once: the cast trusts the checked length, and a swap between reads would break it
		var tiles = storage.Tiles;
		var heightMap = tiles is null ? storage.WholeMaps.Heights : null;
		if ( tiles is null && heightMap is null )
			return false;

		var resolution = tiles?.Heights.Resolution ?? storage.Resolution;
		if ( resolution <= 0 )
			throw new InvalidOperationException( "Terrain resolution must be positive." );

		int resolutionSquared;
		try
		{
			resolutionSquared = checked(resolution * resolution);
		}
		catch ( OverflowException )
		{
			throw new InvalidOperationException( "Terrain resolution is too large." );
		}

		if ( heightMap is not null && heightMap.Length != resolutionSquared )
			throw new InvalidOperationException( "Terrain data is invalid." );

		var sizeScale = storage.TerrainSize / resolution;
		var heightScale = storage.TerrainHeight / ushort.MaxValue;
		var offset = new Transform( MapOrigin + new Vector3( 0.5f, 0.5f ) * sizeScale, Rotation.From( 0, 0, 90 ) );

		// Transform ray into local space
		ray = ray.ToLocal( WorldTransform.ToWorld( offset ) );
		var end = ray.ProjectSafe( distance );

		bool hit = tiles is not null
			? CastTiles( tiles.Heights, ray.Position, end, sizeScale, heightScale, out position, out normal, out fraction )
			: Box3dWorld.CastHeightField( ray.Position, end, heightMap, resolution, resolution, sizeScale, heightScale, out position, out normal, out fraction );

		if ( !hit )
			return false;

		position = offset.PointToWorld( position );
		normal = offset.NormalToWorld( normal );
		return true;
	}

	private void CreateTextureMaps()
	{
		// Absolutely fucked if these aren't valid
		Assert.NotNull( Storage );
		Storage.LevelGaps( WholeMap );
		UpdateHoleState( WholeMap );
		BuildHeightData();
		CreateMaps();
	}
}
