namespace SceneTests.Components;

[TestClass]
public class PolygonMeshMergeTests
{
	[TestMethod]
	[DataRow( false, 3f )]
	[DataRow( true, 4f )]
	public void MergeBoundaryEdges( bool toLast, float expectedX )
	{
		var mesh = new PolygonMesh();
		var a = mesh.AddVertex( new Vector3( 2, 0, 0 ) );
		var b = mesh.AddVertex( new Vector3( 2, 4, 0 ) );
		var c = mesh.AddVertex( new Vector3( 4, 0, 0 ) );
		var d = mesh.AddVertex( new Vector3( 4, 4, 0 ) );
		mesh.AddFace( a, b, mesh.AddVertex( Vector3.Zero ) );
		mesh.AddFace( d, c, mesh.AddVertex( new Vector3( 6, 0, 0 ) ) );

		var first = mesh.FindEdgeConnectingVertices( a, b );
		var second = mesh.FindEdgeConnectingVertices( c, d );
		var success = toLast
			? mesh.MergeEdges( first, second, 1f, out var merged )
			: mesh.MergeEdges( first, second, out merged );

		Assert.IsTrue( success );
		Assert.IsFalse( mesh.IsEdgeOpen( merged ) );
		var line = mesh.GetEdgeLine( merged );
		Assert.AreEqual( expectedX, line.Start.x );
		Assert.AreEqual( expectedX, line.End.x );
		Assert.AreEqual( 4f, line.Start.Distance( line.End ) );
	}
}
