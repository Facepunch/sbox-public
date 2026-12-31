namespace Sandbox;

/// <summary>
/// How many texels of each quadtree node of a terrain are holes, by the tiles of <see cref="TerrainHeightBounds"/>. Holes are cut
/// by the vertices, so a node with a hole's edge in it needs vertices near that edge however flat its ground is.
/// </summary>
internal sealed class TerrainHoles
{
	private const int TileTexels = TerrainHeightBounds.TileTexels;

	public int Resolution { get; }

	// Per level, row-major, nodes a side at [level]
	private readonly int[][] _counts;
	private readonly int[] _tiles;

	private TerrainHoles( int resolution, int[][] counts, int[] tiles )
	{
		Resolution = resolution;
		_counts = counts;
		_tiles = tiles;
	}

	/// <summary>Hole texels in the whole map.</summary>
	public int Count => _counts[^1][0];

	/// <summary>Whether a node has both holes and ground.</summary>
	public bool HasEdge( int level, int x, int y )
	{
		int count = _counts[level][y * _tiles[level] + x];
		if ( count == 0 ) return false;

		int size = TileTexels << level;
		return count < Math.Min( size, Resolution - x * size ) * Math.Min( size, Resolution - y * size );
	}

	/// <summary>Count the holes, only again in <paramref name="region"/> (texels, on the map) when there's a previous count of the same map.</summary>
	public static TerrainHoles Build( uint[] control, int resolution, TerrainHoles previous, RectInt region )
	{
		var tiles = TerrainHeightBounds.TileCounts( resolution );
		if ( previous?.Resolution != resolution )
		{
			previous = null;
			region = new RectInt( 0, 0, resolution, resolution );
		}

		// A frame may be drawing with the previous one, so it isn't written to
		var counts = new int[tiles.Length][];
		counts[0] = previous is null ? new int[tiles[0] * tiles[0]] : (int[])previous._counts[0].Clone();

		if ( region.Width > 0 && region.Height > 0 )
		{
			System.Threading.Tasks.Parallel.For( region.Top / TileTexels, (region.Bottom - 1) / TileTexels + 1, ty =>
			{
				for ( int tx = region.Left / TileTexels; tx <= (region.Right - 1) / TileTexels; tx++ )
				{
					int x0 = tx * TileTexels, width = Math.Min( TileTexels, resolution - x0 );
					int count = 0;
					for ( int y = ty * TileTexels; y < Math.Min( (ty + 1) * TileTexels, resolution ); y++ )
					{
						foreach ( var packed in control.AsSpan( y * resolution + x0, width ) )
						{
							if ( new CompactTerrainMaterial( packed ).IsHole ) count++;
						}
					}

					counts[0][ty * tiles[0] + tx] = count;
				}
			} );
		}

		for ( int level = 1; level < tiles.Length; level++ )
		{
			int n = tiles[level], below = tiles[level - 1];
			counts[level] = new int[n * n];
			for ( int y = 0; y < below; y++ )
				for ( int x = 0; x < below; x++ )
					counts[level][(y >> 1) * n + (x >> 1)] += counts[level - 1][y * below + x];
		}

		return new TerrainHoles( resolution, counts, tiles );
	}
}
