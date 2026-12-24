using System;

namespace SceneTests.Components;

[TestClass]
public class PolygonMeshInsetTests
{
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 2 )]
	public void OversizedInsetKeepsInnerRing( int steps )
	{
		var mesh = new PolygonMesh();
		var ring = Enumerable.Range( 0, 16 )
			.Select( i => MathF.Tau * i / 16 )
			.Select( a => new Vector3( MathF.Cos( a ), MathF.Sin( a ), 0 ) * 2 );
		var face = mesh.AddFace( mesh.AddVertices( ring.ToArray() ) );

		Assert.IsTrue( mesh.InsetFaces( [face], 8, steps, out var result ) );
		Assert.AreEqual( 1, result.InsetFaces.Count );
		Assert.AreEqual( 16, mesh.GetFaceVertices( result.InsetFaces[0] ).Length );
		Assert.AreEqual( 16 * (steps + 1), result.ConnectingFaces.Count );
		mesh.Rebuild();
		Assert.AreEqual( 0, mesh.BadFaces.Count );
	}

	[TestMethod]
	public void InsetConnectedFacesPreservesInteriorVertex()
	{
		var mesh = new PolygonMesh();
		var middle = mesh.AddVertex( Vector3.Zero );
		var corners = mesh.AddVertices( [new( -8, -8, 0 ), new( 8, -8, 0 ), new( 8, 8, 0 ), new( -8, 8, 0 )] );
		for ( var i = 0; i < corners.Length; i++ )
			mesh.AddFace( middle, corners[i], corners[(i + 1) % corners.Length] );

		Assert.IsTrue( mesh.InsetFaces( mesh.FaceHandles.ToArray(), 2, 0, out var result ) );
		Assert.AreEqual( 4, result.ConnectingFaces.Count );
		Assert.AreEqual( 4, result.InsetFaces.Count );
		Assert.IsTrue( result.InsetFaces.All( f => mesh.GetFaceVertices( f ).Contains( middle ) ) );
		Assert.AreEqual( 9, mesh.VertexHandles.Count() );
		mesh.Rebuild();
		Assert.AreEqual( 0, mesh.BadFaces.Count );
	}
}
