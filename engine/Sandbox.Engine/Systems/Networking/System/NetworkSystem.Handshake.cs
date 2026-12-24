using Sandbox.Engine;
using Sandbox.Modals;

namespace Sandbox.Network;

/// <summary>
/// A network system is a bunch of connections that people can send messages 
/// over. Right now it can be a dedicated server, a listen server, a pure client,
/// or a p2p system.
/// </summary>
internal partial class NetworkSystem
{
	/// <summary>
	/// Checks the identity of a client handshake independently of its current protocol stage.
	/// </summary>
	internal bool IsCurrentClientHandshake( Connection host, Connection local, Guid? handshakeId ) =>
		Networking.System == this && !IsDisconnecting && !IsDisconnected
		&& ReferenceEquals( HostConnection, host ) && ReferenceEquals( Connection.Local, local )
		&& local?.HandshakeId == handshakeId;

	// Outstanding requests to the previous host may never get a reply.
	internal event Action ClientHandshakeEnded;

	internal long WorkshopGameVersion { get; private set; }

	// NetSim schedules these reads on the peer's frame queue so worker timing can't change the join frame.
	internal TaskFactory SnapshotReaders { get; init; } = new( TaskScheduler.Default );

	void InstallHandshakeMessages()
	{
		AddHandler<ServerInfo>( On_Handshake_ServerInfo );
		AddHandler<UserInfo>( On_Handshake_ClientInfo );
		AddHandler<Welcome>( On_Handshake_Welcome );
		AddHandler<RequestInitialSnapshot>( On_Handshake_RequestSnapshot );
		AddHandler<InitialSnapshotResponse>( On_Handshake_Snapshot );
		AddHandler<MountedVPKsResponse>( On_Handshake_MountedVPKs );
		AddHandler<ClientReady>( On_Handshake_ClientReady );
		AddHandler<Activate>( On_Handshake_Activate );
		AddHandler<RestartHandshakeMsg>( On_Handshake_Restart );
		AddHandler<KickMsg>( On_Kick );
		AddHandler<JoinStatusMsg>( On_JoinStatus );
		AddHandler<JoinSeenMsg>( On_JoinSeen );
	}

