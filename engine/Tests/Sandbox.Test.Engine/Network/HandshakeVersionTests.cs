using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace NetworkTests;

[TestClass, DoNotParallelize]
public class HandshakeVersionTests
{
	private sealed class RecordingConnection( bool isHost ) : EmptyConnection( Guid.NewGuid() )
	{
		internal readonly List<object> Sent = [];
		internal string ClosedReason { get; private set; }
		public override bool IsHost => isHost;

		internal override void InternalSend( NetPacket packet, NetFlags flags )
		{
			var reader = ByteStream.CreateReader( Decode( packet.Span ) );
			try
			{
				if ( reader.Read<InternalMessageType>() == InternalMessageType.Packed )
					Sent.Add( System.TypeLibrary.FromBytes<object>( ref reader ) );
			}
			finally
			{
				reader.Dispose();
			}
		}

		internal override void InternalClose( int closeCode, string closeReason ) => ClosedReason = closeReason;
	}

	static void Deliver<T>( NetworkSystem system, Connection source, T message ) =>
		DeliverPacked( system, source, system.TypeLibrary.ToBytes( message ) );

	static void DeliverPacked( NetworkSystem system, Connection source, byte[] payload )
	{
		var bs = ByteStream.Create( 256 );
		try
		{
			bs.Write( InternalMessageType.Packed );
			bs.Write( payload );
			var reader = ByteStream.CreateReader( bs.ToSpan() );
			try
			{
				system.HandleIncomingMessage( new NetworkSystem.NetworkMessage { Source = source, Data = reader } );
			}
			finally
			{
				reader.Dispose();
			}
		}
		finally
		{
			bs.Dispose();
		}
	}

	public class HandshakeDllProxy : DispatchProxy
	{
		public Action<string> OnDisconnect { get; set; }
		public TypeLibrary Library { get; set; }

		protected override object Invoke( MethodInfo method, object[] args )
		{
			if ( method.Name == nameof( IGameInstanceDll.Disconnect ) )
			{
				OnDisconnect?.Invoke( (string)args[0] );
				return null;
			}

			if ( method.Name == $"get_{nameof( IGameInstanceDll.TypeLibrary )}" )
				return Library;

			if ( method.Name == nameof( IGameInstanceDll.InstallNetworkTables ) )
				return null;

			throw new NotSupportedException( method.Name );
		}
	}

	[DataTestMethod]
	[DataRow( false, 1, 0, false )]
	[DataRow( false, -1, 0, false )]
	[DataRow( true, 1, 0, true )]
	[DataRow( true, -1, 0, true )]
	[DataRow( false, 0, 1, true )]
	[DataRow( false, 0, -1, true )]
	public void ClientHandshakeEnforcesProtocolAndDeveloperApi( bool developerHost, int apiOffset, int protocolOffset, bool shouldDisconnect ) =>
		CheckClientHandshake( developerHost, apiOffset, protocolOffset, shouldDisconnect );

	[TestMethod]
	public void UnreadableHostGreetingEndsJoinImmediately() =>
		CheckClientHandshake( false, 0, 0, true, legacyGreeting: true );

