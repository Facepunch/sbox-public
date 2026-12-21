namespace Sandbox;

/// <summary>
/// How far each quadtree node of a terrain strays from its full-detail surface. A level-L node is the level-L tile of
/// <see cref="TerrainHeightBounds"/>: a <see cref="TerrainHeightBounds.TileTexels"/>-cell grid with 2^L texels a cell, its
/// vertices at texel corners reading the heightmap there (the average of the four texels around, as the vertex shader's
/// bilinear sample of the full-res map does). A node's error bounds every level-0 vertex's distance from the node's surface:
/// what its finer vertices miss of the coarse surface, plus its children's errors. Errors are in raw height units / 65535.
/// </summary>
internal sealed class TerrainLodTree
{
	private const int Cells = TerrainHeightBounds.TileTexels;

	/// <summary>The heights it was built from.</summary>
	public ushort[] Source { get; }

	public int Resolution { get; }

	// Per level from 1, row-major, nodes a side at [level]
	private readonly float[][] _error;
	private readonly int[] _nodes;

	private TerrainLodTree( ushort[] source, int resolution, float[][] error, int[] nodes )
	{
		Source = source;
		Resolution = resolution;
		_error = error;
		_nodes = nodes;
	}

	/// <summary>A node's error. Level 0 is the full-detail surface itself.</summary>
	public float Error( int level, int x, int y ) => level == 0 ? 0.0f : _error[level][y * _nodes[level] + x];

	public static TerrainLodTree Build( ushort[] heights, int resolution )
	{
		var nodes = TerrainHeightBounds.TileCounts( resolution );
		var error = new float[nodes.Length][];

		// The surface at a texel corner, in raw height units
		float Corner( int x, int y )
		{
			int x0 = Math.Clamp( x - 1, 0, resolution - 1 ), x1 = Math.Clamp( x, 0, resolution - 1 );
			int y0 = Math.Clamp( y - 1, 0, resolution - 1 ), y1 = Math.Clamp( y, 0, resolution - 1 );
			return (heights[y0 * resolution + x0] + heights[y0 * resolution + x1] + heights[y1 * resolution + x0] + heights[y1 * resolution + x1]) * 0.25f;
		}

		for ( int level = 1; level < nodes.Length; level++ )
		{
			int n = nodes[level], below = nodes[level - 1];
			int coarse = 1 << level, fine = coarse >> 1;
			var errors = error[level] = new float[n * n];
			var childErrors = error[level - 1];

			System.Threading.Tasks.Parallel.For( 0, n, y =>
			{
				const int side = Cells + 1;
				Span<float> corners = stackalloc float[side * side];

				for ( int x = 0; x < n; x++ )
				{
					int ox = x * Cells * coarse, oy = y * Cells * coarse;

					for ( int cy = 0; cy <= Cells; cy++ )
						for ( int cx = 0; cx <= Cells; cx++ )
							corners[cy * side + cx] = Corner( ox + cx * coarse, oy + cy * coarse );

					// The finer level's vertices against the node's triangles (split along the x0y0 - x1y1 diagonal, as the block mesh is),
					// with the first past the map's edge, which the triangles cut by it reach to
					float missed = 0.0f;
					for ( int b = 0; b <= Cells * 2 && oy + (b - 1) * fine < resolution; b++ )
					{
						int cy = b >> 1;
						for ( int a = 0; a <= Cells * 2 && ox + (a - 1) * fine < resolution; a++ )
						{
							int cx = a >> 1;
							float c00 = corners[cy * side + cx];
							float surface = ((a & 1) << 1 | (b & 1)) switch
							{
								0 => c00,
								2 => (c00 + corners[cy * side + cx + 1]) * 0.5f,
								1 => (c00 + corners[(cy + 1) * side + cx]) * 0.5f,
								_ => (c00 + corners[(cy + 1) * side + cx + 1]) * 0.5f,
							};

							missed = MathF.Max( missed, MathF.Abs( Corner( ox + a * fine, oy + b * fine ) - surface ) );
						}
					}

					float children = 0.0f;
					if ( childErrors is not null )
					{
						for ( int cy = y * 2; cy < Math.Min( y * 2 + 2, below ); cy++ )
							for ( int cx = x * 2; cx < Math.Min( x * 2 + 2, below ); cx++ )
								children = MathF.Max( children, childErrors[cy * below + cx] );
					}

					errors[y * n + x] = missed / 65535.0f + children;
				}
			} );
		}

		return new TerrainLodTree( heights, resolution, error, nodes );
	}
}
