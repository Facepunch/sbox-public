using Sandbox.Diagnostics;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;
using System;
using System.Collections.Generic;

namespace NetworkTests;

#pragma warning disable CS8981

[TestClass]
public class TcpConnectionTest
{
	[TestInitialize]
	public void TestInitialize()
	{
		Logging.Enabled = true;
		Project.Clear();
		var dir = $"{Environment.CurrentDirectory}/.source2/test_download_cache/tcp";
		AssetDownloadCache.Initialize( dir );
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Project.Clear();
	}

	Sandbox.Network.StringTable InstallDataTables( NetworkSystem system )
	{
		Sandbox.Network.StringTable table = new( "Assembly", true );

		if ( system.IsHost )
		{
			table.Set( "TestAssembly", new byte[883712] );
			table.Set( "AnotherAssembly", new byte[345600] );
			table.Set( "MoreAssembly", new byte[376346] );
			table.Set( "WhatNotAnotherOne", new byte[153019] );
		}

		system.InstallTable( table );
		return table;
	}

	[TestMethod]
	[DoNotParallelize]
	public void Tcp_FakeLagReceivesOnTickThread()
	{
		using var listener = new System.Net.Sockets.TcpListener( System.Net.IPAddress.Loopback, 0 );
		listener.Start();
		using var peer = new System.Net.Sockets.TcpClient();
		peer.Connect( (System.Net.IPEndPoint)listener.LocalEndpoint );
		var channel = new TcpChannel( listener.AcceptTcpClient() );
		var previousFakeLag = Networking.FakeLag;
		var received = new System.Collections.Concurrent.ConcurrentQueue<(byte Value, int Thread)>();
		var tickThread = Environment.CurrentManagedThreadId;
		NetworkSystem.MessageHandler handler = msg => received.Enqueue( (msg.Data.Read<byte>(), Environment.CurrentManagedThreadId) );

		try
		{
			Networking.FakeLag = 100;
			channel.incoming.Writer.TryWrite( [Connection.FlagRaw, 1] );
			channel.InternalRecv( handler );
			Assert.IsTrue( received.IsEmpty );

			// Turning lag off must not let new packets overtake pending packets.
			Networking.FakeLag = 0;
			channel.incoming.Writer.TryWrite( [Connection.FlagRaw, 2] );
			channel.InternalRecv( handler );
			Assert.IsTrue( received.IsEmpty );

			System.Threading.Thread.Sleep( 300 );
			Assert.IsTrue( received.IsEmpty, "The fake-lag worker must not dispatch incoming messages" );

			channel.InternalRecv( handler );
			CollectionAssert.AreEqual( new[] { ((byte)1, tickThread), ((byte)2, tickThread) }, received.ToArray() );
		}
		finally
		{
			Networking.FakeLag = previousFakeLag;
			channel.Close( 0, "Test complete" );
		}
	}

	[TestMethod]
	[DoNotParallelize]
	[DataRow( 0 )]
	[DataRow( 100 )]
	public void Tcp_ReceiveStopsWhenCallbackCloses( int fakeLag )
	{
		using var listener = new System.Net.Sockets.TcpListener( System.Net.IPAddress.Loopback, 0 );
		listener.Start();
		using var peer = new System.Net.Sockets.TcpClient();
		peer.Connect( (System.Net.IPEndPoint)listener.LocalEndpoint );
		var channel = new TcpChannel( listener.AcceptTcpClient() );
		var previousFakeLag = Networking.FakeLag;
		var received = new List<byte>();
		var closed = false;
		NetworkSystem.MessageHandler handler = msg =>
		{
			received.Add( msg.Data.Read<byte>() );
			if ( !closed )
			{
				channel.Close( 0, "Closed by callback" );
				closed = true;
			}
		};

		try
		{
			Networking.FakeLag = fakeLag;
			channel.incoming.Writer.TryWrite( [Connection.FlagRaw, 1] );
			channel.incoming.Writer.TryWrite( [Connection.FlagRaw, 2] );
			channel.InternalRecv( handler );
			if ( fakeLag > 0 )
			{
				Assert.AreEqual( 0, received.Count );
				System.Threading.Thread.Sleep( 300 );
				channel.InternalRecv( handler );
			}

			CollectionAssert.AreEqual( new byte[] { 1 }, received.ToArray() );
			channel.incoming.Writer.TryWrite( [Connection.FlagRaw, 3] );
			channel.InternalRecv( handler );
			CollectionAssert.AreEqual( new byte[] { 1 }, received.ToArray(), "Closed channels must not resume receiving" );
		}
		finally
		{
			Networking.FakeLag = previousFakeLag;
			if ( !closed ) channel.Close( 0, "Test complete" );
		}
	}

