using HalfEdgeMesh;
using System;
using System.Collections.Generic;
using static Sandbox.PolygonMesh;

namespace SceneTests.Components;

[TestClass]
public class PolygonMeshBridgeTests
{
	// Two tapered sleeves with facing open ends. The rims are parallel but their walls are not.
	static PolygonMesh Sleeves( out List<HalfEdgeHandle> from, out List<HalfEdgeHandle> to, bool flat = false )
	{
		var mesh = new PolygonMesh();
		HalfEdgeHandle[] Sleeve( float z, float end )
		{
			VertexHandle[] Ring( float height, float radius ) =>
			[
				mesh.AddVertex( new Vector3( -radius, -radius, height ) ),
				mesh.AddVertex( new Vector3( radius, -radius, height ) ),
				mesh.AddVertex( new Vector3( radius, radius, height ) ),
				mesh.AddVertex( new Vector3( -radius, radius, height ) )
			];

			var a = Ring( z, 2 );
			var b = flat ? Ring( z, 4 ) : Ring( end, 1 );
			var edges = new HalfEdgeHandle[4];
			for ( int i = 0; i < 4; i++ )
			{
				int j = (i + 1) % 4;
				if ( z < end ) mesh.AddFace( a[i], a[j], b[j], b[i] );
				else mesh.AddFace( a[j], a[i], b[i], b[j] );
				edges[i] = mesh.FindEdgeConnectingVertices( a[i], a[j] );
			}

			return edges;
		}

		Assert.IsTrue( mesh.CorrelateOpenEdges( Sleeve( 0, -2 ), Sleeve( 8, 10 ), out from, out to ) );
		return mesh;
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 3 )]
	public void OpenChain( int count )
	{
		PolygonMesh MakePair( out List<HalfEdgeHandle> from, out List<HalfEdgeHandle> to )
		{
			var mesh = new PolygonMesh();
			HalfEdgeHandle[] Strip( float z, float end )
			{
				var edges = new HalfEdgeHandle[count];
				var a = mesh.AddVertex( new Vector3( 0, 0, z ) );
				var b = mesh.AddVertex( new Vector3( 0, -2, end ) );
				for ( int i = 0; i < count; i++ )
				{
					var c = mesh.AddVertex( new Vector3( i + 1, 0, z ) );
					var d = mesh.AddVertex( new Vector3( i + 1, -2, end ) );
					if ( z < end ) mesh.AddFace( a, c, d, b );
					else mesh.AddFace( b, d, c, a );
					edges[i] = mesh.FindEdgeConnectingVertices( a, c );
					a = c;
					b = d;
				}

				return edges;
			}

			Assert.IsTrue( mesh.CorrelateOpenEdges( Strip( 0, -2 ), Strip( 8, 10 ), out from, out to ) );
			return mesh;
		}

		var mesh = MakePair( out var from, out var to );
		Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, new() { MergeFactor = 0.25f }, out var seam ) );
		Assert.AreEqual( count, seam.Count );
		Assert.AreEqual( 3 * (count + 1), mesh.VertexHandles.Count() );
		foreach ( var edge in seam )
		{
			Assert.IsFalse( mesh.IsEdgeOpen( edge ) );
			Assert.AreEqual( 2f, mesh.GetEdgeLine( edge ).Start.z );
			Assert.AreEqual( 2f, mesh.GetEdgeLine( edge ).End.z );
		}

		// Existing callers that supply no interpolation mode follow each edge's face.
		mesh = MakePair( out from, out to );
		var original = new BridgeInterpolationParameters { NumSteps = 2, FromDeltaN = 0.4f, ToDeltaN = 0.4f };
		Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, original, out var curved ) );
		foreach ( var edge in curved )
			Assert.AreEqual( 2.4f / MathF.Sqrt( 2 ), mesh.GetEdgeLine( edge ).Start.y, 0.001f );

		foreach ( var mode in new[] { BridgeInterpolationMode.BlendPath, BridgeInterpolationMode.BlendSurface } )
		{
			mesh = MakePair( out from, out to );
			var options = new BridgeInterpolationParameters { NumSteps = 2, Interpolation = mode, FromDeltaN = 0.4f, ToDeltaN = 0.4f };
			Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, options, out var middle ) );
			Assert.AreEqual( count, middle.Count );
			foreach ( var edge in middle )
			{
				var line = mesh.GetEdgeLine( edge );
				Assert.AreEqual( 4f, line.Start.z, 0.001f );
				Assert.AreEqual( 1f, line.Start.Distance( line.End ), 0.001f );
				if ( mode == BridgeInterpolationMode.BlendPath ) Assert.AreEqual( 0f, line.Start.y );
				else Assert.IsTrue( line.Start.y > 0 );
			}
		}
	}

	[TestMethod]
	public void BlendSurfaceContinuesFlatRimsIntoOpening()
	{
		var mesh = Sleeves( out var from, out var to, flat: true );
		var options = new BridgeInterpolationParameters
		{
			NumSteps = 2,
			Interpolation = BridgeInterpolationMode.BlendSurface,
			FromDeltaN = 0.25f,
			ToDeltaN = 0.25f
		};
		Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, options, out var middle ) );
		var radius = 2f - 1.5f / MathF.Sqrt( 2 );
		foreach ( var edge in middle )
		{
			var p = mesh.GetEdgeLine( edge ).Start;
			Assert.AreEqual( 4f, p.z, 0.001f );
			Assert.AreEqual( radius, MathF.Abs( p.x ), 0.001f );
			Assert.AreEqual( radius, MathF.Abs( p.y ), 0.001f );
		}
	}

	[TestMethod]
	[DataRow( 0f )]
	[DataRow( 0.25f )]
	[DataRow( 1f )]
	public void WeldLoop( float factor )
	{
		var mesh = Sleeves( out var from, out var to );
		Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, new() { MergeFactor = factor }, out var seam ) );
		Assert.AreEqual( 12, mesh.VertexHandles.Count() );
		Assert.AreEqual( 8, mesh.FaceHandles.Count() );
		Assert.AreEqual( 4, seam.Distinct().Count() );
		foreach ( var edge in seam )
		{
			Assert.IsFalse( mesh.IsEdgeOpen( edge ) );
			var line = mesh.GetEdgeLine( edge );
			Assert.AreEqual( 8 * factor, line.Start.z );
			Assert.AreEqual( 8 * factor, line.End.z );
			Assert.AreEqual( 4f, line.Start.Distance( line.End ) );
		}
	}

	[TestMethod]
	public void EmptyBoundariesHaveNoFrame()
	{
		var mesh = Sleeves( out var from, out var to );
		var zero = (Vector3.Zero, Vector3.Zero, Vector3.Zero);
		Assert.AreEqual( zero, mesh.ComputeBridgeBasis( [], to ) );
		Assert.AreEqual( zero, mesh.ComputeBridgeBasis( from, [] ) );
		Assert.AreEqual( zero, mesh.ComputeBridgeBasis( [], [] ) );
	}

	[TestMethod]
	public void InvalidInputsLeaveMeshUntouched()
	{
		var mesh = Sleeves( out var from, out var to );
		Assert.IsFalse( mesh.BridgeEdgesInterpolated( [], [], new() { NumSteps = 1 }, out var edges ) );
		Assert.AreEqual( 0, edges.Count );
		Assert.IsFalse( mesh.BridgeEdgesInterpolated( from, to, new() { NumSteps = 0 }, out edges ) );
		Assert.AreEqual( 0, edges.Count );
		Assert.AreEqual( 16, mesh.VertexHandles.Count() );
		Assert.AreEqual( 8, mesh.FaceHandles.Count() );
		Assert.IsTrue( from.All( mesh.IsEdgeOpen ) );
		Assert.IsTrue( to.All( mesh.IsEdgeOpen ) );
	}

	[TestMethod]
	public void CollinearChainsHaveUsableHandles()
	{
		var mesh = new PolygonMesh();
		HalfEdgeHandle Edge( float x )
		{
			var a = mesh.AddVertex( new Vector3( x, 0, 0 ) );
			var b = mesh.AddVertex( new Vector3( x + 1, 0, 0 ) );
			mesh.AddFace( a, b, mesh.AddVertex( new Vector3( x, 1, 0 ) ) );
			return mesh.FindEdgeConnectingVertices( a, b );
		}

		var first = Edge( 0 );
		var last = Edge( 4 );
		var basis = mesh.ComputeBridgeBasis( [first], [last] );
		Assert.AreEqual( 1f, MathF.Abs( basis.Normal.y ), 0.0001f );
		Assert.AreEqual( 1f, MathF.Abs( basis.Tangent.x ), 0.0001f );
		Assert.AreEqual( 0f, Vector3.Dot( basis.Normal, basis.Tangent ), 0.0001f );
	}

	[TestMethod]
	[DataRow( -1f, -1f, 0.02f, 4f )]
	[DataRow( -2f, 2f, 0.02f, 5.5f )]
	[DataRow( 2f, 2f, 4f, 5.5f )]
	public void ShapeParametersRespectLimits( float factor, float smoothness, float radius, float height )
	{
		var mesh = Sleeves( out var from, out var to );
		var options = new BridgeInterpolationParameters
		{
			NumSteps = 2,
			FromDeltaN = 0.5f,
			Interpolation = BridgeInterpolationMode.BlendPath,
			Smoothness = smoothness,
			ProfileFactor = factor
		};
		Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, options, out var middle ) );
		foreach ( var edge in middle )
		{
			var p = mesh.GetEdgeLine( edge ).Start;
			Assert.AreEqual( radius, MathF.Abs( p.x ), 0.0001f );
			Assert.AreEqual( radius, MathF.Abs( p.y ), 0.0001f );
			Assert.AreEqual( height, p.z, 0.0001f );
		}
	}

	[TestMethod]
	public void DefaultParametersPreserveCurvature()
	{
		var mesh = Sleeves( out var from, out var to );
		BridgeInterpolationParameters options = default;
		options.NumSteps = 2;
		options.FromDeltaN = 0.5f;

		Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, options, out var edges ) );
		// The midpoint of the cubic with control heights 0, 4, 8, 8 is above the linear midpoint (4).
		Assert.AreEqual( 5.5f, mesh.GetEdgeLine( edges[0] ).Start.z, 0.0001f );
	}

	[TestMethod]
	public void SmoothnessAndSurfaceTangents()
	{
		Vector3[] Positions( BridgeInterpolationMode mode, float smoothness )
		{
			var mesh = Sleeves( out var from, out var to );
			var options = new BridgeInterpolationParameters
			{
				NumSteps = 4,
				Interpolation = mode,
				Smoothness = smoothness,
				FromDeltaN = 0.4f,
				ToDeltaN = 0.4f
			};
			Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, options, out var edges ) );
			Assert.AreEqual( 12, edges.Count );
			Assert.AreEqual( 24, mesh.FaceHandles.Count() );
			return edges.Select( e => mesh.GetEdgeLine( e ).Start ).ToArray();
		}

		var linear = Positions( BridgeInterpolationMode.Linear, 1 );
		Assert.AreEqual( 2f, linear[0].z );
		var path = Positions( BridgeInterpolationMode.BlendPath, 1 );
		var surface = Positions( BridgeInterpolationMode.BlendSurface, 1 );
		Assert.AreEqual( 2f, MathF.Abs( path[1].x ), 0.0001f );
		Assert.IsTrue( MathF.Abs( surface[1].x ) > 2f );
		foreach ( var mode in new[] { BridgeInterpolationMode.BlendPath, BridgeInterpolationMode.BlendSurface } )
		{
			var straight = Positions( mode, 0 );
			var half = Positions( mode, 0.5f );
			var full = mode == BridgeInterpolationMode.BlendPath ? path : surface;
			for ( int i = 0; i < linear.Length; ++i )
			{
				Assert.AreEqual( linear[i], straight[i] );
				Assert.IsTrue( Vector3.Lerp( linear[i], full[i], 0.5f ).AlmostEqual( half[i] ) );
			}
		}
	}

	[TestMethod]
	[DataRow( BridgeProfileShape.Smooth, 0.15625f )]
	[DataRow( BridgeProfileShape.Sphere, 0.6614378f )]
	[DataRow( BridgeProfileShape.Root, 0.5f )]
	[DataRow( BridgeProfileShape.InverseSquare, 0.4375f )]
	[DataRow( BridgeProfileShape.Sharp, 0.0625f )]
	[DataRow( BridgeProfileShape.Linear, 0.25f )]
	public void ProfileFollowsRingCenter( BridgeProfileShape shape, float weight )
	{
		foreach ( float factor in new[] { -0.5f, 0.5f } )
		{
			var mesh = Sleeves( out var from, out var to );
			var options = new BridgeInterpolationParameters
			{
				NumSteps = 8,
				Interpolation = BridgeInterpolationMode.Linear,
				ProfileFactor = factor,
				ProfileShape = shape
			};
			Assert.IsTrue( mesh.BridgeEdgesInterpolated( from, to, options, out var edges ) );
			float Radius( HalfEdgeHandle edge ) => MathF.Abs( mesh.GetEdgeLine( edge ).Start.x );
			Assert.AreEqual( 2f, Radius( from[0] ) );
			Assert.AreEqual( 2f, Radius( to[0] ) );
			Assert.AreEqual( 2 * (1 + factor * weight), Radius( edges[0] ), 0.0001f );
			Assert.AreEqual( 2 * (1 + factor), Radius( edges[3] ), 0.0001f );
			Assert.AreEqual( Radius( edges[0] ), Radius( edges[6] ), 0.0001f );
		}
	}
}
