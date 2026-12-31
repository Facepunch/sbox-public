using Sandbox.AssetCompiler.Physics;

namespace TestAssetCompiler;

[TestClass]
public class CollisionMeshTest
{
	/// <summary>A hilly square of two triangles per cell.</summary>
	static (Vector3[] Vertices, int[] Indices) Ground( int cells, Func<int, int, float> height )
	{
		var side = cells + 1;
		var vertices = new Vector3[side * side];
		for ( var i = 0; i < vertices.Length; i++ ) vertices[i] = new( i % side * 10, i / side * 10, height( i % side, i / side ) );
		var indices = new List<int>();
		for ( var y = 0; y < cells; y++ )
		{
			for ( var x = 0; x < cells; x++ )
			{
				var corner = y * side + x;
				indices.AddRange( corner, corner + 1, corner + side + 1, corner, corner + side + 1, corner + side );
			}
		}
		return (vertices, [.. indices]);
	}

	static CollisionMesh Create( Vector3[] vertices, int[] indices, byte[] materials = null )
	{
		var mesh = CollisionMesh.Create( vertices, indices, materials, out var error );
		Assert.IsNotNull( mesh, error );
		return mesh;
	}

	[TestMethod]
	public void EveryTriangleIsInItsLeafsBox()
	{
		// Enough for it to be built on several threads
		var (vertices, indices) = Ground( 150, ( x, y ) => MathF.Sin( x * 0.3f ) * 50 + MathF.Cos( y * 0.2f ) * 30 );
		var mesh = Create( vertices, indices );
		Assert.AreEqual( indices.Length, mesh.Triangles.Length );

		var seen = new int[mesh.Triangles.Length / 3];
		Visit( 0, mesh.Min, mesh.Max );
		Assert.IsTrue( seen.All( x => x == 1 ) );

		void Visit( int index, Vector3 min, Vector3 max )
		{
			var node = mesh.Nodes[index];
			Assert.IsTrue( node.Min.x >= min.x && node.Min.y >= min.y && node.Min.z >= min.z && node.Max.x <= max.x && node.Max.y <= max.y && node.Max.z <= max.z );
			if ( node.Type != CollisionMesh.Node.Leaf )
			{
				Visit( index + 1, node.Min, node.Max );
				Visit( index + node.Count, node.Min, node.Max );
				return;
			}
			for ( var i = 0; i < node.Count; i++ )
			{
				var triangle = (int)node.FirstTriangle + i;
				seen[triangle]++;
				foreach ( var corner in mesh.Triangles.AsSpan( triangle * 3, 3 ) ) Assert.IsTrue( new BBox( node.Min, node.Max ).Contains( mesh.Vertices[corner] ) );
			}
		}
	}

	[TestMethod]
	public void SurfacesFollowTheirTriangles()
	{
		var (vertices, indices) = Ground( 20, ( x, y ) => 0 );
		var materials = Enumerable.Range( 0, indices.Length / 3 ).Select( i => (byte)(vertices[indices[i * 3]].x / 10) ).ToArray();
		var mesh = Create( vertices, indices, materials );
		for ( var i = 0; i < mesh.Materials.Length; i++ ) Assert.AreEqual( (byte)(mesh.Vertices[mesh.Triangles[i * 3]].x / 10), mesh.Materials[i] );
	}

	[TestMethod]
	public void SharedEdgesKnowWhichWayTheyFold()
	{
		int[] indices = [0, 1, 2, 1, 0, 3];
		Assert.AreEqual( 0x11, FlagsWith( 0 ) );
		Assert.AreEqual( 0x10, FlagsWith( -5 ) );
		Assert.AreEqual( 0x01, FlagsWith( 5 ) );

		int FlagsWith( float height )
		{
			var mesh = Create( [new( 0, 0, 0 ), new( 10, 0, 0 ), new( 0, 10, 0 ), new( 0, -10, height )], indices );
			Assert.AreEqual( mesh.Flags[0], mesh.Flags[1] );
			return mesh.Flags[0];
		}
	}

	[TestMethod]
	public void TrianglesAndVerticesOfNoUseAreLeftOut()
	{
		var mesh = Create( [new( 5 ), new( 0, 0, 0 ), new( 10, 0, 0 ), new( 0, 10, 0 ), new( 7 )], [1, 2, 2, 1, 2, 3] );
		Assert.AreEqual( 3, mesh.Vertices.Length );
		CollectionAssert.AreEqual( new[] { 0, 1, 2 }, mesh.Triangles );
	}

	[TestMethod]
	public void NothingToCollideWithIsAnError()
	{
		Assert.IsNull( CollisionMesh.Create( [new( 0 ), new( 1 ), new( 2 )], [0, 1, 2], default, out var error ) );
		Assert.IsNotNull( error );
		Assert.IsNull( CollisionMesh.Create( [new( float.NaN ), new( 1, 0, 0 ), new( 0, 1, 0 )], [0, 1, 2], default, out error ) );
		Assert.IsNotNull( error );
		Assert.IsNull( CollisionMesh.Create( [], [], default, out error ) );
		Assert.IsNotNull( error );
	}

	[TestMethod]
	public void TreesStayShallowEnoughForTheEngine()
	{
		// Each triangle is a little further out than all of the ones before it are wide
		var vertices = new List<Vector3>();
		for ( var (i, at) = (0, 1f); i < 1200; i++, at *= 1.012f )
		{
			vertices.AddRange( new( at, 0, 0 ), new( at + 0.1f, 0, 0 ), new( at, 0.1f + at * 0.001f, 0 ) );
		}
		var mesh = Create( [.. vertices], [.. Enumerable.Range( 0, vertices.Count )] );
		Assert.IsTrue( Depth( 0 ) < 255 );

		int Depth( int index ) => mesh.Nodes[index].Type == CollisionMesh.Node.Leaf ? 1 : 1 + Math.Max( Depth( index + 1 ), Depth( index + mesh.Nodes[index].Count ) );
	}
}
