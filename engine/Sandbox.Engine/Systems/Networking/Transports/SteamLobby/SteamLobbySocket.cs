using System.Collections.Concurrent;
using NativeEngine;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.SteamApi;
using System.Diagnostics;
using System.Threading.Channels;
using System.Threading;

namespace Sandbox.Network;

/// <summary>
/// Full mesh over a Steam lobby. The owner is only who a joiner handshakes with; afterwards it follows the host.
/// </summary>
internal class SteamLobbySocket : NetworkSocket, ILobby
{
	public ConcurrentDictionary<ulong, SteamLobbyConnection> Connections { get; } = new();

	internal int NetworkChannel => (int)(Id % int.MaxValue);

	/// <summary>
	/// The connection to the lobby owner. This is who we handshake with when joining.
	/// </summary>
	Connection ownerConnection;

	ulong Id => SteamLobby.Id;

	// Asks Steam, not Connections, which lags behind a member who has only just joined
	bool ILobby.AcceptsSessionFrom( ulong steamId ) => !_disposed && SteamLobby.GetMemberIds().Contains( steamId );

	IEnumerable<ulong> ILobby.GetSessionMembers() => _disposed ? [] : SteamLobby.GetMemberIds().Where( id => id != SteamClient.SteamId.ValueUnsigned );

	NetworkSystem System;
	volatile bool _disposed;

	/// <summary>
	/// The SteamId of the owner of this lobby.
	/// </summary>
	public ulong HostSteamId => Owner.Id;

	/// <summary>
	/// The SteamId of the host of this lobby.
	/// </summary>
	public ulong LobbySteamId => SteamLobby.Id;

	/// <summary>
	/// How many cunts are in this lobby.
	/// </summary>
	public int LobbyMemberCount => SteamLobby.MemberCount;

	/// <summary>
	/// Current owner of this lobby.
	/// </summary>
	internal Sandbox.Friend Owner;

	/// <summary>
	/// The underlying Steam lobby.
	/// </summary>
	internal Lobby SteamLobby;

	/// <summary>
	/// Current config of this lobby.
	/// </summary>
	LobbyConfig config;

	internal override bool SupportsHostMigration => true;

	/// <summary>
	/// Who the host lets in. Lobbies without it predate privacy being enforced, so assume the worst.
	/// </summary>
	internal LobbyPrivacy Privacy => Enum.TryParse<LobbyPrivacy>( SteamLobby.GetData( "access_level" ), out var privacy ) ? privacy : LobbyPrivacy.Private;

	/// <summary>
	/// Should we tell our Steam friends how to join? Anyone with the lobby id can, so only when the host would let them in.
	/// </summary>
	internal bool AdvertiseJoin => Privacy switch
	{
		LobbyPrivacy.Public => true,
		LobbyPrivacy.FriendsOnly => Owner.IsMe,
		_ => false
	};

	/// <summary>
	/// Groups everyone in this game together in the Steam friends list, without giving away the lobby id.
	/// </summary>
	internal string PresenceGroup => Privacy == LobbyPrivacy.Public ? $"{LobbySteamId}" : SteamLobby.GetData( "presence_group" );

	public SteamLobbySocket( Lobby lobby )
	{
		SteamLobby = lobby;

		UpdateConnections();

		LobbyManager.Register( this );
		((ILobby)this).OnLobbyUpdated();
	}

	private void LoadConfig( LobbyConfig config )
	{
		this.config = config;

		SteamLobby.SetData( "destroy_when_host_leaves", config.DestroyWhenHostLeaves.ToString() );

		if ( !string.IsNullOrEmpty( config.Name ) )
		{
			Networking.UpdateServerName( config.Name );
			SteamLobby.SetData( "name", config.Name );
		}
		else
		{
			Networking.UpdateServerName( $"{Utility.Steam.PersonaName}" );
			SteamLobby.SetData( "auto_name", "1" );
			SteamLobby.SetData( "name", $"{Utility.Steam.PersonaName}" );
		}

		SteamLobby.SetData( "hdn", config.Hidden ? "1" : "0" );
	}

