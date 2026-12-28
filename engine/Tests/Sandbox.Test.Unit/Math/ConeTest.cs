namespace MathTests;

[TestClass]
public class ConeTest
{
	// Base of radius 10 at the origin, tapering to a point 100 up.
	static readonly Cone TaperedCone = new( Vector3.Zero, new Vector3( 0, 0, 100 ), 10, 0 );

	/// <summary>
	/// Points on the axis inside the cone should be contained; points beyond
	/// the slanted surface or past the ends should not.
	/// </summary>
	[TestMethod]
	public void Contains()
	{
		Assert.IsTrue( TaperedCone.Contains( new Vector3( 0, 0, 1 ) ) );
		Assert.IsTrue( TaperedCone.Contains( new Vector3( 4, 0, 10 ) ) );

		Assert.IsFalse( TaperedCone.Contains( new Vector3( 9, 0, 90 ) ) );
		Assert.IsFalse( TaperedCone.Contains( new Vector3( 0, 0, 150 ) ) );
		Assert.IsFalse( TaperedCone.Contains( new Vector3( 0, 0, -10 ) ) );
	}

	/// <summary>
	/// Bounds should fully enclose the base circle and the tip.
	/// </summary>
	[TestMethod]
	public void Bounds()
	{
		var bounds = TaperedCone.Bounds;

		Assert.IsTrue( bounds.Mins.z <= 0 );
		Assert.IsTrue( bounds.Maxs.z >= 100 );
		Assert.IsTrue( bounds.Mins.x <= -10 );
		Assert.IsTrue( bounds.Maxs.x >= 10 );
	}

	/// <summary>
	/// Sampled random points must always satisfy Contains.
	/// </summary>
	[TestMethod]
	public void RandomPointInsideIsContained()
	{
		for ( int i = 0; i < 100; i++ )
		{
			var p = TaperedCone.RandomPointInside;
			Assert.IsTrue( TaperedCone.Contains( p ), $"{p} not inside cone" );
		}
	}

	/// <summary>
	/// Random points inside should be spread evenly over the volume.
	/// </summary>
	[TestMethod]
	public void RandomPointInsideIsUniform()
	{
		// The radius is 25 at half the height, and volumes are relative to the radius cubed
		var cone = new Cone( Vector3.Zero, new Vector3( 0, 0, 40 ), 40, 10 );
		const float count = 100000;
		int lower = 0;

		for ( int i = 0; i < count; i++ )
		{
			if ( cone.RandomPointInside.z < 20 ) lower++;
		}

		Assert.AreEqual( (64000 - 15625) / 63000f, lower / count, 0.01f );
	}

	/// <summary>
	/// Random points on the surface should be spread evenly over the side and both flat ends.
	/// </summary>
	[TestMethod]
	public void RandomPointOnEdgeIsUniform()
	{
		// The slant is 50, so the areas are 1600 and 100 for the flat ends and 2500 for the side, all times PI
		var cone = new Cone( Vector3.Zero, new Vector3( 0, 0, 40 ), 40, 10 );
		const float count = 100000;
		int bottom = 0, top = 0, lowerSide = 0;

		for ( int i = 0; i < count; i++ )
		{
			var z = cone.RandomPointOnEdge.z;
			if ( z == 0 ) bottom++;
			else if ( z == 40 ) top++;
			else if ( z < 20 ) lowerSide++;
		}

		Assert.AreEqual( 1600 / 4200f, bottom / count, 0.01f );
		Assert.AreEqual( 100 / 4200f, top / count, 0.01f );
		Assert.AreEqual( 1625 / 4200f, lowerSide / count, 0.01f );
	}

	/// <summary>
	/// Edge distance should grow as the query point moves away from the surface.
	/// </summary>
	[TestMethod]
	public void EdgeDistanceOrdering()
	{
		var near = TaperedCone.GetEdgeDistance( new Vector3( 15, 0, 0 ) );
		var far = TaperedCone.GetEdgeDistance( new Vector3( 50, 0, 0 ) );

		Assert.IsTrue( near < far );
	}

	/// <summary>
	/// Cones with identical centers and radii should be equal.
	/// </summary>
	[TestMethod]
	public void Equality()
	{
		var a = new Cone( Vector3.Zero, Vector3.Up, 5, 1 );
		var b = new Cone( Vector3.Zero, Vector3.Up, 5, 1 );
		var c = new Cone( Vector3.Zero, Vector3.Up, 5, 2 );

		Assert.IsTrue( a == b );
		Assert.IsTrue( a != c );
	}
}
