using System;
using System.Linq;
using System.Threading.Tasks;
using Sandbox.ConvexHulls;
using static Sandbox.PhysicsBodyBuilder;

namespace ResourceTests;

[TestClass]
public class HullSimplifyTests
{
	static readonly SimplifyMethod[] Simplifiers = [SimplifyMethod.QEM, SimplifyMethod.IVR, SimplifyMethod.IFR];

	/// <summary>Points spread evenly over a ball.</summary>
	static Vector3[] Ball( int count, float radius ) => Enumerable.Range( 0, count ).Select( i =>
	{
		var z = 1 - (2 * i + 1f) / count;
		var angle = i * 2.3999632f;
		return radius * new Vector3( MathF.Sqrt( 1 - z * z ) * MathF.Cos( angle ), MathF.Sqrt( 1 - z * z ) * MathF.Sin( angle ), z );
	} ).ToArray();

	static Vector3[] Simplified( Vector3[] points, HullSimplify? simplify ) =>
		new PhysicsBodyBuilder().AddHull( points, simplify: simplify ).Hulls.Single().SimplifiedPoints();

	/// <summary>The hull the engine makes from the points it's given.</summary>
	static QuickHull Made( Vector3[] points )
	{
		var hull = QuickHull.FromPoints( points, HullBuilder.WeldTolerance );
		Assert.IsTrue( hull.IsValid, hull.Error );
		return hull;
	}

	[TestMethod]
	public void PointsStayAsTheyAreWithoutSimplifying()
	{
		var ball = Ball( 100, 50 );
		CollectionAssert.AreEqual( ball, Simplified( ball, null ) );
		CollectionAssert.AreEqual( ball, Simplified( ball, new HullSimplify { Method = SimplifyMethod.None, MaxVerts = 8 } ) );
		CollectionAssert.AreEqual( ball, Simplified( ball, new HullSimplify { Method = (SimplifyMethod)17 } ) );
	}

	[TestMethod]
	public void DefaultsOnlySimplifyWhatTheEngineCantHave()
	{
		foreach ( var method in Simplifiers )
		{
			// 60 points have 348 half edges, and there can be 256
			var hull = Made( Simplified( Ball( 60, 50 ), new HullSimplify { Method = method } ) );
			Assert.IsTrue( hull.HalfEdgeCount is <= 256 and > 128, $"{method} has {hull.HalfEdgeCount} half edges" );
			Assert.AreEqual( 20, Made( Simplified( Ball( 20, 50 ), new HullSimplify { Method = method } ) ).Vertices.Count, $"{method}" );
		}
	}

	[TestMethod]
	public void LimitsAreKept()
	{
		var ball = Ball( 60, 50 );
		foreach ( var method in Simplifiers )
		{
			Assert.IsTrue( Made( Simplified( ball, new HullSimplify { Method = method, MaxVerts = 16 } ) ).Vertices.Count <= 16, $"{method} vertices" );
			Assert.IsTrue( Made( Simplified( ball, new HullSimplify { Method = method, MaxFaces = 12 } ) ).Faces.Count <= 12, $"{method} faces" );
			Assert.IsTrue( Made( Simplified( ball, new HullSimplify { Method = method, MaxEdges = 40 } ) ).HalfEdgeCount <= 80, $"{method} edges" );
		}
	}

	[TestMethod]
	public void LimitsBelowFourAreNone()
	{
		var ball = Ball( 60, 50 );
		foreach ( var method in Simplifiers )
		{
			var expected = Simplified( ball, new HullSimplify { Method = method } );
			foreach ( var limit in new[] { -1, 0, 1, 3 } )
			{
				CollectionAssert.AreEqual( expected, Simplified( ball, new HullSimplify { Method = method, MaxFaces = limit, MaxEdges = limit, MaxVerts = limit } ), $"{method} {limit}" );
			}
		}
	}

	[TestMethod]
	public void AngleToleranceMergesFaces()
	{
		// The sides of a cylinder are 15 degrees apart
		var cylinder = Enumerable.Range( 0, 48 ).Select( i => new Vector3( 20 * MathF.Cos( i / 2 * MathF.Tau / 24 ), 20 * MathF.Sin( i / 2 * MathF.Tau / 24 ), i % 2 * 40 ) ).ToArray();
		Assert.AreEqual( 26, Made( Simplified( cylinder, new HullSimplify { Method = SimplifyMethod.IFR, AngleTolerance = 5 } ) ).Faces.Count );
		Assert.IsTrue( Made( Simplified( cylinder, new HullSimplify { Method = SimplifyMethod.IFR, AngleTolerance = 20 } ) ).Faces.Count < 20 );
	}

