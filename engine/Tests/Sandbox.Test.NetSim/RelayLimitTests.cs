using Sandbox.Network;

namespace NetSim;

public sealed class SimOwnedValue : Component
{
	[Sync] public string First { get; set; }
	[Sync] public string Second { get; set; }
}

/// <summary>
/// What a client sends to other players goes through the host, which has to send it to every one of them.
/// </summary>
[TestClass]
public class RelayLimitTests
{
	const int MB = 1024 * 1024;

	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	// Random, so it's no smaller compressed
	static string Text( int seed, int length )
	{
		var random = new Random( seed );
		return string.Create( length, random, ( chars, r ) => { for ( var i = 0; i < chars.Length; i++ ) chars[i] = (char)('!' + r.Next( 90 )); } );
	}

	static bool IsOn( NetSimulation sim, SimPeer client ) => sim.Host.System.Connections.OfType<SimConnection>().Any( c => c.RemotePeer == client );

	static long Messages( SimPeer peer, InternalMessageType type ) => peer.Sent.ByType.TryGetValue( type, out var t ) ? t.Messages : 0;

	// As a client that ignores the limits would
	static void Relay( NetSimulation sim, SimPeer from, int bytes, params SimPeer[] to ) => sim.As( from, () =>
	{
		var message = new byte[bytes];
		new Random( 1 ).NextBytes( message );
		message[0] = (byte)InternalMessageType.Unknown;

		var encoded = NetworkSystem.EncodeMulticast( from.Local.Id, NetFlags.Reliable, to.Select( x => x.Local?.Id ?? sim.Host.Local.Id ).ToArray(), message );
		from.ToHost.Send( encoded, NetFlags.Reliable );
		encoded.Release();
	} );

	static void SetProtocol( SimPeer peer, int protocol ) =>
		typeof( NetworkSystem ).GetProperty( nameof( NetworkSystem.ServerProtocol ), global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.NonPublic ).SetValue( peer.System, protocol );

	static Guid Spawn( NetSimulation sim, SimPeer owner )
	{
		var id = sim.As( owner, () =>
		{
			var go = new GameObject( true, "owned" );
			go.Components.Create<SimOwnedValue>();
			go.NetworkSpawn();
			return go.Id;
		} );

		sim.RunSeconds( 1 );
		return id;
	}

	// Which of the numbered calls arrived, in order
	static int[] Received( SimPeer peer ) => RpcProbe.Calls.Where( x => x.StartsWith( $"{peer}: Static " ) ).Select( x => int.Parse( x.Split( ' ' )[2] ) ).ToArray();

