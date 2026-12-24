using Sandbox.Engine;

namespace Sandbox.Network;

/// <summary>
/// Host migration: a leaving host hands a snapshot to a successor, who re-syncs everyone else.
/// Nothing happens on a crash, nobody else has the authoritative state.
/// </summary>
internal partial class NetworkSystem
{
	/// <summary>
	/// The connection we treat as the host. Null when we are the host, or haven't found one yet.
	/// </summary>
	internal Connection HostConnection
	{
		get;
		private set
		{
			if ( ReferenceEquals( field, value ) ) return;
			field = value;
			ClientHandshakeEnded?.Invoke();
		}
	}

	bool _hostMigrationFromServerInfo;

	/// <summary>
	/// True if the host hands the game to another peer when it leaves.
	/// </summary>
	internal bool IsHostMigrationEnabled
	{
		get => IsHost ? CanHandoffHost() : _hostMigrationFromServerInfo;
		set => _hostMigrationFromServerInfo = value;
	}

	enum MigrationPhase
	{
		None,
		Announcing,
		HandingOff,
		HandedOff,
		BecomingHost,
		WaitingForHost,
		WaitingForLocalHost,
		ApplyingResync
	}

	MigrationPhase _migrationPhase;
	bool _isHandingOff => _migrationPhase is MigrationPhase.Announcing or MigrationPhase.HandingOff or MigrationPhase.HandedOff;
	bool _isBecomingHost => _migrationPhase == MigrationPhase.BecomingHost;

	/// <summary>
	/// Leaving, the handoff snapshot is taken once every peer has the announcement. Until then what peers change in the
	/// scene belongs in it: after, they keep track of what they change themselves. Nothing else is taken in, so no
	/// handshake or join starts that we can't finish.
	/// </summary>
	bool IgnoresWhileLeaving( InternalMessageType type ) => _isHandingOff && !(_migrationPhase == MigrationPhase.Announcing
		&& type is InternalMessageType.Rpc or InternalMessageType.DeltaSnapshot or InternalMessageType.DeltaSnapshotCluster
			or InternalMessageType.HeartbeatPing or InternalMessageType.HeartbeatPong);

	bool IgnoresWhileLeaving( object msg ) => _isHandingOff && msg is not (HostHandoffAckMsg or HostLeavingAckMsg)
		&& !(_migrationPhase == MigrationPhase.Announcing && GameSystem?.ChangesObjects( msg ) == true);

	// Leaving host
	Connection _handoffSuccessor;
	readonly HashSet<Guid> _pendingLeaveAcks = new();

	// Successor
	readonly HashSet<Guid> _pendingResyncs = new();

	/// <summary>
	/// They were with the last host, and have our snapshot on its way. One still held back goes stale with a scene
	/// change, as a join snapshot does.
	/// </summary>
	internal bool IsResyncing( Connection c ) => _pendingResyncs.Contains( c.Id ) && !_deferredResyncs.ContainsKey( c.Id );

	/// <summary>
	/// Peers the last host didn't have in, as far as we heard. Theirs goes as a join once everyone in has loaded their
	/// own and seen them joining, as <see cref="JoinBarrier"/>, so that what those sent before sending to them is in it.
	/// </summary>
	readonly Dictionary<Guid, JoinBarrier> _deferredResyncs = new();
	RealTimeSince _timeSinceResyncs;

	/// <summary>
	/// Resyncs sent as a join, they're let in once it's loaded as from <see cref="ClientReady"/>.
	/// </summary>
	readonly HashSet<Guid> _joinResyncs = new();

	/// <summary>
	/// Not let in by a host yet, and sent along to the next scene: they are once it's loaded.
	/// </summary>
	readonly HashSet<Guid> _activateAfterLoad = new();

	/// <summary>
	/// How long the new host holds joiners' resyncs back for peers already in. Meanwhile clients restart their
	/// <see cref="Networking.HostMigrationTimeout"/> when its table shows progress, see <see cref="MigrationProgress"/>.
	/// </summary>
	const float DeferredResyncTimeout = 5;