	[TestMethod]
	public void RemakingAHullKeepsItWithinTheLimits()
	{
		// Far from the origin, rounding puts corners of thin hulls out of their planes, which can split faces again
		for ( var seed = 0; seed < 60; seed++ )
		{
			var random = new Random( seed );
			var points = Enumerable.Range( 0, 80 ).Select( _ =>
			{
				var (turn, z) = (random.NextSingle() * MathF.Tau, random.NextSingle() * 2 - 1);
				var ring = MathF.Sqrt( 1 - z * z );
				return new Vector3( 5000 + ring * MathF.Cos( turn ), 30 * ring * MathF.Sin( turn ) - 300, 60 * z + 7 );
			} ).ToArray();
			var hull = Made( Simplified( points, new HullSimplify { Method = SimplifyMethod.QEM } ) );
			Assert.IsTrue( hull.HalfEdgeCount <= HullOptions.EngineLimit, $"{seed} has {hull.HalfEdgeCount} half edges" );
		}
	}

	[TestMethod]
	public void FlatHullsGetAThickness()
	{
		Vector3[] square = [new( 0, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 ), new( 0, 10, 0 )];
		foreach ( var method in Simplifiers )
		{
			foreach ( var points in new[] { square, square[..3], [new( 1 ), new( 1 ), new( 1 )] } )
			{
				Assert.IsTrue( Made( Simplified( points, new HullSimplify { Method = method } ) ).Faces.Count >= 4, $"{method}" );
			}
		}
	}

	[TestMethod]
	public void BadPointsMakeNoHull()
	{
		foreach ( var method in Simplifiers )
		{
			foreach ( var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity } )
			{
				var points = Ball( 50, 10 );
				points[7].y = bad;
				Assert.IsNull( Simplified( points, new HullSimplify { Method = method } ), $"{method} {bad}" );
			}
		}
	}

	[TestMethod]
	public void BadSettingsAlwaysEnd()
	{
		float[] tolerances = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1, 0, 90, 180, 1e30f];
		int[] limits = [int.MinValue, 4, 5, int.MaxValue];
		var ball = Ball( 24, 50 );
		foreach ( var method in Enum.GetValues<SimplifyMethod>() )
		{
			foreach ( var angle in tolerances )
			{
				foreach ( var distance in tolerances )
				{
					foreach ( var limit in limits )
					{
						Simplified( ball, new HullSimplify { Method = method, AngleTolerance = angle, DistanceTolerance = distance, MaxFaces = limit, MaxEdges = limit, MaxVerts = limit } );
					}
				}
			}
		}
	}

	[TestMethod]
	public void ThreadsGetTheSameHulls()
	{
		var shapes = Enumerable.Range( 30, 60 ).Select( x => Ball( x * 2, x ) ).ToArray();
		var expected = shapes.Select( x => Simplified( x, new HullSimplify { Method = SimplifyMethod.QEM, MaxVerts = 20 } ) ).ToArray();
		Parallel.For( 0, 600, i =>
		{
			var made = Simplified( shapes[i % shapes.Length], new HullSimplify { Method = SimplifyMethod.QEM, MaxVerts = 20 } );
			CollectionAssert.AreEqual( expected[i % shapes.Length], made );
		} );
	}

	[TestMethod]
	public void SimplifyingAgainLeavesLittleGarbage()
	{
		var shape = new PhysicsBodyBuilder().AddHull( Ball( 200, 50 ), simplify: new HullSimplify { Method = SimplifyMethod.IVR, MaxVerts = 32 } ).Hulls.Single();
		shape.SimplifiedPoints();

		// Another thread or a collection can take the memory it kept, so the best of a few counts
		var least = long.MaxValue;
		for ( var i = 0; i < 20; i++ )
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			shape.SimplifiedPoints();
			least = Math.Min( least, GC.GetAllocatedBytesForCurrentThread() - before );
		}
		Assert.IsTrue( least < 2048, $"{least} bytes" );
	}
}
