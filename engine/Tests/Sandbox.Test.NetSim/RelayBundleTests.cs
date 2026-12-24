using Sandbox.Network;

namespace NetSim;

public sealed class BundleProbe : Component
{
	public static readonly List<string> Calls = new();

	[Rpc.Broadcast( NetFlags.Unreliable )]
	public static void Unreliable( int x, string padding ) => Calls.Add( $"{SimPeer.Current}: {x} {padding?.Length ?? 0} from {Rpc.Caller?.Id}" );
}

/// <summary>
/// What peers behind the host send each other mostly can be lost and is tiny. The host passes it on many at a time.
/// </summary>
[TestClass]
public class RelayBundleTests
{
	[TestInitialize]
	public void Init()
	{
		ThreadSafe.MarkMainThread();
		BundleProbe.Calls.Clear();
	}

	static long Messages( SimPeer peer, InternalMessageType type ) => peer.Sent.ByType.TryGetValue( type, out var t ) ? t.Messages : 0;

	static void SetProtocol( SimPeer peer, int protocol ) =>
		typeof( NetworkSystem ).GetProperty( nameof( NetworkSystem.ServerProtocol ), global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.NonPublic ).SetValue( peer.System, protocol );

	static byte[] Cull( Guid objectId )
	{
		var bs = ByteStream.Create( 32 );
		bs.Write( InternalMessageType.SetCullState );
		bs.Write( objectId );
		bs.Write( true );
		var bytes = bs.ToArray();
		bs.Dispose();
		return bytes;
	}

	static void SendParts( Connection to, Guid id, byte[] message )
	{
		var bs = ByteStream.Create( 64 );
		bs.Write( InternalMessageType.MulticastParts );
		bs.Write( (byte)NetFlags.Unreliable );
		bs.Write( id );
		bs.WriteArray( message.AsSpan() );
		var encoded = Connection.EncodePacket( bs );
		bs.Dispose();
		to.Send( encoded, NetFlags.Unreliable );
		encoded.Release();
	}

	// Random, so it's no smaller compressed
	static string Text( int length )
	{
		var random = new Random( length );
		return string.Create( length, random, ( chars, r ) => { for ( var i = 0; i < chars.Length; i++ ) chars[i] = (char)('!' + r.Next( 90 )); } );
	}

	/// <summary>
	/// If we took over from a host on an older version, our peers can be on it too and don't know what a bundle is.
	/// </summary>
	[TestMethod]
	public void OnlyPeersThatKnowBundlesGetThem()
	{
		var together = HostMessages( 1135 );
		var oneAtATime = HostMessages( 1134 );

		Assert.IsTrue( together * 2 < oneAtATime, $"{together} messages from the host, {oneAtATime} one at a time" );
	}

	static long HostMessages( int protocol )
	{
		using var sim = new NetSimulation();
		using var workload = new Workload( sim, new WorkloadSettings { Props = 60 } );
		for ( var i = 0; i < 12; i++ ) workload.AddPlayer( sim.Join() );
		SetProtocol( sim.Host, protocol );

		GameplayTests.RunGame( sim, workload, 1 );
		sim.ResetCounters();
		GameplayTests.RunGame( sim, workload, 2 );

		var messages = sim.Host.Sent.Messages;
		Assert.AreEqual( protocol == 1135, Messages( sim.Host, InternalMessageType.MulticastParts ) > 0 );

		// No more than a packet each, or losing one of several would lose it all
		if ( protocol == 1135 )
		{
			foreach ( var peer in sim.Peers )
				Assert.IsTrue( peer.Sent.Largest[InternalMessageType.MulticastParts] <= SimLinkSettings.PacketBytes, $"{peer} sent {peer.Sent.Largest[InternalMessageType.MulticastParts]} bytes" );
		}

		var problems = GameplayTests.SettleAndCheck( sim, workload );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
		return messages;
	}

	/// <summary>
	/// Whoever joins a session that started on an older version keeps to it, the next host can be on it again.
	/// </summary>
	[TestMethod]
	public void JoinersKeepToWhatTheSessionStartedOn()
	{
		using var sim = new NetSimulation();
		SetProtocol( sim.Host, 1134 );
		var a = sim.Join();
		var b = sim.Join();

		Assert.AreEqual( 1134, a.System.ServerProtocol );

		sim.ResetCounters();
		sim.As( a, () => { for ( var i = 0; i < 5; i++ ) BundleProbe.Unreliable( i, "" ); } );
		sim.RunSeconds( 0.5f );

		Assert.AreEqual( 5, BundleProbe.Calls.Count( x => x.StartsWith( $"{b}: " ) ) );
		Assert.IsTrue( sim.Peers.All( x => Messages( x, InternalMessageType.MulticastParts ) == 0 ) );
	}