	// Everyone else
	Guid _pendingHostId;
	RealTimeSince _timeSincePendingHost;
	Connection _leavingHost;
	bool _hostLost;

	/// <summary>
	/// The host whose resync we've loaded, into which scene. Its table says Snapshot for us until it has our
	/// HostResyncDone, but what peers send meanwhile is already for what we have.
	/// </summary>
	Guid _resyncedWith;
	Scene _resyncedScene;

	bool IsResynced => _resyncedWith != Guid.Empty && _resyncedWith == HostConnection?.Id && Game.ActiveScene == _resyncedScene
		&& Connection.Local.State == Connection.ChannelState.Snapshot;
	RealTimeSince _timeSinceHostLost;

	void InstallHostMigrationMessages()
	{
		AddHandler<HostLeavingMsg>( OnHostLeaving );
		AddHandler<HostLeavingAckMsg>( OnHostLeavingAck );
		AddHandler<HostAccessMsg>( OnHostAccess );
		AddHandler<HostHandoffMsg>( OnHostHandoff );
		AddHandler<HostHandoffAckMsg>( OnHostHandoffAck );
		AddHandler<HostResyncMsg>( OnHostResync );
		AddHandler<HostResyncDoneMsg>( OnHostResyncDone );
	}

	internal void SetHostConnection( Connection connection )
	{
		if ( !IsHost )
			HostConnection = connection;
	}

	bool CanHandoffHost()
	{
		if ( !IsHost || IsDisconnected ) return false;
		if ( Application.IsDedicatedServer ) return false;
		if ( Config.DestroyWhenHostLeaves ) return false;

		return sockets.All( s => s.SupportsHostMigration );
	}

	/// <summary>
	/// Earliest fully connected peer takes over.
	/// </summary>
	Connection PickSuccessor()
	{
		return _connections
			.Where( c => c.State == Connection.ChannelState.Connected && c.Id != Guid.Empty )
			.OrderBy( c => c.ConnectionTime )
			.ThenBy( c => c.Id )
			.FirstOrDefault();
	}

	/// <summary>
	/// We're leaving. Returns true if the caller should pump until <see cref="PumpHostHandoff"/> says everyone acknowledged.
	/// </summary>
	internal bool BeginHostHandoff()
	{
		if ( !IsHost || IsDisconnected || _isHandingOff )
			return false;

		var peers = GetFilteredConnections( Connection.ChannelState.Welcome ).ToArray();
		if ( peers.Length == 0 )
			return false;

		// What arrived so far belongs in the snapshot
		HandleIncomingMessages();
		_migrationPhase = MigrationPhase.Announcing;

		var successor = CanHandoffHost() && (GameSystem?.CanSnapshot ?? false) ? PickSuccessor() : null;
		_handoffSuccessor = successor;

		foreach ( var peer in peers )
		{
			_pendingLeaveAcks.Add( peer.Id );
		}

		// Same reliable channel, so everything queued before this arrives first
		Broadcast( new HostLeavingMsg { SuccessorId = successor?.Id ?? Guid.Empty }, Connection.ChannelState.Welcome, flags: NetFlags.Reliable | NetFlags.SendImmediate );

		return true;
	}

	void SendHostHandoff()
	{
		var successor = _handoffSuccessor;

		// Something taken in while announcing can have changed scene
		if ( successor is not null && GameSystem?.CanSnapshot != true )
		{
			Log.Warning( "The scene changed while handing off the host - nobody takes over" );
			successor = null;
		}

		if ( successor is null )
		{
			_migrationPhase = MigrationPhase.HandedOff;
			return;
		}

		Log.Info( $"Handing off host to {successor}" );

		_migrationPhase = MigrationPhase.HandingOff;

		// Who we let in goes first, so the successor doesn't let them in again
		SendTableUpdates();

		// Same reliable channel, so it arrives before the snapshot
		successor.SendMessage( new HostAccessMsg { Privacy = Access.Privacy, Password = Access.Password, InvitedJoiners = Access.Invited.ToArray(), AdmittedJoiners = Access.Admitted.ToArray() }, NetFlags.Reliable | NetFlags.SendImmediate );
		GameSystem.SendSnapshot( successor, snapshot => new HostHandoffMsg { Snapshot = snapshot }, handoff: true, flags: NetFlags.Reliable | NetFlags.SendImmediate );

		foreach ( var socket in sockets )
		{
			socket.OnHostChanged( successor );
		}
	}

