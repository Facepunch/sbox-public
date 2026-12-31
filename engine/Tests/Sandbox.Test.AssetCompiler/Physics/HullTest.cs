using Sandbox.AssetCompiler.Physics;
using Sandbox.ConvexHulls;

namespace TestAssetCompiler;

[TestClass]
public class HullTest
{
	static readonly HullSimplification[] Simplifiers = [HullSimplification.Quadric, HullSimplification.RemoveVertices, HullSimplification.MergeFaces];

	static Vector3[] Box( Vector3 size, Vector3 center = default ) =>
		[.. from x in new[] { -0.5f, 0.5f } from y in new[] { -0.5f, 0.5f } from z in new[] { -0.5f, 0.5f } select center + new Vector3( x, y, z ) * size];

	/// <summary>Points spread evenly over a ball.</summary>
	static Vector3[] Ball( int count, float radius ) => [.. Enumerable.Range( 0, count ).Select( i =>
	{
		var z = 1 - (2 * i + 1f) / count;
		var angle = i * 2.3999632f;
		return radius * new Vector3( MathF.Sqrt( 1 - z * z ) * MathF.Cos( angle ), MathF.Sqrt( 1 - z * z ) * MathF.Sin( angle ), z );
	} )];

	static CollisionHull Create( Vector3[] points, HullOptions options = null )
	{
		var hull = CollisionHull.Create( points, options ?? HullOptions.Exact, out var error );
		Assert.IsNotNull( hull, error );
		AssertClosed( hull );
		return hull;
	}

	static void AssertClosed( CollisionHull hull )
	{
		Assert.AreEqual( 2, hull.Vertices.Length - hull.Edges.Length / 2 + hull.Faces.Length );
		for ( var i = 0; i < hull.Edges.Length; i++ )
		{
			var edge = hull.Edges[i];
			Assert.AreEqual( i ^ 1, edge.Twin );
			Assert.AreEqual( edge.Face, hull.Edges[edge.Next].Face );
			Assert.AreEqual( hull.Edges[edge.Twin].Origin, hull.Edges[edge.Next].Origin );
		}
		for ( var i = 0; i < hull.Faces.Length; i++ ) Assert.AreEqual( i, hull.Edges[hull.Faces[i]].Face );
	}

	/// <summary>How far the farthest point is out of the hull.</summary>
	static float Outside( CollisionHull hull, Vector3[] points ) => points.Max( point => hull.Planes.Max( x => Vector3.Dot( x.Normal, point ) - x.Offset ) );

	[TestMethod]
	public void BoxHasSixFacesAndItsMass()
	{
		var hull = Create( Box( new( 10, 20, 30 ), new( 100, 0, 0 ) ) );
		Assert.AreEqual( 8, hull.Vertices.Length );
		Assert.AreEqual( 24, hull.Edges.Length );
		Assert.AreEqual( 6, hull.Faces.Length );
		Assert.AreEqual( 6000, hull.Volume, 0.01f );
		Assert.IsTrue( hull.MassCenter.AlmostEqual( new( 100, 0, 0 ), 0.001f ) );
		Assert.IsTrue( hull.Center.AlmostEqual( new( 100, 0, 0 ), 0.001f ) );
		Assert.AreEqual( 5, hull.InnerRadius, 0.001f );
		Assert.AreEqual( new Vector3( 5, 10, 15 ).Length, hull.Radius, 0.001f );

		// Mass times the squares of the other two sides over 12
		Assert.AreEqual( 6000 * (400 + 900) / 12f, hull.Inertia.X.x, 10 );
		Assert.AreEqual( 6000 * (100 + 900) / 12f, hull.Inertia.Y.y, 10 );
		Assert.AreEqual( 6000 * (100 + 400) / 12f, hull.Inertia.Z.z, 10 );
		Assert.AreEqual( 0, hull.Inertia.X.y, 0.1f );
	}

	[TestMethod]
	public void PointsInsideAndTwiceAreLeftOut()
	{
		var box = Box( new( 10 ) );
		var hull = Create( [.. box, .. box, .. Ball( 100, 4 ), .. box.Select( x => x * 1.0000001f )] );
		Assert.AreEqual( 8, hull.Vertices.Length );
		Assert.AreEqual( 6, hull.Faces.Length );
	}

	[TestMethod]
	public void FlatPointsGetAThickness()
	{
		var hull = Create( [new( 0, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 ), new( 0, 10, 0 )] );
		Assert.AreEqual( 0, hull.Min.z );
		Assert.AreEqual( 1, hull.Max.z );
	}

	[TestMethod]
	public void NothingToMakeAHullOfIsAnError()
	{
		Assert.IsNull( CollisionHull.Create( [], HullOptions.Exact, out var error ) );
		Assert.AreEqual( "Empty hull", error );
		Assert.IsNull( CollisionHull.Create( [new( float.NaN ), new( 1 ), new( 2 ), new( 3 )], HullOptions.Exact, out error ) );
		Assert.IsNotNull( error );
	}

	[TestMethod]
	public void HullsBeyondTheEnginesLimitsAreAnError()
	{
		Assert.IsNull( CollisionHull.Create( Ball( 400, 100 ), HullOptions.Exact, out var error ) );
		Assert.AreEqual( "Hull too complex for runtime (400 verts, 1194 edges, 796 faces)", error );
	}

	[TestMethod]
	public void SimplifiedHullsFitTheEngine()
	{
		var ball = Ball( 2000, 100 );
		foreach ( var simplifier in Simplifiers )
		{
			var hull = Create( ball, new() { Simplification = simplifier } );
			Assert.IsTrue( hull.Edges.Length <= 256 && hull.Faces.Length <= 256, simplifier.ToString() );
			// Vertices that become one end up on the edge between them, so round shapes shrink
			Assert.IsTrue( hull.Volume is > 0.7f * 4.19e6f and < 1.2f * 4.19e6f, $"{simplifier} has a volume of {hull.Volume}" );
			Assert.IsTrue( Outside( hull, ball ) < 25, $"{simplifier} leaves out {Outside( hull, ball )}" );
		}
	}

