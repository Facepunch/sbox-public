namespace Sandbox;

/// <summary>
/// Which tiles (<see cref="TerrainTiles"/>) of a terrain's maps are on the GPU. It has a fixed number of slots, picks the tiles the
/// views want most, and keeps the page table shaders find them by: for each finest-level tile, where the finest loaded tile over it
/// is. The coarsest tile covers the whole map and never leaves, so there's always something to draw.
/// </summary>
internal sealed class TerrainTilePool
{
	/// <summary>What a view asks for, in terrain-local space. Planes face inwards.</summary>
	public readonly record struct View( Vector3 Camera, Vector3 Scale, float ProjectionScale, bool Orthographic, Plane Left, Plane Right, Plane Top, Plane Bottom );

	/// <summary>How much less detail tiles out of a view's sight get. They're there already when it turns, two levels coarser.</summary>
	private const float OutOfSight = 0.25f;

	// A tile whose children are loaded keeps them until others want their slots this much more
	private const float Keep = 1.25f;

	private const int NotLoaded = -1, Loading = -2, Unreadable = -3;

	// A page with nothing over it, coarser than any tile
	private const uint NoPage = 15;

	private TerrainHeightBounds _bounds;
	private readonly float _heightScale, _unitsPerTexel;

	// Tiles a side at each level, and where the level's tiles start in the arrays by tile
	private readonly int[] _side, _first;

	// By tile: its slot, the last pick that wanted it, the detail in world units that's missing without its children, its score, and
	// the next in its list
	private readonly int[] _slot, _lastWanted;
	private readonly float[] _missing, _score;
	private readonly int[] _next;

	// By slot: the tile in it
	private readonly int[] _tile;
	private int _pick;

	// Tiles waiting for their children to be wanted, in lists by score, 32 to each doubling of it, one-based
	private readonly int[] _byScore = new int[1 << 13];
	private readonly int[] _wanted;

	public int Resolution { get; }

	/// <summary>Finest-level tiles a side: the page table's size.</summary>
	public int PagesPerSide => _side[0];

	public int Levels => _side.Length;

	/// <summary>Slots a side in the pool's textures.</summary>
	public int SlotsPerSide { get; }

	public int Slots => _tile.Length;

	/// <summary>
	/// By finest-level tile, row-major: the level of the finest tile loaded over it (4 bits), then the first texel in the pool's
	/// textures of that tile's slot, x and y (14 bits each).
	/// </summary>
	public uint[] Pages { get; }

	/// <summary>Moves on with every change to <see cref="Pages"/>.</summary>
	public int Version { get; private set; }

	/// <summary>The tiles the last pick wants, those it wants most first, parents before their children.</summary>
	public ReadOnlySpan<int> Wanted => _wanted.AsSpan( 0, WantedCount );
	public int WantedCount { get; private set; }

	/// <param name="bounds">The heightmap's tile heights.</param>
	/// <param name="unitsPerTexel">World units between the map's texels.</param>
	/// <param name="heightScale">World units of the full height range.</param>
	/// <param name="missing">The detail in world units a tile (level, x, y) leaves out, or less than 0 if there's nothing in it to load.</param>
	/// <param name="slotsPerSide">Slots a side in the pool's textures.</param>
	public TerrainTilePool( TerrainHeightBounds bounds, float unitsPerTexel, float heightScale, Func<int, int, int, float> missing, int slotsPerSide )
	{
		_unitsPerTexel = unitsPerTexel;
		_heightScale = heightScale;
		Resolution = bounds.Resolution;
		SlotsPerSide = slotsPerSide;

		_side = TerrainTiles.Counts( Resolution );
		_first = new int[_side.Length];
		int tiles = 0;
		for ( int level = 0; level < _side.Length; level++ )
		{
			_first[level] = tiles;
			tiles += _side[level] * _side[level];
		}

		_slot = new int[tiles];
		_slot.AsSpan().Fill( NotLoaded );
		_lastWanted = new int[tiles];
		_missing = new float[tiles];
		_score = new float[tiles];
		_next = new int[tiles];
		Refresh( bounds, missing );

		_tile = new int[slotsPerSide * slotsPerSide];
		_tile.AsSpan().Fill( NotLoaded );
		_wanted = new int[Math.Min( _tile.Length, tiles )];
		Pages = new uint[PagesPerSide * PagesPerSide];
		Pages.AsSpan().Fill( NoPage );
	}

	/// <summary>The ground has changed: pick by these from now on. The parameters are the constructor's.</summary>
	public void Refresh( TerrainHeightBounds bounds, Func<int, int, int, float> missing )
	{
		_bounds = bounds;
		for ( int tile = 0; tile < _missing.Length; tile++ )
		{
			var (level, x, y) = Unpack( tile );
			_missing[tile] = missing( level, x, y );
		}
	}

	/// <summary>Texels where the ground is changing and what tiles leave out isn't known. They go by how big their own texels are.</summary>
	public RectInt? Detailed { get; set; }