	static void CheckClientHandshake( bool developerHost, int apiOffset, int protocolOffset, bool shouldDisconnect, bool legacyGreeting = false )
	{
		var previousSystem = Networking.System;
		var previousLocal = Connection.Local;
		var previousDll = IGameInstanceDll.Current;
		var previousLoading = LoadingScreen.IsVisible;
		try
		{
			var system = new NetworkSystem( "version-client", SharedTypeLibrary.ScriptingWithSystem );
			var host = new RecordingConnection( isHost: true );
			Networking.System = system;
			system.Connect( host );

			var disconnects = new List<string>();
			var dll = DispatchProxy.Create<IGameInstanceDll, HandshakeDllProxy>();
			((HandshakeDllProxy)dll).OnDisconnect = disconnects.Add;
			((HandshakeDllProxy)dll).Library = SharedTypeLibrary.ScriptingWithSystem;
			IGameInstanceDll.Current = dll;

			if ( legacyGreeting )
			{
				// 1135 starts with ServerName. The new reader treats the string header as a two-byte body.
				var identity = system.TypeLibrary.GetType( typeof( ServerInfo ) ).Identity;
				DeliverPacked( system, host, [(byte)BytePack.Identifier.Runtime, .. BitConverter.GetBytes( identity ), .. system.TypeLibrary.ToBytes( "OldServer" )] );
				Assert.IsTrue( system.IsDisconnected );
				Assert.AreEqual( 1, disconnects.Count );
				StringAssert.Contains( disconnects[0], "incompatible version" );
				return;
			}

			var handshakeId = Guid.NewGuid();
			Deliver( system, host, new ServerInfo
			{
				ServerName = "test",
				ServerData = new(),
				Host = new ChannelInfo { Id = host.Id },
				Assigned = new ChannelInfo { Id = Guid.NewGuid() },
				EngineVersion = Protocol.Network + protocolOffset,
				ApiVersion = Protocol.Api + apiOffset,
				IsDeveloperHost = developerHost,
				HandshakeId = handshakeId
			} );

			if ( shouldDisconnect )
			{
				Assert.AreEqual( 1, disconnects.Count );
				Assert.IsTrue( system.IsDisconnected );
				var expectsNewer = protocolOffset != 0 ? protocolOffset > 0 : apiOffset > 0;
				StringAssert.Contains( disconnects[0], expectsNewer ? "newer version" : "older version" );
			}
			else
			{
				Assert.AreEqual( 0, disconnects.Count );
				Assert.IsFalse( system.IsDisconnected );
				Assert.IsTrue( host.Sent.Exists( m => m is UserInfo ) );
			}
		}
		finally
		{
			LoadingScreen.IsVisible = previousLoading;
			IGameInstanceDll.Current = previousDll;
			Connection.Local = previousLocal;
			Networking.System = previousSystem;
		}
	}

	[DataTestMethod]
	[DataRow( false, 1, 0, false )]
	[DataRow( false, -1, 0, false )]
	[DataRow( true, 1, 0, true )]
	[DataRow( true, -1, 0, true )]
	[DataRow( false, 0, 1, true )]
	[DataRow( false, 0, -1, true )]
	public void HostHandshakeEnforcesProtocolAndDeveloperApi( bool developerHost, int apiOffset, int protocolOffset, bool shouldKick )
	{
		var previousSystem = Networking.System;
		var previousLocal = Connection.Local;
		try
		{
			var system = new NetworkSystem( "version-host", SharedTypeLibrary.ScriptingWithSystem )
			{
				Config = new(),
				IsDeveloperHost = developerHost
			};
			Networking.System = system;
			Connection.Local = new LocalConnection( Guid.NewGuid() );
			system.InitializeHost();

			var client = new RecordingConnection( isHost: false );
			system.OnConnected( client );

			Deliver( system, client, new UserInfo
			{
				Name = "joiner",
				UserData = new(),
				EngineVersion = Protocol.Network + protocolOffset,
				ApiVersion = Protocol.Api + apiOffset,
				HandshakeId = client.HandshakeId
			} );

			if ( shouldKick )
			{
				var kick = client.Sent.Find( m => m is KickMsg );
				Assert.IsNotNull( kick );
				var reason = ((KickMsg)kick).Reason;
				var clientIsNewer = protocolOffset != 0 ? protocolOffset > 0 : apiOffset > 0;
				StringAssert.Contains( reason, clientIsNewer ? "older version" : "out of date" );
			}
			else
			{
				Assert.IsFalse( client.Sent.Exists( m => m is KickMsg ) );
				Assert.IsTrue( client.Sent.Exists( m => m is Welcome ) );
			}
		}
		finally
		{
			Connection.Local = previousLocal;
			Networking.System = previousSystem;
		}
	}
}
