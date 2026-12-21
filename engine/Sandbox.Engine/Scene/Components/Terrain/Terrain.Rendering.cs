using Sandbox.Rendering;
using System.Runtime.InteropServices;
using static Sandbox.ModelRenderer;

namespace Sandbox;

public partial class Terrain
{
	// I think I've made all of these public for the editor... Feels shitty
	public Texture HeightMap { get; private set; }
	public Texture ControlMap { get; private set; }

	// Baked geometric normal map, updated by a compute pass whenever the heightmap changes
	internal Texture NormalMap { get; private set; }
	ComputeShader _normalBakeCs;
	bool _normalBakeDirty;

	private TerrainClipmapSceneObject _so { get; set; }

	// The camera nodes are picked for
	CameraComponent ClipCamera => Scene.IsEditor ? Application.Editor.Camera : Scene.Camera;

	// A 60 degree horizontal field of view at 16:9 on a 1080p screen, before there's a camera
	const float DefaultTanHalfVerticalFov = 0.3248f;
	const float DefaultScreenHeight = 1080.0f;

	// The camera's screen height in pixels over 2 tan(fov/2): the pixels a unit spans at unit distance, or at any distance
	// when it's orthographic
	(float Scale, bool Orthographic) ProjectionScale()
	{
		var cam = ClipCamera;
		float tanHalf = DefaultTanHalfVerticalFov, height = DefaultScreenHeight;
		if ( cam.IsValid() )
		{
			var size = cam.ScreenRect.Size;
			if ( size.y > 0 ) height = size.y;
			if ( cam.Orthographic )
				return (height / MathF.Max( cam.OrthographicHeight, 1e-3f ), true);

			tanHalf = MathF.Tan( cam.FieldOfView.DegreeToRadian() * 0.5f );
			if ( cam.FovAxis == CameraComponent.Axis.Horizontal && size.x > 0 )
				tanHalf *= size.y / size.x;
		}

		return (height / (2.0f * tanHalf), false);
	}

	// What the scene object picks nodes by this frame
	TerrainClipmapSceneObject.LodInputs GetLodInputs()
	{
		float displacement = 0.0f;
		if ( UseVertexDisplacement )
		{
			foreach ( var material in Storage.Materials )
				displacement = MathF.Max( displacement, MathF.Abs( material?.DisplacementScale ?? 0.0f ) );
		}

		var (scale, orthographic) = ProjectionScale();
		return new( _heightBounds, _lodTree, _gpuDirty, displacement, scale, orthographic, LodPixelError );
	}

	// World units between heightmap texels
	float UnitsPerTexel => Storage.TerrainSize / Storage.Resolution;

	/// <summary>
	/// Create buffers needed for terrain rendering, set sane empties, always bound
	/// </summary>
	void CreateBuffers()
	{
		if ( TerrainBuffer != null )
			return;

		TerrainBuffer = new( 1 );
		MaterialsBuffer = new( 64 );

		// GPU allocation can fail (e.g. test runners without a render device)
		if ( !TerrainBuffer.IsValid || !MaterialsBuffer.IsValid )
			return;

		var gpuTerrain = new GPUTerrain()
		{
			Transform = Matrix.Identity,
			TransformInv = Matrix.Identity,
			HeightMapTextureID = 0,
			ControlMapTextureID = 0,
			UnitsPerTexel = 1024,
			HeightScale = 1024,
			HeightBlending = false,
			HeightBlendSharpness = 0
		};

		var gpuMaterials = new GPUTerrainMaterial[64];
		for ( int i = 0; i < 64; i++ )
		{
			gpuMaterials[i] = new GPUTerrainMaterial
			{
				BCRTextureID = 0,
				NHOTextureID = 0,
				UVScale = 1.0f,
				Metalness = 0.0f,
				NormalStrength = 1.0f,
				HeightBlendStrength = 1.0f,
				DisplacementScale = 0.0f,
				Flags = TerrainFlags.None,
			};
		}

		TerrainBuffer.SetData( MemoryMarshal.CreateReadOnlySpan( ref gpuTerrain, 1 ) );
		MaterialsBuffer.SetData( gpuMaterials );
	}

