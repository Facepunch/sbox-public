using Sandbox.Rendering;
using System.Runtime.InteropServices;

namespace Sandbox;

public partial class Terrain
{
	/// <summary>
	/// GPU memory for each terrain's maps. One whose maps are bigger keeps the parts its views need (<see cref="TerrainStream"/>).
	/// </summary>
	[ConVar( "r_terrain_pool", Min = 0, Help = "Megabytes of GPU memory for a terrain's maps. Bigger maps stream in as they're needed. 0 always keeps them whole." )]
	internal static int PoolMegabytes { get; set; } = 96;

	/// <summary>How many pixels a texel of a streamed control map may cover before a finer one loads.</summary>
	[ConVar( "r_terrain_texel_pixels", ConVarFlags.Cheat, Min = 0.1f )]
	internal static float TexelPixels { get; set; } = 2.0f;

	// Null while the maps are whole
	internal TerrainStream _stream;
	private int _streamPool;

	// Something read or wrote the whole maps. They stay whole then: it may well do it again
	private bool _wholeMaps;

	// The whole maps, null while they stream
	private Texture _heightMap, _controlMap;

	// Where shaders find a texel of a map that streams, the heights' pages then the surface's (sbox/terrain/maps.slangh)
	private GpuBuffer<uint> _pagesBuffer;
	private uint[] _pages = [];

	/// <summary>The whole heightmap on the GPU. A terrain whose maps stream loads all of them the first time this is read, and stops streaming.</summary>
	public Texture HeightMap
	{
		get
		{
			CatchUp();
			UseWholeMaps();
			return _heightMap;
		}
	}

	/// <summary>The whole control map on the GPU. A terrain whose maps stream loads all of them the first time this is read, and stops streaming.</summary>
	public Texture ControlMap
	{
		get
		{
			CatchUp();
			UseWholeMaps();
			return _controlMap;
		}
	}

	// Shaders compiled before maps streamed, or reading them raw, bind the "Terrain" buffer, which has the whole ones' textures
	private bool CanStream( bool knownShader ) => !_wholeMaps && knownShader && !Borealis.Shaders.ShaderStage.AnyBinds( "Terrain" );

	private Material DrawnMaterial => MaterialOverride ?? Material.Load( "materials/core/terrain.vmat" );

	/// <summary>Put the maps on the GPU: whole, or what the camera sees of them.</summary>
	private void CreateMaps()
	{
		DisposeMaps();
		_streamPool = PoolMegabytes;

		long budget = PoolMegabytes * 1024L * 1024L;
		if ( TerrainStream.Streams( Storage.Resolution, budget ) && CanStream( TerrainClipmapSceneObject.IsKnownShader( DrawnMaterial ) ) )
		{
			_stream = new TerrainStream( Storage.Source, StreamShape(), UnitsPerTexel, Storage.TerrainHeight, budget );
			if ( _stream.Heights is null ) CreateHeightTexture();
			if ( _stream.Surface is null ) CreateControlTexture();
			if ( _stream.Surface is null ) RebakeNormalMap( WholeMap );

			// All there for the first frame
			Span<TerrainTilePool.View> views = stackalloc TerrainTilePool.View[1];
			_stream.Fill( views[..CameraView( views )], LodPixelError, TexelPixels );
		}
		else
		{
			CreateHeightTexture();
			CreateControlTexture();
			RebakeNormalMap( WholeMap );
		}

		ShowEdits();
		UpdatePages();
	}

	// Tiles where the ground is changing have to show it, whatever they left out before
	private TerrainStream.Shape StreamShape()
	{
		var detailed = _staleErrors;
		foreach ( var (region, _) in _unread ) detailed = Union( detailed, region );
		return new( _heightBounds, _lodTree, _holes, detailed );
	}

	private void DisposeMaps()
	{
		_so?.CancelBake();
		_normalBakeRegion = null;

		// What's been edited and not read back is only in these
		if ( _unread.Count > 0 && _edit is { Heights.Lent: true } )
		{
			_edit.Keep();
			_heightMap = null;
		}

		_stream?.Dispose();
		_heightMap?.Dispose();
		_controlMap?.Dispose();
		NormalMap?.Dispose();

		_stream = null;
		_heightMap = null;
		_controlMap = null;
		NormalMap = null;
	}

	private void CreateHeightTexture() => _heightMap = CreateMap( Storage.Source.Heights, ImageFormat.R16, "terrain_heightmap" );
	private void CreateControlTexture() => _controlMap = CreateMap( Storage.Source.Control, ImageFormat.R32_UINT, "terrain_controlmap" );

	private static unsafe Texture CreateMap<T>( TerrainMap<T> map, ImageFormat format, string name ) where T : unmanaged
	{
		int size = map.Resolution;
		T* unpacked = null;
		try
		{
			ReadOnlySpan<T> texels = map.Whole;
			if ( map.Whole is null )
			{
				unpacked = (T*)NativeMemory.Alloc( (nuint)(size * size), (nuint)sizeof( T ) );
				map.ReadMap( unpacked );
				texels = new( unpacked, size * size );
			}

			return Texture.Create( size, size, format ).WithData( texels ).WithUAVBinding().WithName( name ).Finish();
		}
		finally
		{
			NativeMemory.Free( unpacked );
		}
	}

