using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Keeps the parts of a big terrain's maps that its views need on the GPU, in pools of tiles (<see cref="TerrainTilePool"/>). The
/// heights go by how far each tile's ground strays from the full-detail ground, as the mesh does. The control map and the normals share
/// a pool and go by how big their texels are on screen. A map no bigger than its pool isn't here: it's whole, in a texture of its own.
/// </summary>
internal sealed class TerrainStream : IDisposable
{
	private const int BytesPerHeight = 2, BytesPerSurface = 8;

	// How much finer the control map is where a hole has an edge. A texel left out there is ground where there's none, or a gap closed
	private const float HoleDetail = 2;

	// Tiles read from the maps at once, and put on the GPU in a frame
	private const int Loads = 32, UploadsPerFrame = 16;

	// What tiles are read from. Another takes its place when some of the maps change
	private volatile TerrainMapSource _maps;
	private readonly int _resolution;
	private readonly float _unitsPerTexel, _heightScale, _spacing;

	/// <summary>What's known of the ground, which tiles are picked by. <paramref name="Detailed"/> is where it's changing (<see cref="TerrainTilePool.Detailed"/>).</summary>
	public readonly record struct Shape( TerrainHeightBounds Bounds, TerrainLodTree Tree, TerrainHoles Holes, RectInt? Detailed = null );
	private Shape _shape;

	/// <summary>The pools, null for a map that's whole.</summary>
	public TerrainTilePool Heights { get; }
	public TerrainTilePool Surface { get; }

	public Texture HeightTexture { get; }
	public Texture ControlTexture { get; }
	public Texture NormalTexture { get; }

	// What was last picked for
	private TerrainTilePool.View[] _views = [];
	private int _viewCount = -1;
	private float _heightPixels, _surfacePixels;

	private readonly Load[] _loads = new Load[Loads];

	// For reading loaded tiles again, once something has changed
	private Load[] _reloads;

	// Reads a tile on a worker. Kept, with its samples, for the next one
	private sealed class Load : IThreadPoolWorkItem
	{
		public TerrainStream Stream;
		public TerrainTilePool Pool;
		public int Tile;
		public bool Busy, Failed;
		public volatile bool Done;

		// The maps changed since it started
		public bool Again;

		public readonly ushort[] Heights = new ushort[TerrainTiles.NormalHeights * TerrainTiles.NormalHeights];
		public readonly uint[] Control = new uint[TerrainTiles.Samples * TerrainTiles.Samples];
		public readonly uint[] Normals = new uint[TerrainTiles.Samples * TerrainTiles.Samples];

		public void Execute()
		{
			try
			{
				Stream.Read( this );
				Failed = false;
			}
			catch ( Exception e )
			{
				Log.Warning( e, "Terrain tile failed to load" );
				Failed = true;

				// Flat ground of the first material, not the last tile's, in case there's nothing coarser
				Array.Clear( Heights );
				Array.Clear( Control );
				Array.Fill( Normals, 0x80008000u );
			}

			Done = true;
		}
	}

	// A third of the budget is for heights
	private static int SlotsPerSide( long budget, bool heights )
	{
		long bytes = heights ? budget / 3 : budget - budget / 3;
		return (int)Math.Sqrt( bytes / (double)(TerrainTiles.Samples * TerrainTiles.Samples * (heights ? BytesPerHeight : BytesPerSurface)) );
	}

	private static bool Streams( int resolution, long budget, bool heights ) =>
		(long)resolution * resolution * (heights ? BytesPerHeight : BytesPerSurface) > (heights ? budget / 3 : budget - budget / 3);

	/// <summary>Whether any map of this size is too big for its share of a budget.</summary>
	public static bool Streams( int resolution, long budget ) => budget > 0 && (Streams( resolution, budget, true ) || Streams( resolution, budget, false ));

	public TerrainStream( TerrainMapSource maps, in Shape shape, float unitsPerTexel, float heightScale, long budget )
	{
		_maps = maps;
		_shape = shape;
		_resolution = shape.Bounds.Resolution;
		_unitsPerTexel = unitsPerTexel;
		_heightScale = heightScale;
		_spacing = unitsPerTexel / MathF.Max( heightScale, 1e-4f );

		if ( Streams( _resolution, budget, heights: true ) )
		{
			Heights = new TerrainTilePool( shape.Bounds, unitsPerTexel, heightScale, MissingHeights( shape ), SlotsPerSide( budget, heights: true ) ) { Detailed = shape.Detailed };
			HeightTexture = Pool( Heights, ImageFormat.R16, "terrain_heightpool" );
		}

		if ( Streams( _resolution, budget, heights: false ) )
		{
			Surface = new TerrainTilePool( shape.Bounds, unitsPerTexel, heightScale, MissingSurface( shape ), SlotsPerSide( budget, heights: false ) ) { Detailed = shape.Detailed };
			ControlTexture = Pool( Surface, ImageFormat.R32_UINT, "terrain_controlpool" );
			NormalTexture = Pool( Surface, ImageFormat.RG1616, "terrain_normalpool" );
		}

		for ( int i = 0; i < _loads.Length; i++ ) _loads[i] = new Load { Stream = this };
	}

