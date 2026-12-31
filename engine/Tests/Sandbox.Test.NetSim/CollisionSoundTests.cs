namespace NetSim;

/// <summary>
/// A long thin object, so bounds checks can tell its length from its width
/// </summary>
public sealed class SimPlank : Component, Component.IHasBounds
{
	public BBox LocalBounds => new( new Vector3( -500, -10, -10 ), new Vector3( 500, 10, 10 ) );
}

/// <summary>
/// Any client can broadcast collision sounds, receivers only play the ones near an object the sender owns.
/// </summary>
[TestClass]
public class CollisionSoundTests
{
	[TestMethod]
	public void ClientSoundsNeedANearbyOwnedObjectAndAreRateLimited()
	{
		ThreadSafe.MarkMainThread();
		using var sim = new NetSimulation();
		var first = sim.Join();
		var second = sim.Join();
		var listener = sim.Join();
		var position = new Vector3( 100, 200, 300 );

		// Turned so its length runs along Y
		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "plank" );
			go.WorldPosition = position;
			go.WorldRotation = Rotation.FromYaw( 90 );
			go.Components.Create<SimPlank>();
			go.Network.SetOwnerTransfer( OwnerTransfer.Takeover );
			go.NetworkSpawn( null );
			return go.Id;
		} );
		sim.RunSeconds( 0.5f );

		void Take( SimPeer peer )
		{
			sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( id ).Network.TakeOwnership() );
			sim.RunSeconds( 0.5f );
		}

		bool Allow( SimPeer sender, Vector3 offset ) => sim.As( listener, () =>
			Game.ActiveScene.GetSystem<CollisionSoundSystem>().AllowSound( Connection.Find( sender.Local.Id ), position + offset, 500 ) );

		Take( first );
		Assert.IsTrue( Allow( first, new Vector3( 0, 700, 0 ) ), "Past the end" );
		Assert.IsFalse( Allow( first, new Vector3( 450, 0, 0 ) ), "Off the side" );
		Assert.IsFalse( Allow( second, Vector3.Zero ), "Not the owner" );

		Take( second );
		Assert.IsFalse( Allow( first, Vector3.Zero ), "Previous owner" );
		Assert.AreEqual( 16, Enumerable.Range( 0, 30 ).Count( _ => Allow( second, Vector3.Zero ) ), "Rate limit" );

		sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( id ).Destroy() );
		sim.RunSeconds( 1.5f );
		Assert.IsFalse( Allow( second, Vector3.Zero ), "Destroyed" );
	}
}