	private float Missing( int tile, int level, int x, int y )
	{
		int size = TerrainTiles.Texels << level;
		return Detailed is { } part && part.Left <= (x + 1) * size && part.Right > x * size && part.Top <= (y + 1) * size && part.Bottom > y * size
			? MathF.Max( _missing[tile], _unitsPerTexel * (1 << level) ) : _missing[tile];
	}

	private static uint Page( int level, int x, int y ) => (uint)level | (uint)x << 4 | (uint)y << 18;

	public (int Level, int X, int Y) Unpack( int tile )
	{
		int level = 0;
		while ( level + 1 < _first.Length && _first[level + 1] <= tile ) level++;
		tile -= _first[level];
		return (level, tile % _side[level], tile / _side[level]);
	}

	/// <summary>The first texel of a slot in the pool's textures.</summary>
	public (int X, int Y) SlotTexel( int slot ) => (slot % SlotsPerSide * TerrainTiles.Samples, slot / SlotsPerSide * TerrainTiles.Samples);

	public bool IsLoaded( int tile ) => _slot[tile] >= 0;

	/// <summary>The slot a loaded tile is in.</summary>
	public int Slot( int tile ) => _slot[tile];

	/// <summary>
	/// The loaded tiles that have something from these texels: samples of them or right after them, or a normal from the height of one.
	/// </summary>
	public IEnumerable<int> LoadedIn( RectInt part )
	{
		for ( int level = 0; level < _side.Length; level++ )
		{
			int step = 1 << level, size = TerrainTiles.Texels << level;
			var (left, right) = TerrainTiles.Over( part.Left - step, part.Right + step, size, _side[level] );
			var (top, bottom) = TerrainTiles.Over( part.Top - step, part.Bottom + step, size, _side[level] );
			for ( int y = top; y <= bottom; y++ )
			{
				for ( int x = left; x <= right; x++ )
				{
					int tile = _first[level] + y * _side[level] + x;
					if ( IsLoaded( tile ) ) yield return tile;
				}
			}
		}
	}

	/// <summary>
	/// Pick the tiles the views want: those that leave out more than <paramref name="pixels"/> pixels are split, the ones that show most
	/// first, for as long as there are slots.
	/// </summary>
	public void Pick( ReadOnlySpan<View> views, float pixels )
	{
		_pick++;
		WantedCount = 0;
		Array.Clear( _byScore );

		int root = _slot.Length - 1;
		Want( root );
		int highest = Queue( views, pixels, root, float.MaxValue );

		for ( int list = highest, last = ScoreList( pixels ); list >= last; list-- )
		{
			while ( _byScore[list] is var first && first > 0 )
			{
				if ( WantedCount + 4 > _wanted.Length ) return;

				int tile = first - 1;
				_byScore[list] = _next[tile];

				var (level, x, y) = Unpack( tile );
				int below = _side[level - 1];
				for ( int cy = y * 2; cy < Math.Min( y * 2 + 2, below ); cy++ )
				{
					for ( int cx = x * 2; cx < Math.Min( x * 2 + 2, below ); cx++ )
					{
						int child = _first[level - 1] + cy * below + cx;
						if ( Missing( child, level - 1, cx, cy ) < 0 ) continue;

						Want( child );
						Queue( views, pixels, child, _score[tile] );
					}
				}
			}
		}

		void Want( int tile )
		{
			_wanted[WantedCount++] = tile;
			_lastWanted[tile] = _pick;
		}
	}

	private static int ScoreList( float score ) => BitConverter.SingleToInt32Bits( score ) >> 18;

	// Queue a tile to be split if what it leaves out shows. Its score is never above its parent's, whose list is the last one that can
	// be added to
	private int Queue( ReadOnlySpan<View> views, float pixels, int tile, float most )
	{
		var (level, x, y) = Unpack( tile );
		if ( level == 0 ) return -1;

		float score = 0.0f;
		foreach ( ref readonly var view in views ) score = MathF.Max( score, Pixels( view, tile, level, x, y ) );
		if ( HasLoadedChild( level, x, y ) ) score *= Keep;
		score = _score[tile] = MathF.Min( score, most );
		if ( !(score > pixels) ) return -1;

		int list = ScoreList( score );
		_next[tile] = _byScore[list];
		_byScore[list] = tile + 1;
		return list;
	}