	[TestMethod]
	[DoNotParallelize]
	public async Task Tcp_ServerClient()
	{
		// Only this test needs a library, so the others don't pay for building one
		var tl = new TypeLibrary();
		tl.AddAssembly( typeof( Bootstrap ).Assembly, false );
		tl.AddAssembly( GetType().Assembly, true );

		// A port the system has free: the game's own (Networking.LocalPort, 55333) can be held by a game or another test run
		int port;
		using ( var probe = new System.Net.Sockets.TcpListener( System.Net.IPAddress.Loopback, 0 ) )
		{
			probe.Start();
			port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
			probe.Stop();
		}

		var server = new NetworkSystem( "server", tl );
		var client = new NetworkSystem( "client", tl );
		Connection serverLocal = new LocalConnection( Guid.NewGuid() );
		Connection clientLocal = new LocalConnection( Guid.NewGuid() );
		var previousTitle = LoadingScreen.Title;
		var previousVisible = LoadingScreen.IsVisible;

		// Both endpoints share a process, but each handshake belongs to its own active session.
		static void RunAs( NetworkSystem system, ref Connection local, Action action )
		{
			var previousSystem = Networking.System;
			var previousLocal = Connection.Local;
			try
			{
				Networking.System = system;
				Connection.Local = local;
				action();
			}
			finally
			{
				// ServerInfo replaces the client's local connection with the assigned identity.
				local = Connection.Local;
				Connection.Local = previousLocal;
				Networking.System = previousSystem;
			}
		}

		var clientState = Connection.ChannelState.Unconnected;
		var clientLocalState = Connection.ChannelState.Unconnected;
		void TickPeers()
		{
			RunAs( server, ref serverLocal, server.Tick );
			RunAs( client, ref clientLocal, () =>
			{
				client.Tick();
				// State resolves connection info through the active session too.
				clientState = client.Connection.State;
				clientLocalState = Connection.Local.State;
			} );
		}

		try
		{
			RunAs( server, ref serverLocal, server.InitializeHost );
			RunAs( server, ref serverLocal, () => server.AddSocket( new TcpSocket( "127.0.0.1", port ) ) );
			var serverTable = InstallDataTables( server );

			Assert.AreEqual( 4, serverTable.Entries.Count );

			RunAs( client, ref clientLocal, () => client.Connect( new TcpChannel( "127.0.0.1", port ) ) );
			var clientTable = InstallDataTables( client );
			Assert.AreEqual( 0, clientTable.Entries.Count );

			Assert.IsTrue( client.IsClient );

			for ( int i = 0; i < 500; i++ )
			{
				TickPeers();
				await Task.Delay( 20 );

				if ( clientLocalState == Connection.ChannelState.Connected )
				{
					Console.WriteLine( "Client fully connected.." );
					break;
				}

				// As far as this harness gets: the tables arrived and the client handled the host's
				// Welcome (the last handshake message it can act on without a game instance)
				if ( clientState != Connection.ChannelState.Unconnected
					&& clientTable.Entries.Count == serverTable.Entries.Count
					&& clientLocalState >= Connection.ChannelState.Welcome )
				{
					Console.WriteLine( "Client handshake parked.." );
					break;
				}
			}

			// Full Connected needs a game instance to load the network tables and snapshot.
			// This harness stops after Welcome. Remember the state so the idle phase can detect a drop.
			Assert.AreNotEqual( Connection.ChannelState.Unconnected, clientState, "Client handshake never progressed" );
			Assert.IsTrue( clientLocalState >= Connection.ChannelState.Welcome, "Client handshake did not reach Welcome" );
			var stateAfterHandshake = clientState;

			Assert.AreEqual( 4, clientTable.Entries.Count );

			// Stay connected for a second while both sides keep ticking. Heartbeats themselves are
			// sent from Networking.PreFrameTick, not NetworkSystem.Tick, so this only catches a drop.
			for ( int i = 0; i < 50; i++ )
			{
				TickPeers();
				await Task.Delay( 20 );
			}

			// A dropped connection during the idle window should fail the test
			Assert.AreEqual( stateAfterHandshake, clientState, "Client connection state changed while idling on heartbeats" );
		}
		finally
		{
			try
			{
				RunAs( client, ref clientLocal, client.Disconnect );
			}
			finally
			{
				try
				{
					RunAs( server, ref serverLocal, server.Disconnect );
				}
				finally
				{
					LoadingScreen.Title = previousTitle;
					LoadingScreen.IsVisible = previousVisible;
				}
			}
		}
	}

	/// <summary>
	/// The other end closing the socket is a player leaving: the channel closes without logging an exception (a dedicated
	/// server logged an EndOfStreamException warning with a stack trace for every player who left).
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void Tcp_PeerClosingIsNotAWarning()
	{
		using var listener = new System.Net.Sockets.TcpListener( System.Net.IPAddress.Loopback, 0 );
		listener.Start();
		var peer = new System.Net.Sockets.TcpClient();
		peer.Connect( (System.Net.IPEndPoint)listener.LocalEndpoint );
		var channel = new TcpChannel( listener.AcceptTcpClient() );

		var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
		void OnEmitted( LogEvent e ) { if ( e.Message.Contains( "TcpChannel" ) ) warnings.Enqueue( e.Message ); }
		Logging.OnEmitted += OnEmitted;

		try
		{
			var connected = System.Diagnostics.Stopwatch.StartNew();
			while ( !channel.IsConnected && connected.Elapsed.TotalSeconds < 5 ) System.Threading.Thread.Sleep( 10 );
			Assert.IsTrue( channel.IsConnected, "The channel never saw its socket connected" );

			peer.Close();

			var closed = System.Diagnostics.Stopwatch.StartNew();
			while ( !channel.IsConnectionLost && closed.Elapsed.TotalSeconds < 5 ) System.Threading.Thread.Sleep( 10 );
			Assert.IsTrue( channel.IsConnectionLost, "The channel didn't notice the peer closing" );
			Assert.IsTrue( warnings.IsEmpty, string.Join( "\n", warnings ) );
		}
		finally
		{
			Logging.OnEmitted -= OnEmitted;
			channel.InternalClose( 0, "test" );
		}
	}
}