	/// <summary>
	/// True once the successor has the snapshot and every peer has acknowledged.
	/// </summary>
	internal bool PumpHostHandoff()
	{
		HandleIncomingMessages();

		// A resync travels over a different connection from the announcement. Wait for every
		// peer to receive the announcement before the successor can send any resyncs.
		if ( _migrationPhase == MigrationPhase.Announcing && _pendingLeaveAcks.Count == 0 )
			SendHostHandoff();

		return _migrationPhase == MigrationPhase.HandedOff;
	}

	void OnHostHandoffAck( HostHandoffAckMsg msg, Connection source, Guid msgId )
	{
		if ( _migrationPhase == MigrationPhase.HandingOff && source == _handoffSuccessor )
			_migrationPhase = MigrationPhase.HandedOff;
	}

	void OnHostLeavingAck( HostLeavingAckMsg msg, Connection source, Guid msgId ) => _pendingLeaveAcks.Remove( source.Id );

	void OnHostLeaving( HostLeavingMsg msg, Connection source, Guid msgId )
	{
		if ( IsHost || !source.IsHost )
			return;

		source.SendMessage( new HostLeavingAckMsg(), NetFlags.Reliable | NetFlags.SendImmediate );

		if ( msg.SuccessorId == Guid.Empty )
		{
			LeaveBecauseHostLeft();
			return;
		}

		_hostLost = false;
		_leavingHost = source;
		Game.ActiveScene?.TrackHandoff();

		// The handoff follows
		if ( msg.SuccessorId == Connection.Local.Id )
			return;

		ExpectNewHost( msg.SuccessorId );
	}

	void ExpectNewHost( Guid successorId )
	{
		_pendingHostId = successorId;
		_timeSincePendingHost = 0;
		var successor = FindConnection( successorId );

		if ( successor is null )
		{
			// Star topology, we only had a channel to the old host. Local instances can rejoin over loopback.
			if ( Application.IsJoinLocal )
			{
				// Keep this channel alive until our announcement ack has reached the old host.
				// Reconnecting now would cancel the TCP send queue and could rejoin the old listener.
				_migrationPhase = MigrationPhase.WaitingForLocalHost;
				return;
			}

			LeaveBecauseHostLeft();
			return;
		}

		Log.Info( $"Host is changing to {successor}" );

		_migrationPhase = MigrationPhase.WaitingForHost;
		SetHostConnection( successor );
	}

	HostAccessMsg? _handoffAccess;

	void OnHostAccess( HostAccessMsg msg, Connection source, Guid msgId )
	{
		if ( IsHost || !source.IsHost )
			return;

		_handoffAccess = msg;
	}

	async Task OnHostHandoff( HostHandoffMsg msg, Connection source, Guid msgId )
	{
		if ( IsHost || !source.IsHost )
			return;

		source.SendMessage( new HostHandoffAckMsg(), NetFlags.Reliable | NetFlags.SendImmediate );

		// We can join a 1132 game, but can't take over hosting its existing clients.
		if ( ServerProtocol == Protocol.LegacyNetwork )
		{
			LeaveBecauseHostLeft();
			return;
		}

		// Our own Config is the default one we joined with - the game's privacy comes from the old host
		if ( _handoffAccess is { } access )
		{
			Access.Load( access.Privacy, access.InvitedJoiners, access.AdmittedJoiners );
			Access.Password = access.Password ?? "";
		}
		else
		{
			// Shouldn't happen, it's sent first. Don't open the game up: keep who's here, let nobody new in.
			Log.Warning( "Host handoff arrived without the join rules - only letting existing players back in" );
			Access.Load( LobbyPrivacy.Private, null, _connections.Where( c => c.State >= Connection.ChannelState.Welcome ).Select( c => (ulong)c.SteamId ) );
		}

		_handoffAccess = null;
		Access.Admit( source.SteamId );

		await BecomeHostAsync( source, msg.Snapshot );
	}