	// How many pixels of a view the detail a tile leaves out covers, at its nearest point
	private float Pixels( in View view, int tile, int level, int x, int y )
	{
		float size = (TerrainTiles.Texels << level) * _unitsPerTexel, edge = Resolution * _unitsPerTexel;
		var (low, high) = _bounds.Range( level + TileLevels, x, y );
		float a = low / 65535.0f * _heightScale, b = high / 65535.0f * _heightScale;
		var mins = new Vector3( x * size, y * size, MathF.Min( a, b ) );
		var maxs = new Vector3( MathF.Min( (x + 1) * size, edge ), MathF.Min( (y + 1) * size, edge ), MathF.Max( a, b ) );

		var scale = view.Scale;
		float pixels = Missing( tile, level, x, y ) * view.ProjectionScale * MathF.Max( MathF.Max( MathF.Abs( scale.x ), MathF.Abs( scale.y ) ), MathF.Abs( scale.z ) );
		if ( !view.Orthographic )
		{
			var c = view.Camera;
			var offset = new Vector3( Math.Clamp( c.x, mins.x, maxs.x ), Math.Clamp( c.y, mins.y, maxs.y ), Math.Clamp( c.z, mins.z, maxs.z ) ) - c;
			pixels /= MathF.Max( (offset * scale).Length, 1e-3f );
		}

		bool seen = InFront( view.Left, mins, maxs ) && InFront( view.Right, mins, maxs ) && InFront( view.Top, mins, maxs ) && InFront( view.Bottom, mins, maxs );
		return seen ? pixels : pixels * OutOfSight;
	}

	/// <summary>The level of the height bounds whose tiles are the finest of these.</summary>
	public static readonly int TileLevels = System.Numerics.BitOperations.Log2( TerrainTiles.Texels / TerrainHeightBounds.TileTexels );

	private static bool InFront( in Plane p, Vector3 mins, Vector3 maxs ) =>
		(p.Normal.x < 0 ? mins.x : maxs.x) * p.Normal.x + (p.Normal.y < 0 ? mins.y : maxs.y) * p.Normal.y + (p.Normal.z < 0 ? mins.z : maxs.z) * p.Normal.z >= p.Distance;

	private bool HasLoadedChild( int level, int x, int y )
	{
		int below = _side[level - 1], first = _first[level - 1];
		for ( int cy = y * 2; cy < Math.Min( y * 2 + 2, below ); cy++ )
			for ( int cx = x * 2; cx < Math.Min( x * 2 + 2, below ); cx++ )
				if ( _slot[first + cy * below + cx] >= 0 ) return true;

		return false;
	}

	/// <summary>Take the next wanted tile that isn't loaded or loading, or -1. <paramref name="at"/> is how far through them it is.</summary>
	public int NextMissing( ref int at )
	{
		while ( at < WantedCount )
		{
			int tile = _wanted[at++];
			if ( _slot[tile] != NotLoaded ) continue;

			_slot[tile] = Loading;
			return tile;
		}

		return -1;
	}

	/// <summary>
	/// A tile can't be read. It's never asked for again, and what's over it stays in its place. False for the one over the whole map, which
	/// something has to be placed for.
	/// </summary>
	public bool Fail( int tile )
	{
		if ( tile == _slot.Length - 1 ) return false;

		_slot[tile] = Unreadable;
		return true;
	}

	/// <summary>
	/// A tile has loaded: give it a slot and point the page table at it. -1 when every slot holds a tile that's wanted, and it's dropped.
	/// </summary>
	public int Place( int tile )
	{
		_slot[tile] = NotLoaded;

		// An empty slot, else the one whose tile was wanted longest ago
		int slot = -1;
		for ( int i = 0; i < _tile.Length; i++ )
		{
			if ( _tile[i] == NotLoaded )
			{
				slot = i;
				break;
			}

			int wanted = _lastWanted[_tile[i]];
			if ( wanted != _pick && (slot < 0 || wanted < _lastWanted[_tile[slot]]) ) slot = i;
		}

		if ( slot < 0 ) return -1;

		if ( _tile[slot] is var old and not NotLoaded )
		{
			_slot[old] = NotLoaded;
			var (level, x, y) = Unpack( old );
			Point( level, x, y, finer: false, LoadedAbove( level, x, y ) );
		}

		_slot[tile] = slot;
		_tile[slot] = tile;

		{
			var (level, x, y) = Unpack( tile );
			var (px, py) = SlotTexel( slot );
			Point( level, x, y, finer: true, Page( level, px, py ) );
		}

		Version++;
		return slot;
	}

	// The page of the finest loaded tile over one that's leaving
	private uint LoadedAbove( int level, int x, int y )
	{
		while ( ++level < _side.Length )
		{
			x >>= 1;
			y >>= 1;
			if ( _slot[_first[level] + y * _side[level] + x] is var slot and >= 0 )
			{
				var (px, py) = SlotTexel( slot );
				return Page( level, px, py );
			}
		}

		return NoPage;
	}

	// Point the pages under a tile elsewhere: those with nothing as fine, or those that were its own
	private void Point( int level, int x, int y, bool finer, uint page )
	{
		int right = Math.Min( (x + 1) << level, PagesPerSide ), bottom = Math.Min( (y + 1) << level, PagesPerSide );
		for ( int py = y << level; py < bottom; py++ )
		{
			for ( int px = x << level; px < right; px++ )
			{
				ref uint old = ref Pages[py * PagesPerSide + px];
				int at = (int)(old & 15u);
				if ( finer ? at > level : at == level ) old = page;
			}
		}
	}
}