	void CreateClipmapSceneObject()
	{
		if ( !Active || !Graphics.IsAvailable || Storage is null )
			return;

		// These get created once
		CreateBuffers();

		Assert.NotNull( Scene );

		BackupRenderAttributes( _so?.Attributes );

		// A bake queued on the old scene object, not run yet, goes with it: bake again on the new one
		if ( _so is not null && _normalBakeCs is not null )
			_normalBakeDirty = true;

		_so?.Delete();
		_so = null;

		var material = MaterialOverride ?? Material.Load( "materials/core/terrain.vmat" );

		_so = new TerrainClipmapSceneObject( Scene.SceneWorld )
		{
			UnitsPerTexel = UnitsPerTexel,
			HeightScale = Storage.TerrainHeight,
		};

		// How many of the finest LOD levels carry the subdivided (displaceable) mesh
		int displacedLevels = SubdivisionFactor > 1 ? SubdivisionLodCount : 0;
		_so.Build( SubdivisionFactor, displacedLevels, material );

		_so.Tags.SetFrom( GameObject.Tags );
		_so.Transform = WorldTransform;
		_so.Component = this;

		_so.Flags.IsOpaque = true;
		_so.Flags.IsTranslucent = false;

		_so.Batchable = false;

		_so.Flags.ExcludeGameLayer = RenderType == ShadowRenderType.ShadowsOnly;
		_so.Flags.CastShadows = RenderType != ShadowRenderType.Off;

		RestoreRenderAttributes( _so.Attributes );

		// If we have no textures, push a grid texture (SUCKS)
		_so.Attributes.SetCombo( "D_GRID", Storage?.Materials.Count == 0 );

		_so.Attributes.Set( "TerrainHasHoles", _hasHoles );
		_so.Lod = GetLodInputs();

		_so.Attributes.Set( "Terrain", TerrainBuffer );
		_so.Attributes.Set( "TerrainMaterials", MaterialsBuffer );

		// Shaders compiled against the camera's rings place a node right around a centre of zero, without the rings' morph
		_so.Attributes.Set( "ClipCameraLocal", Vector2.Zero );
		_so.Attributes.Set( "ClipMorphStartCells", 1e9f );
		_so.Attributes.Set( "ClipMorphEndCells", 2e9f );

		// Displacement fades to zero at this distance; nodes nearer count it as error, so they're fine enough to show it
		float fadeDist = DisplacementFadeTexels * UnitsPerTexel * (1 << (Math.Max( displacedLevels, 1 ) - 1));
		_so.Attributes.Set( "DisplacementFadeDist", fadeDist );
		_so.DisplacementDistance = fadeDist;

		// We want these accessible globally too, probably
		Scene.RenderAttributes.Set( "Terrain", TerrainBuffer );
		Scene.RenderAttributes.Set( "TerrainMaterials", MaterialsBuffer );
		Scene.RenderAttributes.Set( "TerrainCount", 1 );
	}

	[StructLayout( LayoutKind.Sequential, Pack = 0 )]
	private struct GPUTerrain
	{
		public Matrix Transform;
		public Matrix TransformInv;

		public int HeightMapTextureID;
		public int ControlMapTextureID;

		public float UnitsPerTexel;
		public float HeightScale;

		public bool HeightBlending;
		public float HeightBlendSharpness;
		public int SamplerIndex;
		public int NormalMapTextureID;
	}

	[StructLayout( LayoutKind.Sequential )]
	private struct GPUTerrainMaterial
	{
		public int BCRTextureID;
		public int NHOTextureID;
		public float UVScale;
		public TerrainFlags Flags;
		public float Metalness;
		public float HeightBlendStrength;
		public float NormalStrength;
		public float DisplacementScale;
	}

	GpuBuffer<GPUTerrain> TerrainBuffer;
	GpuBuffer<GPUTerrainMaterial> MaterialsBuffer;

