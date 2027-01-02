namespace Sandbox;

/// <summary>
/// The lowest and highest height in square tiles of a heightmap, from <see cref="TileTexels"/> texels a side up to one
/// tile for the whole map, each level's tiles twice the size of the one below. Culling reads it to bound a region's
/// heights tighter than the terrain's whole height range. Heights are the heightmap's raw 16-bit values.
/// </summary>
internal sealed class TerrainHeightBounds
{
	public const int TileTexels = 16;

	/// <summary>The heightmap's size, in texels a side.</summary>
	public int Resolution { get; }

	// Per level, row-major, tiles a side at [level]
	private readonly ushort[][] _min, _max;
	private readonly int[] _tiles;

	private TerrainHeightBounds( int resolution, ushort[][] min, ushort[][] max, int[] tiles )
	{
		Resolution = resolution;
		_min = min;
		_max = max;
		_tiles = tiles;
	}

	public int Levels => _tiles.Length;

	/// <summary>Tiles a side at a level.</summary>
	public int Tiles( int level ) => _tiles[level];

	/// <summary>The lowest and highest height in a tile.</summary>
	public (ushort Low, ushort High) Range( int level, int x, int y ) => (_min[level][y * _tiles[level] + x], _max[level][y * _tiles[level] + x]);

	/// <summary>Tiles a side at each level, from <see cref="TileTexels"/>-texel tiles up to one for the whole map.</summary>
	public static int[] TileCounts( int resolution )
	{
		var tilesPerLevel = new List<int>();
		for ( int tiles = (resolution + TileTexels - 1) / TileTexels; ; tiles = (tiles + 1) / 2 )
		{
			tilesPerLevel.Add( tiles );
			if ( tiles == 1 ) break;
		}

		return [.. tilesPerLevel];
	}

	/// <summary>
	/// Build a map's bounds, a tile of it at a time. Those with no ground have a low above their high, which adds nothing to others'. With
	/// the previous bounds of the same map, only what's in <paramref name="part"/> (texels) is read, where it has changed since.
	/// </summary>
	public static TerrainHeightBounds Build( TerrainMap<ushort> heights, TerrainHeightBounds previous = null, RectInt part = default )
	{
		int resolution = heights.Resolution;
		var tilesPerLevel = TileCounts( resolution );
		int n = tilesPerLevel[0];
		var min = new ushort[tilesPerLevel.Length][];
		var max = new ushort[tilesPerLevel.Length][];
		if ( previous?.Resolution == resolution )
		{
			// A frame may be drawing with the previous one, so it isn't written to
			min[0] = (ushort[])previous._min[0].Clone();
			max[0] = (ushort[])previous._max[0].Clone();
		}
		else
		{
			part = new RectInt( 0, 0, resolution, resolution );
			min[0] = new ushort[n * n];
			max[0] = new ushort[n * n];
		}

		var (left, right) = TerrainTiles.Over( part.Left, part.Right, TileTexels, n );
		var (top, bottom) = TerrainTiles.Over( part.Top, part.Bottom, TileTexels, n );
		for ( int y = top; y <= bottom; y++ )
		{
			min[0].AsSpan( y * n + left, right - left + 1 ).Fill( ushort.MaxValue );
			max[0].AsSpan( y * n + left, right - left + 1 ).Clear();
		}

		heights.ForEach( 0, part, ( x, y, samples ) =>
		{
			const int inside = TerrainTiles.Texels / TileTexels;
			for ( int ty = Math.Max( y * inside, top ); ty <= Math.Min( (y + 1) * inside - 1, bottom ); ty++ )
			{
				for ( int tx = Math.Max( x * inside, left ); tx <= Math.Min( (x + 1) * inside - 1, right ); tx++ )
				{
					// Samples past the map's edges are the edges', so the tile has whole ones
					int first = ((ty - y * inside) * TileTexels + 1) * TerrainTiles.NormalHeights + (tx - x * inside) * TileTexels + 1;
					(min[0][ty * n + tx], max[0][ty * n + tx]) = Range( samples.AsSpan( first ), TerrainTiles.NormalHeights, TileTexels, TileTexels );
				}
			}
		} );

		return Build( resolution, min, max, tilesPerLevel );
	}

	private static (ushort Low, ushort High) Range( ReadOnlySpan<ushort> heights, int stride, int width, int height )
	{
		ushort low = ushort.MaxValue, high = 0;
		for ( int y = 0; y < height; y++ )
		{
			foreach ( var h in heights.Slice( y * stride, width ) )
			{
				if ( h < low ) low = h;
				if ( h > high ) high = h;
			}
		}

		return (low, high);
	}

	// The levels above the finest
	private static TerrainHeightBounds Build( int resolution, ushort[][] min, ushort[][] max, int[] tilesPerLevel )
	{
		for ( int level = 1; level < tilesPerLevel.Length; level++ )
		{
			int below = tilesPerLevel[level - 1];
			int n = tilesPerLevel[level];
			var lo = min[level] = new ushort[n * n];
			var hi = max[level] = new ushort[n * n];
			var loBelow = min[level - 1];
			var hiBelow = max[level - 1];

			for ( int ty = 0; ty < n; ty++ )
			{
				for ( int tx = 0; tx < n; tx++ )
				{
					ushort l = ushort.MaxValue, h = 0;
					for ( int cy = ty * 2; cy < Math.Min( ty * 2 + 2, below ); cy++ )
					{
						for ( int cx = tx * 2; cx < Math.Min( tx * 2 + 2, below ); cx++ )
						{
							l = Math.Min( l, loBelow[cy * below + cx] );
							h = Math.Max( h, hiBelow[cy * below + cx] );
						}
					}

					lo[ty * n + tx] = l;
					hi[ty * n + tx] = h;
				}
			}
		}

		return new TerrainHeightBounds( resolution, min, max, tilesPerLevel );
	}

	/// <summary>
	/// The lowest and highest height over the texels in [min, max), clamped to the map, from the tiles covering it: at most
	/// two a side, so it may span up to twice the region. False when the region misses the map.
	/// </summary>
	public bool Query( float minX, float minY, float maxX, float maxY, out ushort low, out ushort high )
	{
		low = ushort.MaxValue;
		high = 0;

		int x0 = Math.Max( (int)MathF.Floor( minX ), 0 ), y0 = Math.Max( (int)MathF.Floor( minY ), 0 );
		int x1 = Math.Min( (int)MathF.Ceiling( maxX ), Resolution ), y1 = Math.Min( (int)MathF.Ceiling( maxY ), Resolution );
		if ( x0 >= x1 || y0 >= y1 ) return false;

		// The smallest tiles at least as big as the region
		int size = Math.Max( x1 - x0, y1 - y0 );
		int level = 0;
		while ( level < _tiles.Length - 1 && (TileTexels << level) < size ) level++;

		int tileTexels = TileTexels << level;
		int n = _tiles[level];
		var lo = _min[level];
		var hi = _max[level];

		for ( int ty = y0 / tileTexels; ty <= (y1 - 1) / tileTexels; ty++ )
		{
			for ( int tx = x0 / tileTexels; tx <= (x1 - 1) / tileTexels; tx++ )
			{
				low = Math.Min( low, lo[ty * n + tx] );
				high = Math.Max( high, hi[ty * n + tx] );
			}
		}

		return true;
	}
}
