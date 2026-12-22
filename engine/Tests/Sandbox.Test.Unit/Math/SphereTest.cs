using System;

namespace MathTests;

[TestClass]
public class SphereTest
{
	[TestMethod]
	public void TraceSphere()
	{
		{
			var sphere = new Sphere( 0, 5 );
			var ray = new Ray( new Vector3( -100, 0, 0 ), new Vector3( 1, 0, 0 ) );
			Assert.IsTrue( sphere.Trace( ray, 100, out var dist ) );
			Assert.AreEqual( 95.0f, dist );
		}

		{
			var sphere = new Sphere( 0, 5 );
			var ray = new Ray( new Vector3( 100, 0, 0 ), new Vector3( -1, 0, 0 ) );
			Assert.IsTrue( sphere.Trace( ray, 100, out var dist ) );
			Assert.AreEqual( 95.0f, dist );
		}

		{
			var sphere = new Sphere( 0, 95 );
			var ray = new Ray( new Vector3( 100, 0, 0 ), new Vector3( -1, 0, 0 ) );
			Assert.IsTrue( sphere.Trace( ray, 100, out var dist ) );
			Assert.AreEqual( 5.0f, dist );
		}

		{
			var sphere = new Sphere( 0, 10 );
			var ray = new Ray( new Vector3( 100, 11, 0 ), new Vector3( -1, 0, 0 ) );
			Assert.IsFalse( sphere.Trace( ray, float.MaxValue, out var dist ) );
		}

	}

	[TestMethod]
	public void SerializeSphere()
	{
		var sphere = new Sphere( new Vector3( 1, 2, 3 ), 32 );

		var json = Json.Serialize( sphere );

		var newSphere = Json.Deserialize<Sphere>( json );

		Assert.AreEqual( sphere.Radius, newSphere.Radius );
		Assert.AreEqual( sphere.Center, newSphere.Center );
	}

	/// <summary>
	/// Seeding the shared random (what Game.SetRandomSeed does) makes every shape's random point helpers,
	/// and WithAimCone without an explicit random, repeat the same results like Color.Random and Vector3.Random do.
	/// </summary>
	[TestMethod]
	public void ShapeRandomPointsFollowRandomSeed()
	{
		var sphere = new Sphere( new Vector3( 1, 2, 3 ), 32 );
		var box = new BBox( new Vector3( -10, -20, -30 ), new Vector3( 40, 50, 60 ) );
		var capsule = new Capsule( new Vector3( 0, 0, 10 ), new Vector3( 0, 0, 90 ), 10 );
		var cone = new Cone( new Vector3( 0, 0, 0 ), new Vector3( 0, 0, 50 ), 20, 5 );

		var helpers = new (string Name, Func<Vector3> Draw)[]
		{
			("Sphere.RandomPointInside", () => sphere.RandomPointInside),
			("Sphere.RandomPointOnEdge", () => sphere.RandomPointOnEdge),
			("BBox.RandomPointInside", () => box.RandomPointInside),
			("BBox.RandomPointOnEdge", () => box.RandomPointOnEdge),
			("Capsule.RandomPointInside", () => capsule.RandomPointInside),
			("Capsule.RandomPointOnEdge", () => capsule.RandomPointOnEdge),
			("Cone.RandomPointInside", () => cone.RandomPointInside),
			("Cone.RandomPointOnEdge", () => cone.RandomPointOnEdge),
			("Vector3.WithAimCone", () => Vector3.Forward.WithAimCone( 30f )),
			("Vector3.WithAimCone (h/v)", () => Vector3.Forward.WithAimCone( 30f, 10f )),
		};

		try
		{
			foreach ( var (name, draw) in helpers )
			{
				CollectionAssert.AreEqual( DrawSeeded( draw ), DrawSeeded( draw ), $"{name} ignores the random seed" );
			}
		}
		finally
		{
			// Don't leave the fixed seed behind for other tests on this thread
			SandboxSystem.SetRandomSeed( System.Random.Shared.Next() );
		}
	}

	static Vector3[] DrawSeeded( Func<Vector3> draw )
	{
		SandboxSystem.SetRandomSeed( 3995 );

		var points = new Vector3[32];
		for ( int i = 0; i < points.Length; i++ )
			points[i] = draw();

		return points;
	}
}
