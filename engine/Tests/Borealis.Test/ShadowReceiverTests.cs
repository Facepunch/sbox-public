using Borealis;
using Borealis.Shadows;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// A sun cascade's receivers (<see cref="ShadowReceivers"/>): a caster counts only when its box, swept the way the light
/// travels, crosses the camera's frustum within the cascade's sphere.
/// </summary>
[TestClass]
public class ShadowReceiverTests
{
	// The camera at the origin looking down +X (90 degrees), the sun straight down, the cascade's sphere 500 units ahead
	static ShadowReceivers Receivers( bool cylinders = false )
	{
		var view = ShadowSystem.InfoOf( LookingDownX(), false );
		var sphere = new Vector3( 500, 0, 0 );
		return ShadowReceivers.For( view, new Vector3( 0, 0, -1 ), sphere, 500, sphere, 500, 10, cylinders );
	}

	static bool Shadows( in ShadowReceivers receivers, Vector3 center ) => receivers.MayShadow( center, new Vector3( 10, 10, 10 ) );

	[TestMethod]
	public void ACasterAboveTheViewCounts()
	{
		var receivers = Receivers();
		Assert.IsTrue( Shadows( receivers, new Vector3( 500, 0, 300 ) ), "its shadow falls into the view" );
		Assert.IsTrue( Shadows( receivers, new Vector3( 500, 0, 0 ) ), "inside it" );
	}

	[TestMethod]
	public void ACasterWhoseShadowMissesTheViewDoesNot()
	{
		var receivers = Receivers();
		Assert.IsFalse( Shadows( receivers, new Vector3( -300, 0, 300 ) ), "behind the camera" );
		Assert.IsFalse( Shadows( receivers, new Vector3( 500, 900, 0 ) ), "beside the frustum" );
		Assert.IsFalse( Shadows( receivers, new Vector3( 500, 0, -2000 ) ), "below it, the light going away" );
		Assert.IsFalse( Shadows( receivers, new Vector3( 1500, 0, 300 ) ), "past the sphere" );
	}

	[TestMethod]
	public void ACylinderHasNoDepth()
	{
		// In the frustum, but further along the light than the sphere reaches
		var inside = new Vector3( 900, 0, -600 );
		Assert.IsFalse( Shadows( Receivers(), inside ), "past a sphere" );

		var receivers = Receivers( cylinders: true );
		Assert.IsTrue( Shadows( receivers, inside ), "anywhere along the light within a cylinder" );
		Assert.IsFalse( Shadows( receivers, new Vector3( -300, 0, 300 ) ), "but still not behind the camera" );
	}
}
