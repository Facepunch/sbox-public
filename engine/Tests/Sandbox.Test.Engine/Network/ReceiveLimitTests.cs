using Sandbox.Compression;
using Sandbox.Internal;
using Sandbox.Network;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace NetworkTests;

/// <summary>
/// What one client sends can't run the host out of memory, or keep it too busy for everyone else.
/// </summary>
[TestClass, DoNotParallelize]
public class ReceiveLimitTests
{
	const int MB = 1024 * 1024;

	int _delivered;
	int _lastLength;

	[TestInitialize]
	public void StopTheClock() => RealTime.SimulatedNow = 1000;

	[TestCleanup]
	public void RestoreTheClock() => RealTime.SimulatedNow = null;

	[TestMethod]
	public void JoiningClientCanSendItsHandshake()
	{
		var client = Client( Connection.ChannelState.LoadingServerInformation );

		Send( client, new byte[2 * MB] );

		Assert.AreEqual( 1, _delivered );
		Assert.AreEqual( 2 * MB, _lastLength );
		Assert.IsNull( client.Closed );
	}

	[TestMethod]
	public void OversizedClaimIsRefusedBeforeAnythingIsAllocated()
	{
		var client = Client( Connection.ChannelState.LoadingServerInformation );
		var packet = Claim( 200 * MB );
		Send( Client( Connection.ChannelState.LoadingServerInformation ), packet.ToArray(), encoded: true );

		var before = GC.GetAllocatedBytesForCurrentThread();
		Send( client, packet, encoded: true );

		Assert.IsTrue( GC.GetAllocatedBytesForCurrentThread() - before < MB );
		Assert.AreEqual( 0, _delivered );
		StringAssert.Contains( client.Closed, "too big" );
	}

	[TestMethod]
	public void NothingIsTakenFromAClosedClient()
	{
		var client = Client( Connection.ChannelState.Connected );
		Send( client, Claim( 200 * MB ), encoded: true );
		Assert.IsNotNull( client.Closed );

		Send( client, [1, 2, 3] );

		Assert.AreEqual( 0, _delivered );
	}

	[TestMethod]
	public void ClientThatsInCanSendBigMessages()
	{
		var client = Client( Connection.ChannelState.Connected );

		Send( client, new byte[30 * MB] );
		Assert.AreEqual( 30 * MB, _lastLength );
		Assert.IsNull( client.Closed );

		Send( client, new byte[33 * MB] );
		Assert.AreEqual( 1, _delivered );
		StringAssert.Contains( client.Closed, "too big" );
	}

	[TestMethod]
	public void RestartedHandshakeKeepsTheLimitsOfAClientThatWasIn()
	{
		var client = Client( Connection.ChannelState.Connected );
		Send( client, [1] );
		client.State = Connection.ChannelState.LoadingServerInformation;

		Send( client, new byte[20 * MB] );

		Assert.AreEqual( 20 * MB, _lastLength );
		Assert.IsNull( client.Closed );
	}

	[TestMethod]
	public void ManyBigMessagesAtOnceAreTooMuch()
	{
		var client = Client( Connection.ChannelState.Connected );
		var message = Encode( new byte[16 * MB] );

		for ( var i = 0; i < 5; i++ ) Send( client, message, encoded: true );
		Assert.AreEqual( 5, _delivered );
		Assert.IsNull( client.Closed );

		// A second later there's room for another
		RealTime.SimulatedNow += 1;
		Send( client, message, encoded: true );
		Assert.AreEqual( 6, _delivered );

		Send( client, message, encoded: true );
		Assert.AreEqual( 6, _delivered );
		StringAssert.Contains( client.Closed, "Too much data" );
	}