	[TestMethod]
	public void SimplifiedHullsHaveNoMoreVerticesThanAskedFor()
	{
		var ball = Ball( 500, 50 );
		foreach ( var simplifier in Simplifiers )
		{
			foreach ( var vertices in new[] { 8, 16, 32, 64 } )
			{
				var hull = Create( ball, new() { Simplification = simplifier, MaxVertices = vertices } );
				Assert.IsTrue( hull.Vertices.Length <= vertices, $"{simplifier} has {hull.Vertices.Length} of {vertices}" );
				Assert.IsTrue( hull.Volume > 0.2f * 523598, $"{simplifier} with {vertices} has a volume of {hull.Volume}" );
			}
		}
	}

	[TestMethod]
	public void SimplifiedHullsHaveNoMoreHalfEdgesThanAskedFor()
	{
		var ball = Ball( 500, 50 );
		foreach ( var simplifier in Simplifiers )
		{
			foreach ( var edges in new[] { 24, 60, 120 } )
			{
				var hull = Create( ball, new() { Simplification = simplifier, MaxHalfEdges = edges } );
				Assert.IsTrue( hull.Edges.Length <= edges, $"{simplifier} has {hull.Edges.Length} of {edges}" );
			}
		}
	}

	[TestMethod]
	public void BuildersCanMakeOneHullAfterAnother()
	{
		var builder = new HullBuilder();
		var shapes = new[] { Ball( 300, 50 ), Box( new( 10, 20, 30 ) ), [new( 0 ), new( 5, 0, 0 ), new( 0, 5, 0 )], [new( float.NaN ), new( 1 ), new( 2 ), new( 3 )], Ball( 80, 5 ) };
		foreach ( var simplifier in Enum.GetValues<HullSimplification>() )
		{
			foreach ( var points in shapes )
			{
				var options = new HullOptions { Simplification = simplifier, MaxVertices = 24 };
				var expected = new HullBuilder().Build( points, options, out _ );
				CollectionAssert.AreEqual( expected?.Positions, builder.Build( points, options, out _ )?.Positions );
			}
		}
	}

	[TestMethod]
	public void VerticesMeetWhereTheyMoveTheSurfaceTheLeast()
	{
		// The ends of a short ridge become one in the middle of it
		Vector3[] roof = [new( -10, -10, 0 ), new( 10, -10, 0 ), new( 10, 10, 0 ), new( -10, 10, 0 ), new( -0.5f, 0, 10 ), new( 0.5f, 0, 10 )];
		var hull = Create( roof, new() { MaxVertices = 5 } );
		Assert.AreEqual( 5, hull.Vertices.Length );
		var top = hull.Vertices.MaxBy( x => x.z );
		Assert.IsTrue( Vector3.DistanceBetween( top, new( 0, 0, 10 ) ) < 0.001f, $"{top}" );
	}

	[TestMethod]
	public void SimplifyingABoxKeepsIt()
	{
		foreach ( var simplifier in Simplifiers )
		{
			var hull = Create( Box( new( 10, 20, 30 ) ), new() { Simplification = simplifier } );
			Assert.AreEqual( 6, hull.Faces.Length, simplifier.ToString() );
			Assert.AreEqual( 6000, hull.Volume, 1, simplifier.ToString() );
		}
	}

	[TestMethod]
	public void RemovingVerticesOnlyTakesPointsAway()
	{
		var ball = Ball( 300, 50 );
		var hull = Create( ball, new() { Simplification = HullSimplification.RemoveVertices, MaxVertices = 20 } );
		Assert.AreEqual( 20, hull.Vertices.Length );
		Assert.IsTrue( hull.Vertices.All( x => ball.Any( y => x.AlmostEqual( y, 0.001f ) ) ) );
	}

	[TestMethod]
	public void PointsInAnyOrderMakeTheSameShape()
	{
		var random = new Random( 5 );
		for ( var i = 0; i < 50; i++ )
		{
			var points = Enumerable.Range( 0, 40 ).Select( _ => new Vector3( random.NextSingle(), random.NextSingle(), random.NextSingle() ) * 100 ).ToArray();
			var first = Create( points );
			random.Shuffle( points );
			var second = Create( points );
			Assert.AreEqual( first.Volume, second.Volume, first.Volume * 1e-4f );
			Assert.AreEqual( first.Vertices.Length, second.Vertices.Length );
		}
	}

	[TestMethod]
	public void AwkwardPointsAlwaysEnd()
	{
		// Grids, needles and near planes, which have many points at the same distance
		var random = new Random( 7 );
		for ( var i = 0; i < 300; i++ )
		{
			var scale = new Vector3( MathF.Pow( 10, random.Next( -4, 5 ) ), MathF.Pow( 10, random.Next( -4, 5 ) ), MathF.Pow( 10, random.Next( -4, 5 ) ) );
			var points = Enumerable.Range( 0, random.Next( 1, 200 ) ).Select( _ => new Vector3( random.Next( 5 ), random.Next( 5 ), random.Next( 5 ) ) * scale ).ToArray();
			foreach ( var simplifier in Enum.GetValues<HullSimplification>() )
			{
				var hull = CollisionHull.Create( points, new() { Simplification = simplifier, MaxVertices = random.Next( 0, 40 ) }, out var error );
				if ( hull is null ) Assert.IsNotNull( error );
				else AssertClosed( hull );
			}
		}
	}
}