	private Func<int, int, int, float> MissingHeights( Shape shape )
	{
		var error = shape.Tree.TileError( _heightScale );
		return ( level, x, y ) => shape.Holes.IsEmpty( level + TerrainTilePool.TileLevels, x, y ) ? -1 : error( level, x, y );
	}

	private Func<int, int, int, float> MissingSurface( Shape shape ) => ( level, x, y ) =>
	{
		int node = level + TerrainTilePool.TileLevels;
		return shape.Holes.IsEmpty( node, x, y ) ? -1 : _unitsPerTexel * (1 << level) * (shape.Holes.HasEdge( node, x, y ) ? HoleDetail : 1);
	};

	private static Texture Pool( TerrainTilePool pool, ImageFormat format, string name )
	{
		int size = pool.SlotsPerSide * TerrainTiles.Samples;
		return Texture.Create( size, size, format ).WithUAVBinding().WithName( name ).Finish();
	}

	public void Dispose()
	{
		HeightTexture?.Dispose();
		ControlTexture?.Dispose();
		NormalTexture?.Dispose();
	}

	/// <summary>
	/// Load and upload towards what the views want, a frame's worth. True when the page tables changed. <paramref name="heightPixels"/>
	/// is how many pixels off the ground may be, <paramref name="surfacePixels"/> how many a texel of the control map may cover.
	/// </summary>
	public bool Update( in Shape shape, ReadOnlySpan<TerrainTilePool.View> views, float heightPixels, float surfacePixels )
	{
		Reshape( shape );
		bool changed = Upload( UploadsPerFrame );
		Pick( views, heightPixels, surfacePixels );

		foreach ( var load in _loads )
		{
			if ( load.Busy ) continue;
			if ( !Next( load ) ) break;

			ThreadPool.UnsafeQueueUserWorkItem( load, preferLocal: false );
		}

		return changed;
	}

	/// <summary>Load everything the views want before returning.</summary>
	public void Fill( ReadOnlySpan<TerrainTilePool.View> views, float heightPixels, float surfacePixels )
	{
		Pick( views, heightPixels, surfacePixels );

		while ( true )
		{
			int count = 0;
			while ( count < _loads.Length && Next( _loads[count] ) ) count++;
			if ( count == 0 ) return;

			System.Threading.Tasks.Parallel.For( 0, count, i => _loads[i].Execute() );
			Upload( count );
		}
	}

	private void Reshape( in Shape shape )
	{
		if ( shape == _shape ) return;

		if ( shape.Bounds != _shape.Bounds || shape.Tree != _shape.Tree || shape.Holes != _shape.Holes )
		{
			Heights?.Refresh( shape.Bounds, MissingHeights( shape ) );
			Surface?.Refresh( shape.Bounds, MissingSurface( shape ) );
		}

		Heights?.Detailed = shape.Detailed;
		Surface?.Detailed = shape.Detailed;
		_shape = shape;
		_viewCount = -1;
	}

	/// <summary>Part of the maps changed. The loaded tiles that have some of it are read again before this returns.</summary>
	public void Reload( TerrainMapSource maps, Terrain.SyncFlags changed, RectInt part )
	{
		_maps = maps;

		// The ones being read may have what was there before
		foreach ( var load in _loads )
			load.Again |= load.Busy;

		var tiles = new List<(TerrainTilePool Pool, int Tile)>();
		if ( Heights is not null && changed.HasFlag( Terrain.SyncFlags.Height ) ) tiles.AddRange( Heights.LoadedIn( part ).Select( x => (Heights, x) ) );
		if ( Surface is not null ) tiles.AddRange( Surface.LoadedIn( part ).Select( x => (Surface, x) ) );

		_reloads ??= [.. Enumerable.Range( 0, Loads ).Select( _ => new Load { Stream = this } )];
		for ( int first = 0; first < tiles.Count; first += Loads )
		{
			int count = Math.Min( Loads, tiles.Count - first );
			System.Threading.Tasks.Parallel.For( 0, count, i =>
			{
				(_reloads[i].Pool, _reloads[i].Tile) = tiles[first + i];
				_reloads[i].Execute();
			} );

			for ( int i = 0; i < count; i++ )
				if ( !_reloads[i].Failed ) Write( _reloads[i], _reloads[i].Pool.Slot( _reloads[i].Tile ) );
		}
	}