	[TestMethod]
	[DataRow( Connection.ChannelState.LoadingServerInformation, 1000 )]
	[DataRow( Connection.ChannelState.Connected, 20000 )]
	public void MessageFloodIsCutOff( object state, int burst )
	{
		var client = Client( (Connection.ChannelState)state );

		for ( var i = 0; i < burst; i++ ) Send( client, [1] );
		Assert.AreEqual( burst, _delivered );
		Assert.IsNull( client.Closed );

		Send( client, [1] );
		Assert.AreEqual( burst, _delivered );
		StringAssert.Contains( client.Closed, "Too many messages" );
	}

	[TestMethod]
	public void SteadyTrafficIsNeverCutOff()
	{
		var client = Client( Connection.ChannelState.Connected );

		for ( var second = 0; second < 60; second++ )
		{
			for ( var i = 0; i < 2000; i++ ) Send( client, [1] );
			RealTime.SimulatedNow += 1;
		}

		Assert.AreEqual( 120000, _delivered );
		Assert.IsNull( client.Closed );
	}

	/// <summary>
	/// What waited while we were frozen is handled at once, but they didn't send it at once.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void BacklogCountsFromWhenItArrived( bool overAMinute )
	{
		var client = Client( Connection.ChannelState.Connected );

		for ( var i = 0; i < 60 * 1000; i++ )
			client.OnRawPacketReceived( [Connection.FlagRaw, 1], _ => _delivered++, overAMinute ? RealTime.NowDouble - 60 + i / 1000.0 : null );

		Assert.AreEqual( overAMinute ? 60000 : 20000, _delivered );
		Assert.AreEqual( overAMinute, client.Closed is null );
	}

	[TestMethod]
	[DataRow( Connection.ChannelState.Welcome, false, true )]
	[DataRow( Connection.ChannelState.Snapshot, false, true )]
	[DataRow( Connection.ChannelState.Snapshot, true, false )]
	[DataRow( Connection.ChannelState.LoadingServerInformation, false, false )]
	[DataRow( Connection.ChannelState.Connected, false, false )]
	public void OnlySilentJoinersLoseTheirPlace( object state, bool answers, bool dropped )
	{
		var client = Client( (Connection.ChannelState)state );
		var connections = (HashSet<Connection>)typeof( NetworkSystem ).GetField( "_connections", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic ).GetValue( client.System );
		connections.Add( client );

		for ( var second = 0; second < NetworkSystem.JoinTimeout; second++ )
		{
			Assert.IsNull( client.Closed );
			if ( answers ) Send( client, [1] );
			RealTime.SimulatedNow += 1;
			client.System.DropStalledJoins();
		}

		Assert.AreEqual( dropped, client.Closed is not null );
		Assert.AreEqual( dropped, connections.Count == 0 );
	}

	[TestMethod]
	public void OnlyRepeatedMalformedPacketsCloseTheConnection()
	{
		var client = Client( Connection.ChannelState.Connected );

		for ( var i = 0; i < 20; i++ ) Send( client, [0xff, 1], encoded: true );
		Assert.IsNull( client.Closed );

		Send( client, [0xff, 1], encoded: true );
		StringAssert.Contains( client.Closed, "malformed" );
	}

	[TestMethod]
	public void ChunksLeftFromAnEarlierConnectionAreIgnored()
	{
		var client = Client( Connection.ChannelState.LoadingServerInformation );
		var chunk = Connection.BuildChunkPacket( new byte[16], 1, 1000 );

		for ( var i = 1; i < 900; i++ ) Send( client, chunk, encoded: true );
		Send( client, [1] );

		Assert.AreEqual( 1, _delivered );
		Assert.IsNull( client.Closed );
	}

	[TestMethod]
	public void ChunkCountAloneAllocatesNothing()
	{
		var client = Client( Connection.ChannelState.Connected );
		var chunk = Connection.BuildChunkPacket( new byte[16], 0, 256 );
		Send( Client( Connection.ChannelState.Connected ), chunk, encoded: true );

		var before = GC.GetAllocatedBytesForCurrentThread();
		Send( client, chunk, encoded: true );

		Assert.IsTrue( GC.GetAllocatedBytesForCurrentThread() - before < 64 * 1024 );
		Assert.IsNull( client.Closed );
	}