	/// <summary>
	/// Upload the Terrain buffer, this should be called when some base settings change.
	/// </summary>
	private void UpdateTerrainBuffer()
	{
		// No GPU, no GPU buffer..
		if ( !Graphics.IsAvailable )
			return;

		if ( Storage is null )
			return;

		// Buffer not created yet, or its GPU allocation failed
		if ( TerrainBuffer is not { IsValid: true } )
			return;

		var transform = Matrix.FromTransform( WorldTransform );

		var gpuTerrain = new GPUTerrain()
		{
			Transform = transform,
			TransformInv = transform.Inverted,
			HeightMapTextureID = HeightMap?.Index ?? 0,
			ControlMapTextureID = ControlMap?.Index ?? 0,
			UnitsPerTexel = UnitsPerTexel,
			HeightScale = Storage.TerrainHeight,
			HeightBlending = Storage.MaterialSettings.HeightBlendEnabled,
			HeightBlendSharpness = Storage.MaterialSettings.HeightBlendSharpness,
			SamplerIndex = SamplerState.GetBindlessIndex( Storage.MaterialSettings.Sampler ),
			NormalMapTextureID = NormalMap?.Index ?? 0,
		};

		// Upload to the GPU buffer
		TerrainBuffer.SetData( MemoryMarshal.CreateReadOnlySpan( ref gpuTerrain, 1 ) );

		if ( _so.IsValid() )
		{
			_so.UnitsPerTexel = UnitsPerTexel;
			_so.HeightScale = Storage.TerrainHeight;
		}
	}

	// Texels from the camera that vertex displacement fades out over, at the finest subdivided level
	const int DisplacementFadeTexels = 128;

	// Tile heights for culling and node errors for picking LODs, from the CPU heightmap. The errors are rebuilt off the main
	// thread after an edit; until they're in, the region edited on the GPU (not read back) draws in full detail.
	internal TerrainHeightBounds _heightBounds;
	internal TerrainLodTree _lodTree;
	internal RectInt? _gpuDirty;
	internal System.Threading.Tasks.Task<TerrainLodTree> _lodTreeBuild;
	bool _lodTreeStale;
	int _gpuEdits, _lodTreeBuildEdits;

	/// <summary>Rebuild the height data from the CPU heightmap. The node errors are built now when <paramref name="wait"/>, else off the main thread.</summary>
	internal void UpdateHeightData( bool wait )
	{
		// Nothing drawn yet: creating the texture maps builds it
		if ( !wait && _heightBounds is null )
			return;

		_heightBounds = TerrainHeightBounds.Build( Storage.HeightMap, Storage.Resolution );

		if ( !wait )
		{
			RebuildLodTree();
			return;
		}

		// A build still running read older heights
		_lodTreeBuild = null;
		_lodTreeStale = false;
		_lodTree = TerrainLodTree.Build( Storage.HeightMap, Storage.Resolution );
		_gpuDirty = null;
	}

	void RebuildLodTree()
	{
		if ( _lodTreeBuild is { IsCompleted: false } )
		{
			_lodTreeStale = true;
			return;
		}

		var heights = Storage.HeightMap;
		int resolution = Storage.Resolution;
		_lodTreeBuildEdits = _gpuEdits;
		_lodTreeBuild = System.Threading.Tasks.Task.Run( () => TerrainLodTree.Build( heights, resolution ) );
	}

	// Take a finished error build: it covers the GPU edits read back before it started
	internal void ApplyLodTree()
	{
		if ( _lodTreeBuild is not { IsCompleted: true } build )
			return;

		_lodTreeBuild = null;
		if ( build.IsFaulted )
			Log.Warning( build.Exception, "Terrain LOD errors failed to build" );
		else if ( Storage is not null && build.Result.Source == Storage.HeightMap )
		{
			_lodTree = build.Result;
			if ( _gpuEdits == _lodTreeBuildEdits ) _gpuDirty = null;
		}

		if ( _lodTreeStale && Storage is not null )
		{
			_lodTreeStale = false;
			RebuildLodTree();
		}
	}