	/// <summary>
	/// Server says hello to the client. It tells the client some basic information about itself.
	/// The client can determine here whether they still want to join or not.
	/// </summary>
	async Task On_Handshake_ServerInfo( ServerInfo msg, Connection source, Guid msgId )
	{
		if ( !source.IsHost )
			return;

		IsDeveloperHost = msg.IsDeveloperHost;
		IsHostMigrationEnabled = msg.HostMigration;

		source.UpdateFrom( msg.Host );
		source.HostSteamId = msg.HostSteamId;
		source.State = Connection.ChannelState.LoadingServerInformation;

		ClearEarlyMessages();
		_joinStage = JoinStage.AwaitingSnapshot;
		_activated = false;

		// Joining over with the host we were waiting on, no resync is coming
		if ( _migrationPhase is MigrationPhase.WaitingForHost or MigrationPhase.ApplyingResync )
		{
			_pendingHostId = Guid.Empty;
			_migrationPhase = MigrationPhase.None;
		}

		var local = new LocalConnection( msg.Assigned.Id )
		{
			HandshakeId = msg.HandshakeId,
			State = Connection.ChannelState.LoadingServerInformation
		};
		Connection.Local = local;
		ClientHandshakeEnded?.Invoke();
		WorkshopGameVersion = 0;

		bool IsLoadingServerInfo() => IsCurrentClientHandshake( source, local, msg.HandshakeId )
			&& local.State == Connection.ChannelState.LoadingServerInformation;

		// Friend joins, invites and parties connect without the server list's version filter.
		if ( msg.EngineVersion != Protocol.Network )
		{
			log.Info( $"Host is on network protocol {msg.EngineVersion}, ours is {Protocol.Network}" );
			IGameInstanceDll.Current?.Disconnect( msg.EngineVersion > Protocol.Network
				? "The server is on a newer version of s&box than yours. Restart Steam to update, then join again."
				: "The server is on an older version of s&box. It can be joined once it's updated." );
			Networking.Disconnect();
			return;
		}

		// Developer hosts send compiled CodeArchive assemblies directly instead of per-API backend builds.
		if ( msg.IsDeveloperHost && msg.ApiVersion != Protocol.Api )
		{
			log.Info( $"Developer host is on engine API {msg.ApiVersion}, ours is {Protocol.Api}" );
			IGameInstanceDll.Current?.Disconnect( msg.ApiVersion > Protocol.Api
				? "The server is on a newer version of s&box than yours. Restart Steam to update, then join again."
				: "The server is on an older version of s&box. It can be joined once it's updated." );
			Networking.Disconnect();
			return;
		}

		//
		// Tell the server all about ourselves
		//
		var output = UserInfo.Local;

		if ( !source.OnReceiveServerInfo( ref output, msg ) )
		{
			return;
		}

		if ( !IsLoadingServerInfo() ) return;

		// This handshake owns the loading UI, including developer joins with no package load.
		LoadingScreen.IsVisible = true;

		//
		// sv_password - before we load anything for it
		//
		if ( msg.PasswordRequired )
		{
			var password = await GetServerPassword( msg.ServerName, source, local, msg.HandshakeId );
			if ( !IsLoadingServerInfo() ) return;
			if ( password is null )
				return;

			output.Password = password;
		}

		log.Trace( $"Server Id is {source.Id}" );
		log.Trace( $"Map is {msg.MapName} ({msg.Map})" );
		log.Trace( $"Server Name is {msg.ServerName}" );
		log.Trace( $"Engine version is {msg.EngineVersion}" );
		log.Trace( $"Game Package is {msg.GamePackage}" );
		log.Trace( $"My Client ID is {Connection.Local.Id}" );

		// This is a bit of a mess, it needs a good cleaning up. If they have a menu package, then load it first.
		if ( !string.IsNullOrEmpty( msg.GamePackage ) )
		{
			LoadingScreen.Title = $"Loading {msg.GamePackage}";

			log.Trace( $"Loading menu package.. {msg.GamePackage}" );

			var flags = GameLoadingFlags.Remote | GameLoadingFlags.Reload;
			if ( IsDeveloperHost ) flags |= GameLoadingFlags.Developer;

			if ( !Application.IsStandalone )
			{
				LaunchArguments.Map = msg.Map;

				// The package installer needs the host revision before it asks Steam for an update.
				WorkshopGameVersion = msg.GameWorkshopId != 0 ? msg.GameWorkshopVersion : 0;
				bool success = await IGameInstanceDll.Current.LoadGamePackageAsync( msg.GamePackage, flags, default );
				if ( !IsLoadingServerInfo() ) return;
				if ( !success )
				{
					// Failed to load the game package, we can't continue
					Networking.Disconnect();
					return;
				}

				// The game is loaded during the handshake, independently of the session's map and addon requirements.
				if ( Application.GamePackage is LocalPackage )
					WorkshopGameVersion = 0;
				else if ( msg.GameWorkshopId != 0 )
				{
					if ( Application.GamePackage?.WorkshopId != msg.GameWorkshopId )
					{
						IGameInstanceDll.Current.Disconnect( "The server is using a different Workshop item for this game." );
						Networking.Disconnect();
						return;
					}
				}
			}
		}
		else
		{
			log.Trace( $"No game package - must be a developer" );
		}

		if ( IGameInstanceDll.Current is not null )
		{
			// TypeLibrary was probably rebuilt, keep it up to date
			TypeLibrary = IGameInstanceDll.Current.TypeLibrary;
		}

		foreach ( var (k, v) in msg.ServerData )
		{
			Networking.SetData( k, v );
		}

		Networking.MaxPlayers = msg.MaxPlayers;
		Networking.ServerName = msg.ServerName;
		Networking.MapName = msg.MapName;
		Networking.IsDedicatedServer = msg.IsDedicatedServer;

		// start resolving the map's info/title, but don't block the handshake on it
		Application.Map?.ResolveInfoAsync().ContinueWith( t => Log.Warning( t.Exception, "Couldn't get the map's title" ), TaskContinuationOptions.OnlyOnFaulted );

		//
		// Tell me what I need
		//
		LoadingScreen.Title = "Fetching Server Data";

		InstallStringTables();
		log.Trace( $"Fetching Server Data.." );

		source.SendMessage( output with
		{
			HandshakeId = msg.HandshakeId
		} );
	}