	public static async Task<SteamLobbySocket> Create( LobbyConfig config )
	{
		var lobbyType = config.Privacy switch
		{
			LobbyPrivacy.Public => LobbyType.Public,
			LobbyPrivacy.FriendsOnly => LobbyType.FriendsOnly,
			_ => LobbyType.Private
		};

		var steamlobby = await SteamMatchmaking.CreateLobbyAsync( lobbyType, config.MaxPlayers );
		if ( !steamlobby.HasValue )
		{
			Log.Warning( "An error occured when creating the lobby!" );
			return null;
		}

		// Wait for the lobby to exist
		for ( int i = 0; i < 200; i++ )
		{
			if ( LobbyManager.ActiveLobbies.Contains( steamlobby.Value.Id ) )
				break;

			await Task.Delay( 10 );
		}

		if ( !LobbyManager.ActiveLobbies.Contains( steamlobby.Value.Id ) )
		{
			Log.Warning( "Didn't enter lobby in a reasonable time!" );
			steamlobby.Value.Leave();
			return null;
		}

		var lobby = new SteamLobbySocket( steamlobby.Value );
		lobby.LoadConfig( config );

		foreach ( var (k, v) in Networking.ServerData )
		{
			steamlobby.Value.SetData( k, v );
		}

		Networking.MaxPlayers = config.MaxPlayers;
		Networking.IsDedicatedServer = false;

		steamlobby.Value.SetData( "lobby_type", "scene" );
		steamlobby.Value.SetData( "dev", Application.IsEditor ? "1" : "0" );
		steamlobby.Value.SetData( "game", Application.GameIdent );
		steamlobby.Value.SetData( "revision", $"{Application.GamePackage?.Revision?.VersionId}" );
		steamlobby.Value.SetData( "api", Protocol.Api.ToString() );
		steamlobby.Value.SetData( "protocol", Protocol.Network.ToString() );
		steamlobby.Value.SetData( "buildid", $"{Application.Version}" );
		steamlobby.Value.SetData( "access_level", $"{config.Privacy}" );
		steamlobby.Value.SetData( "presence_group", $"{Guid.NewGuid():N}" );
		steamlobby.Value.SetData( "pw", Networking.System?.Access.HasPassword == true ? "1" : "0" );
		steamlobby.Value.SetData( "addons", WorkshopItems.Current?.AddonIds ?? "" );

		return lobby;
	}

	public static async Task<(RoomEnter Response, SteamLobbySocket Socket, string Error)> Join( ulong lobbyId, CancellationToken token = default )
	{
		var result = await SteamMatchmaking.JoinLobbyAsync( lobbyId );
		if ( result.Response != RoomEnter.Success || result.Lobby is not { } lobby )
		{
			return (result.Response, null, $"Steam could not join the lobby: {result.Response} ({(int)result.Response}).");
		}

		if ( token.IsCancellationRequested )
		{
			lobby.Leave();
			return default;
		}

		for ( int i = 0; i < 200; i++ )
		{
			if ( token.IsCancellationRequested ) break;
			if ( LobbyManager.ActiveLobbies.Contains( lobby.Id ) )
				break;

			await Task.Delay( 10 );
		}

		if ( token.IsCancellationRequested || !LobbyManager.ActiveLobbies.Contains( lobby.Id ) )
		{
			Log.Warning( "Didn't enter lobby in a reasonable time!" );
			lobby.Leave();
			return (default, null, "Steam accepted the lobby join, but lobby membership was not confirmed within 2 seconds.");
		}

		var socket = new SteamLobbySocket( lobby );
		var timeout = Stopwatch.StartNew();

		// Wait for the owner to show up or time out
		while ( timeout.Elapsed.TotalSeconds < 5f )
		{
			if ( token.IsCancellationRequested ) break;

			if ( socket.ownerConnection is not null )
				return (result.Response, socket, null);

			await Task.Delay( 100 );
		}

		Log.Warning( $"Timed out connecting to lobby." );
		socket.Dispose();
		return (default, null, "Joined the Steam lobby, but its owner was not available within 5 seconds.");
	}