	static SimOwnedValue Value( SimPeer peer, Guid id ) => peer.Scene.Directory.FindByGuid( id )?.Components.Get<SimOwnedValue>();

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 5 )]
	public void TooMuchForOthersClosesTheSenderHoweverManyItsFor( int targets )
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		var others = Enumerable.Range( 0, targets ).Select( _ => sim.Join() ).ToArray();
		sim.RunSeconds( 5 );

		for ( var i = 0; i < 6; i++ ) Relay( sim, sender, MB, others );
		sim.RunSeconds( 0.5f );
		Assert.IsTrue( IsOn( sim, sender ) );

		for ( var i = 0; i < 2; i++ ) Relay( sim, sender, MB, others );
		sim.RunSeconds( 0.5f );
		Assert.IsFalse( IsOn( sim, sender ) );
		Assert.IsTrue( others.All( x => IsOn( sim, x ) ) );
	}

	[TestMethod]
	public void MessageTooBigForOthersClosesTheSender()
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		var other = sim.Join();
		var before = sim.Host.Sent.Bytes;

		Relay( sim, sender, 5 * MB, other );
		sim.RunSeconds( 0.5f );

		Assert.IsFalse( IsOn( sim, sender ) );
		Assert.IsTrue( sim.Host.Sent.Bytes - before < MB, "It was passed on" );
	}

	[TestMethod]
	public void WhatOnlyTheHostGetsIsNotForOthers()
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		sim.Join();

		for ( var i = 0; i < 3; i++ ) Relay( sim, sender, 5 * MB, sim.Host );
		sim.RunSeconds( 0.5f );

		Assert.IsTrue( IsOn( sim, sender ) );
	}

	[TestMethod]
	public void ClientDoesNotSendWhatItWouldBeDisconnectedFor()
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		var other = sim.Join();
		RpcProbe.Calls.Clear();

		sim.As( sender, () => RpcProbe.Static( 1, new string( 'a', 5 * MB ) ) );
		sim.As( sender, () => RpcProbe.Static( 2, "small" ) );
		sim.RunSeconds( 0.5f );

		Assert.IsTrue( IsOn( sim, sender ) );
		Assert.IsFalse( RpcProbe.Calls.Any( x => x.StartsWith( $"{other}: Static 1" ) ) );
		Assert.IsTrue( RpcProbe.Calls.Any( x => x.StartsWith( $"{other}: Static 2" ) ) );
	}

	/// <summary>
	/// Movement can be lost, so past the limit it is: by whoever sends it, or the host if they don't. What has to
	/// arrive still does.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void OwningALotThatMovesDisconnectsNobody( bool sendsLess )
	{
		var (size, rate) = (Connection.RelayMessageKiB, Connection.RelayDataKiB);
		try
		{
			(Connection.RelayMessageKiB, Connection.RelayDataKiB) = (16, 16);

			using var sim = new NetSimulation();
			var owner = sim.Join();
			var other = sim.Join();
			RpcProbe.Calls.Clear();

			// On a version that doesn't know the limits it doesn't keep to them
			if ( !sendsLess ) SetProtocol( owner, 1134 );

			var moving = new List<GameObject>();
			for ( var frame = 0; frame < 600; frame++ )
			{
				sim.As( owner, () =>
				{
					if ( moving.Count < 100 )
					{
						moving.Add( new GameObject( true, "moving" ) );
						moving[^1].NetworkSpawn();
					}

					foreach ( var go in moving )
						go.WorldPosition = new Vector3( frame, MathF.Sin( frame * 0.1f ) * 500, moving.IndexOf( go ) * 10 );

					if ( frame % 30 == 0 ) RpcProbe.Static( frame, "still here" );
				} );

				sim.Step();
			}

			sim.RunSeconds( 5 );

			Assert.IsTrue( IsOn( sim, owner ) );
			var sent = owner.Sent.ByType[InternalMessageType.Multicast].Uncompressed / 1024;
			Assert.AreEqual( sendsLess, sent < 16 * 20, $"{sent} KB" );
			Assert.IsTrue( sent > 16 * 5, $"{sent} KB" );
			Assert.AreEqual( 20, RpcProbe.Calls.Count( x => x.StartsWith( $"{other}: Static " ) ) );

			// And once there's room again, everything is where it should be
			foreach ( var go in moving )
				Assert.IsTrue( other.Scene.Directory.FindByGuid( go.Id ).WorldPosition.Distance( go.WorldPosition ) < 1 );
		}
		finally
		{
			(Connection.RelayMessageKiB, Connection.RelayDataKiB) = (size, rate);
		}
	}

	/// <summary>
	/// Everyone answers everyone else's updates, so one message for each answer is more the fuller the server.
	/// </summary>
	[TestMethod]
	public void AcknowledgementsGoUpTogether()
	{
		const int players = 24;
		using var sim = new NetSimulation();
		using var workload = new Workload( sim, new WorkloadSettings { Props = 20 } );
		for ( var i = 0; i < players; i++ ) workload.AddPlayer( sim.Join() );

		GameplayTests.RunGame( sim, workload, 1 );
		sim.ResetCounters();
		GameplayTests.RunGame( sim, workload, 2 );

		var perSecond = sim.Clients.Average( x => x.Sent.Messages ) / 2;
		Assert.IsTrue( perSecond < 200, $"Each client sends {perSecond:F0} messages a second" );
		Assert.IsTrue( sim.Clients.All( x => Messages( x, InternalMessageType.MulticastParts ) > 0 ) );
		Assert.AreEqual( players, sim.Host.System.Connections.Count() );
	}

	/// <summary>
	/// They're what stops a value being sent again.
	/// </summary>
	[TestMethod]
	[DataRow( 1135, true )]
	[DataRow( 1134, false )]
	public void AcknowledgementsReachTheirPeersOnEveryProtocolWeJoin( int protocol, bool together )
	{
		using var sim = new NetSimulation();
		var owner = sim.Join();
		sim.Join(); sim.Join();
		foreach ( var client in sim.Clients ) SetProtocol( client, protocol );

		var id = Spawn( sim, owner );
		sim.As( owner, () => Value( owner, id ).First = "changed" );
		sim.RunSeconds( 1 );

		foreach ( var client in sim.Clients )
			Assert.AreEqual( "changed", sim.As( client, () => Value( client, id ).First ) );

		Assert.AreEqual( together, sim.Clients.Any( x => Messages( x, InternalMessageType.MulticastParts ) > 0 ) );

		sim.ResetCounters();
		sim.RunSeconds( 2 );
		Assert.AreEqual( 0, Messages( owner, InternalMessageType.DeltaSnapshotCluster ) );
	}

	[TestMethod]
	public void BigValueGoesUpOnceForEveryoneBehindTheHost()
	{
		using var sim = new NetSimulation();
		var owner = sim.Join();
		for ( var i = 0; i < 5; i++ ) sim.Join();
		var id = Spawn( sim, owner );
		var text = Text( 1, MB );

		sim.ResetCounters();
		sim.As( owner, () => Value( owner, id ).First = text );
		sim.RunSeconds( 1 );

		foreach ( var client in sim.Clients )
			Assert.AreEqual( text, sim.As( client, () => Value( client, id ).First ) );

		// The host's and everyone else's
		Assert.IsTrue( owner.Sent.Bytes < 2.2 * MB, $"The owner sent {owner.Sent.Bytes / 1024} KB" );

		// And the same when it changes hands, which sends all it has
		sim.ResetCounters();
		sim.As( owner, () => owner.Scene.Directory.FindByGuid( id ).Network.DropOwnership() );
		sim.RunSeconds( 1 );

		Assert.IsTrue( owner.Sent.Bytes > MB && owner.Sent.Bytes < 2.2 * MB, $"The owner sent {owner.Sent.Bytes / 1024} KB" );
		Assert.IsTrue( IsOn( sim, owner ) );
	}

	/// <summary>
	/// More at once than the host takes from us goes over a few seconds, and nothing overtakes it.
	/// </summary>
	[TestMethod]
	public void MoreThanTheHostTakesAtOnceGoesOverTime()
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = 0.05f, JitterSeconds = 0.05f, HiccupsPerSecond = 0.3f, HiccupSeconds = 1 } } );
		using var workload = new Workload( sim, new WorkloadSettings { Props = 50 } );
		var sender = sim.Join();
		var other = sim.Join();
		workload.AddPlayer( sender );
		workload.AddPlayer( other );
		GameplayTests.RunGame( sim, workload, 1 );
		RpcProbe.Calls.Clear();

		sim.As( sender, () => { for ( var i = 0; i < 12; i++ ) RpcProbe.Static( i, Text( i, MB ) ); } );
		GameplayTests.RunGame( sim, workload, 1 );
		sim.As( sender, () => RpcProbe.Static( 12, "last" ) );

		var received = Received( other ).Length;
		Assert.IsTrue( received is >= 3 and < 12, $"{received} arrived in the first second" );

		GameplayTests.RunGame( sim, workload, 20 );

		Assert.IsTrue( IsOn( sim, sender ) );
		CollectionAssert.AreEqual( Enumerable.Range( 0, 13 ).ToArray(), Received( other ) );
		CollectionAssert.AreEqual( Enumerable.Range( 0, 13 ).ToArray(), Received( sim.Host ) );

		var problems = GameplayTests.SettleAndCheck( sim, workload );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}

	/// <summary>
	/// What was waiting when we froze doesn't all go at once after it, the host wouldn't take that.
	/// </summary>
	[TestMethod]
	public void SenderFreezeDisconnectsNobody()
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		var other = sim.Join();
		RpcProbe.Calls.Clear();

		sim.As( sender, () => { for ( var i = 0; i < 14; i++ ) RpcProbe.Static( i, Text( i, MB ) ); } );
		sim.RunSeconds( 0.5f );

		sender.Paused = true;
		sim.RunSeconds( 25 );
		sender.Paused = false;
		sim.RunSeconds( 0.5f );
		Assert.IsTrue( sender.ToHost.HasPendingSends );

		sim.RunSeconds( 20 );
		Assert.IsTrue( IsOn( sim, sender ) );
		CollectionAssert.AreEqual( Enumerable.Range( 0, 14 ).ToArray(), Received( other ) );
	}

	/// <summary>
	/// Movement keeps using up what room there is, and a big message needs nearly all of it.
	/// </summary>
	[TestMethod]
	public void MovementDoesNotKeepABigMessageWaiting()
	{
		var (size, rate) = (Connection.RelayMessageKiB, Connection.RelayDataKiB);
		try
		{
			(Connection.RelayMessageKiB, Connection.RelayDataKiB) = (64, 13);

			using var sim = new NetSimulation();
			var owner = sim.Join();
			var other = sim.Join();
			RpcProbe.Calls.Clear();

			var moving = sim.As( owner, () => Enumerable.Range( 0, 100 ).Select( _ =>
			{
				var go = new GameObject( true, "moving" );
				go.NetworkSpawn();
				return go;
			} ).ToArray() );

			for ( var frame = 0; frame < 1200; frame++ )
			{
				sim.As( owner, () =>
				{
					foreach ( var go in moving )
						go.WorldPosition = new Vector3( frame, MathF.Sin( frame * 0.1f ) * 500, 0 );

					if ( frame == 300 ) RpcProbe.Static( 1, Text( 1, 60 * 1024 ) );
				} );

				sim.Step();
			}

			CollectionAssert.AreEqual( new[] { 1 }, Received( other ) );
			Assert.IsTrue( IsOn( sim, owner ) );
		}
		finally
		{
			(Connection.RelayMessageKiB, Connection.RelayDataKiB) = (size, rate);
		}
	}

	/// <summary>
	/// Whoever takes over a session from an older version hosts players who don't know the limits.
	/// </summary>
	[TestMethod]
	public void OlderSessionHasNoLimits()
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		var other = sim.Join();
		foreach ( var peer in sim.Clients.Append( sim.Host ) ) SetProtocol( peer, 1134 );
		RpcProbe.Calls.Clear();

		sim.As( sender, () => { for ( var i = 0; i < 4; i++ ) RpcProbe.Static( i, Text( i, 5 * MB ) ); } );
		sim.RunSeconds( 2 );

		Assert.IsTrue( IsOn( sim, sender ) );
		CollectionAssert.AreEqual( Enumerable.Range( 0, 4 ).ToArray(), Received( other ) );
	}

	/// <summary>
	/// Only what's for other players waits, and what's reliable after it.
	/// </summary>
	[TestMethod]
	public void MovementReachesTheHostWhileOthersWait()
	{
		using var sim = new NetSimulation();
		var owner = sim.Join();
		sim.Join();

		var go = sim.As( owner, () =>
		{
			var moving = new GameObject( true, "moving" );
			moving.NetworkSpawn();
			return moving;
		} );
		sim.RunSeconds( 0.5f );

		sim.As( owner, () => { for ( var i = 0; i < 10; i++ ) RpcProbe.Static( i, Text( i, MB ) ); } );
		for ( var i = 1; i <= 60; i++ )
		{
			sim.As( owner, () => go.WorldPosition = new Vector3( i, 0, 0 ) );
			sim.Step();
		}

		sim.RunSeconds( 0.5f );
		Assert.IsTrue( owner.ToHost.HasPendingSends );
		Assert.AreEqual( 60, sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( go.Id ).WorldPosition.x ), 0.1f );
	}

	[TestMethod]
	public void ValuesTooBigForOneMessageGoInSeveral()
	{
		using var sim = new NetSimulation();
		var owner = sim.Join();
		var other = sim.Join();
		var id = Spawn( sim, owner );
		var (first, second) = (Text( 1, 5 * MB / 2 ), Text( 2, 5 * MB / 2 ));

		// More together than can go at once too, so one waits a moment
		sim.As( owner, () => { Value( owner, id ).First = first; Value( owner, id ).Second = second; } );
		sim.RunSeconds( 4 );

		Assert.IsTrue( IsOn( sim, owner ) );
		Assert.AreEqual( first, sim.As( other, () => Value( other, id ).First ) );
		Assert.AreEqual( second, sim.As( other, () => Value( other, id ).Second ) );
	}

	/// <summary>
	/// After a freeze the host has all that came during it at once, and nobody sent it any faster.
	/// </summary>
	[TestMethod]
	public void HostFreezeDisconnectsNobody()
	{
		var (size, rate) = (Connection.RelayMessageKiB, Connection.RelayDataKiB);
		try
		{
			(Connection.RelayMessageKiB, Connection.RelayDataKiB) = (16, 32);

			using var sim = new NetSimulation();
			using var workload = new Workload( sim, new WorkloadSettings { Props = 50 } );
			for ( var i = 0; i < 4; i++ ) workload.AddPlayer( sim.Join() );
			GameplayTests.RunGame( sim, workload, 1 );

			sim.ResetCounters();
			sim.Host.Paused = true;
			GameplayTests.RunGame( sim, workload, 40 );
			sim.Host.Paused = false;

			var relayed = sim.Clients.Min( x => x.Sent.ByType[InternalMessageType.Multicast].Uncompressed );
			Assert.IsTrue( relayed > 32 * 1024 * 5, $"Only {relayed / 1024} KB was waiting" );

			GameplayTests.RunGame( sim, workload, 1 );
			Assert.AreEqual( 4, sim.Host.System.Connections.Count() );
		}
		finally
		{
			(Connection.RelayMessageKiB, Connection.RelayDataKiB) = (size, rate);
		}
	}
}
