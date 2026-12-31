using Sandbox.Network;
using SceneTests;
using System;
using System.Linq;

namespace AudioTests;

[TestClass, DoNotParallelize]
public class CollisionSoundNetworkTests : SceneTest
{
	Scene scene;
	CollisionSoundSystem system;

	[TestInitialize]
	public void Initialize()
	{
		scene = new Scene();
		system = scene.GetSystem<CollisionSoundSystem>();
	}

	[TestCleanup]
	public void Cleanup()
	{
		CollisionSoundSystem.Networked = true;
		scene.Destroy();
	}

	sealed class HostConnection() : EmptyConnection( Guid.NewGuid() )
	{
		public override bool IsHost => true;
	}

	int Allowed( Connection caller, int count ) =>
		Enumerable.Range( 0, count ).Count( _ => system.AllowSound( caller, Vector3.Zero, 500 ) );

	[TestMethod]
	public void HostAndLocalAreNotRateLimited()
	{
		Assert.AreEqual( 17, Allowed( Connection.Local, 17 ) );
		Assert.AreEqual( 17, Allowed( new HostConnection(), 17 ) );
	}

	[TestMethod]
	public void InvalidValuesAreRejected()
	{
		var host = new HostConnection();

		Assert.IsFalse( system.AllowSound( host, new Vector3( float.NaN, 0, 0 ), 500 ) );
		Assert.IsFalse( system.AllowSound( host, Vector3.Zero, float.PositiveInfinity ) );
		Assert.IsTrue( system.AllowSound( host, Vector3.Zero, 500 ) );
	}

	[TestMethod]
	public void RemoteSoundsIgnoredWhenNotNetworked()
	{
		CollisionSoundSystem.Networked = false;

		Assert.IsFalse( system.AllowSound( new HostConnection(), Vector3.Zero, 500 ) );
		Assert.IsTrue( system.AllowSound( Connection.Local, Vector3.Zero, 500 ) );
	}
}
