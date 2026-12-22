namespace NetSim;

/// <summary>
/// A client that needs something before it can handle what the host sends next, like a package the host has
/// started using, holds those messages and carries on until it has it.
/// </summary>
[TestClass]
public class MessageHoldTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	static Guid SpawnProp( NetSimulation sim ) => sim.As( sim.Host, () =>
	{
		var go = new GameObject( true, "prop" );
		go.Components.Create<SimProp>();
		go.NetworkSpawn();
		return go.Id;
	} );

	static SimProp Prop( SimPeer peer, Guid id ) => peer.Scene.Directory.FindByGuid( id )?.Components.Get<SimProp>();

	/// <summary>
	/// What the host sends while a client waits is handled once the wait is over, in the order it was sent, and
	/// the client's frames go on in between.
	/// </summary>
	[TestMethod]
	public void HeldMessagesAreHandledInOrderOnceTheWaitIsOver()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();
		var other = sim.Join();
		RpcLog.Entries.Clear();

		var waiting = new TaskCompletionSource();
		var hold = sim.As( client, () => client.System.HoldMessagesUntil( waiting.Task ) );

		// Each of these needs the one before it: the object, a value on it, a call on it
		var id = SpawnProp( sim );
		sim.RunSeconds( 0.25f );
		sim.As( sim.Host, () =>
		{
			var prop = Prop( sim.Host, id );
			prop.Heat = 7;
			prop.Hit( 1, seq: 1 );
		} );

		var framesBefore = sim.Frame;
		sim.RunSeconds( 2 );

		Assert.IsFalse( hold.IsCompleted );
		Assert.IsTrue( sim.Frame > framesBefore && client.IsConnected, "The client carries on while it waits" );
		Assert.IsNull( sim.As( client, () => Prop( client, id ) ), "A held create was handled" );
		Assert.AreEqual( 7f, sim.As( other, () => Prop( other, id )?.Heat ), "A client that wasn't waiting was held up too" );

		waiting.SetResult();
		sim.RunSeconds( 2 );

		Assert.IsTrue( hold.IsCompleted );
		Assert.AreEqual( 7f, sim.As( client, () => Prop( client, id )?.Heat ), "The held create and its value didn't arrive" );
		Assert.AreEqual( 1, RpcLog.Entries.Count( x => x.Peer == client.Name && x.Method == nameof( SimProp.Hit ) ), "The held call ran other than once" );

		// And it's back to normal
		sim.As( sim.Host, () => Prop( sim.Host, id ).Heat = 9 );
		sim.RunSeconds( 1 );
		Assert.AreEqual( 9f, sim.As( client, () => Prop( client, id )?.Heat ) );
	}

	/// <summary>
	/// A wait that fails, like a download that didn't work, doesn't leave the client holding messages forever.
	/// </summary>
	[TestMethod]
	public void AWaitThatFailsLetsTheMessagesThrough()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var waiting = new TaskCompletionSource();
		var hold = sim.As( client, () => client.System.HoldMessagesUntil( waiting.Task ) );

		var id = SpawnProp( sim );
		sim.RunSeconds( 1 );
		Assert.IsNull( sim.As( client, () => Prop( client, id ) ) );

		waiting.SetException( new System.IO.IOException( "download failed" ) );
		sim.RunSeconds( 1 );

		Assert.IsTrue( hold.IsCompletedSuccessfully );
		Assert.IsNotNull( sim.As( client, () => Prop( client, id ) ), "The client kept holding messages after its wait failed" );
	}

	/// <summary>
	/// The snapshot a client joins with isn't held like a message, but what's in it can need what the client is
	/// still getting, so the client loads it once the wait is over.
	/// </summary>
	[TestMethod]
	public void AJoiningClientLoadsItsSnapshotOnceTheWaitIsOver()
	{
		using var sim = new NetSimulation();
		var id = SpawnProp( sim );
		sim.RunSeconds( 0.25f );

		var client = sim.AddClient();
		var waiting = new TaskCompletionSource();
		var hold = sim.As( client, () => client.System.HoldMessagesUntil( waiting.Task ) );

		sim.RunSeconds( 2 );

		Assert.IsFalse( hold.IsCompleted );
		Assert.IsNull( sim.As( client, () => client.Scene?.Directory.FindByGuid( id ) ), "The snapshot was loaded during the wait" );
		Assert.IsFalse( client.IsConnected, "The client was in before it had what it waited for" );

		waiting.SetResult();
		for ( var i = 0; i < 600 && !client.IsConnected; i++ )
			sim.Step();

		Assert.IsTrue( client.IsConnected, $"The client didn't finish joining: {client.Local.State}" );
		Assert.IsNotNull( sim.As( client, () => Prop( client, id ) ), "The snapshot's objects didn't arrive" );
	}
}