	/// <summary>
	/// Heights in <paramref name="region"/> (texels) were edited on the GPU, and the CPU copy is stale there until they're read
	/// back: draw it in full detail and unculled by height, and rebake the normal map. Without a region, the stale height
	/// data is kept until the read back.
	/// </summary>
	internal void HeightsChangedOnGpu( RectInt? region )
	{
		_gpuEdits++;
		if ( region is { } r )
		{
			if ( _gpuDirty is { } dirty )
			{
				dirty.Add( r );
				r = dirty;
			}

			_gpuDirty = r;
		}

		RebakeNormalMap();
	}

	/// <summary>
	/// Rebuild the baked normal map after height edits.
	/// </summary>
	internal void RebakeNormalMap()
	{
		if ( !Graphics.IsAvailable || Storage is null )
			return;

		// Persistent UAV target, reused across bakes so the bindless index stays stable
		int res = Storage.Resolution;
		if ( NormalMap is null || NormalMap.Width != res )
		{
			NormalMap?.Dispose();

			NormalMap = Texture.Create( res, res, ImageFormat.RG1616 )
				.WithUAVBinding()
				.WithName( "terrain_normalmap" )
				.Finish();
		}

		// OnPreRender records the bake and the scene object runs it on the render thread.
		// The dirty flag coalesces rapid edits into one bake per frame.
		_normalBakeCs ??= new ComputeShader( "terrain/cs_terrain_normal" );
		_normalBakeDirty = true;

		// Resync the buffer's texture index (only changes if the texture was recreated)
		UpdateTerrainBuffer();
	}

	CommandList RecordNormalBake()
	{
		var cmd = new CommandList( "TerrainNormalBake" );
		cmd.Attributes.Set( "Heightmap", HeightMap );
		cmd.Attributes.Set( "OutputMap", NormalMap );
		cmd.Attributes.Set( "HeightScale", Storage.TerrainHeight );
		cmd.Attributes.Set( "UnitsPerTexel", UnitsPerTexel );

		cmd.DispatchCompute( _normalBakeCs, Storage.Resolution, Storage.Resolution, 1 );

		// Make the compute writes visible to the terrain shader sampling the texture
		cmd.UavBarrier( NormalMap );

		return cmd;
	}

	/// <summary>
	/// Upload the Materials buffer and update the collider's surfaces. Call this when materials are added, removed or modified.
	/// </summary>
	public unsafe void UpdateMaterialsBuffer()
	{
		UpdateColliderSurfaces();

		// No GPU, no GPU buffer..
		if ( !Graphics.IsAvailable )
			return;

		if ( Storage is null )
			return;

		// Buffer not created yet, or its GPU allocation failed
		if ( MaterialsBuffer is not { IsValid: true } )
			return;

		var gpuMaterials = new GPUTerrainMaterial[64];

		for ( int i = 0; i < 64; i++ )
		{
			var layer = Storage.Materials.ElementAtOrDefault( i );

			gpuMaterials[i] = new GPUTerrainMaterial
			{
				BCRTextureID = layer?.BCRTexture?.Index ?? 0,
				NHOTextureID = layer?.NHOTexture?.Index ?? 0,
				UVScale = 1.0f / (layer?.UVScale ?? 1.0f),
				Metalness = layer?.Metalness ?? 0.0f,
				NormalStrength = 1.0f / (layer?.NormalStrength ?? 1.0f),
				HeightBlendStrength = layer?.HeightBlendStrength ?? 1.0f,
				DisplacementScale = layer?.DisplacementScale ?? 0.0f,
				Flags = layer?.Flags ?? TerrainFlags.None,
			};
		}

		MaterialsBuffer.SetData( gpuMaterials );

		// If we have no textures, push a grid texture (SUCKS)
		_so.Attributes.SetCombo( "D_GRID", Storage.Materials.Count == 0 );
	}
}