	[TestMethod]
	public void TooManyChunksAreRefused()
	{
		var client = Client( Connection.ChannelState.LoadingServerInformation );

		Send( client, Connection.BuildChunkPacket( new byte[16], 0, 64 ), encoded: true );

		StringAssert.Contains( client.Closed, "too big" );
	}

	[TestMethod]
	public void ChunkTotalCantChangeOnTheWay()
	{
		var client = Client( Connection.ChannelState.Connected );

		// The second would be the last of the message it says it's in
		Send( client, Connection.BuildChunkPacket( [Connection.FlagRaw, 1], 0, 3 ), encoded: true );
		Send( client, Connection.BuildChunkPacket( [2], 1, 2 ), encoded: true );

		Assert.AreEqual( 0, _delivered );
	}

	[TestMethod]
	public void HostCanSendTheWholeGame()
	{
		var host = new Peer( isHost: true );

		Send( host, new byte[100 * MB] );
		for ( var i = 0; i < 30000; i++ ) Send( host, [1] );

		Assert.AreEqual( 30001, _delivered );
		Assert.IsNull( host.Closed );
	}

	[TestMethod]
	public void ClientOnlyDropsWhatAnotherClientSendsTooMuchOf()
	{
		var peer = new Peer { System = new NetworkSystem( "receive-limit-client", new TypeLibrary() ), State = Connection.ChannelState.Connected };

		Send( peer, Claim( 200 * MB ), encoded: true );
		Assert.AreEqual( 0, _delivered );
		Assert.IsNull( peer.Closed );

		Send( peer, [1] );
		Assert.AreEqual( 1, _delivered );
	}

	[TestMethod]
	public void LimitsCanBeTurnedOff()
	{
		var (size, data, rate) = (Connection.ClientMessageKiB, Connection.ClientDataKiB, Connection.ClientMessageRate);
		try
		{
			Connection.ClientMessageKiB = Connection.ClientDataKiB = Connection.ClientMessageRate = 0;
			var client = Client( Connection.ChannelState.Connected );

			Send( client, new byte[100 * MB] );
			for ( var i = 0; i < 30000; i++ ) Send( client, [1] );

			Assert.AreEqual( 30001, _delivered );
			Assert.IsNull( client.Closed );
		}
		finally
		{
			(Connection.ClientMessageKiB, Connection.ClientDataKiB, Connection.ClientMessageRate) = (size, data, rate);
		}
	}

	static Peer Client( Connection.ChannelState state )
	{
		var system = new NetworkSystem( "receive-limit-host", new TypeLibrary() );
		typeof( NetworkSystem ).GetProperty( nameof( NetworkSystem.IsHost ) ).SetValue( system, true );
		return new Peer { System = system, State = state };
	}

	static byte[] Encode( byte[] message )
	{
		var packet = Connection.EncodePacket( message, count: false );
		try { return packet.Span.ToArray(); }
		finally { packet.Release(); }
	}

	// A compressed message that only says how big it is
	static byte[] Claim( int bytes )
	{
		var packet = new byte[16];
		packet[0] = Connection.FlagCompressed;
		BinaryPrimitives.WriteInt32LittleEndian( packet.AsSpan( 1 ), bytes );
		return packet;
	}

	void Send( Peer from, byte[] message, bool encoded = false )
	{
		var bytes = encoded ? message : Encode( message );
		foreach ( var packet in Connection.CreatePackets( bytes, NetFlags.Reliable ) )
		{
			from.OnRawPacketReceived( packet, m =>
			{
				_delivered++;
				_lastLength = m.Data.Length;
			} );
		}
	}

	sealed class Peer( bool isHost = false ) : Connection
	{
		public string Closed;
		public override bool IsHost => isHost;
		internal override void InternalSend( NetPacket packet, NetFlags flags ) { }
		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) => Closed = closeReason;
	}
}