	/// <summary>Stop streaming for good: something needs the whole maps' textures.</summary>
	private void UseWholeMaps()
	{
		_wholeMaps = true;
		if ( _stream is null || Storage is null )
			return;

		CreateMaps();
		UpdateTerrainBuffer();
	}

	// The main camera, before anything has drawn the terrain. Returns how many views it wrote
	private int CameraView( Span<TerrainTilePool.View> views )
	{
		var camera = ClipCamera;
		if ( !camera.IsValid() )
			return 0;

		var (scale, orthographic) = ProjectionScale();
		views[0] = TerrainClipmapSceneObject.TileView( camera.GetFrustum(), MapTransform, MapTransform.PointToLocal( camera.WorldPosition ), scale, orthographic );
		return 1;
	}

	/// <summary>Stream a frame's worth towards what the views drawn lately see.</summary>
	private void UpdateStream()
	{
		Span<TerrainTilePool.View> views = stackalloc TerrainTilePool.View[TerrainClipmapSceneObject.MaxViews];
		int count = _so.NextFrame( views );

		// An edit on whole maps is only in their textures until it's read back
		bool canReplace = _stream is not null || _unread.Count == 0;
		if ( _streamPool != PoolMegabytes && canReplace && CanStream( _so.HasKnownShader ) )
		{
			CreateMaps();
			UpdateTerrainBuffer();
		}

		if ( _stream is null )
			return;

		if ( !CanStream( _so.HasKnownShader ) )
		{
			UseWholeMaps();
			return;
		}

		if ( count == 0 ) count = CameraView( views );
		if ( _stream.Update( StreamShape(), views[..count], LodPixelError, TexelPixels ) )
		{
			// What has just loaded doesn't have them
			ShowEdits();
			UpdatePages();
		}
	}

	private void UpdatePages()
	{
		int heights = _stream?.Heights?.Pages.Length ?? 0, surface = _stream?.Surface?.Pages.Length ?? 0;
		int count = Math.Max( heights + surface, 1 );
		if ( _pages.Length != count )
		{
			_pages = new uint[count];
			_pagesBuffer?.Dispose();
			_pagesBuffer = new GpuBuffer<uint>( count, GpuBuffer.UsageFlags.Structured, "TerrainPages" );
			if ( _so.IsValid() ) SetMapAttributes();
		}

		_stream?.Heights?.Pages.CopyTo( _pages, 0 );
		_stream?.Surface?.Pages.CopyTo( _pages, heights );
		if ( _pagesBuffer.IsValid ) _pagesBuffer.SetData( _pages );
	}

	private void SetMapAttributes()
	{
		_so.Attributes.Set( "TerrainMaps", _mapsBuffer );
		_so.Attributes.Set( "TerrainPages", _pagesBuffer );
		SetSceneAttributes();
	}

	/// <summary>Must match TerrainMaps in sbox/terrain/maps.slangh.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct GPUTerrainMaps
	{
		public Matrix Transform;
		public Matrix TransformInv;

		public int HeightTexture;
		public int ControlTexture;
		public int NormalTexture;
		public int Sampler;

		public float UnitsPerTexel;
		public float HeightScale;
		public int HeightBlending;
		public float HeightBlendSharpness;

		public int Resolution;
		public int HeightTextureSize;
		public int SurfaceTextureSize;
		public int PagesPerSide;

		public int HeightPages;
		public int SurfacePages;
		public Vector2 TilingOrigin;
	}

	private GpuBuffer<GPUTerrainMaps> _mapsBuffer;

	private void UpdateMapsBuffer( in GPUTerrain terrain )
	{
		if ( _mapsBuffer is not { IsValid: true } )
			return;

		var heights = _stream?.HeightTexture ?? _heightMap;
		var control = _stream?.ControlTexture ?? _controlMap;
		var maps = new GPUTerrainMaps
		{
			Transform = terrain.Transform,
			TransformInv = terrain.TransformInv,
			HeightTexture = heights?.Index ?? 0,
			ControlTexture = control?.Index ?? 0,
			NormalTexture = (_stream?.NormalTexture ?? NormalMap)?.Index ?? 0,
			Sampler = terrain.SamplerIndex,
			UnitsPerTexel = terrain.UnitsPerTexel,
			HeightScale = terrain.HeightScale,
			HeightBlending = terrain.HeightBlending ? 1 : 0,
			HeightBlendSharpness = terrain.HeightBlendSharpness,
			Resolution = Storage.Resolution,
			HeightTextureSize = heights?.Width ?? 1,
			SurfaceTextureSize = control?.Width ?? 1,
			PagesPerSide = TerrainTiles.Counts( Storage.Resolution )[0],
			HeightPages = _stream?.Heights is null ? -1 : 0,
			SurfacePages = _stream?.Surface is null ? -1 : _stream.Heights?.Pages.Length ?? 0,
			TilingOrigin = MapOrigin,
		};

		_mapsBuffer.SetData( MemoryMarshal.CreateReadOnlySpan( ref maps, 1 ) );
	}
}