	internal override void Initialize( NetworkSystem networkSystem )
	{
		System = networkSystem;
		RegisterForNetworkThread();

		foreach ( var c in Connections.Values )
		{
			OnClientConnect?.Invoke( c );
		}

		// Joining: the owner is who we handshake with
		if ( !networkSystem.IsHost && ownerConnection is not null )
		{
			networkSystem.SetHostConnection( ownerConnection );
		}
	}

	internal override void SetData( string key, string value )
	{
		SteamLobby.SetData( key, value );
	}

	internal override void SetAddons( string ids )
	{
		SteamLobby.SetData( "addons", ids );
	}

	internal override void SetServerName( string name )
	{
		SteamLobby.SetData( "auto_name", "0" );
		SteamLobby.SetData( "name", name );
	}

	internal override void OnHostChanged( Connection newHost )
	{
		if ( !Owner.IsMe )
			return;

		if ( newHost == Connection.Local )
		{
			var hostCount = (SteamLobby.GetData( "hostcount" )?.ToInt() ?? 0) + 1;
			SteamLobby.SetData( "hostcount", hostCount.ToString() );
			return;
		}

		if ( newHost is SteamLobbyConnection lobbyConnection )
		{
			SetOwner( lobbyConnection.Friend.Id );
		}
	}

	private void SetOwner( ulong steamId )
	{
		// The new host publishes its own location once it owns the lobby.
		SteamLobby.DeleteData( LobbyPing.MetadataKey );
		SteamLobby.SetData( "_ownerid", $"{steamId}" );
		SteamLobby.SetOwner( steamId );
		Owner = new( steamId );
	}

	internal override void Dispose()
	{
		if ( _disposed ) return;
		_disposed = true;
		LobbyManager.Unregister( this );
		foreach ( var connection in Connections.Values )
		{
			connection.ClosedWithLobby = true;
			connection.Dispose();
		}
		Connections.Clear();
		SteamLobby.Leave();
		OutgoingMessages.Writer.TryComplete();
		RegisterForNetworkThread();
		IncomingSteamMessage.Close( IncomingMessages );
	}

	private struct OutgoingMessage
	{
		public SteamLobbyConnection Target { get; set; }
		public NetPacket Packet { get; set; }
		/// <summary>
		/// Delivery options for this packet.
		/// </summary>
		public NetFlags Flags { get; set; }

		public bool IsClose => Packet is null;
	}

	private Channel<OutgoingMessage> OutgoingMessages { get; } = Channel.CreateUnbounded<OutgoingMessage>();
	private Channel<IncomingSteamMessage> IncomingMessages { get; } = Channel.CreateUnbounded<IncomingSteamMessage>();

	/// <summary>
	/// Enqueue a message to be sent on the networking thread.
	/// </summary>
	internal void SendMessage( SteamLobbyConnection target, NetPacket packet, NetFlags flags )
	{
		// Ours until the networking thread has handed it to Steam
		packet.AddReference();

		if ( !OutgoingMessages.Writer.TryWrite( new() { Target = target, Packet = packet, Flags = flags } ) )
			packet.Release();
	}

	internal void CloseChannel( SteamLobbyConnection target )
	{
		OutgoingMessages.Writer.TryWrite( new() { Target = target } );
	}

	/// <summary>
	/// Send any queued outgoing messages via Steam Networking API.
	/// </summary>
	private unsafe void ProcessOutgoingMessage( in OutgoingMessage msg )
	{
		// A queued packet belongs to this connection, even if the same Steam user rejoins.
		var target = msg.Target;

		if ( msg.IsClose )
		{
			SteamNative.NetworkingMessages.CloseChannelWithUser( target.Friend.Id, NetworkChannel );
			return;
		}

		// Steam copies it, so it's released whatever happens
		try
		{
			if ( !target.IsValid && !target.ClosedWithLobby ) return;

			fixed ( byte* d = msg.Packet.Buffer )
			{
				var result = SteamNative.NetworkingMessages.SendMessageToUser( target.Friend.Id, (IntPtr)d, msg.Packet.Length, msg.Flags, NetworkChannel );
				if ( result == Result.OK )
				{
					target.LastSendError = null;
					target.MessagesSent++;
					return;
				}

				if ( target.LastSendError != result )
					Log.Warning( $"Steam send to {target.Friend.Id} in lobby {Id} failed: {result} ({(int)result})." );
				target.LastSendError = result;
			}
		}
		finally
		{
			msg.Packet.Release();
		}
	}

