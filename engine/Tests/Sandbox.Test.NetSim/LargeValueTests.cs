namespace NetSim;

/// <summary>
/// A host-written value too big for a snapshot cluster, like Sandbox's DuplicatorTool.CopiedJson.
/// </summary>
public sealed class SimLargeValue : Component
{
	[Sync( SyncFlags.FromHost )] public string Json { get; set; }
	[Sync( SyncFlags.FromHost )] public int Counter { get; set; }
	[Sync( SyncFlags.FromHost )] public NetDictionary<string, string> Table { get; set; } = new();
}

[TestClass]
public class LargeValueTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	static readonly SimLinkSettings LossyLink = new() { LatencySeconds = 0.04f, JitterSeconds = 0.01f, Loss = 0.01f };

	/// <summary>
	/// Doesn't compress below Steam's largest unreliable message.
	/// </summary>
	static string MakeValue( int seed, int bytes )
	{
		var random = new Random( seed );
		var chars = new char[bytes];
		for ( var i = 0; i < chars.Length; i++ ) chars[i] = (char)('!' + random.Next( 90 ));
		return new string( chars );
	}

	static Guid Spawn( NetSimulation sim ) => sim.As( sim.Host, () =>
	{
		var go = new GameObject( true, "duplicator" );
		go.Components.Create<SimLargeValue>();
		go.NetworkSpawn();
		return go.Id;
	} );

	static void Set( NetSimulation sim, Guid id, string value ) =>
		sim.As( sim.Host, () => sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Json = value );

	static bool AllHave( NetSimulation sim, Guid id, string value ) => sim.Clients.All( c =>
		sim.As( c, () => c.Scene.Directory.FindByGuid( id )?.Components.Get<SimLargeValue>()?.Json ) == value );

	/// <summary>
	/// A value bigger than Steam sends unreliably reaches everyone, and goes out once rather than on every resend.
	/// </summary>
	[TestMethod]
	public void LargeValueReachesEveryClientOnce()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = LossyLink } );
		sim.Join(); sim.Join(); sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );

		var value = MakeValue( 1, 2 * 1024 * 1024 );
		var sentBefore = sim.Host.Sent.Bytes;
		Set( sim, id, value );
		sim.RunSeconds( 3 );

		Assert.IsTrue( AllHave( sim, id, value ), "A client is missing the value" );

		// Each client's copy once, compressed, and the small traffic around it
		var sent = sim.Host.Sent.Bytes - sentBefore;
		Assert.IsTrue( sent < sim.Clients.Count * value.Length * 1.1, $"The host sent {sent / 1024} KB for {sim.Clients.Count} copies of {value.Length / 1024} KB" );

		// Nothing more of it once they have it
		sentBefore = sim.Host.Sent.Bytes;
		sim.RunSeconds( 2 );
		Assert.IsTrue( sim.Host.Sent.Bytes - sentBefore < 64 * 1024, $"The host sent {(sim.Host.Sent.Bytes - sentBefore) / 1024} KB after everyone had it" );
	}

	/// <summary>
	/// A value that changes while the last is on its way ends up as the newest, and the older one isn't sent again.
	/// </summary>
	[TestMethod]
	public void LargeValueChangedInFlightEndsUpNewest()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = LossyLink } );
		sim.Join(); sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );

		var first = MakeValue( 1, 1024 * 1024 );
		var second = MakeValue( 2, 1024 * 1024 );
		var sentBefore = sim.Host.Sent.Bytes;

		Set( sim, id, first );
		sim.Step();
		Set( sim, id, second );
		sim.RunSeconds( 3 );

		Assert.IsTrue( AllHave( sim, id, second ), "A client doesn't have the newest value" );

		// At most both values to each client
		var sent = sim.Host.Sent.Bytes - sentBefore;
		Assert.IsTrue( sent < sim.Clients.Count * 2 * first.Length * 1.1, $"The host sent {sent / 1024} KB for {sim.Clients.Count} clients" );
	}

	/// <summary>
	/// Over an upload that takes longer than any acknowledgement wait to carry the value, it still goes once to each
	/// client: what's on its way reliably isn't sent again behind itself.
	/// </summary>
	[TestMethod]
	public void LargeValueOverASlowLinkGoesOnce()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = LossyLink with { SendRateBytesPerSecond = 192 * 1024 } } );
		sim.Join(); sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );

		var value = MakeValue( 3, 1536 * 1024 );
		var sentBefore = sim.Host.Sent.Bytes;
		Set( sim, id, value );
		sim.RunSeconds( 20 );

		Assert.IsTrue( AllHave( sim, id, value ), "A client is missing the value" );

		var sent = sim.Host.Sent.Bytes - sentBefore;
		Assert.IsTrue( sent < sim.Clients.Count * value.Length * 1.1, $"The host sent {sent / 1024} KB for {sim.Clients.Count} copies of {value.Length / 1024} KB" );
	}

	/// <summary>
	/// The object's other values keep going out in clusters while its big one is on its way, rather than waiting for its
	/// answer, and are current once the link has carried it.
	/// </summary>
	[TestMethod]
	public void SmallValuesKeepGoingDuringATransfer()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = LossyLink with { SendRateBytesPerSecond = 192 * 1024 } } );
		var client = sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );

		var value = MakeValue( 4, 1024 * 1024 );
		Set( sim, id, value );
		sim.Step();

		long Clusters() => sim.Host.Sent.ByType.TryGetValue( Sandbox.Network.InternalMessageType.DeltaSnapshotCluster, out var t ) ? t.Messages : 0;
		var clustersBefore = Clusters();

		// Two seconds of counting, the value needs more than five to arrive
		for ( var i = 1; i <= 120; i++ )
		{
			sim.As( sim.Host, () => sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Counter = i );
			sim.Step();
		}

		Assert.IsFalse( AllHave( sim, id, value ), "The value arrived quicker than the link allows" );
		Assert.IsTrue( Clusters() - clustersBefore >= 40, $"{Clusters() - clustersBefore} clusters went out while the counter changed every frame" );

		sim.RunSeconds( 10 );
		Assert.IsTrue( AllHave( sim, id, value ), "A client is missing the value" );
		Assert.AreEqual( 120, sim.As( client, () => client.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Counter ) );
	}

	/// <summary>
	/// A client that has lost the object turns the value away. Steam delivered it, so it isn't sent again and again.
	/// </summary>
	[TestMethod]
	public void TurnedAwayValueIsSentOnce()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = LossyLink } );
		var keeps = sim.Join();
		var loses = sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );
		sim.As( loses, () => loses.Scene.Directory.FindByGuid( id ).DestroyImmediate() );

		var value = MakeValue( 5, 256 * 1024 );
		var sentBefore = sim.Host.Sent.Bytes;
		Set( sim, id, value );
		sim.RunSeconds( 30 );

		Assert.AreEqual( value, sim.As( keeps, () => keeps.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Json ) );

		// One copy to each client, compressed a little
		var copies = (sim.Host.Sent.Bytes - sentBefore) / (double)value.Length;
		Assert.IsTrue( copies < 2.2, $"The host sent {copies:F1} copies in 30 s" );
	}

	/// <summary>
	/// A big value added to a table with a short key list: the keys go with it, so it can be read when it arrives.
	/// </summary>
	[TestMethod]
	public void LargeTableValueGoesWithItsKeys()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var id = Spawn( sim );
		sim.As( sim.Host, () => sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Table["small"] = "value" );
		sim.RunSeconds( 0.5f );

		var big = MakeValue( 9, 100 * 1024 );
		sim.As( sim.Host, () => sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Table["big"] = big );
		sim.RunSeconds( 2 );

		Assert.AreEqual( big, sim.As( client, () => client.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Table.TryGetValue( "big", out var v ) ? v : null ) );
	}

	/// <summary>
	/// Big values of a table whose key list is too big for a packet as well: each arrives, none goes without the keys
	/// it's read with.
	/// </summary>
	[TestMethod]
	public void LargeTableValuesKeepTheirKeys()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var id = Spawn( sim );
		SimLargeValue Host() => sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>();

		sim.As( sim.Host, () =>
		{
			for ( var i = 0; i < 60; i++ )
				Host().Table[$"a fairly long key name so the key list needs more than one packet {i}"] = "small";
		} );
		sim.RunSeconds( 0.5f );

		var first = MakeValue( 7, 100 * 1024 );
		var second = MakeValue( 8, 100 * 1024 );
		sim.As( sim.Host, () => Host().Table["first"] = first );
		for ( var i = 0; i < 6; i++ ) sim.Step();
		sim.As( sim.Host, () => Host().Table["second"] = second );
		sim.RunSeconds( 3 );

		string Client( string key ) => sim.As( client, () => client.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Table.TryGetValue( key, out var v ) ? v : null );
		Assert.AreEqual( first, Client( "first" ) );
		Assert.AreEqual( second, Client( "second" ) );
	}

	/// <summary>
	/// A value bigger than a receiver reads isn't sent at all, and the object's other values still are.
	/// </summary>
	[TestMethod]
	public void UnreadableValueIsNotSent()
	{
		using var sim = new NetSimulation();
		var client = sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );

		var sentBefore = sim.Host.Sent.Bytes;
		Set( sim, id, MakeValue( 6, Sandbox.Network.DeltaSnapshotSystem.MaxValueBytes + 1024 ) );
		sim.As( sim.Host, () => sim.Host.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Counter = 7 );
		sim.RunSeconds( 2 );

		Assert.IsTrue( sim.Host.Sent.Bytes - sentBefore < 1024 * 1024, $"The host sent {(sim.Host.Sent.Bytes - sentBefore) / 1024} KB" );
		Assert.AreEqual( 7, sim.As( client, () => client.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Counter ) );
		Assert.IsNull( sim.As( client, () => client.Scene.Directory.FindByGuid( id ).Components.Get<SimLargeValue>().Json ) );
	}

	/// <summary>
	/// Values under the limit still go in clusters, every frame they change.
	/// </summary>
	[TestMethod]
	public void SmallValuesStayInClusters()
	{
		using var sim = new NetSimulation();
		sim.Join();

		var id = Spawn( sim );
		sim.RunSeconds( 0.5f );

		for ( var i = 0; i < 10; i++ )
		{
			var value = MakeValue( i, 512 );
			Set( sim, id, value );
			sim.RunSeconds( 0.2f );
			Assert.IsTrue( AllHave( sim, id, value ), $"Change {i} didn't arrive" );
		}

		Assert.IsFalse( sim.Host.Sent.ByType.ContainsKey( Sandbox.Network.InternalMessageType.DeltaSnapshot ), "A small value went reliably" );
	}
}