	/// <summary>
	/// Including one that's too big to go with others, which can't overtake those before it.
	/// </summary>
	[TestMethod]
	public void MessagesArriveInTheOrderTheyWereSent()
	{
		using var sim = new NetSimulation();
		var sender = sim.Join();
		var others = new[] { sim.Join(), sim.Join() };
		var sizes = new[] { 10, 300, 10, 700, 700, 10, 3000, 10, 1100, 10, 1000, 20 };

		sim.ResetCounters();
		sim.As( sender, () => { for ( var i = 0; i < sizes.Length; i++ ) BundleProbe.Unreliable( i, Text( sizes[i] ) ); } );
		sim.RunSeconds( 0.5f );

		foreach ( var other in others )
		{
			var expected = sizes.Select( ( size, i ) => $"{other}: {i} {size} from {sender.Local.Id}" ).ToArray();
			CollectionAssert.AreEqual( expected, BundleProbe.Calls.Where( x => x.StartsWith( $"{other}: " ) ).ToArray() );
		}

		Assert.IsTrue( Messages( sim.Host, InternalMessageType.MulticastParts ) > 0 );
		Assert.IsTrue( Messages( sim.Host, InternalMessageType.Multicast ) > 0 );
	}

	/// <summary>
	/// A bundle to one peer has messages from several, each handled as from whoever sent it.
	/// </summary>
	[TestMethod]
	public void MessagesFromSeveralPeersAreFromWhoSentThem()
	{
		using var sim = new NetSimulation();
		var target = sim.Join();
		var senders = new[] { sim.Join(), sim.Join(), sim.Join() };

		sim.ResetCounters();
		foreach ( var sender in senders ) sim.As( sender, () => BundleProbe.Unreliable( senders.IndexOf( sender ), "" ) );
		sim.RunSeconds( 0.5f );

		foreach ( var sender in senders )
			Assert.AreEqual( 1, BundleProbe.Calls.Count( x => x == $"{target}: {senders.IndexOf( sender )} 0 from {sender.Local.Id}" ) );
	}

	/// <summary>
	/// Only the host says who something is from.
	/// </summary>
	[TestMethod]
	public void ClientCannotSendAnotherABundleAsSomeoneElse()
	{
		using var sim = new NetSimulation( new NetSimSettings { Mesh = true } );
		var a = sim.Join();
		var b = sim.Join();
		var owner = sim.Join();

		var id = sim.As( owner, () =>
		{
			var go = new GameObject( true, "owned" );
			go.NetworkSpawn();
			return go.Id;
		} );
		sim.RunSeconds( 1 );

		bool Culled() => sim.As( b, () => Game.ActiveScene.Directory.FindByGuid( id ).IsNetworkCulled );

		sim.As( a, () => SendParts( Networking.System.FindConnection( b.Local.Id ), owner.Local.Id, Cull( id ) ) );
		sim.RunSeconds( 0.5f );
		Assert.IsFalse( Culled() );

		// The same from the host is
		sim.As( sim.Host, () => SendParts( Networking.System.FindConnection( b.Local.Id ), owner.Local.Id, Cull( id ) ) );
		sim.RunSeconds( 0.5f );
		Assert.IsTrue( Culled() );
	}

	/// <summary>
	/// To the host the id is who it's for, and it comes from whoever sent it.
	/// </summary>
	[TestMethod]
	public void HostPassesPartsOnAsTheirSender()
	{
		using var sim = new NetSimulation();
		var a = sim.Join();
		var b = sim.Join();
		var c = sim.Join();

		var id = sim.As( b, () =>
		{
			var go = new GameObject( true, "owned" );
			go.NetworkSpawn();
			return go.Id;
		} );
		sim.RunSeconds( 1 );

		bool Culled() => sim.As( c, () => Game.ActiveScene.Directory.FindByGuid( id ).IsNetworkCulled );

		sim.As( a, () => SendParts( a.ToHost, c.Local.Id, Cull( id ) ) );
		sim.RunSeconds( 0.5f );
		Assert.IsFalse( Culled() );

		sim.As( b, () => SendParts( b.ToHost, c.Local.Id, Cull( id ) ) );
		sim.RunSeconds( 0.5f );
		Assert.IsTrue( Culled() );
	}
}
