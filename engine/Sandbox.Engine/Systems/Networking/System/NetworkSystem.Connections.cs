using Sandbox.Engine;
using Sandbox.Internal;

namespace Sandbox.Network;

internal partial class NetworkSystem
{
	[SkipHotload]
	private readonly HashSet<Connection> _connections = [];

	[SkipHotload]
	private readonly Dictionary<Guid, Connection> _connectionLookup = new();

	public IEnumerable<Connection> Connections => _connections;

	/// <summary>
	/// Stand-ins for peers we have no direct connection to, see <see cref="Connection.Find"/>.
	/// </summary>
	[SkipHotload]
	internal readonly Dictionary<Guid, Connection> MockConnections = new();

	/// <summary>
	/// If true then this host is sending assemblies and other files via network tables
	/// and as such, does not need to load assemblies from the package (if it even exists).
	/// </summary>
	public bool IsDeveloperHost { get; set; }

	/// <summary>
	/// Get whether there are any connections still doing the handshake process.
	/// </summary>
	/// <returns></returns>
	internal bool IsHandshaking()
	{
		return _connections.Count != 0 && _connections.Any( c => c.State != Connection.ChannelState.Connected );
	}

	/// <summary>
	/// Find a connection by its unique id.
	/// </summary>
	/// <param name="id"></param>
	/// <returns></returns>
	internal Connection FindConnection( Guid id )
	{
		if ( Connection is not null && Connection.Id == id )
			return Connection;

		if ( _connectionLookup.TryGetValue( id, out var cached ) )
			return cached;

		foreach ( var c in _connections )
		{
			if ( c.Id == id )
			{
				_connectionLookup[id] = c;
				return c;
			}
		}

		return null;
	}

	internal void OnConnected( Connection channel )
	{
		Log.Trace( $"{this}: On Connected {channel}" );

		_connections.Add( channel );

		channel.InitializeSystem( this );

		if ( IsHost )
		{
			// If we're the host and have a new connection then start handshaking
			channel.GenerateConnectionId();
			StartHandshake( channel );
		}

		if ( channel.Id != Guid.Empty )
		{
			_connectionLookup[channel.Id] = channel;
		}
	}

	/// <summary>
	/// Start the handshaking process with the specified client <see cref="Connection"/>.
	/// </summary>
	/// <param name="channel"></param>
	internal void StartHandshake( Connection channel )
	{
		RemoveFromJoinBarriers( channel );
		_pendingResyncs.Remove( channel.Id );
		_deferredResyncs.Remove( channel.Id );
		_joinResyncs.Remove( channel.Id );
		_activateAfterLoad.Remove( channel.Id );
		(GameSystem as SceneNetworkSystem)?.PendingSceneLoads.Remove( channel.Id );
		channel.HandshakeId = Guid.NewGuid();
		channel.JoinStarted = System.Diagnostics.Stopwatch.GetTimestamp();
		var gameWorkshopId = Application.GamePackage is { InstallsFromWorkshop: true } game ? game.WorkshopId : 0;

		var hello = new ServerInfo
		{
			ServerName = Networking.ServerName,
			ServerData = Networking.ServerData,
			MaxPlayers = Networking.MaxPlayers,
			MapName = Networking.MapName,
			EngineVersion = Protocol.Network,
			ApiVersion = Protocol.Api,
			GamePackage = Application.GamePackage?.GetVersionedIdent() ?? Application.GameIdent ?? "",
			GameWorkshopId = gameWorkshopId,
			GameWorkshopVersion = PackageManager.GameAssets?.Version ?? 0,
			Map = Application.Map?.Text,
			Host = new ChannelInfo { Id = Connection.Local.Id },
			HostSteamId = Connection.Local.SteamId,
			Assigned = new ChannelInfo { Id = channel.Id },
			IsDeveloperHost = IsDeveloperHost || IsLocalProject( Application.GamePackage ),
			HostMigration = IsHostMigrationEnabled,
			IsDedicatedServer = Application.IsDedicatedServer,
			PasswordRequired = NeedsPassword( channel ),
			HandshakeId = channel.HandshakeId
		};

		channel.SendMessage( hello );
		channel.State = Connection.ChannelState.LoadingServerInformation;
	}

	/// <summary>
	/// A game that runs from a project on our disk, like a dedicated server's <c>+game my.sbproj</c>. It might not be published,
	/// or not with what's in it now, and joining clients get its code and files from us.
	/// </summary>
	internal static bool IsLocalProject( Package game ) => game is LocalPackage { IsBuiltIn: false };

	/// <summary>
	/// Restart the handshaking process. This could be used if the host changed
	/// while we're connecting.
	/// </summary>
	internal void RestartHandshake()
	{
		var host = HostConnection;
		if ( host is null )
			return;

		// Invalidate outstanding work immediately. The next ServerInfo supplies a new ID.
		ClearEarlyMessages();
		_joinStage = JoinStage.AwaitingSnapshot;
		var local = Connection.Local;
		local.HandshakeId = Guid.Empty;
		ClientHandshakeEnded?.Invoke();
		local.State = Connection.ChannelState.Unconnected;
		_activated = false;
		host.SendMessage( new RestartHandshakeMsg() );
	}