	[SkipHotload] static readonly Lock networkSocketsLock = new();
	[SkipHotload] static volatile SteamLobbySocket[] networkSockets = [];

	bool registeredForNetworkThread;
	long lastNetworkUpdate;
	long nextNetworkError;
	long nextSessionPoll;
	readonly Lock _relayLock = new();
	(bool HasSnapshot, SteamNetworkingAvailability Status, string Detail) _relay;

	void RegisterForNetworkThread()
	{
		if ( registeredForNetworkThread ) return;
		registeredForNetworkThread = true;
		lastNetworkUpdate = Stopwatch.GetTimestamp();
		lock ( networkSocketsLock ) networkSockets = [.. networkSockets, this];
		Networking.WakeThread();
	}

	internal static bool HasNetworkThreadSockets => networkSockets.Length > 0;

	internal static void ProcessLobbyMessagesInThread()
	{
		foreach ( var socket in networkSockets )
		{
			try
			{
				socket.ProcessMessagesInThread();
			}
			catch ( Exception e )
			{
				var now = Stopwatch.GetTimestamp();
				if ( now < socket.nextNetworkError ) continue;
				socket.nextNetworkError = now + Stopwatch.Frequency;
				Log.Error( e, "Steam lobby networking error" );
			}
		}
	}

	internal override void ProcessMessagesInThread()
	{
		Volatile.Write( ref lastNetworkUpdate, Stopwatch.GetTimestamp() );

		if ( _disposed )
		{
			ProcessOutgoingMessages( 0 );
			if ( OutgoingMessages.Reader.Completion.IsCompleted )
			{
				lock ( networkSocketsLock ) networkSockets = [.. networkSockets.Where( socket => socket != this )];
			}
			return;
		}

		if ( SteamNative.NetworkingMessages.IsAvailable() )
		{
			ProcessOutgoingMessages( Networking.MaxOutgoingMessagesPerTick );
			IncomingSteamMessage.Receive( IncomingMessages.Writer, NetworkChannel, SteamNative.NetworkingMessages.ReceiveMessagesOnChannel );
		}

		PollSessions();
	}

	void ProcessOutgoingMessages( int maxOutgoing )
	{
		var outgoingCount = 0;
		while ( OutgoingMessages.Reader.TryRead( out var msg ) )
		{
			ProcessOutgoingMessage( msg );
			if ( maxOutgoing > 0 && ++outgoingCount >= maxOutgoing ) break;
		}
	}

	void PollSessions()
	{
		var now = Stopwatch.GetTimestamp();
		if ( now < Volatile.Read( ref nextSessionPoll ) ) return;
		Volatile.Write( ref nextSessionPoll, now + Stopwatch.Frequency );

		var isClient = System is not null && !System.IsHost;
		foreach ( var (_, connection) in Connections ) connection.PollSession( isClient );
		if ( !isClient ) return;

		var status = Networking.GetSteamRelayStatus( out var detail );
		lock ( _relayLock ) _relay = (true, status, detail);
	}

	internal override void GetIncomingMessages( NetworkSystem.MessageHandler handler )
	{
		while ( IncomingMessages.Reader.TryRead( out var msg ) )
		{
			Connections.TryGetValue( msg.SteamId, out var connection );
			msg.Dispatch( connection, handler );
		}
	}

