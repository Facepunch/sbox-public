using HalfEdgeMesh;
using System;
using System.Collections.Generic;

namespace SceneTests.Components;

[TestClass]
public class PolygonMeshBevelTests
{
	[TestMethod]
	[DataRow( 0f )]
	[DataRow( 1f )]
	public void BevelFlatCornerPreservesOneFace( float shape )
	{
		var mesh = new PolygonMesh();
		var vertices = mesh.AddVertices( [Vector3.Zero, new Vector3( 16, 0, 0 ), new Vector3( 16, 16, 0 ), new Vector3( 0, 16, 0 )] );
		mesh.AddFace( vertices );

		Assert.IsTrue( mesh.BevelVertices( [vertices[0]], 4, 8, shape, out var cuts ) );
		Assert.AreEqual( 1, mesh.FaceHandles.Count() );
		Assert.AreEqual( 12, mesh.VertexHandles.Count() );
		Assert.AreEqual( 9, cuts.Distinct().Count() );

		foreach ( var vertex in cuts )
		{
			var p = mesh.GetVertexPosition( vertex );
			var distance = shape == 0 ? p.x + p.y : p.Distance( new Vector3( 4, 4, 0 ) );
			Assert.AreEqual( 4f, distance, 0.001f );
		}
	}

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

	[TestMethod]
	[DataRow( 60, 1, 0 )]
	[DataRow( 90, 3, 0 )]
	[DataRow( 120, 2, 0 )]
	[DataRow( 90, 1, 16 )]
	public void WidthIsMeasuredBetweenBevelBoundaries( int angle, int segments, int skew )
	{
		var mesh = new PolygonMesh();
		var direction = Rotation.FromYaw( angle ) * Vector3.Forward;
		var corners = new[] { Vector3.Zero, Vector3.Forward * 40 + Vector3.Up * skew, direction * 40 };
		var bottom = mesh.AddVertices( corners );
		var top = mesh.AddVertices( corners.Select( p => p + Vector3.Up * 20 ).ToArray() );
		mesh.AddFace( bottom.Reverse().ToArray() );
		mesh.AddFace( top );
		for ( var i = 0; i < corners.Length; i++ )
		{
			var j = (i + 1) % corners.Length;
			mesh.AddFace( bottom[i], bottom[j], top[j], top[i] );
		}

		var edges = bottom.Select( ( v, i ) => mesh.FindEdgeConnectingVertices( v, top[i] ) ).ToArray();
		Assert.IsTrue( mesh.BevelEdges( edges, PolygonMesh.BevelEdgesMode.RemoveClosedEdges, segments, 4, 1, PolygonMesh.BevelWidthType.Width ) );
		foreach ( var corner in corners )
		{
			// Measure perpendicular to the vertical edges, even when the end cap slopes.
			var points = mesh.GetVertexPositions().Where( p => p.z < 20 ).Select( p => p.WithZ( 0 ) )
				.Where( p => p.Distance( corner.WithZ( 0 ) ) < 16 ).ToArray();
			Assert.AreEqual( segments + 1, points.Length );
			// At shape 1 the profile follows the original corner. The two boundary
			// vertices are farthest from the corner, even on very acute angles.
			var sides = points.OrderByDescending( p => p.Distance( corner.WithZ( 0 ) ) ).Take( 2 ).ToArray();
			Assert.AreEqual( 4f, sides[0].Distance( sides[1] ), 0.001f );
		}
	}

	[TestMethod]
	[DataRow( 16 )]
	[DataRow( 24 )]
	[DataRow( 32 )]
	public void WideBevelKeepsEllipticalCapTriangulable( int sides )
	{
		var mesh = new PolygonMesh();
		var points = Enumerable.Range( 0, sides )
			.Select( i => MathF.Tau * i / sides )
			.Select( a => new Vector3( 70 * MathF.Cos( a ), 15 * MathF.Sin( a ), 0 ) ).ToArray();
		var bottom = mesh.AddVertices( points );
		var top = mesh.AddVertices( points.Select( p => p + Vector3.Up * 40 ).ToArray() );
		mesh.AddFace( bottom.Reverse().ToArray() );
		var cap = mesh.AddFace( top );
		for ( int i = 0; i < sides; i++ )
		{
			var j = (i + 1) % sides;
			mesh.AddFace( bottom[i], bottom[j], top[j], top[i] );
		}

		Assert.IsTrue( mesh.BevelEdges( mesh.GetFaceEdges( cap ), PolygonMesh.BevelEdgesMode.RemoveClosedEdges, 2, 8, 1 ) );
		var model = mesh.Rebuild();
		Assert.AreEqual( 0, mesh.BadFaces.Count );
		for ( int x = -60; x <= 60; x += 10 )
			Assert.IsTrue( model.Trace.Ray( new Vector3( x, 0, 50 ), new Vector3( x, 0, 30 ) ).Run().Hit, $"Missing cap at x={x}" );
	}

	[TestMethod]
	[DataRow( 10, 1 )]
	[DataRow( 15, 1 )]
	[DataRow( 10, 3 )]
	public void FullWidthBevelReachesNeighboringEdge( int width, int segments )
	{
		var mesh = new PolygonMesh();
		var corners = new[] { new Vector3( 0, 0, 0 ), new Vector3( 10, 0, 0 ), new Vector3( 10, 10, 0 ), new Vector3( 0, 10, 0 ) };
		var bottom = mesh.AddVertices( corners );
		var top = mesh.AddVertices( corners.Select( p => p + Vector3.Up * 20 ).ToArray() );
		mesh.AddFace( bottom.Reverse().ToArray() );
		mesh.AddFace( top );
		for ( int i = 0; i < 4; i++ )
		{
			var j = (i + 1) % 4;
			mesh.AddFace( bottom[i], bottom[j], top[j], top[i] );
		}

		var edge = mesh.FindEdgeConnectingVertices( bottom[0], top[0] );
		Assert.IsTrue( mesh.BevelEdges( [edge], PolygonMesh.BevelEdgesMode.RemoveClosedEdges, segments, width, 0.42f ) );
		mesh.Rebuild();
		Assert.AreEqual( 0, mesh.BadFaces.Count );
		Assert.AreEqual( 4 + 2 * segments, mesh.VertexHandles.Count() );
		Assert.AreEqual( 4 + segments, mesh.FaceHandles.Count() );
	}
}