	/// <summary>
	/// Called from the host to add a connection to the ConnectionInfo table
	/// </summary>
	internal void AddConnection( Connection source, UserInfo data )
	{
		var info = ConnectionInfo.Add( source );
		info.Update( data );
		OnConnectionInfoUpdated();
	}

	internal void OnDisconnected( Connection source )
	{
		if ( !_connections.Contains( source ) )
			return;

		// The leaving host is removed once we've loaded their snapshot
		if ( _isBecomingHost && source == _leavingHost )
			return;

		if ( !IsHost && source == HostConnection )
		{
			OnHostLost( source );
		}

		RemovePeer( source );
	}

	/// <summary>
	/// Forget a peer; tell the game if it had been told they joined.
	/// </summary>
	void RemovePeer( Connection source )
	{
		var known = _connections.Remove( source );
		_pendingLeaveAcks.Remove( source.Id );
		_pendingResyncs.Remove( source.Id );
		_joinResyncs.Remove( source.Id );
		_activateAfterLoad.Remove( source.Id );

		// The server channel of a star topology client
		if ( Connection == source )
		{
			Connection.Close( 0, "Host changed" );
			Connection = null;
			known = true;
		}

		if ( !known )
			return;

		Sandbox.Diagnostics.DevTools.NetworkLog.Session( "Peer left", source );

		if ( source.State >= Connection.ChannelState.Welcome )
		{
			// We only need to call this if we called OnConnected, which would only
			// be the case if they got to at least the Welcome state during the handshake.
			GameSystem?.OnLeave( source );
		}

		_connectionLookup.Remove( source.Id );

		// What a join that never finished had got to, for the log below
		var joining = IsHost && source.JoinStarted != 0 && source.State != Connection.ChannelState.Connected ? $"{source.State} in {DescribeJoin( source )}" : null;

		source.State = Connection.ChannelState.Unconnected;

		if ( !IsHost )
			return;

		var why = source.EndReason is null ? "" : $": {source.EndReason}";
		if ( joining is null ) Log.Info( $"{source.Name} [{source.SteamId}] disconnected{why}" );
		else Log.Warning( $"{source.Name} [{source.SteamId}] disconnected while joining{why}. They got to {joining}" );

		ConnectionInfo.Remove( source.Id );
		OnConnectionInfoUpdated();

		// After the game has handled them leaving, so a snapshot this lets go has that in it
		RemoveFromJoinBarriers( source );
	}

	/// <summary>
	/// How a join has gone so far, for the host's log: how long, and how much of what it was sent is still on its way.
	/// </summary>
	static string DescribeJoin( Connection joiner )
	{
		var stats = joiner.Stats;
		var snapshot = joiner.SnapshotBytes > 0 ? $"snapshot {joiner.SnapshotBytes.FormatBytes()} ({joiner.SnapshotDecodedBytes.FormatBytes()} before compression)" : "no snapshot sent";
		// Steam gives no quality until it has measured some
		var quality = stats.RemoteConnectionQuality < 0 ? "unknown" : $"{stats.RemoteConnectionQuality:0.00}";
		return $"{System.Diagnostics.Stopwatch.GetElapsedTime( joiner.JoinStarted ).TotalSeconds:0.0}s, {snapshot}, {stats.PendingReliableBytes.FormatBytes()} unsent, {stats.UnackedReliableBytes.FormatBytes()} unacknowledged, quality out {quality}, ping {stats.Ping}";
	}

	/// <summary>
	/// We were disconnected from the server. This will almost always be when we're on a dedicated server
	/// and it has closed down.
	/// </summary>
	internal void OnServerDisconnection( int reasonCode, string reasonString )
	{
		var message = IsBadPassword( reasonString ) ? "Wrong password." : $"The server connection closed.\nReason: {reasonString} (code {reasonCode}).";
		if ( Connection.Local.State == Connection.ChannelState.Unconnected )
		{
			// Keep diagnostics for a failed join without showing another dialog after teardown.
			FailureReason ??= message;
			return;
		}

		FailureReason = message;
		Sandbox.Diagnostics.DevTools.NetworkLog.Session( $"Ended: {reasonString}", HostConnection, ends: true );
		IGameInstanceDll.Current.Disconnect( FailureReason );
	}

	/// <summary>
	/// Called any time we suspect the connection info might have changed, which
	/// lets us tell the sockets/connections to update any information they hold.
	/// </summary>
	internal void OnConnectionInfoUpdated()
	{
		foreach ( var socket in sockets )
		{
			socket.OnConnectionInfoUpdated( this );
		}

		_connectionLookup.Clear();
	}
}
