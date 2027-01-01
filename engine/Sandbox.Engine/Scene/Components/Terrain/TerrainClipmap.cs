using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// The terrain's instanced geometry: one square block mesh every quadtree node draws (<see cref="TerrainLodSelection"/>),
/// and the per-node data the vertex shader (sbox/terrain/clipmap.slangh) places it by.
/// </summary>
internal static class TerrainClipmap
{
	[StructLayout( LayoutKind.Sequential )]
	public struct PosVertex
	{
		[VertexLayout.Position]
		public Vector3 position; // xy = block-local coord in [0, cells a side]

		public PosVertex( Vector3 position ) => this.position = position;
	}

	// Per node. Must match TerrainMeshlet (clipmap.slangh).
	[StructLayout( LayoutKind.Sequential )]
	public struct Meshlet
	{
		// The node's lower corner, in its own cells. Shaders already compiled read this, so its meaning can't change
		public Vector2 BlockOffset;

		// 2^Level texels a cell
		public int Level;

		// Bits 0-3: edges facing a coarser neighbour (TerrainLodSelection.EdgeMinX...); 4-11: cells a side; 12-15: that
		// neighbour's mesh subdivision; 16-19: edges facing a neighbour that isn't subdivided
		public uint Pad;
	}

	// The one mesh every meshlet instances: a blockSize x blockSize grid of quads over [0, blockSize].
	// density subdivides each cell further.
	public static Mesh BuildBlockMesh( int blockSize, int density, Material material )
	{
		density = Math.Max( 1, density );
		int quads = blockSize * density;
		int side = quads + 1;
		float step = 1.0f / density;

		var vertices = new List<PosVertex>( side * side );
		for ( int y = 0; y <= quads; y++ )
			for ( int x = 0; x <= quads; x++ )
				vertices.Add( new PosVertex( new Vector3( x * step, y * step, 0 ) ) );

		var indices = BlockIndices( quads );
		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer( vertices.Count, vertices );
		mesh.CreateIndexBuffer( indices.Count, indices );
		return mesh;
	}

	// Two triangles for each quad of a block, whose vertices are row by row
	internal static List<int> BlockIndices( int quads )
	{
		var indices = new List<int>( quads * quads * 6 );
		int Idx( int x, int y ) => y * (quads + 1) + x;

		for ( int y = 0; y < quads; y++ )
		{
			for ( int x = 0; x < quads; x++ )
			{
				// Split where the collision's heightfield splits its cells (b3GetHeightFieldTriangle), so slopes match it too
				int a = Idx( x, y ), b = Idx( x + 1, y ), c = Idx( x + 1, y + 1 ), d = Idx( x, y + 1 );
				indices.Add( a ); indices.Add( b ); indices.Add( d );
				indices.Add( b ); indices.Add( c ); indices.Add( d );
			}
		}

		return indices;
	}
}
