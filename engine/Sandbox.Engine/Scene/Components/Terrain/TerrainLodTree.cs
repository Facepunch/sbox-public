namespace Sandbox;

/// <summary>
/// How far each quadtree node of a terrain strays from its full-detail surface. A level-L node is the level-L tile of
/// <see cref="TerrainHeightBounds"/>: a <see cref="TerrainHeightBounds.TileTexels"/>-cell grid with 2^L texels a cell, its
/// vertices on texels' heights, as the collision's are. A node's error bounds every level-0 vertex's distance from the
/// node's surface: what its finer vertices miss of the coarse surface, plus its children's errors. Errors are in raw height
/// units / 65535.
/// </summary>
internal sealed class TerrainLodTree
{
	private const int Cells = TerrainHeightBounds.TileTexels;

	public int Resolution { get; }

	// Per level from 1, row-major, nodes a side at [level]
	private readonly float[][] _error;
	private readonly int[] _nodes;

	private TerrainLodTree( int resolution, float[][] error, int[] nodes )
	{
		Resolution = resolution;
		_error = error;
		_nodes = nodes;
	}

	/// <summary>A node's error. Level 0 is the full-detail surface itself.</summary>
	public float Error( int level, int x, int y ) => level == 0 ? 0.0f : _error[level][y * _nodes[level] + x];

	/// <summary>The largest error of the nodes in a tile (<see cref="TerrainTiles"/>) at the tile's level, in world units.</summary>
	public Func<int, int, int, float> TileError( float heightScale ) => ( level, x, y ) =>
	{
		const int nodes = TerrainTiles.Texels / Cells;
		float worst = 0.0f;
		for ( int ny = y * nodes; ny < Math.Min( (y + 1) * nodes, _nodes[level] ); ny++ )
			for ( int nx = x * nodes; nx < Math.Min( (x + 1) * nodes, _nodes[level] ); nx++ )
				worst = MathF.Max( worst, Error( level, nx, ny ) );

		return worst * MathF.Abs( heightScale );
	};

	/// <summary>
	/// Build a map's errors, a tile of it at a time. With the previous ones of the same map, only what's in <paramref name="part"/> (texels)
	/// is read, where it has changed since.
	/// </summary>
	public static TerrainLodTree Build( TerrainMap<ushort> heights, TerrainLodTree previous = null, RectInt part = default )
	{
		int resolution = heights.Resolution;
		var nodes = TerrainHeightBounds.TileCounts( resolution );
		var error = new float[nodes.Length][];
		if ( previous?.Resolution != resolution )
		{
			previous = null;
			part = new RectInt( 0, 0, resolution, resolution );
		}

		for ( int level = 1; level < nodes.Length; level++ )
		{
			// The tiles with the finer level's vertices for samples, or for those bigger than the whole map's tile, every step-th
			int n = nodes[level], fine = 1 << (level - 1);
			int tiles = Math.Min( level - 1, heights.Levels - 1 );
			int step = 1 << (level - 1 - tiles);
			int inside = TerrainTiles.Texels / (Cells * 2 * step);

			// A frame may be drawing with the previous one, so it isn't written to
			var errors = error[level] = previous is null ? new float[n * n] : (float[])previous._error[level].Clone();
			var (left, right) = TerrainTiles.Over( part.Left, part.Right, Cells * 2 * fine, n );
			var (top, bottom) = TerrainTiles.Over( part.Top, part.Bottom, Cells * 2 * fine, n );
			for ( int y = top; y <= bottom; y++ )
				errors.AsSpan( y * n + left, right - left + 1 ).Clear();

			heights.ForEach( tiles, part, ( tx, ty, samples ) =>
			{
				for ( int y = Math.Max( ty * inside, top ); y <= Math.Min( (ty + 1) * inside - 1, bottom ); y++ )
				{
					for ( int x = Math.Max( tx * inside, left ); x <= Math.Min( (tx + 1) * inside - 1, right ); x++ )
					{
						int first = ((y - ty * inside) * Cells * 2 * step + 1) * TerrainTiles.NormalHeights + (x - tx * inside) * Cells * 2 * step + 1;
						errors[y * n + x] = Missed( samples.AsSpan( first ), TerrainTiles.NormalHeights, step,
							Reach( resolution, x * Cells * 2 * fine, fine ), Reach( resolution, y * Cells * 2 * fine, fine ) );
					}
				}
			} );
		}

		AddChildren( error, nodes, part );
		return new TerrainLodTree( resolution, error, nodes );
	}

	// The last of a node's finer vertices, from texel start on, that its surface needs: the first past the map's edge, which the
	// triangles cut by it reach to
	private static int Reach( int resolution, int start, int fine ) => Math.Min( Cells * 2, (resolution - 1 - start) / fine + 1 );

	// How far the finer level's vertices are at most from a node's triangles (split along the x1y0 - x0y1 diagonal, as the block mesh is).
	// A vertex is step samples from the next
	private static float Missed( ReadOnlySpan<ushort> heights, int stride, int step, int lastX, int lastY )
	{
		float missed = 0.0f;
		for ( int b = 0; b <= lastY; b++ )
		{
			// The coarse rows above and below it
			var row = heights[(b * step * stride)..];
			var above = heights[((b & ~1) * step * stride)..];
			var below = heights[(((b + 1) & ~1) * step * stride)..];

			for ( int a = 0; a <= lastX; a++ )
			{
				int left = (a & ~1) * step, right = ((a + 1) & ~1) * step;

				// On a vertex or along an edge or the diagonal, halfway between the two at its ends
				float surface = ((float)above[right] + below[left]) * 0.5f;
				missed = MathF.Max( missed, MathF.Abs( row[a * step] - surface ) );
			}
		}

		return missed / 65535.0f;
	}

	// A node's error has its children's worst on top. Those that have some of a part have children that do
	private static void AddChildren( float[][] error, int[] nodes, RectInt part )
	{
		for ( int level = 2; level < nodes.Length; level++ )
		{
			int n = nodes[level], below = nodes[level - 1];
			var children = error[level - 1];
			var (left, right) = TerrainTiles.Over( part.Left, part.Right, Cells << level, n );
			var (top, bottom) = TerrainTiles.Over( part.Top, part.Bottom, Cells << level, n );
			for ( int y = top; y <= bottom; y++ )
			{
				for ( int x = left; x <= right; x++ )
				{
					float worst = 0.0f;
					for ( int cy = y * 2; cy < Math.Min( y * 2 + 2, below ); cy++ )
						for ( int cx = x * 2; cx < Math.Min( x * 2 + 2, below ); cx++ )
							worst = MathF.Max( worst, children[cy * below + cx] );

					error[level][y * n + x] += worst;
				}
			}
		}
	}
}