	/// <summary>
	/// Load the previous host's snapshot as the host, then re-sync everyone else.
	/// </summary>
	internal async Task BecomeHostAsync( Connection previousHost, SnapshotMsg snapshot )
	{
		if ( IsHost || _isBecomingHost )
			return;

		_migrationPhase = MigrationPhase.BecomingHost;
		_leavingHost = previousHost;

		Log.Info( $"Becoming the host (previous host was {previousHost})" );

		try
		{
			HostConnection = null;
			IsHost = true;
			_pendingHostId = Guid.Empty;
			Connection.Local.State = Connection.ChannelState.Connected;

			// Whatever we were holding came from before the handoff, which has all of it
			ClearEarlyMessages();

			// Still joining, the handoff is our snapshot now: we load it as a joiner
			var joining = _joinStage != JoinStage.None;
			if ( joining )
				_joinStage = JoinStage.Loading;

			IGameInstanceDll.Current?.OnBecameHost();

			var established = _connections.Where( c => c != previousHost && c.State == Connection.ChannelState.Connected ).ToHashSet();

			// Nobody gets live updates until they've loaded our snapshot
			foreach ( var c in _connections )
			{
				if ( c != previousHost && c.State == Connection.ChannelState.Connected )
					c.State = Connection.ChannelState.MountVPKs;
			}

			if ( GameSystem is not null )
			{
				await GameSystem.BecomeHostAsync( previousHost, snapshot );
			}

			if ( IsDisconnected )
				return;

			// A host holds nothing, what peers sent meanwhile was handled as it came
			if ( joining && _joinStage == JoinStage.Loading )
				_joinStage = JoinStage.None;

			RemovePeer( previousHost );
			(GameSystem as SceneNetworkSystem)?.DoOrphanedActionsOfLeavers();

			// Only who the old host let in carries over. A resync skips the join check, so anyone
			// else past the handshake has to go through it again.
			foreach ( var c in _connections.Where( IsUnadmittedPeer ) )
			{
				Log.Info( $"{c.Name} [{c.SteamId}] wasn't let in by the previous host - restarting their handshake" );
				c.State = Connection.ChannelState.Unconnected;
			}

			var peers = _connections.ToArray();
			foreach ( var c in peers )
			{
				if ( c.State < Connection.ChannelState.Welcome )
					StartHandshake( c );
			}

			if ( GameSystem is not null )
			{
				var resync = peers.Where( c => c.State >= Connection.ChannelState.Welcome ).ToArray();
				var resynced = resync.Where( established.Contains ).Select( c => c.Id ).ToArray();

				// The rest join, at Snapshot now. The table says so right behind everyone's resync, as a new attempt
				// that every peer says it's seen, from when it sends to them through us
				foreach ( var connection in resync.Where( c => !established.Contains( c ) ) )
				{
					var barrier = new JoinBarrier { Joiner = connection, HandshakeId = connection.HandshakeId, Attempt = connection.NextJoinAttempt(), Started = 0 };
					barrier.Waiting.UnionWith( resynced );

					_pendingResyncs.Add( connection.Id );
					_deferredResyncs[connection.Id] = barrier;
					connection.State = Connection.ChannelState.Snapshot;
				}

				SnapshotCapture shared = null;
				_timeSinceResyncs = 0;
				foreach ( var connection in resync.Where( established.Contains ) )
				{
					shared = StartResync( connection, shared, false );
				}
			}

			foreach ( var socket in sockets )
			{
				socket.OnHostChanged( Connection.Local );
			}

			Networking.AddLocalListenSocket( this );
		}
		catch ( Exception e )
		{
			Log.Error( e, "Error becoming the new host" );
			// Never hand a partially applied snapshot to another successor.
			Networking.Disconnect( handoffHost: false );
			IGameInstanceDll.Current?.Disconnect( "Error loading the host handoff." );
		}
		finally
		{
			_migrationPhase = MigrationPhase.None;
			_leavingHost = null;
		}
	}