	void UpdateConnections()
	{
		if ( _disposed || Id == 0 || !LobbyManager.ActiveLobbies.Contains( Id ) )
			return;

		UpdateOwnerFromLobby();

		var members = SteamLobby.GetMemberIds();
		foreach ( var member in members )
		{
			if ( member != 0 )
				AddConnection( member );
		}

		var toRemove = Connections.Values.Where( x => !members.Contains( x.Friend.Id ) ).ToArray();

		foreach ( var c in toRemove )
		{
			OnClientDisconnect?.Invoke( c );
			Connections.Remove( c.Friend.Id, out _ );
			c.Dispose();
		}
	}

	private void AddConnection( ulong v )
	{
		if ( Connections.ContainsKey( v ) )
			return;

		var friend = new Friend( (long)v );
		if ( friend.IsMe )
			return;

		Log.Trace( $"Lobby connection from {friend.Name} / {friend.Id}!" );

		var c = new SteamLobbyConnection( this, friend );
		Connections.TryAdd( v, c );

		OnClientConnect?.Invoke( c );
		Volatile.Write( ref nextSessionPoll, 0 );
	}

	RealTimeUntil timeUntilPingLocationUpdate;
	ulong pingLocationOwner;

	/// <summary>
	/// Refreshes the host's relay marker periodically, retrying sooner while Steam is still measuring.
	/// </summary>
	void UpdatePingLocation()
	{
		if ( pingLocationOwner == Owner.Id && timeUntilPingLocationUpdate > 0 )
			return;

		pingLocationOwner = Owner.Id;

		var location = SteamNative.NetworkingUtils.GetLocalPingLocationString();
		var metadata = LobbyPing.CreateMetadata( Owner.Id, location );

		if ( metadata is null )
		{
			SteamLobby.DeleteData( LobbyPing.MetadataKey );
			timeUntilPingLocationUpdate = 5;
		}
		else
		{
			SteamLobby.SetData( LobbyPing.MetadataKey, metadata );
			timeUntilPingLocationUpdate = 60;
		}
	}

	internal override void Tick( NetworkSystem networkSystem )
	{
		if ( _disposed ) return;
		FollowHost();

		if ( !Owner.IsMe )
		{
			pingLocationOwner = 0;
			return;
		}

		// Should we automatically update the name of this lobby? Should be the case
		// if a lobby name was not provided during creation.
		if ( SteamLobby.GetData( "auto_name" ) == "1" )
		{
			Networking.UpdateServerName( $"{Utility.Steam.PersonaName}" );
			SteamLobby.SetData( "name", $"{Utility.Steam.PersonaName}" );
		}

		SteamLobby.SetData( "_ownerid", $"{Utility.Steam.SteamId}" );
		SteamLobby.SetData( "map", Application.Map?.Text ?? string.Empty );

		// Follows sv_password, and the password a new host took over
		if ( networkSystem.IsHost )
		{
			SteamLobby.SetData( "pw", networkSystem.Access.HasPassword ? "1" : "0" );
		}

		UpdatePingLocation();
	}

	/// <summary>
	/// Steam made us owner but we're not the host: pass ownership to the host.
	/// </summary>
	private void FollowHost()
	{
		if ( System is null || !Owner.IsMe || System.IsHost )
			return;

		if ( System.HostConnection is SteamLobbyConnection host )
		{
			SetOwner( host.Friend.Id );
		}
	}

	internal void OnSessionFailed( SteamId steamId, SteamSessionStatus failure )
	{
		if ( !Connections.TryGetValue( steamId, out var connection ) )
			return;

		connection.OnSessionFailed( failure );
		var message = $"Steam session failed in lobby {Id}, peer {steamId}: {failure}";
		if ( connection.HasHostFallback )
			Log.Trace( message );
		else
			Log.Warning( message );

		// Steam starts a new session on the next send, without what the old one had in flight.
		// A join waits on the snapshot that was in it, so it would never finish: fail it instead.
		if ( System is null )
			return;

		if ( System.IsHost && connection.State < Connection.ChannelState.Connected )
		{
			connection.Kick( "The connection dropped while joining. Try joining again." );
		}
		else if ( !System.IsHost && System.HostConnection == connection && Connection.Local.State < Connection.ChannelState.Connected )
		{
			System.OnServerDisconnection( (int)NetConnectionEnd.Misc_Timeout, "The connection to the host dropped while joining. Try joining again." );
		}
	}

