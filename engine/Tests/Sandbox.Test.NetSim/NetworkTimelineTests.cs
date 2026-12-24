using System.Reflection;
using System.Text.Json;
using Sandbox.Diagnostics;
using Sandbox.Network;
using static Sandbox.Diagnostics.DevTools.NetworkLog;

namespace NetSim;

/// <summary>
/// The Network tab's timeline records what a session sent and received, and its filters pick out the right entries.
/// Every simulated peer writes to the same log, so one call shows up as sent once and received by each peer it reached.
/// </summary>
[TestClass]
public class NetworkTimelineTests
{
	static readonly FieldInfo CollectUntil = typeof( DevTools ).GetField( "_collectUntil", BindingFlags.Static | BindingFlags.NonPublic );

	[TestInitialize]
	public void Init()
	{
		ThreadSafe.MarkMainThread();
		StopCollecting();
		DevTools.NetworkLog.Clear();
		RpcProbe.Calls.Clear();
	}

	// Simulations all start at the same time, so a request left behind would carry on into the next one
	[TestCleanup]
	public void StopCollecting() => ((Dictionary<string, double>)CollectUntil.GetValue( null )).Remove( "network" );

	static (NetSimulation Sim, SimPeer A, SimPeer B, Guid Id) Start<T>( Action beforeSpawn = null ) where T : Component, new()
	{
		var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = 0.05f } } );
		var a = sim.Join();
		var b = sim.Join();
		beforeSpawn?.Invoke();

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "timeline probe" );
			go.Components.Create<T>();
			go.NetworkSpawn();
			return go.Id;
		} );

		sim.RunSeconds( 1 );
		return (sim, a, b, id);
	}

	static void Collect() => DevTools.CollectFor( "network", 3600 );

	static T Get<T>( Guid id ) where T : Component => Game.ActiveScene.Directory.FindByGuid( id ).Components.Get<T>();

	static List<Entry> Recorded( Kind kind )
	{
		var events = new List<Entry>();
		CopyTimeline( events, 0 );
		return events.Where( e => e.Kind == kind ).ToList();
	}

	static void AssertCall( Guid id, string method, string args, int received )
	{
		var calls = Recorded( Kind.Rpc ).Where( e => e.Name == $"NetSim.RpcProbe.{method}" ).ToList();
		var sent = calls.Single( e => e.Outbound );
		Assert.AreEqual( args, sent.Value );
		Assert.AreEqual( id, sent.ObjectId );
		Assert.AreEqual( "timeline probe", sent.ObjectName );
		Assert.IsTrue( sent.Size > 0 );

		var arrived = calls.Where( e => !e.Outbound ).ToList();
		Assert.AreEqual( received, arrived.Count, $"{method} received" );
		foreach ( var e in arrived )
		{
			Assert.AreEqual( args, e.Value, $"{method} arguments on the way in" );
			Assert.AreEqual( id, e.ObjectId );
		}
	}

	[TestMethod]
	public void RpcsAreLoggedWithTheirArgumentsBothWays()
	{
		var (sim, a, b, id) = Start<RpcProbe>();
		using var _ = sim;
		Collect();

		sim.As( sim.Host, () =>
		{
			var probe = Get<RpcProbe>( id );
			probe.None();
			probe.References( probe.GameObject, probe, "hello", null, [1, 2, 3] );
			// More than six parameters and generic ones are invoked by reflection
			probe.Seven( 1, 2, 3, 4, 5, 6, 7 );
			probe.Generic( 5 );
		} );
		sim.RunSeconds( 0.5f );

		AssertCall( id, "None", "no args", 2 );
		AssertCall( id, "References", "go=timeline probe, probe=RpcProbe on timeline probe, text=\"hello\", nothing=null, numbers=Int32[] (3)", 2 );
		AssertCall( id, "Seven", "a=1, b=2, c=3, d=4, e=5, f=6, g=7", 2 );
		AssertCall( id, "Generic", "value=5", 2 );

		foreach ( var call in new[] { "None", "Seven 28", "Generic Int32 5" } )
			Assert.AreEqual( 3, RpcProbe.Calls.Count( c => c.Contains( $": {call} from " ) ), $"{call} still runs once on each peer" );
	}

	[TestMethod]
	public void FilteredRpcsNameWhoTheyWentTo()
	{
		var (sim, a, b, id) = Start<RpcProbe>();
		using var _ = sim;
		Collect();

		var peer = sim.As( sim.Host, () =>
		{
			var probe = Get<RpcProbe>( id );
			var connection = Connection.Find( b.Local.Id );
			using ( Sandbox.Rpc.FilterInclude( connection ) ) probe.Seven( 1, 0, 0, 0, 0, 0, 0 );
			using ( Sandbox.Rpc.FilterExclude( _ => true ) ) probe.None();
			probe.Generic( 1 );
			return PeerName( connection );
		} );
		sim.RunSeconds( 0.5f );

		var calls = Recorded( Kind.Rpc );
		Assert.AreEqual( peer, calls.Single( e => e.Outbound && e.Name.EndsWith( ".Seven" ) ).Peer );
		Assert.AreEqual( 1, calls.Count( e => !e.Outbound && e.Name.EndsWith( ".Seven" ) ) );
		Assert.AreEqual( "all", calls.Single( e => e.Outbound && e.Name.EndsWith( ".Generic" ) ).Peer );

		// Nothing was sent, so it has no size and isn't counted as traffic
		var nobody = calls.Single( e => e.Name.EndsWith( ".None" ) );
		Assert.AreEqual( "nobody", nobody.Peer );
		Assert.AreEqual( 0, nobody.Size );
		sim.As( sim.Host, () => Assert.IsFalse( NetworkDebugSystem.Current.OutboundStats.ContainsKey( "NetSim.RpcProbe.None" ) ) );
	}

	[TestMethod]
	public void NothingIsLoggedUnlessCollecting()
	{
		var (sim, a, b, id) = Start<RpcProbe>();
		using var _ = sim;
		DevTools.NetworkLog.Clear();

		sim.As( sim.Host, () => Get<RpcProbe>( id ).None() );
		sim.RunSeconds( 0.5f );

		var events = new List<Entry>();
		CopyTimeline( events, 0 );
		Assert.AreEqual( 0, events.Count );
		Assert.AreEqual( 3, RpcProbe.Calls.Count );
	}

	[TestMethod]
	public void SyncChangeWakesASleepingObject()
	{
		var (sim, a, b, id) = Start<DormancyProbe>( Collect );
		using var _ = sim;
		sim.RunSeconds( 3 );

		Assert.AreEqual( DevTools.NetDormancy.AsleepIdle, Recorded( Kind.Dormancy ).Last( e => e.ObjectId == id ).Dormancy );

		// The object is a proxy to the clients, and in this shared log their frames would drop the host's dormancy for it
		a.Paused = b.Paused = true;
		DevTools.NetworkLog.Clear();
		sim.Run( 10 );
		sim.As( sim.Host, () => Get<DormancyProbe>( id ).HostValue = 91 );
		sim.Run( 10 );

		var woke = Recorded( Kind.Dormancy ).First( e => e.ObjectId == id && !e.Dormancy.IsAsleep() );
		StringAssert.EndsWith( woke.Value, "sync change" );

		a.Paused = b.Paused = false;
		sim.RunSeconds( 0.5f );

		var syncs = Recorded( Kind.SyncVar ).Where( e => e.ObjectId == id && e.Name.EndsWith( ".HostValue" ) && !e.Resend ).ToList();
		Assert.IsTrue( syncs.Any( e => e.Outbound && e.Value == "91" ), "Sent value" );
		Assert.IsTrue( syncs.Any( e => !e.Outbound && e.Value == "91" ), "Received value" );
	}

	[TestMethod]
	public void RepeatedWireBytesAreResends()
	{
		using var sim = new NetSimulation();
		Collect();
		var entry = new NetworkTable.Entry { DebugName = "Probe.Value", GetValue = () => 1 };
		var serializer = new NetworkTable.Entry { DebugName = "Probe.List", GetValue = () => 1, IsSerializerType = true };

		SyncVar( entry, [1, 2], outbound: true, null );
		SyncVar( entry, [1, 2], outbound: true, null );
		SyncVar( entry, [1, 2], outbound: false, null );
		SyncVar( entry, [1, 3], outbound: true, null );
		// These send deltas, where the same bytes can be another change
		SyncVar( serializer, [1, 2], outbound: true, null );
		SyncVar( serializer, [1, 2], outbound: true, null );

		CollectionAssert.AreEqual( new[] { false, true, false, false, false, false }, Recorded( Kind.SyncVar ).Select( e => e.Resend ).ToArray() );
	}

	[TestMethod]
	public void AddedEntriesAreCopiedUntilSomeAreDropped()
	{
		using var sim = new NetSimulation();
		Collect();
		static void Log( int size ) => Message( Kind.Object, "Test", size, true, null, Guid.Empty );

		Log( 1 );
		var events = new List<Entry>();
		var copied = CopyTimeline( events, 0 );
		var before = events.Count;

		Log( 2 );
		Log( 3 );
		Assert.IsTrue( CopyAdded( events, ref copied ) );
		CollectionAssert.AreEqual( new[] { 2, 3 }, events.Skip( before ).Select( e => e.Size ).ToArray() );
		Assert.IsTrue( CopyAdded( events, ref copied ) );
		Assert.AreEqual( before + 2, events.Count, "Nothing new to copy" );

		for ( int i = 0; i <= Capacity; i++ ) Log( i );
		Assert.IsFalse( CopyAdded( events, ref copied ), "Some were dropped before they were copied" );
		Assert.IsTrue( Dropped > 0 );
		CopyTimeline( events, 0 );
		Assert.AreEqual( Capacity, events.Count );
		Assert.AreEqual( Capacity, events[^1].Size );
	}

	[TestMethod]
	[DataRow( "", true )]
	[DataRow( "crate", true )]
	[DataRow( "health", true )]
	[DataRow( "crate barrel", false )]
	[DataRow( "barrel,crate", true )]
	[DataRow( "name:Crate*", true )]
	[DataRow( "name:rate*", false )]
	[DataRow( "name:health", false )]
	[DataRow( "comp:prop", true )]
	[DataRow( "comp:game", false )]
	[DataRow( "comp:*.Health", true )]
	[DataRow( "id:12345678", true )]
	[DataRow( "id:5678", false )]
	[DataRow( "tag:door", false )]
	[DataRow( "name:crate comp:door", false )]
	public void FilterMatchesObjectsAndTracks( string text, bool expected )
	{
		var filter = Filter.Parse( text );
		var matches = filter.MatchesObject( new Guid( "12345678-0000-0000-0000-000000000000" ), "Crate 7", null )
			&& filter.MatchesTrack( "Crate 7", "My.Game.Prop.Health" );
		Assert.AreEqual( expected, matches );
	}

	[TestMethod]
	public void FilterMatchesTagsAndOwners()
	{
		using var sim = new NetSimulation();
		sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "tagged" );
			go.Tags.Add( "player" );
			bool Matches( string text ) => Filter.Parse( text ).MatchesObject( go.Id, go.Name, go );

			Assert.IsTrue( Matches( "tag:player" ) );
			Assert.IsTrue( Matches( "tag:door,pla*" ) );
			Assert.IsFalse( Matches( "tag:play" ), "Whole tags unless there's a wildcard" );
			Assert.IsTrue( Matches( "owner:no" ) );
			Assert.IsFalse( Matches( "owner:somebody" ) );
		} );
	}

	[TestMethod]
	public void ActiveOnlyHidesObjectsThatOnlySlept()
	{
		var moving = Guid.NewGuid();
		var sleeping = Guid.NewGuid();
		static Entry Make( Guid id, Kind kind ) => new( 1, kind, "Track", "all", true, 1, id, "Object" );
		List<Entry> events = [Make( moving, Kind.Dormancy ), Make( sleeping, Kind.Dormancy ), Make( moving, Kind.SyncVar ), Make( SessionLane, Kind.Session )];

		var show = new Show( Sync: true, Rpc: true, Dormancy: true, Snapshots: true, Transforms: false, Resends: false, ActiveOnly: true );
		var selection = new Selection();
		var into = new List<Entry>();
		selection.Select( events, show, Filter.Parse( "Object" ), into );
		CollectionAssert.AreEqual( new[] { moving, moving, SessionLane }, into.Select( e => e.ObjectId ).ToArray() );

		// Its dormancy was held back, so the first message means selecting again
		Assert.IsTrue( selection.Activate( Make( sleeping, Kind.Rpc ) ) );
		Assert.IsFalse( selection.Activate( Make( moving, Kind.Rpc ) ) );
	}

	[TestMethod]
	public void TimelineToolSummarisesTheMatchingObjects()
	{
		var (sim, a, b, id) = Start<RpcProbe>();
		using var _ = sim;
		Collect();

		sim.As( sim.Host, () =>
		{
			Get<RpcProbe>( id ).Generic( 1 );
			Get<RpcProbe>( id ).Generic( 2 );
			RpcProbe.Static( 3, "other" );
		} );

		var result = sim.As( sim.Host, () => Editor.Mcp.PerfTools.NetTimeline( filter: $"id:{id}", snapshots: false, limit: 1 ).GetAwaiter().GetResult() );
		var json = JsonSerializer.SerializeToElement( result );

		Assert.AreEqual( "host", json.GetProperty( "Session" ).GetString() );
		var probe = json.GetProperty( "Objects" ).EnumerateArray().Single( o => o.GetProperty( "Id" ).GetGuid() == id );
		Assert.AreEqual( 2, probe.GetProperty( "Rpcs" ).GetInt32() );
		Assert.IsTrue( probe.GetProperty( "BytesSent" ).GetInt64() > 0 );
		Assert.AreEqual( 0, probe.GetProperty( "BytesReceived" ).GetInt64() );

		var newest = json.GetProperty( "Events" ).EnumerateArray().Single();
		Assert.AreEqual( "value=2", newest.GetProperty( "Value" ).GetString() );
		Assert.AreEqual( "sent", newest.GetProperty( "Direction" ).GetString() );
		Assert.AreEqual( "all", newest.GetProperty( "Peer" ).GetString() );
	}
}
