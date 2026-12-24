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

	public static TerrainHeightBounds Build( ushort[] heights, int resolution )
	{
		var tilesPerLevel = TileCounts( resolution );
		int levels = tilesPerLevel.Length;
		var min = new ushort[levels][];
		var max = new ushort[levels][];

		int n = tilesPerLevel[0];
		min[0] = new ushort[n * n];
		max[0] = new ushort[n * n];

		System.Threading.Tasks.Parallel.For( 0, n, ty =>
		{
			int y0 = ty * TileTexels, y1 = Math.Min( y0 + TileTexels, resolution );
			for ( int tx = 0; tx < n; tx++ )
			{
				int x0 = tx * TileTexels, x1 = Math.Min( x0 + TileTexels, resolution );
				ushort lo = ushort.MaxValue, hi = 0;
				for ( int y = y0; y < y1; y++ )
				{
					var row = heights.AsSpan( y * resolution + x0, x1 - x0 );
					foreach ( var h in row )
					{
						if ( h < lo ) lo = h;
						if ( h > hi ) hi = h;
					}
				}

				min[0][ty * n + tx] = lo;
				max[0][ty * n + tx] = hi;
			}
		} );

		for ( int level = 1; level < levels; level++ )
		{
			int below = tilesPerLevel[level - 1];
			n = tilesPerLevel[level];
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