	internal string DescribeConnectionFailure( double elapsed )
	{
		var peer = System?.HostConnection as SteamLobbyConnection ?? ownerConnection as SteamLobbyConnection;
		var steamId = peer?.Friend.Id ?? HostSteamId;
		var status = peer?.SessionStatus ?? default;
		// Steam may already have discarded a failed session; retain the callback's reason.
		if ( status.State == ConnectionState.None && peer?.SessionFailure is { } failure ) status = failure;
		var sendError = peer?.LastSendError is { } lastError
			? $"Last failed Steam send: {lastError} ({(int)lastError})." : null;
		var message = status.DescribeTimeout( elapsed, sendError );
		if ( status.Reason == 0 && peer?.SessionFailure is { Reason: not 0 } previousFailure )
			message += $"\nLast Steam session failure ({previousFailure.Reason}): {previousFailure.Detail}";
		var stalled = Stopwatch.GetElapsedTime( Volatile.Read( ref lastNetworkUpdate ) ).TotalSeconds;
		if ( stalled >= 1 ) message += $"\nSteam networking has not answered for {stalled:0} seconds.";
		bool hasRelaySnapshot;
		SteamNetworkingAvailability relay;
		string relayDetail;
		lock ( _relayLock ) (hasRelaySnapshot, relay, relayDetail) = _relay;
		var relayDiagnosis = hasRelaySnapshot ? $", relay {relay} ({relayDetail})" : "";
		Log.Warning( $"Join failed: lobby {Id}, host {steamId}{relayDiagnosis}. {message}" );
		if ( hasRelaySnapshot && relay != SteamNetworkingAvailability.Current ) message += $"\nSteam relay: {relay}. {relayDetail}";
		return message;
	}

	internal override void OnConnectionInfoUpdated( NetworkSystem networkSystem )
	{
		foreach ( var info in networkSystem.ConnectionInfo.All )
		{
			SetConnectionId( info.Value.SteamId, info.Value );
		}
	}

	/// <summary>
	/// Make sure this steamid has this connection id
	/// </summary>
	private void SetConnectionId( ulong steamId, ConnectionInfo info )
	{
		if ( Connections.TryGetValue( steamId, out var connection ) )
		{
			connection.UpdateFromInfo( info );
		}
	}

	void UpdateOwnerFromLobby()
	{
		Owner = SteamLobby.Owner;
		ownerConnection = Owner.IsMe ? Connection.Local : Connections.GetValueOrDefault( Owner.Id );
	}

	ulong ILobby.Id => SteamLobby.Id;

	void ILobby.OnMemberEnter( Friend friend )
	{
		Log.Trace( $"OnLobbyMemberEnter {friend}!" );
		UpdateConnections();
	}

	void ILobby.OnMemberLeave( Friend friend )
	{
		Log.Trace( $"OnLobbyMemberLeave {friend}!" );
		UpdateConnections();
	}

	void ILobby.OnMemberUpdated( Friend friend )
	{
		// nothing to do
	}

	void ILobby.OnLobbyUpdated()
	{
		UpdateOwnerFromLobby();

		if ( System is null )
			return;

		FollowHost();

		if ( System.IsHost )
			return;

		// Until we're in the game the owner is the host; if they change mid-connect we start over
		if ( Connection.Local.State == Connection.ChannelState.Connected )
			return;

		if ( ownerConnection is null || ownerConnection == Connection.Local )
			return;

		if ( System.HostConnection == ownerConnection )
			return;

		var hadHost = System.HostConnection is not null;
		System.SetHostConnection( ownerConnection );

		if ( !hadHost )
			return;

		Log.Info( "Lobby owner changed while connecting - restarting handshake" );
		System.RestartHandshake();
	}
}
