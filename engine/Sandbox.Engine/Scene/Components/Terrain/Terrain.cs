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

		if ( !Scene.GetAllComponents<Terrain>().Any( t => t != this && t.Active ) )
		{
			Scene.RenderAttributes.Set( "TerrainCount", 0 );
		}
	}

	// Tear down the scene object and the GPU textures. Shared by DestroyInternal and Create (which rebuilds them).
	void DisposeRenderResources()
	{
		BackupRenderAttributes( _so?.Attributes );
		_so?.Delete();
		_so = null;

		HeightMap?.Dispose();
		ControlMap?.Dispose();
		NormalMap?.Dispose();

		HeightMap = null;
		ControlMap = null;
		NormalMap = null;
		_normalBakeCs = null;
		_normalBakeDirty = false;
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

		_so.ReleaseRetired();
		ApplyLodTree();
		_so.LodTree = _lodTree;
		_so.Dirty = _gpuDirty;
		_so.ProjectionScale = ProjectionScale();
		_so.PixelError = LodPixelError;

		if ( _normalBakeDirty && _normalBakeCs is not null )
		{
			_normalBakeDirty = false;
			_so.QueueBake( RecordNormalBake() );
		}

		_so.Attributes.Set( "VertexDisplacement", UseVertexDisplacement );

		var cam = ClipCamera;
		if ( cam.IsValid() )
			_so.UpdateClipCamera( cam.WorldPosition );

		if ( Storage is null )
			return;

		float displacement = 0.0f;
		foreach ( var material in Storage.Materials )
		{
			// Tell texture streaming we want at least 4k textures if they have them
			// We could make this way way smarter, if materials are further away from us we can request a lower mip
			// if we're not using them at all, simply don't mark them as used

			material.BCRTexture?.MarkUsed( 4096 );
			material.NHOTexture?.MarkUsed( 4096 );

			displacement = MathF.Max( displacement, MathF.Abs( material.DisplacementScale ) );
		}

		_so.HeightMargin = UseVertexDisplacement ? displacement : 0.0f;
	}

	protected override void OnTagsChanged()
	{
		base.OnTagsChanged(); // Collider
		_so?.Tags.SetFrom( Tags );
	}

	/// <summary>
	/// Call on enable or storage change
	/// </summary>
	public void Create() => Create( rebuildCollider: true );

	void Create( bool rebuildCollider )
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
	}

	protected override void DrawGizmos()
	{
		base.DrawGizmos();

		if ( !Gizmo.Settings.Selection )
			return;

		if ( Gizmo.IsSelected )
		{
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.4f );
			if ( Storage != null )
				Gizmo.Draw.LineBBox( new BBox( Vector3.Zero, new Vector3( Storage.TerrainSize, Storage.TerrainSize, Storage.TerrainHeight ) ) );
		}
	}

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

	internal unsafe bool RayIntersects( Ray ray, float distance, out Vector3 position, out Vector3 normal, out float fraction )
	{
		position = default;
		normal = WorldTransform.Rotation.Up;
		fraction = 1f;

		// Read once: the native cast trusts the checked length, and a swap between reads would break it
		var storage = Storage;
		if ( storage?.HeightMap is not { } heightMap )
			return false;

		var resolution = storage.Resolution;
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

		if ( heightMap.Length != resolutionSquared )
			throw new InvalidOperationException( "Terrain data is invalid." );

		var sizeScale = storage.TerrainSize / resolution;
		var heightScale = storage.TerrainHeight / ushort.MaxValue;
		var offset = new Transform( new Vector3( 0.5f, 0.5f ) * sizeScale, Rotation.From( 0, 0, 90 ) );

		// Transform ray into local space
		ray = ray.ToLocal( WorldTransform.ToWorld( offset ) );

		fixed ( ushort* heights = &heightMap[0] )
		{
			if ( g_pPhysicsSystem.CastHeightField(
				out position,
				out normal,
				out fraction,
				ray.Position,
				ray.ProjectSafe( distance ),
				(IntPtr)heights,
				resolution,
				resolution,
				sizeScale,
				heightScale ) )
			{
				position = offset.PointToWorld( position );
				normal = offset.NormalToWorld( normal );

				return true;
			}
		}

		return false;
	}

	private void CreateTextureMaps()
	{
		// Absolutely fucked if these aren't valid
		Assert.NotNull( Storage );
		Assert.NotNull( Storage.HeightMap );
		Assert.NotNull( Storage.ControlMap );

		HeightMap?.Dispose();
		ControlMap?.Dispose();

		HeightMap = Texture.Create( Storage.Resolution, Storage.Resolution, ImageFormat.R16 )
			.WithData( new ReadOnlySpan<ushort>( Storage.HeightMap ) )
			.WithUAVBinding()
			.WithName( "terrain_heightmap" )
			.Finish();

		ControlMap = Texture.Create( Storage.Resolution, Storage.Resolution, ImageFormat.R32_UINT )
			.WithData( new ReadOnlySpan<UInt32>( Storage.ControlMap ) )
			.WithUAVBinding()
			.WithName( "terrain_controlmap" )
			.Finish();

		UpdateHoleState( new RectInt( 0, 0, Storage.Resolution, Storage.Resolution ) );
		UpdateHeightData( wait: true );
		RebakeNormalMap();
	}
}