	bool IsUnadmittedPeer( Connection c )
	{
		return c is SteamLobbyConnection
			&& c.State >= Connection.ChannelState.Welcome
			&& !Access.IsAdmitted( c.SteamId );
	}

	SnapshotCapture StartResync( Connection connection, SnapshotCapture shared, bool asJoin )
	{
		_pendingResyncs.Add( connection.Id );
		connection.State = Connection.ChannelState.Snapshot;

		if ( asJoin )
			_joinResyncs.Add( connection.Id );
		else
			_joinResyncs.Remove( connection.Id );

		var previousHostId = _leavingHost?.Id ?? Guid.Empty;
		var vpks = new MountedVPKsResponse();
		GameSystem.GetMountedVPKs( connection, ref vpks );
		var maps = vpks.MountedVPKs;
		return GameSystem.SendSnapshot( connection, snapshot => new HostResyncMsg { PreviousHostId = previousHostId, Snapshot = snapshot, MountedVPKs = maps, AsJoin = asJoin }, shared: shared );
	}

	async Task OnHostResync( HostResyncMsg msg, Connection source, Guid msgId )
	{
		if ( IsHost )
			return;

		if ( _migrationPhase != MigrationPhase.WaitingForHost || source.Id != _pendingHostId )
		{
			Log.Warning( $"Ignoring host resync from {source}, we were expecting {_pendingHostId}" );
			return;
		}

		_migrationPhase = MigrationPhase.ApplyingResync;
		SetHostConnection( source );

		// This is our snapshot now. Joining, what comes after it waits until it's loaded, as with the one we joined with
		var joining = _joinStage != JoinStage.None || msg.AsJoin;
		var awaitingSnapshot = _joinStage == JoinStage.AwaitingSnapshot;
		var handshake = Connection.Local.HandshakeId;
		ClearEarlyMessages();
		_joinStage = joining ? JoinStage.Loading : JoinStage.None;

		var previousHost = _leavingHost;
		_leavingHost = null;

		if ( previousHost is not null )
			RemovePeer( previousHost );

		// Nothing to load it into yet: join this host from the start
		if ( GameSystem is null )
		{
			_pendingHostId = Guid.Empty;
			_migrationPhase = MigrationPhase.None;
			RestartHandshake();
			return;
		}

		// What our join snapshot would have come with
		if ( awaitingSnapshot )
			await GameSystem.MountVPKs( source, new MountedVPKsResponse { MountedVPKs = msg.MountedVPKs } );

		try
		{
			await GameSystem.ResyncFromHostAsync( previousHost, source, msg.Snapshot );
		}
		catch ( Exception e )
		{
			Log.Error( e );
			IGameInstanceDll.Current?.Disconnect( "Error loading snapshot from the new host." );
			return;
		}

		if ( IsDisconnected )
			return;

		// Another handoff or a restarted join meanwhile
		if ( _migrationPhase != MigrationPhase.ApplyingResync || HostConnection != source )
			return;

		_pendingHostId = Guid.Empty;
		_migrationPhase = MigrationPhase.None;

		// Joining over meanwhile, from the start, with this host
		if ( Connection.Local.HandshakeId != handshake )
			return;

		// We're in once it's loaded, though the host's table can say otherwise until it has our HostResyncDone
		Connection.Local.State = Connection.ChannelState.Connected;
		_resyncedWith = source.Id;
		_resyncedScene = Game.ActiveScene;

		if ( joining && _joinStage == JoinStage.Loading )
		{
			_joinStage = JoinStage.None;

			using var sceneScope = (GameSystem as SceneNetworkSystem)?.PushScope() ?? default;
			DispatchEarlyMessages();
		}

		source.SendMessage( new HostResyncDoneMsg { HandshakeId = Connection.Local.HandshakeId, Active = _activated } );
	}