	/// <summary>
	/// The password for a server that wants one: the password convar, or else we ask the player. Null if
	/// there isn't one or its handshake is no longer current.
	/// </summary>
	async Task<string> GetServerPassword( string serverName, Connection host, Connection local, Guid? handshakeId )
	{
		if ( !string.IsNullOrEmpty( Networking.Password ) )
			return Networking.Password;

		if ( Networking.IsMatchmaking || IModalSystem.Current is null )
		{
			IGameInstanceDll.Current.Disconnect( "This server needs a password. Set it with password \"...\" and connect again." );
			Networking.Disconnect();
			return null;
		}

		LoadingScreen.IsVisible = false;

		Task<string> prompt;
		using ( GlobalContext.MenuScope() )
		{
			prompt = IModalSystem.Current.ServerPassword( serverName );
		}

		var password = await prompt;

		// Gave up on it, or went somewhere else while it was up
		if ( !IsCurrentClientHandshake( host, local, handshakeId )
			|| local.State != Connection.ChannelState.LoadingServerInformation )
			return null;

		if ( string.IsNullOrEmpty( password ) )
		{
			IGameInstanceDll.Current.Disconnect();
			Networking.Disconnect();
			return null;
		}

		// Kept like Source's, so a reconnect doesn't ask again
		Networking.Password = password;
		LoadingScreen.IsVisible = true;
		LoadProgress.Resume();

		return password;
	}

	/// <summary>
	/// The host turned us away for the wrong password. Forget it, so joining again asks for it.
	/// </summary>
	static bool IsBadPassword( string reason )
	{
		if ( reason != JoinAccess.BadPasswordReason )
			return false;

		Networking.Password = "";
		return true;
	}

