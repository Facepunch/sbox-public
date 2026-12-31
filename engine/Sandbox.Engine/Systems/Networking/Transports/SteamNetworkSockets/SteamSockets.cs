using System.Collections.Concurrent;
using NativeEngine;
using System.Threading.Channels;

namespace Sandbox.Network;

internal static partial class SteamNetwork
{
	/// <summary>
	/// A socket that listens on a SteamId and virtual port.
	/// </summary>
	internal class IdListenSocket : Socket
	{
		readonly string address;
		public IdListenSocket( int virtualPort )
		{
			SteamNetwork.Initialize();

			InitHandle( SteamNative.NetworkingSockets.CreateListenSocketP2P( virtualPort ) );
			address = SteamNative.NetworkingSockets.GetIdentity();
		}

		public override string ToString() => $"SteamIdSocket - {address}";
	}

	/// <summary>
	/// A socket that listens on an IP address and port.
	/// </summary>
	internal class IpListenSocket : Socket
	{
		readonly string address;

		public IpListenSocket()
		{
			SteamNetwork.Initialize();

			InitHandle( Networking.HideAddress
				? SteamNative.NetworkingSockets.CreateListenSocketP2PFakeIP()
				: SteamNative.NetworkingSockets.CreateListenSocketIP( Networking.Port ) );
			address = SteamNative.NetworkingSockets.GetListenSocketAddress( handle );
		}

		public override string ToString() => $"SteamIpSocket - {address}";
	}

	/// <summary>
	/// A listen socket, one socket to many. We should really use this just for dedicated servers.
	/// </summary>
	internal abstract class Socket : NetworkSocket, IValid
	{
		protected HSteamListenSocket handle;
		protected HSteamNetPollGroup pollGroup;

		public bool IsValid => handle.Id != 0;

		public ConcurrentDictionary<uint, Connection> Connections { get; } = new();

		protected void InitHandle( HSteamListenSocket h )
		{
			handle = h;
			pollGroup = SteamNative.NetworkingSockets.CreatePollGroup();
			sockets[h] = this;
		}

		internal override void Dispose()
		{
			sockets.Remove( handle );
			OutgoingSteamMessage.Close( OutgoingMessages );
			IncomingSteamMessage.Close( IncomingMessages );

			SteamNative.NetworkingSockets.CloseListenSocket( handle );
			handle = default;

			SteamNative.NetworkingSockets.DestroyPollGroup( pollGroup );
			pollGroup = default;
		}

		readonly PendingConnections pending = new();

		/// <summary>
		/// We're about to accept this connection. It isn't anyone's until <see cref="OnConnected"/>.
		/// </summary>
		internal void OnConnecting( HSteamNetConnection connection, string address )
		{
			if ( pending.Add( connection, address ) is { } abandoned )
				SteamNative.NetworkingSockets.CloseConnection( abandoned, 0, "Replaced by a newer attempt" );
		}

		internal void OnConnected( HSteamNetConnection connection )
		{
			// It can finish connecting just as a newer attempt replaces it
			if ( !pending.Connected( connection ) )
			{
				SteamNative.NetworkingSockets.CloseConnection( connection, 0, "Replaced by a newer attempt" );
				return;
			}

			Assert.False( Connections.ContainsKey( connection.Id ) );

			var c = new SocketConnection( this, connection );
			Connections[connection.Id] = c;
			OnClientConnect?.Invoke( c );

			SteamNative.NetworkingSockets.SetConnectionPollGroup( connection, pollGroup );
		}

		internal void OnDisconnected( HSteamNetConnection connection, string why )
		{
			if ( !Connections.Remove( connection.Id, out var c ) )
			{
				pending.Failed( connection, why );
				SteamNative.NetworkingSockets.CloseConnection( connection, 0, "Disconnect" );
				return;
			}

			c.EndReason ??= why;

			OnClientDisconnect?.Invoke( c );
			c.Close( 0, "Disconnect" );
		}

		internal void OnConnectionClosed( HSteamNetConnection connection, SocketConnection c )
		{
			if ( !Connections.Remove( connection.Id, out _ ) )
				return;

			if ( !IsValid )
				return;

			OnClientDisconnect?.Invoke( c );
		}

		private Channel<OutgoingSteamMessage> OutgoingMessages { get; } = Channel.CreateUnbounded<OutgoingSteamMessage>();
		private Channel<IncomingSteamMessage> IncomingMessages { get; } = Channel.CreateUnbounded<IncomingSteamMessage>();

		internal void SendMessage( HSteamNetConnection connection, NetPacket packet, NetFlags flags )
		{
			OutgoingSteamMessage.Enqueue( OutgoingMessages.Writer, connection, packet, flags );
		}

		internal override void ProcessMessagesInThread()
		{
			if ( !SteamNative.NetworkingSockets.IsAvailable() )
				return;

			OutgoingSteamMessage.SendQueued( OutgoingMessages.Reader, refusedSends );
			IncomingSteamMessage.Receive( IncomingMessages.Writer, pollGroup, SteamNative.NetworkingSockets.ReceiveMessagesOnPollGroup );
		}

		readonly System.Collections.Concurrent.ConcurrentQueue<OutgoingSteamMessage.Refused> refusedSends = new();

		internal override void GetIncomingMessages( NetworkSystem.MessageHandler handler )
		{
			while ( refusedSends.TryDequeue( out var refused ) )
			{
				// Gone already, by this or by leaving
				if ( !Connections.TryGetValue( refused.Connection.Id, out var c ) )
					continue;

				// An unreliable message can be lost anyway
				if ( !refused.Reliable )
				{
					refused.Report( $"{c.Name} [{c.SteamId}]" );
					continue;
				}

				// They've missed a message they were owed, so nothing sent to them after it can be trusted
				refused.Report( $"{c.Name} [{c.SteamId}], closing their connection" );
				c.DropUnsent = true;
				c.Close( (int)SteamApi.NetConnectionEnd.App_Generic, refused.Result == SteamApi.Result.LimitExceeded
					? "Send buffer overflow"
					: $"Reliable send refused ({refused.Result})" );
			}

			while ( IncomingMessages.Reader.TryRead( out var msg ) )
			{
				Connections.TryGetValue( msg.Connection.Id, out var connection );
				msg.Dispatch( connection, handler );
			}
		}

		internal override void SetData( string key, string value )
		{
			DedicatedServer.SetData( key, value );
		}

		internal override void SetServerName( string name )
		{
			DedicatedServer.Name = name;
		}
	}
}