	void OnHostResyncDone( HostResyncDoneMsg msg, Connection source, Guid msgId )
	{
		if ( !IsHost || !_pendingResyncs.Remove( source.Id ) )
			return;

		var asJoin = _joinResyncs.Remove( source.Id );

		// Only the host that let them start joining made it, what we let in after goes by theirs
		if ( source.HandshakeId == Guid.Empty )
			source.HandshakeId = msg.HandshakeId;

		// Sent along to the next scene meanwhile, they're in once that's loaded
		if ( (GameSystem as SceneNetworkSystem)?.PendingSceneLoads.ContainsKey( source.Id ) == true )
		{
			if ( !msg.Active )
				_activateAfterLoad.Add( source.Id );

			return;
		}

		source.State = Connection.ChannelState.Connected;
		Log.Info( $"{source.Name} [{source.SteamId}] is connected to the new host" );

		if ( msg.Active )
			return;

		// The last host never got as far as the game hearing of them. Or it did, and left before letting them in
		if ( asJoin )
			GameSystem?.OnJoined( source );

		source.SendMessage( new Activate { HandshakeId = source.HandshakeId } );
	}

	/// <summary>
	/// They loaded the scene we sent them along to, see <see cref="_activateAfterLoad"/>.
	/// </summary>
	internal void OnSceneLoaded( Connection source )
	{
		if ( _activateAfterLoad.Remove( source.Id ) )
			source.SendMessage( new Activate { HandshakeId = source.HandshakeId } );
	}

	/// <summary>
	/// The host is gone. The game ends unless a handoff from them is still queued; give it a moment.
	/// </summary>
	internal void OnHostLost( Connection host )
	{
		if ( IsHost || IsDisconnected || _isBecomingHost || _hostLost )
			return;

		if ( _pendingHostId != Guid.Empty && host.Id != _pendingHostId )
			return;

		_hostLost = true;
		_timeSinceHostLost = 0;
	}

	void LeaveBecauseHostLeft()
	{
		if ( IsDisconnected )
			return;

		Log.Info( "The host has left the game" );
		IGameInstanceDll.Current?.Disconnect( "The host has left the game." );
	}

	void TickDeferredResyncs()
	{
		if ( _deferredResyncs.Count == 0 || IsSceneLoading )
			return;

		var waiting = _pendingResyncs.Any( id => !_deferredResyncs.ContainsKey( id ) ) || _deferredResyncs.Values.Any( b => b.Waiting.Count > 0 );
		if ( waiting && _timeSinceResyncs < DeferredResyncTimeout )
			return;

		var deferred = _deferredResyncs.ToArray();
		_deferredResyncs.Clear();

		using var sceneScope = (GameSystem as SceneNetworkSystem)?.PushScope() ?? default;

		SnapshotCapture shared = null;
		foreach ( var (id, barrier) in deferred )
		{
			if ( FindConnection( id ) is not { } c || c.HandshakeId != barrier.HandshakeId || !_pendingResyncs.Contains( id ) )
				continue;

			shared = StartResync( c, shared, true );
		}
	}

	void TickHostMigration()
	{
		if ( IsHost )
		{
			TickDeferredResyncs();
			return;
		}

		if ( IsDisconnected || _isBecomingHost )
			return;

		// Another host, scene load or handshake since
		if ( _resyncedWith != Guid.Empty && (_resyncedWith != HostConnection?.Id || Game.ActiveScene != _resyncedScene || Connection.Local.State < Connection.ChannelState.Snapshot) )
		{
			_resyncedWith = Guid.Empty;
			_resyncedScene = null;
		}

		if ( _migrationPhase == MigrationPhase.WaitingForLocalHost && (Connection is null || Connection.IsConnectionLost) )
		{
			Log.Info( "Host changed - rejoining local host" );
			Networking.Connect( "local" );
			return;
		}

		if ( Connection is not null && Connection.IsConnectionLost )
			OnHostLost( Connection );

		if ( _hostLost && _pendingHostId == Guid.Empty && _timeSinceHostLost > 2f )
		{
			_hostLost = false;
			LeaveBecauseHostLeft();
			return;
		}

		if ( _pendingHostId != Guid.Empty && _migrationPhase != MigrationPhase.ApplyingResync && _timeSincePendingHost > Networking.HostMigrationTimeout )
		{
			Log.Warning( "Timed out waiting for the new host" );
			IGameInstanceDll.Current?.Disconnect( "Timed out waiting for the new host." );
		}
	}
}
