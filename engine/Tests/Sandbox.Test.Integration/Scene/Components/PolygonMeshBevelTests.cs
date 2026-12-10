using HalfEdgeMesh;
using System.Collections.Generic;

namespace SceneTests.Components;

[TestClass]
public class PolygonMeshBevelTests
{
	/// <summary>
	/// A bevel that stops partway along an edge closes each end with a corner face. Every face it adds takes the bevelled
	/// faces' material, at one segment as at two.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	public void StoppedBevelGivesEveryFaceAMaterial( int segments )
	{
		var outer = Material.Load( "materials/dev/reflectivity_30.vmat" );
		var middle = Material.Load( "materials/dev/primary_white.vmat" );

		// A 10 x 10 x 30 column, its sides in three bands, the middle band in its own material
		var mesh = new PolygonMesh();
		var corners = new[] { new Vector3( 0, 0, 0 ), new Vector3( 10, 0, 0 ), new Vector3( 10, 10, 0 ), new Vector3( 0, 10, 0 ) };
		var v = new VertexHandle[4][];
		for ( int k = 0; k < 4; k++ )
			v[k] = mesh.AddVertices( corners.Select( c => c + Vector3.Up * k * 10 ).ToArray() );
		mesh.SetFaceMaterial( mesh.AddFace( v[0][3], v[0][2], v[0][1], v[0][0] ), outer );
		mesh.SetFaceMaterial( mesh.AddFace( v[3][0], v[3][1], v[3][2], v[3][3] ), outer );
		for ( int k = 0; k < 3; k++ )
		{
			for ( int i = 0; i < 4; i++ )
			{
				var face = mesh.AddFace( v[k][i], v[k][(i + 1) % 4], v[k + 1][(i + 1) % 4], v[k + 1][i] );
				mesh.SetFaceMaterial( face, k == 1 ? middle : outer );
			}
		}

		// One corner edge of the middle band
		var edge = mesh.FindEdgeConnectingVertices( v[1][0], v[2][0] );
		var newFaces = new List<FaceHandle>();
		Assert.IsTrue( mesh.BevelEdges( [edge], PolygonMesh.BevelEdgesMode.RemoveClosedEdges, segments, 2f, 0.42f, outNewFaces: newFaces ) );

		Assert.AreEqual( 0, mesh.FaceHandles.Count( f => mesh.GetFaceMaterial( f ) is null ) );
		Assert.IsTrue( newFaces.Count > 0 );
		foreach ( var face in newFaces )
			Assert.AreEqual( middle, mesh.GetFaceMaterial( face ), $"{mesh.GetFaceCenter( face )}" );
	}
}