	/// <summary>
	/// Part of the maps was changed on the GPU, and nothing else has it yet. Give it to the loaded tiles that have some of it. The normals of a
	/// coarse tile near where the edit's textures end are close, not exact.
	/// </summary>
	public void Draw( TerrainEdit edit, Terrain.SyncFlags changed, RectInt part )
	{
		if ( changed.HasFlag( Terrain.SyncFlags.Height ) )
		{
			edit.CopyToTiles( TerrainEdit.Copied.Heights, part, Heights, HeightTexture, _spacing );
			edit.CopyToTiles( TerrainEdit.Copied.Normals, part, Surface, NormalTexture, _spacing );
		}

		if ( changed.HasFlag( Terrain.SyncFlags.Control ) )
			edit.CopyToTiles( TerrainEdit.Copied.Control, part, Surface, ControlTexture, _spacing );
	}

	private int _heightsAt, _surfaceAt;

	private void Pick( ReadOnlySpan<TerrainTilePool.View> views, float heightPixels, float surfacePixels )
	{
		if ( _viewCount == views.Length && _heightPixels == heightPixels && _surfacePixels == surfacePixels && views.SequenceEqual( _views.AsSpan( 0, _viewCount ) ) )
			return;

		if ( _views.Length < views.Length ) _views = new TerrainTilePool.View[views.Length];
		views.CopyTo( _views );
		_viewCount = views.Length;
		_heightPixels = heightPixels;
		_surfacePixels = surfacePixels;

		Heights?.Pick( views, heightPixels );
		Surface?.Pick( views, surfacePixels );
		_heightsAt = _surfaceAt = 0;
	}

	// Give a load the next tile that's missing, the ground's shape first
	private bool Next( Load load )
	{
		int tile = Heights?.NextMissing( ref _heightsAt ) ?? -1;
		load.Pool = Heights;
		if ( tile < 0 )
		{
			tile = Surface?.NextMissing( ref _surfaceAt ) ?? -1;
			load.Pool = Surface;
		}

		if ( tile < 0 ) return false;

		load.Tile = tile;
		load.Busy = true;
		load.Done = false;
		return true;
	}

	private void Read( Load load )
	{
		var maps = _maps;
		var (level, x, y) = load.Pool.Unpack( load.Tile );
		maps.Heights.Read( level, x, y, load.Heights );

		if ( load.Pool == Heights )
		{
			// Without the border, which is only for normals
			for ( int row = 0; row < TerrainTiles.Samples; row++ )
				load.Heights.AsSpan( (row + 1) * TerrainTiles.NormalHeights + 1, TerrainTiles.Samples ).CopyTo( load.Heights.AsSpan( row * TerrainTiles.Samples ) );
			return;
		}

		maps.Control.Read( level, x, y, load.Control );
		TerrainTiles.Normals( load.Heights, _resolution, level, x, y, _spacing, load.Normals );
	}

	private bool Upload( int most )
	{
		bool changed = false;
		foreach ( var load in _loads )
		{
			if ( !load.Busy || !load.Done ) continue;

			if ( load.Again )
			{
				load.Again = false;
				load.Done = false;
				ThreadPool.UnsafeQueueUserWorkItem( load, preferLocal: false );
				continue;
			}

			if ( most-- == 0 ) break;

			load.Busy = false;
			if ( load.Failed && load.Pool.Fail( load.Tile ) ) continue;

			int slot = load.Pool.Place( load.Tile );
			if ( slot < 0 ) continue;

			changed = true;
			Write( load, slot );
		}

		return changed;
	}

	private void Write( Load load, int slot )
	{
		var (x, y) = load.Pool.SlotTexel( slot );
		if ( load.Pool == Heights )
		{
			Write<ushort>( HeightTexture, load.Heights, x, y );
			return;
		}

		Write<uint>( ControlTexture, load.Control, x, y );
		Write<uint>( NormalTexture, load.Normals, x, y );

		static void Write<T>( Texture texture, T[] samples, int x, int y ) where T : unmanaged =>
			texture.Update( new ReadOnlySpan<T>( samples, 0, TerrainTiles.Samples * TerrainTiles.Samples ), x, y, TerrainTiles.Samples, TerrainTiles.Samples );
	}
}