	async Task On_Handshake_ClientInfo( UserInfo msg, Connection source, Guid msgId )
	{
		// Only the host lets people in. A peer would check them against rules it doesn't have.
		if ( !IsHost || source.IsHost )
			return;

		if ( msg.HandshakeId != source.HandshakeId )
			return;

		// Already asked the game about this one, don't let them wait twice
		if ( source.JoinWait is not null )
			return;

		if ( source.State != Connection.ChannelState.LoadingServerInformation )
		{
			source.Kick( $"Invalid Handshake State {source.State}" );
			Log.Info( $"Kicking {source.Name} [{source.SteamId}] Invalid Handshake State {source.State}" );
			return;
		}

		if ( msg.EngineVersion != Protocol.Network )
		{
			Log.Info( $"Kicking {msg.Name} [{msg.SteamId}] - network protocol {msg.EngineVersion}, ours is {Protocol.Network}" );
			source.Kick( msg.EngineVersion > Protocol.Network
				? "The server is on an older version of s&box. It can be joined once it's updated."
				: "Your s&box is out of date. Restart Steam to update, then join again." );
			return;
		}

		if ( IsDeveloperHost && msg.ApiVersion != Protocol.Api )
		{
			Log.Info( $"Kicking {msg.Name} [{msg.SteamId}] - engine API {msg.ApiVersion}, ours is {Protocol.Api}" );
			source.Kick( msg.ApiVersion > Protocol.Api
				? "The server is on an older version of s&box. It can be joined once it's updated."
				: "Your s&box is out of date. Restart Steam to update, then join again." );
			return;
		}

		bool IsCurrentPeerHandshake( Connection.ChannelState stage = Connection.ChannelState.LoadingServerInformation ) =>
			Networking.System == this && IsHost && !IsDisconnecting && !IsDisconnected
			&& _connections.Contains( source ) && source.HandshakeId == msg.HandshakeId
			&& source.State == stage;

		if ( !await source.OnReceiveUserInfo( msg ) )
			return;

		if ( !IsCurrentPeerHandshake() ) return;

		//
		// Lobbies and steam network connections are trusted, so we can take the Steam Id from them,
		// we shouldn't trust any other type of connection... but local TCP we can let slide.
		//
		if ( source is SteamLobbyConnection slob )
		{
			msg.SteamId = slob.Friend.Id;
		}

		var pendingInfo = new ConnectionInfo( null )
		{
			ConnectionId = source.Id,
			State = source.State
		};
		source.PreInfo = pendingInfo;
		pendingInfo.Update( msg );

		Log.Info( $"{msg.Name} [{msg.SteamId}] is connecting" );

		//
		// Private and friends-only lobbies. Steam lets anyone with the lobby id join it, so this is
		// the only thing keeping people out. Only lobby connections have a Steam Id we can trust; the
		// rest are loopback (local instances), or a dedicated server's, which this doesn't cover.
		//
		if ( !Application.IsDedicatedServer && source is SteamLobbyConnection )
		{
			if ( !Access.CanJoin( msg.SteamId, out var privacyDenial ) )
			{
				Log.Info( $"Kicked {msg.Name} [{msg.SteamId}] - not allowed into this {Access.Privacy} lobby" );
				source.Kick( privacyDenial );
				return;
			}
		}

		//
		// sv_password. Asked of every kind of connection, dedicated servers included.
		//
		if ( NeedsPassword( source ) && !Access.CheckPassword( msg.Password ) )
		{
			Log.Info( $"Kicked {msg.Name} [{msg.SteamId}] - {(string.IsNullOrEmpty( msg.Password ) ? "no password" : "bad password")}" );
			source.Kick( JoinAccess.BadPasswordReason );
			return;
		}

		if ( GameSystem is not null )
		{
			using var wait = new System.Threading.CancellationTokenSource();
			source.JoinWait = wait;
			await GameSystem.OnConnecting( source, wait.Token );

			// Not ours any more if they started over while waiting
			if ( source.JoinWait == wait )
				source.JoinWait = null;

			if ( !IsCurrentPeerHandshake() )
			{
				if ( ReferenceEquals( source.PreInfo, pendingInfo ) )
					source.PreInfo = null;
				return;
			}
		}

		if ( source.IsServerFull )
		{
			source.PreInfo = null;
			source.Close( (int)SteamApi.NetConnectionEnd.App_Generic, "Server Full" );
			return;
		}

		var denialReason = "";

		var accepted = GameSystem?.AcceptConnection( source, ref denialReason ) ?? true;
		if ( !IsCurrentPeerHandshake() )
		{
			// A game callback can remove the peer or start another handshake.
			if ( ReferenceEquals( source.PreInfo, pendingInfo ) )
				source.PreInfo = null;
			return;
		}

		if ( !accepted )
		{
			Log.Info( $"Kicking {msg.Name} [{msg.SteamId}] - {denialReason}" );
			source.Kick( denialReason );
			return;
		}

		// They're in, so they can come back - even after the host has changed
		if ( source is SteamLobbyConnection )
		{
			Access.Admit( msg.SteamId );
		}

		source.PreInfo = null;
		// Existing clients need pending updates. The joining client gets their current values in its snapshots.
		SendTableUpdates();
		source.State = Connection.ChannelState.Welcome;

		//log.Info( $"Client SteamId is {data.SteamId}" );
		//log.Info( $"Client EngineVersion is {data.EngineVersion}" );

		var output = new Welcome();
		output.HandshakeId = msg.HandshakeId;
		if ( Game.ActiveScene?.Source is SceneFile scene )
			output.SceneResource = scene.ResourceIdLong;

		foreach ( var table in tables )
		{
			table.SendSnapshot( source );
		}

		//
		// They're connected now dummy
		//
		msg.ConnectionTime = DateTime.UtcNow;

		//
		// Add player info to the manager. This will get sent to all the other players, so this
		// player is part of the game now.
		//
		{
			AddConnection( source, msg );
		}

		//
		// Tell game this guy has connected. This happens after ConnectionInfo so that
		// everyone can look up their name etc.
		//
		GameSystem?.OnConnected( source );
		if ( !IsCurrentPeerHandshake( Connection.ChannelState.Welcome ) ) return;

		source.SendMessage( output );

		// Now, so everyone knows them before anything they send is passed on
		SendTableUpdates();
	}

