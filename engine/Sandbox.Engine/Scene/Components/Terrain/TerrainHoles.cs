namespace Sandbox;

/// <summary>
/// Which quadtree nodes of a terrain have holes and which have ground, by the tiles of <see cref="TerrainHeightBounds"/>. A node's
/// texels are those its vertices are on, so the first past its far edges are its too. Holes are cut by the vertices, so a node with a
/// hole's edge in it needs vertices near that edge however flat its ground is. One with no ground needn't be drawn.
/// </summary>
internal sealed class TerrainHoles
{
	private const int TileTexels = TerrainHeightBounds.TileTexels;

	[Flags]
	private enum Has : byte
	{
		Hole = 1,
		Ground = 2,
		Both = Hole | Ground
	}

	public int Resolution { get; }

	// Per level, row-major, nodes a side at [level]
	private readonly Has[][] _has;
	private readonly int[] _tiles;

	private TerrainHoles( int resolution, Has[][] has, int[] tiles )
	{
		Resolution = resolution;
		_has = has;
		_tiles = tiles;
	}

	/// <summary>Whether there are any in the whole map.</summary>
	public bool Any => (_has[^1][0] & Has.Hole) != 0;

	/// <summary>Whether a node has both holes and ground.</summary>
	public bool HasEdge( int level, int x, int y ) => _has[level][y * _tiles[level] + x] == Has.Both;

	/// <summary>Whether a node is all holes.</summary>
	public bool IsEmpty( int level, int x, int y ) => _has[level][y * _tiles[level] + x] == Has.Hole;

	/// <summary>
	/// Find a map's holes, a tile of it at a time. With the previous ones of the same map, only what's in <paramref name="part"/> (texels) is
	/// read, where it has changed since.
	/// </summary>
	public static TerrainHoles Build( TerrainMap<uint> control, TerrainHoles previous = null, RectInt part = default )
	{
		int resolution = control.Resolution;
		var tiles = TerrainHeightBounds.TileCounts( resolution );
		int n = tiles[0];
		var has = new Has[tiles.Length][];
		if ( previous?.Resolution == resolution )
		{
			// A frame may be drawing with the previous one, so it isn't written to
			has[0] = (Has[])previous._has[0].Clone();
		}
		else
		{
			part = new RectInt( 0, 0, resolution, resolution );
			has[0] = new Has[n * n];
		}

		var (left, right) = TerrainTiles.Over( part.Left, part.Right, TileTexels, n );
		var (top, bottom) = TerrainTiles.Over( part.Top, part.Bottom, TileTexels, n );
		for ( int y = top; y <= bottom; y++ )
			has[0].AsSpan( y * n + left, right - left + 1 ).Fill( Has.Hole );

		control.ForEach( 0, part, ( x, y, samples ) =>
		{
			const int inside = TerrainTiles.Texels / TileTexels;
			for ( int ty = Math.Max( y * inside, top ); ty <= Math.Min( (y + 1) * inside - 1, bottom ); ty++ )
			{
				for ( int tx = Math.Max( x * inside, left ); tx <= Math.Min( (x + 1) * inside - 1, right ); tx++ )
				{
					// Samples past the map's edges are the edges', so the tile has whole ones
					int first = (ty - y * inside) * TileTexels * TerrainTiles.Samples + (tx - x * inside) * TileTexels;
					has[0][ty * n + tx] = In( samples.AsSpan( first ), TerrainTiles.Samples, TileTexels + 1, TileTexels + 1 );
				}
			}
		} );

		return Build( resolution, has, tiles );
	}

	private static Has In( ReadOnlySpan<uint> control, int stride, int width, int height )
	{
		Has has = 0;
		for ( int y = 0; y < height && has != Has.Both; y++ )
		{
			foreach ( var packed in control.Slice( y * stride, width ) )
				has |= new CompactTerrainMaterial( packed ).IsHole ? Has.Hole : Has.Ground;
		}

		return has;
	}

	// The levels above the finest
	private static TerrainHoles Build( int resolution, Has[][] has, int[] tiles )
	{
		for ( int level = 1; level < tiles.Length; level++ )
		{
			int n = tiles[level], below = tiles[level - 1];
			has[level] = new Has[n * n];
			for ( int y = 0; y < below; y++ )
				for ( int x = 0; x < below; x++ )
					has[level][(y >> 1) * n + (x >> 1)] |= has[level - 1][y * below + x];
		}

		return new TerrainHoles( resolution, has, tiles );
	}
}