	async Task On_Handshake_Welcome( Welcome msg, Connection source, Guid msgId )
	{
		if ( !source.IsHost )
			return;

		if ( Connection.Local is not LocalConnection local )
			throw new UnauthorizedAccessException();

		if ( msg.HandshakeId != Connection.Local.HandshakeId )
			return;

		// The tables come first, and on a restarted handshake the connection table we already have says we're welcome
		if ( Connection.Local.State is not (Connection.ChannelState.LoadingServerInformation or Connection.ChannelState.Welcome) )
			throw new UnauthorizedAccessException();

		Connection.Local.State = Connection.ChannelState.Welcome;
		OnLetIn();

		log.Trace( "Welcome!" );

		bool IsWaitingForTables() => IsCurrentClientHandshake( source, local, msg.HandshakeId )
			&& local.State == Connection.ChannelState.Welcome;

		if ( !IsWaitingForTables() || IGameInstanceDll.Current is not { } instance ) return;
		LoadingScreen.Title = "Loading Network Tables";
		var tablesLoaded = await instance.LoadNetworkTables( this );
		if ( !IsWaitingForTables() ) return;
		if ( !tablesLoaded )
		{
			// code archive compile failed or something
			Networking.Disconnect();
			return;
		}

		// Only read a scene already registered locally. The peer never supplies a path.
		var file = msg.SceneResource == 0 ? null : Game.Resources.GetByIdLong<SceneFile>( msg.SceneResource );
		var read = SnapshotBaseline.Reader( file );
		var baseline = read is null ? null : SnapshotReaders.StartNew( read );

		LoadingScreen.Title = "Init Game System";
		await InitializeGameSystemAsync();
		if ( !IsWaitingForTables() ) return;
		var prepared = baseline is null ? null : await baseline;
		if ( !IsWaitingForTables() ) return;

		log.Trace( $"Game Network System: {GameSystem}" );

		//
		// Here would be a goodish place to send a bunch of CRC's of the loaded state, so
		// the server can compare and reject if we're loading assemblies wrong (cheater)
		//
		LoadingScreen.Title = "Fetching Snapshot";

		local.State = Connection.ChannelState.MountVPKs;

		var output = new RequestInitialSnapshot();

		source.JoinBaseline = prepared;
		output.SceneBaseline = source.JoinBaseline?.Hash ?? 0;
		output.HandshakeId = msg.HandshakeId;
		output.UserData = UserInfo.Local.UserData;

		source.SendMessage( output );
	}

	Task On_Handshake_RequestSnapshot( RequestInitialSnapshot msg, Connection source, Guid msgId )
	{
		if ( !IsHost || source.IsHost )
			return Task.CompletedTask;

		if ( msg.HandshakeId != source.HandshakeId )
			return Task.CompletedTask;

		if ( source.State != Connection.ChannelState.Welcome )
		{
			source.Kick( $"Invalid Handshake State {source.State}" );
			Log.Info( $"Kicking {source.Name} [{source.SteamId}] Invalid Handshake State {source.State}" );
			return Task.CompletedTask;
		}

		if ( msg.UserData is not null )
		{
			source.UpdateUserData( msg.UserData );
		}

		source.State = Connection.ChannelState.Snapshot;

		log.Trace( $"[{this}] Requesting a snapshot" );

		SendSnapshotWhenSeen( source, msg.SceneBaseline );
		return Task.CompletedTask;
	}

	Task _mountingVPKs = Task.CompletedTask;

	/// <summary>
	/// What the host has mounted, sent right before our snapshot, which can use what's in them.
	/// </summary>
	Task On_Handshake_MountedVPKs( MountedVPKsResponse msg, Connection source, Guid msgId )
	{
		if ( !source.IsHost || IsHost || GameSystem is null )
			return Task.CompletedTask;

		var local = Connection.Local;
		if ( local is null || !IsCurrentClientHandshake( source, local, msg.HandshakeId )
			|| _joinStage != JoinStage.AwaitingSnapshot )
			return Task.CompletedTask;

		_mountingVPKs = GameSystem.MountVPKs( source, msg );
		return _mountingVPKs;
	}

	internal async Task On_Handshake_Snapshot( InitialSnapshotResponse msg, Connection source, Guid msgId )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.Snapshot, msg );
		Sandbox.Diagnostics.DevTools.NetworkLog.Message( Sandbox.Diagnostics.DevTools.NetworkLog.Kind.Snapshot, "SceneSnapshot", msg, false, source );

		bool IsCurrentHost() => Networking.System == this && HostConnection == source && !IsDisconnecting && !IsDisconnected;

		if ( !source.IsHost || !IsCurrentHost() )
			return;

		var local = Connection.Local;
		if ( local is null )
			throw new UnauthorizedAccessException();

		var handshakeId = msg.HandshakeId;
		if ( handshakeId != local.HandshakeId )
			return;

		// Our state comes from the host's connection table too, which can be a step behind or ahead of the handshake
		if ( local.State is not (Connection.ChannelState.Welcome or Connection.ChannelState.MountVPKs or Connection.ChannelState.Snapshot) || _joinStage == JoinStage.Loading )
			throw new UnauthorizedAccessException();

		_joinStage = JoinStage.Loading;
		local.State = Connection.ChannelState.Snapshot;

		// Scene loading can outlive a disconnect, a host change or a restarted handshake.
		bool IsCurrentSnapshot() => IsCurrentClientHandshake( source, local, handshakeId )
			&& local.State == Connection.ChannelState.Snapshot;

		Log.Trace( $"[{this}] Got a snapshot" );

		if ( LoadingScreen.IsVisible )
		{
			LoadingScreen.Title = "Loading Snapshot";
			await FrameStartWaiters.Next();
		}

		if ( !IsCurrentSnapshot() )
			return;

		//
		// Spawn the scene, which could also lead to calling OnStart, OnEnable on components
		// which might create new network instances. So from this point we should be considered
		// live in the game.
		//
		if ( GameSystem is { } gameSystem )
		{
			try
			{
				await _mountingVPKs;
				if ( !IsCurrentSnapshot() ) return;

				// A package the host started using while we were joining can be in the snapshot already
				await WaitForHeldMessages();
				if ( !IsCurrentSnapshot() ) return;

				await gameSystem.LoadInitialSnapshotAsync( msg.Snapshot, IsCurrentSnapshot );
			}
			catch ( OperationCanceledException ) when ( !IsCurrentSnapshot() )
			{
				return;
			}
			catch ( DisconnectException ) when ( IsCurrentSnapshot() )
			{
				// disconnects with its reason - see ExceptionWrapAsync
				throw;
			}
			catch ( Exception e )
			{
				Log.Error( e );

				if ( IsCurrentSnapshot() )
				{
					IGameInstanceDll.Current.Disconnect( "Error Deserializing Snapshot" );
				}

				return;
			}
		}

		if ( !IsCurrentSnapshot() )
			return;

		Log.Trace( $"[{this}] Finished loading snapshot" );

		var output = new ClientReady
		{
			HandshakeId = handshakeId
		};

		source.SendMessage( output );
	}

	Task On_Handshake_ClientReady( ClientReady msg, Connection source, Guid msgId )
	{
		if ( !IsHost || source.IsHost )
			return Task.CompletedTask;

		if ( msg.HandshakeId != source.HandshakeId )
			return Task.CompletedTask;

		Log.Trace( $"[{this}] Client is ready" );

		if ( source.State != Connection.ChannelState.Snapshot )
		{
			source.Kick( $"Invalid Handshake State {source.State}" );
			Log.Info( $"Kicking {source.Name} [{source.SteamId}] Invalid Handshake State {source.State}" );
			return Task.CompletedTask;
		}

		// The full account is for net_debug, a join that fails always gets it
		var took = Networking.Debug ? DescribeJoin( source ) : $"{System.Diagnostics.Stopwatch.GetElapsedTime( source.JoinStarted ).TotalSeconds:0.0}s";
		Log.Info( $"{source.Name} [{source.SteamId}] joined in {took}" );

		source.State = Connection.ChannelState.Connected;
		Sandbox.Diagnostics.DevTools.NetworkLog.Session( "Peer joined", source );

		//
		// Tell game this guy is fully active.
		//
		GameSystem?.OnJoined( source );

		var output = new Activate();
		output.HandshakeId = msg.HandshakeId;

		source.SendMessage( output );

		Log.Info( $"{source.Name} [{source.SteamId}] is connected" );

		return Task.CompletedTask;
	}

	Task On_Handshake_Restart( RestartHandshakeMsg msg, Connection source, Guid msgId )
	{
		if ( !IsHost || source.IsHost )
			return Task.CompletedTask;

		StartHandshake( source );

		return Task.CompletedTask;
	}

	/// <summary>
	/// The host lets us wait and says for what.
	/// </summary>
	void On_JoinStatus( JoinStatusMsg msg, Connection source, Guid msgId )
	{
		if ( !source.IsHost || Connection.Local is not { State: Connection.ChannelState.LoadingServerInformation } local || msg.HandshakeId != local.HandshakeId )
			return;

		IsHeldByHost = true;
		LoadingScreen.IsWaiting = true;
		LoadingScreen.Title = (msg.Title ?? "").Truncate( MaxJoinStatusLength );
		LoadingScreen.Subtitle = (msg.Detail ?? "").Truncate( MaxJoinStatusLength );
	}

	/// <summary>
	/// The host lets us wait before it decides whether we get in, see <see cref="Component.INetworkListener.OnConnecting"/>.
	/// </summary>
	internal bool IsHeldByHost { get; private set; }

	void OnLetIn()
	{
		if ( !IsHeldByHost ) return;

		IsHeldByHost = false;
		LoadingScreen.IsWaiting = false;
		LoadingScreen.Subtitle = "";
	}

	const int MaxJoinStatusLength = 200;

	Task On_Kick( KickMsg msg, Connection source, Guid msgId )
	{
		if ( !source.IsHost )
		{
			// Conna: only the host can kick us.
			return Task.CompletedTask;
		}

		FailureReason = IsBadPassword( msg.Reason ) ? "Wrong password." : $"Kicked from server.\n\nReason: {msg.Reason}";
		Api.Activity.SetExitReason( "kicked", msg.Reason );
		IGameInstanceDll.Current.Disconnect( FailureReason );
		return Task.CompletedTask;
	}

	/// <summary>
	/// A host let us in. A new one only hears it from us, see <see cref="HostResyncDoneMsg"/>.
	/// </summary>
	bool _activated;

	Task On_Handshake_Activate( Activate msg, Connection source, Guid msgId )
	{
		if ( !source.IsHost )
			return Task.CompletedTask;

		if ( Connection.Local is null )
			throw new UnauthorizedAccessException();

		if ( msg.HandshakeId != Connection.Local.HandshakeId )
			return Task.CompletedTask;

		if ( Application.IsEditor )
		{
			IToolsDll.Current?.SetPlaying();
		}

		Log.Trace( $"[{this}] I am spawning into the game!" );
		LoadingScreen.IsVisible = false;
		Api.Activity.LoadFinished();

		Connection.Local.State = Connection.ChannelState.Connected;
		source.JoinBaseline = null;
		_joinStage = JoinStage.None;
		_activated = true;
		Sandbox.Diagnostics.DevTools.NetworkLog.Session( "Joined", source, starts: true );
		source.State = Connection.ChannelState.Connected;

		// Before the party sees we're in and follows
		InviteParty();

		return Task.CompletedTask;
	}
}
