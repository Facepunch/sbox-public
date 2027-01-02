using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Utility;
using Sentry;
using Sandbox.SteamApi;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Global manager to hold and tick the singleton instance of NetworkSystem.
/// </summary>
[Expose]
public static partial class Networking
{
	internal const int ReceiveBatchSize = 32;

	/// <summary>
	/// The current network session, or null. Setting one wakes the network thread, which sleeps while there's none.
	/// </summary>
	internal static NetworkSystem System
	{
		get => _system;
		set
		{
			_system = value;
			if ( value is not null ) _systemSet.Set();
		}
	}

	static NetworkSystem _system;

	[ConVar( "net_max_outgoing", ConVarFlags.Protected, Help = "Maximum outgoing messages to send per tick. 0 = unlimited." )]
	internal static int MaxOutgoingMessagesPerTick { get; set; } = 1024;

	[ConVar( "net_max_incoming", ConVarFlags.Protected, Help = "Maximum incoming messages to receive per tick. 0 = unlimited." )]
	internal static int ReceiveBatchSizePerTick { get; set; } = 1024;

	[ConVar( "net_allow_local", ConVarFlags.Protected, Help = "Allow loopback connections for multi-instance testing on one machine (P2P-like)." )]
	internal static bool AllowLocal { get; set; } = false;

	[ConVar( "net_local_port", ConVarFlags.Protected, Help = "Loopback port local game instances use to join a host on this machine. Change it if Windows has reserved the default." )]
	internal static int LocalPort { get; set; } = 55333;

	[ConVar( "net_host_handoff_timeout", ConVarFlags.Protected, Help = "How long a leaving host waits for the new host to acknowledge the handoff, in seconds." )]
	internal static float HostHandoffTimeout { get; set; } = 3f;

	[ConVar( "net_host_migration_timeout", ConVarFlags.Protected, Help = "How long a client waits for the new host to show up before giving up, in seconds." )]
	internal static float HostMigrationTimeout { get; set; } = 15f;

	/// <summary>
	/// Seconds without hearing from the other end before a connection times out.
	/// </summary>
	internal const int ConnectionTimeout = 120;

	/// <summary>
	/// Seconds a client goes without hearing from the host's game before it disconnects.
	/// </summary>
	internal const int HostTimeout = 60;

	/// <summary>
	/// How long to wait without hearing from the host before we show a "connection problem" warning.
	/// </summary>
	internal const float ConnectionProblemTime = 4f;

	internal static Dictionary<string, string> ServerData { get; set; } = new();

	/// <summary>
	/// Set data about the current server or lobby. Other players can query this
	/// when searching for a game. Note: for now, try to keep the key and value as short
	/// as possible, Steam enforce a character limit on server tags, so it could be possible
	/// to reach that limit when running a Dedicated Server. In the future we'll store this
	/// stuff on our backend, so that won't be a problem.
	/// </summary>
	public static void SetData( string key, string value )
	{
		ServerData[key] = value;

		if ( !IsHost || System is null )
			return;

		foreach ( var s in System.Sockets )
		{
			s.SetData( key, value );
		}

		var msg = new ServerDataMsg { Name = key, Value = value };
		System.Broadcast( msg, Connection.ChannelState.Welcome );
	}

	/// <summary>
	/// Get data about the current server or lobby. This data can be used for filtering
	/// when querying lobbies.
	/// </summary>
	public static string GetData( string key, string defaultValue = "" )
	{
		return ServerData.GetValueOrDefault( key, defaultValue );
	}

	private static string _serverName;
	private static string _mapName;

	/// <summary>
	/// The name of the server you are currently connected to.
	/// </summary>
	public static string ServerName
	{
		get => _serverName;
		set
		{
			if ( _serverName == value )
				return;

			_serverName = value;

			if ( !IsHost || System is null )
				return;

			foreach ( var s in System.Sockets )
			{
				s.SetServerName( value );
			}

			var msg = new ServerNameMsg { Name = value };
			System.Broadcast( msg, Connection.ChannelState.Welcome );
		}
	}

	/// <summary>
	/// The name of the map being used on the server you're connected to.
	/// </summary>
	public static string MapName
	{
		get => _mapName;
		internal set
		{
			if ( _mapName == value )
				return;

			_mapName = value;

			if ( !IsHost || System is null )
				return;

			var msg = new MapNameMsg { Name = value };
			System.Broadcast( msg, Connection.ChannelState.Welcome );
		}
	}

	/// <summary>
	/// The maximum number of players allowed on the server you're connected to.
	/// </summary>
	public static int MaxPlayers { get; internal set; }

	/// <summary>
	/// Is the current server running on a dedicated server.
	/// </summary>
	public static bool IsDedicatedServer { get; internal set; }

	/// <summary>
	/// The last connection string used to connect to a server.
	/// </summary>
	internal static string LastConnectionString { get; set; }

	[ConVar( "net_debug", ConVarFlags.Protected )]
	internal static bool Debug { get; set; }

	[ConVar( "net_hide_address", ConVarFlags.Protected )]
	internal static bool HideAddress { get; set; } = true;

	[ConVar( "net_game_server_token", ConVarFlags.Protected )]
	internal static string GameServerToken { get; set; } = string.Empty;

	static string _serverPassword = "";

	/// <summary>
	/// The password players need to join the server or lobby we host, unless <see cref="LobbyConfig.Password"/>
	/// gives it one. Setting it while hosting changes the game's password.
	/// </summary>
	[ConVar( "sv_password", ConVarFlags.Protected, Help = "Server password for entry into multiplayer games" )]
	internal static string ServerPassword
	{
		get => _serverPassword;
		set
		{
			_serverPassword = value ?? "";

			if ( System is { IsHost: true } system )
			{
				system.SetPassword( _serverPassword );
			}
		}
	}

	/// <summary>
	/// The password we send to servers that ask for one.
	/// </summary>
	[ConVar( "password", ConVarFlags.Protected, Help = "Current server access password" )]
	internal static string Password { get; set; } = "";

	[ConVar( "net_interp_time", ConVarFlags.Protected, Help = "Interpolation time in seconds, 0 to adapt to each connection" )]
	internal static float InterpolationTimeOverride { get; set; }

	/// <summary>
	/// Interpolation reads this far back. <see cref="SnapshotClock"/> shifts sample times
	/// to apply each sender's frame and fixed-step delays.
	/// </summary>
	internal static float InterpolationTime => InterpolationTimeOverride > 0 ? InterpolationTimeOverride : 2f / UpdateRate;

	/// <summary>
	/// How many times a second the host sends snapshots and clients send their ticks. Set on the server, clients use the host's.
	/// </summary>
	[ConVar( "net_update_rate", ConVarFlags.Replicated | ConVarFlags.Protected, Min = 1, Max = 500, Help = "Network updates per second, set by the host and used by every client" )]
	internal static float UpdateRateVar { get; set; } = DefaultUpdateRate;

	internal const float DefaultUpdateRate = 30;

	/// <summary>
	/// <see cref="UpdateRateVar"/> as of this frame. A client's read goes through the replicated table, too slow for every
	/// object, so it's read once a frame by <see cref="RefreshUpdateRate"/>.
	/// </summary>
	internal static float UpdateRate { get; private set; } = DefaultUpdateRate;

	internal static void RefreshUpdateRate() => UpdateRate = UpdateRateVar.Clamp( 1, 500 );

	[ConVar( "net_fakepacketloss", ConVarFlags.Protected | ConVarFlags.Cheat, Help = "Simulate packet loss in %" )]
	internal static int FakePacketLoss { get; set; } = 0;

	[ConVar( "net_fakelag", ConVarFlags.Protected | ConVarFlags.Cheat, Help = "Simulate latency in ms" )]
	internal static int FakeLag { get; set; } = 0;

	[ConVar( "net_send_rate", ConVarFlags.Protected, Help = "Default Steam send rate per connection in KiB/s." )]
	internal static int SendRate { get; set; } = 5120;

	[ConVar( "net_send_rate_sdr", ConVarFlags.Protected, Help = "Maximum send rate in KiB/s for Steam sockets using Steam Datagram Relay." )]
	internal static int SendRateSdr { get; set; } = 1024;

	[ConVar( "net_query_port", ConVarFlags.Protected )]
	internal static int QueryPort { get; set; } = 27016;

	[ConCmd( "hostname", ConVarFlags.Protected | ConVarFlags.Admin )]
	private static void SetHostname( string name )
	{
		ServerName = name;
	}

	[ConVar( "port", ConVarFlags.Protected )]
	internal static int Port { get; set; } = 27015;

	[ConVar( "maxplayers", ConVarFlags.Protected, Min = 0, Help = "Player limit when starting a dedicated server. 0 uses the game's setting." )]
	internal static int MaxPlayersOverride { get; set; }

	[ConCmd( "kick", ConVarFlags.Protected )]
	private static void Kick( string id, string reason = "" )
	{
		if ( !IsHost )
		{
			Log.Warning( "You need to be the host to kick other players!" );
			return;
		}

		if ( string.IsNullOrWhiteSpace( id ) )
		{
			Log.Warning( "Usage: kick <steam id or name> [reason]" );
			return;
		}

		var players = Connection.All.Where( c => c != Connection.Local );
		var matches = FindKickTargets( players, id, c => c.SteamId.ToString(), c => c.DisplayName );

		if ( matches.Count == 0 )
		{
			Log.Warning( "Unable to find a matching connection with that Steam Id or Display Name!" );
			return;
		}

		if ( matches.Count > 1 )
		{
			Log.Warning( $"\"{id}\" matches {matches.Count} players, kick one by Steam Id: {string.Join( ", ", matches.Select( c => $"{c.DisplayName} ({c.SteamId})" ) )}" );
			return;
		}

		matches[0].Kick( reason );
	}

	/// <summary>
	/// Who <c>kick</c> means by <paramref name="id"/>: a Steam Id, else a whole name, else part of a name
	/// (names ignore case). More than one result means it's ambiguous.
	/// </summary>
	internal static List<T> FindKickTargets<T>( IEnumerable<T> candidates, string id, Func<T, string> steamId, Func<T, string> name )
	{
		var list = candidates.ToList();

		var bySteamId = list.Where( c => steamId( c ) == id ).ToList();
		if ( bySteamId.Count > 0 ) return bySteamId;

		var byName = list.Where( c => string.Equals( name( c ), id, StringComparison.OrdinalIgnoreCase ) ).ToList();
		if ( byName.Count > 0 ) return byName;

		return list.Where( c => name( c )?.Contains( id, StringComparison.OrdinalIgnoreCase ) == true ).ToList();
	}

	/// <summary>
	/// Get the latest host stats such as bandwidth used and the current frame rate.
	/// </summary>
	public static HostStats HostStats => System?.HostStats ?? default;

	// Wire-level network stats for this machine, aggregated across all non-local connections.
	// Post-compression, post-framing bytes as reported by the transport layer.
	internal static ConnectionStats LocalStats { get; private set; }

	/// <summary>
	/// True if we can be considered the host of this session. Either we're not connected to a server, or we are host of a server.
	/// </summary>
	public static bool IsHost => System is null || System.IsHost;

	/// <summary>
	/// True if we're currently connected to a server, and we are not the host
	/// </summary>
	public static bool IsClient => System is not null && System.IsClient;

	/// <summary>
	/// True if we're currently connecting to the server
	/// </summary>
	public static bool IsConnecting => System?.IsConnecting ?? false;

	static int _joinsStarting;

	/// <summary>
	/// Joining someone else's game: from the moment the join starts, finding a Steam lobby included, until the game
	/// it joins is loaded, or the join fails. Loading another game meanwhile would leave the session.
	/// </summary>
	internal static bool IsJoining => Volatile.Read( ref _joinsStarting ) > 0 || (IsClient && !Game.InGame);

	/// <summary>
	/// A join is starting, before there's a <see cref="System"/> to show for it. Taken synchronously, before the
	/// first await, so nothing sees a gap.
	/// </summary>
	internal static DisposeAction JoinScope()
	{
		Interlocked.Increment( ref _joinsStarting );
		return new DisposeAction( () => Interlocked.Decrement( ref _joinsStarting ) );
	}

	/// <summary>
	/// True if we're currently connecting to the server
	/// </summary>
	public static bool IsActive => System is not null;

	/// <summary>
	/// True if we're currently disconnecting from the server
	/// </summary>
	internal static bool IsDisconnecting => System is not null && System.IsDisconnecting;

	/// <summary>
	/// The connection of the current network host.
	/// </summary>
	[Obsolete( "Moved to Connection.Host" )]
	public static Connection HostConnection => Connection.Host;

	/// <summary>
	/// A list of connections that are currently on this server. If you're not on a server
	/// this will return only one connection (Connection.Local). Some games restrict the 
	/// connection list - in which case you will get an empty list.
	/// </summary>
	[Obsolete( "Moved to Connection.All" )]
	public static IReadOnlyList<Connection> Connections => Connection.All;

	internal static void Bootstrap()
	{
		if ( SteamNative.NetworkingSockets.Initialize( ConnectionTimeout, Application.IsDedicatedServer ) )
		{
			Log.Info( "Bootstrap Networking..." );
			_appliedNetworkConditions = null;
			_appliedSendRate = null;
			_appliedDebug = null;
		}
	}

	/// <summary>
	/// Internally update the server name without propagating to sockets.
	/// </summary>
	/// <param name="name"></param>
	internal static void UpdateServerName( string name )
	{
		_serverName = name;
	}

	/// <summary>
	/// Get the status of our connection to the Steam Datagram Relay service.
	/// </summary>
	/// <returns></returns>
	internal static SteamNetworkingAvailability GetSteamRelayStatus( out string debugMsg )
	{
		return SteamNative.NetworkingUtils.GetRelayNetworkStatus( out debugMsg );
	}

	/// <summary>
	/// Reset any static members to their defaults or clear them.
	/// </summary>
	internal static void Reset()
	{
		MaxPlayers = 0;
		IsDedicatedServer = false;
		ServerData.Clear();
		LocalStats = default;
	}

	private static (int Latency, int Loss)? _appliedNetworkConditions;

	private static void UpdateFakeLag()
	{
		var conditions = (FakeLag, FakePacketLoss);
		if ( _appliedNetworkConditions != conditions && SteamNative.NetworkingUtils.SetSimulatedNetworkConditions( FakeLag, FakePacketLoss ) )
			_appliedNetworkConditions = conditions;
	}

	private static int? _appliedSendRate;

	internal static int SendRateBytes => Math.Clamp( SendRate, 64, 1024 * 1024 ) * 1024;
	internal static int SendRateSdrBytes => Math.Min( SendRateBytes, Math.Clamp( SendRateSdr, 64, 1024 * 1024 ) * 1024 );

	private static void UpdateSendRate()
	{
		var rate = SendRateBytes;
		if ( _appliedSendRate != rate && SteamNative.NetworkingUtils.SetSendRate( rate ) )
			_appliedSendRate = rate;
	}

	private static bool? _appliedDebug;

	private static void UpdateDebugOutput()
	{
		if ( _appliedDebug == Debug || !SteamNative.NetworkingSockets.IsAvailable() )
			return;

		SteamNative.NetworkingUtils.SetDebugOutputEnabled( Debug );
		_appliedDebug = Debug;
	}

	/// <summary>
	/// Aggregate wire stats across all active non-local connections, expose them via
	/// <see cref="LocalStats"/>, and feed them into the performance telemetry pipeline
	/// so they appear in activity updates alongside frametime and render stats.
	/// </summary>
	private static void UpdateLocalStats()
	{
		if ( System is null )
		{
			LocalStats = default;
			return;
		}

		var totalIn = 0f;
		var totalOut = 0f;
		var totalPing = 0;
		var connectionCount = 0;

		// Iterate System.Connections (real wire connections in the NetworkSystem) rather than
		// Connection.All, which allocates and includes mock ConnectionInfo entries with zero stats.
		foreach ( var c in System.Connections )
		{
			// Don't try to count connections that aren't authenticated yet, Steam stats calls are blocking until fully authed
			if ( c.State < Connection.ChannelState.Welcome )
				continue;

			var s = c.Stats;
			totalIn += s.InBytesPerSecond;
			totalOut += s.OutBytesPerSecond;
			totalPing += s.Ping;
			connectionCount++;
		}

		LocalStats = new ConnectionStats( "local" )
		{
			InBytesPerSecond = totalIn,
			OutBytesPerSecond = totalOut,
			// Average ping across real wire connections; on a client this is just the host ping
			Ping = connectionCount > 0 ? totalPing / connectionCount : 0,
		};
	}

	internal static void PreFrameTick()
	{
		UpdateFakeLag();
		UpdateSendRate();
		UpdateDebugOutput();

		try
		{
			System?.Tick();
			System?.SendTableUpdates();
			System?.SendHeartbeat();
			System?.SendHostStats();
			UpdateLocalStats();
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		// What we passed on for others, acknowledgements and the rest
		SendQueuedNow();
	}

	internal static void PostFrameTick()
	{
		try
		{
			System?.SendTableUpdates();
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		// The frame's snapshots and calls
		SendQueuedNow();
	}

	[Obsolete( "Moved to Connection.Find" )]
	public static Connection FindConnection( Guid id ) => Connection.Find( id );

	/// <summary>
	/// Try to join the best lobby. Return true on success.
	/// Dedicated servers missing both revision and mapident are tried last and require
	/// a player query reply. Waiting for these replies can take up to five extra seconds.
	/// </summary>
	public static async Task<bool> JoinBestLobby( string ident )
	{
		var lobbies = await QueryPublicLobbies( ident );

		//
		// try to join most populated with the fewest historic hosts
		//
		var checks = Services.ServerPlayerChecks.Shared;
		var ordered = lobbies.OrderBy( checks.Failed )
			.ThenBy( x => x.JoinOrder )
			.ThenByDescending( x => x.Members - x.Get( "hostcount" ).ToInt( 0 ) );
		await foreach ( var lobby in checks.QuickPlayCandidates( ordered ) )
		{
			Log.Info( $"Trying to connect to {lobby.LobbyId} ({lobby.Name}).." );
			if ( await TryConnectSteamId( lobby.LobbyId ) )
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// When creating a lobby from the editor, we'll use this override for the lobby privacy.
	/// </summary>
	internal static LobbyPrivacy EditorLobbyPrivacy { get; set; } = LobbyPrivacy.Private;

	/// <summary>
	/// Resolves the effective lobby privacy, applying the editor's lobby privacy setting when running in the editor.
	/// </summary>
	internal static LobbyPrivacy ResolveEditorLobbyPrivacy( LobbyPrivacy requested, LobbyPrivacy editorPrivacy, bool isEditor, out bool overridden )
	{
		if ( isEditor )
		{
			overridden = requested != editorPrivacy;
			return editorPrivacy;
		}

		overridden = false;
		return requested;
	}

	private static CancellationTokenSource lobbyCts;

	/// <summary>
	/// Will create a new lobby with the specified <see cref="LobbyConfig"/> to
	/// customize the lobby further.
	/// </summary>
	public static void CreateLobby( LobbyConfig config )
	{
		// Let's not make a lobby if we're in the editor, and we're not playing a game.
		// Editor tools could call this, and we don't want a lingering lobby.
		if ( Application.IsEditor && !Game.IsPlaying )
			throw new UnauthorizedAccessException( "Unable to create a lobby outside of a game" );

		// If this game can only be hosted on a Dedicated Server, ensure that we are one. We'll allow
		// the Editor to host a lobby as well, though, for testing and development purposes.
		var launchMode = Application.GamePackage?.GetCachedMeta( "LaunchMode", "default" ).ToLower();

		if ( launchMode == "dedicatedserveronly" && !Application.IsDedicatedServer && !Application.IsEditor )
			throw new UnauthorizedAccessException( "This game can only be hosted on a Dedicated Server" );

		if ( IsActive )
			return;

		// The editor can resume scene play after a canceled join has unloaded the local game.
		if ( Application.IsEditor && EngineFileSystem.ProjectSettings is null )
		{
			Log.Warning( "Unable to host a lobby until the editor has loaded the game's project settings." );
			return;
		}

		lobbyCts?.Cancel();
		lobbyCts = new();

		//
		// Did the menu want to override the lobby's max players?
		//
		if ( LaunchArguments.MaxPlayers > 0 )
		{
			config.MaxPlayers = LaunchArguments.MaxPlayers;
		}

		//
		// Did the menu want to override the lobby's name?
		//
		if ( !string.IsNullOrEmpty( LaunchArguments.ServerName ) )
		{
			config.Name = LaunchArguments.ServerName;
		}

		//
		// Did the menu give it a password?
		//
		if ( !string.IsNullOrEmpty( LaunchArguments.Password ) )
		{
			config.Password = LaunchArguments.Password;
		}

		//
		// Did the menu ask for a privacy mode? The more private of it and the game's own wins
		//
		config.Privacy = LaunchArguments.ResolvePrivacy( config.Privacy );

		_ = CreateLobbyAsync( config, lobbyCts.Token );
	}

	/// <summary>
	/// Will create a new lobby.
	/// </summary>
	[Obsolete( "Use CreateLobby( LobbyConfig )" )]
	public static void CreateLobby()
	{
		var config = new LobbyConfig
		{
			MaxPlayers = Application.GamePackage?.GetCachedMeta( "MaxPlayers", 32 ) ?? 32
		};

		CreateLobby( config );
	}

	static async Task<bool> CreateDedicatedServer( LobbyConfig config, CancellationToken token = default )
	{
		if ( MaxPlayersOverride > 0 )
			config.MaxPlayers = MaxPlayersOverride;

		lock ( NetworkThreadLock )
		{
			var net = new NetworkSystem( "server", Engine.IGameInstanceDll.Current.TypeLibrary )
			{
				Config = config
			};

			System = net;
			System.InitializeHost();
		}

		var success = await DedicatedServer.Start( config );
		if ( !success )
		{
			// Currently we shutdown the server if we fail to start the lobby, however lets clean up just incase.
			lock ( NetworkThreadLock )
			{
				System = null;
			}
			return false;
		}

		lock ( NetworkThreadLock )
		{
			System.AddSocket( DedicatedServer.IpSocket );
			System.AddSocket( DedicatedServer.IdSocket );

			if ( AllowLocal )
			{
				System.AddSocket( new TcpSocket( "127.0.0.1", LocalPort ) );
			}

			if ( token.IsCancellationRequested )
				return false;

			Log.Info( $"Server started! (SteamID: {SteamNative.GameServer.GetSteamId()})" );
			if ( !HideAddress )
			{
				var publicIp = SteamNative.GameServer.GetPublicIP();
				Log.Info( $"\tPublic IP is {(string.IsNullOrEmpty( publicIp ) ? "unknown" : $"{publicIp}:{Port}")}" );
			}

			return true;
		}
	}

	static async Task<bool> CreateLobbyAsync( LobbyConfig config, CancellationToken token = default )
	{
		if ( IsActive )
			return false;

		var requestedPrivacy = config.Privacy;
		config.Privacy = ResolveEditorLobbyPrivacy( requestedPrivacy, EditorLobbyPrivacy, Application.IsEditor, out var privacyOverridden );
		if ( privacyOverridden )
		{
			Log.Warning( $"Editor lobby privacy override replaced requested {requestedPrivacy} with {config.Privacy}. Change Lobby Privacy in the editor viewport Network toolbar to adjust this." );
		}

		if ( Application.IsDedicatedServer )
		{
			return await CreateDedicatedServer( config, token );
		}

		var net = new NetworkSystem( "lobbyhost", Engine.IGameInstanceDll.Current.TypeLibrary )
		{
			Config = config
		};

		lock ( NetworkThreadLock )
		{
			System = net;
			net.InitializeHost();
		}

		if ( Engine.IToolsDll.Current is not null )
		{
			await Engine.IToolsDll.Current.OnInitializeHost();
		}

		if ( token.IsCancellationRequested )
			return false;

		var socket = await SteamLobbySocket.Create( config );
		if ( socket is null )
		{
			if ( token.IsCancellationRequested )
				return false;

			await DisconnectAfterLoad( ActiveSceneLoad(), token );
			return false;
		}

		if ( token.IsCancellationRequested )
		{
			socket.Dispose();
			return false;
		}

		net.AddSocket( socket );
		AddLocalListenSocket( net );

		return true;
	}

	/// <summary>
	/// The load the active scene is in the middle of, or null. The host joins the game it hosts at a load's end
	/// (<see cref="GameNetworkSystem.OnLoadedScene"/>), which is where a game spawns its player.
	/// </summary>
	static Task ActiveSceneLoad() => Game.ActiveScene is { } scene && scene.IsValid() && scene.IsLoading ? scene.WaitForLoading() : null;

	/// <summary>
	/// Disconnect after a lobby that couldn't be made, once <paramref name="load"/> (the active scene's, if it's loading) is
	/// over. The host joins at the load's end: a lobby failing after the load leaves the host's player in the game, but
	/// disconnecting during the load meant the host never joined and no player spawned. Which comes first is a race between
	/// the lobby's answer and the map's load. Nothing happens if another lobby or a disconnect came meanwhile (<paramref name="token"/>).
	/// </summary>
	internal static async Task DisconnectAfterLoad( Task load, CancellationToken token )
	{
		if ( load is not null ) await Task.WhenAny( load );
		if ( token.IsCancellationRequested ) return;

		Disconnect();
	}

	/// <summary>
	/// Listen on loopback so local instances can join us.
	/// </summary>
	internal static void AddLocalListenSocket( NetworkSystem net )
	{
		if ( !Application.IsEditor && !Application.IsStandalone && !Application.IsJoinLocal )
			return;

		if ( net.Sockets.Any( s => s is TcpSocket ) )
			return;

		net.AddSocket( new TcpSocket( "127.0.0.1", LocalPort ) );
	}

	/// <summary>
	/// Disconnect from current multiplayer session. If we're the host, the game is handed
	/// to another player first.
	/// </summary>
	public static void Disconnect()
	{
		Disconnect( true );
	}

	internal static void Disconnect( bool handoffHost )
	{
		lobbyCts?.Cancel();
		lobbyCts = null;

		// Joining starts by leaving the last session, even when there isn't one, and a join that fails is left the same way
		LoadingScreen.EndJoin();

		if ( System is null ) return;

		if ( handoffHost )
		{
			HandoffHost();
		}

		lock ( NetworkThreadLock )
		{
			// Send any remaining messages
			System.ProcessMessagesInThread();

			SentrySdk.AddBreadcrumb( $"Disconnected from {System}", "network.disconnect" );

			System.Disconnect();
			System = null;
			IsDedicatedServer = false;

			DedicatedServer.Hide();
		}
	}

	/// <summary>
	/// Hand the game to a successor before the scene goes. Blocks the main thread with a
	/// <see cref="HostHandoffTimeout"/> polling budget; capture and message handling can exceed it.
	/// </summary>
	static void HandoffHost()
	{
		var system = System;
		if ( system is null || !system.IsHost ) return;

		lock ( NetworkThreadLock )
		{
			if ( !system.BeginHostHandoff() ) return;
		}

		var timer = Stopwatch.StartNew();

		while ( timer.Elapsed.TotalSeconds < HostHandoffTimeout )
		{
			lock ( NetworkThreadLock )
			{
				system.ProcessMessagesInThread();

				if ( system.PumpHostHandoff() )
				{
					Log.Info( $"Host handoff acknowledged in {timer.ElapsedMilliseconds}ms" );
					return;
				}
			}

			Thread.Sleep( 5 );
		}

		Log.Warning( "Host handoff was not acknowledged in time" );
	}

	internal static IDisposable DisconnectScope()
	{
		if ( System is null ) return default;

		// Hand off now, while the scene still exists
		HandoffHost();

		System.IsDisconnecting = true;

		return new DisposeAction( () =>
		{
			System?.IsDisconnecting = false;
			Disconnect();
		} );
	}

	public static void Connect( ulong steamid ) => Connect( steamid.ToString() );

	/// <summary>
	/// Will try to determine the right method for connection, and then try to connect.
	/// </summary>
	public static void Connect( string target )
	{
		_ = TryConnect( target );
	}

	/// <summary>
	/// Leave the previous session before connecting. Platform games unload their package too;
	/// standalone games keep the package that their handshake expects to already be loaded.
	/// </summary>
	static void LeaveCurrentGame()
	{
		// Standalone joins reuse the loaded package: their handshake does not load it again.
		if ( !Application.IsStandalone && IGameInstance.Current is not null )
		{
			IGameInstanceDll.Current.CloseGame();
		}

		Disconnect();
	}

	internal enum ConnectStatus
	{
		/// <summary>
		/// Failed with <see cref="ConnectResult.Error"/>.
		/// </summary>
		Failed,

		/// <summary>
		/// Cancelled or superseded by a newer attempt. Don't tell the user.
		/// </summary>
		Interrupted,

		/// <summary>
		/// Connection attempt successful.
		/// </summary>
		Connected,
	}

	internal readonly record struct ConnectResult( ConnectStatus Status, string Error = null )
	{
		public bool Success => Status == ConnectStatus.Connected;

		public static ConnectResult Ok => new( ConnectStatus.Connected );
		public static ConnectResult Fail( string error ) => new( ConnectStatus.Failed, error );
		public static ConnectResult Interrupted => new( ConnectStatus.Interrupted );
	}

	/// <summary>
	/// Attempt to connect to a server.
	/// </summary>
	internal static async Task<bool> TryConnect( string target, int retries = 30, CancellationToken token = default )
	{
		var result = await TryConnectInternal( target, retries, token );
		if ( result.Status == ConnectStatus.Failed ) IGameInstanceDll.Current.Disconnect( result.Error );
		return result.Success;
	}

	/// <summary>
	/// Attempt to connect to a server. Does not report errors to the user.
	/// </summary>
	internal static async Task<ConnectResult> TryConnectInternal( string target, int retries = 30, CancellationToken token = default )
	{
		var request = Api.Activity.PendingRequest;
		var result = ConnectResult.Interrupted;
		using var joining = JoinScope();
		try
		{
			return result = await TryConnectCore( target, retries, token );
		}
		finally
		{
			if ( !result.Success && !IsMatchmaking ) Api.Activity.CancelRequest( request );
		}
	}

	static async Task<ConnectResult> TryConnectCore( string target, int retries, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		LeaveCurrentGame();

		if ( string.IsNullOrWhiteSpace( target ) )
		{
			Log.Warning( "Couldn't connect - target is null!" );
			return ConnectResult.Interrupted;
		}

		//
		// SteamID
		//
		if ( ulong.TryParse( target, out var steamId ) )
		{
			return await TryConnectSteamIdInternal( steamId, retries, token );
		}

		SentrySdk.AddBreadcrumb( $"Connect to '{target}'", "network.connect" );
		Assert.IsNull( System );

		LoadingScreen.IsVisible = true;
		LoadingScreen.Media = null;
		LoadingScreen.Title = "Connecting";

		OnTryConnect( target );
		token.ThrowIfCancellationRequested();

		// Nothing between us and a game on this machine to flood, and it answers at once if it's there
		if ( target == "local" )
		{
			return await ConnectWithRetries( "Could not establish a connection to local", "Connecting to local client..", retries, 3, false, () =>
			{
				System = new( "localclient", IGameInstanceDll.Current.TypeLibrary );
				System.Connect( new TcpChannel( "127.0.0.1", LocalPort ) );
				LastConnectionString = target;
			}, token );
		}

		// replace localhost
		target = target.Replace( "localhost", "127.0.0.1", StringComparison.OrdinalIgnoreCase );

		// append port if needed
		if ( !target.Contains( ':' ) )
			target = $"{target}:{Port}";

		return await ConnectWithRetries( $"Could not establish a connection to {target}", $"Connecting to {target}..", retries, InitialConnectionTimeout, true, () =>
		{
			System = new( "client", IGameInstanceDll.Current.TypeLibrary );
			System.Connect( new SteamNetwork.IpConnection( target ) );
			LastConnectionString = target;
		}, token );
	}

	/// <summary>
	/// Seconds we keep starting new attempts to connect for.
	/// </summary>
	const double ConnectRetryTime = 90;

	/// <summary>
	/// How long to wait after this many failed attempts, in seconds. It grows, and it's random so that everyone a server
	/// dropped at once doesn't come back at once.
	/// </summary>
	internal static double RetryDelay( int failed ) => Math.Min( 8, Math.Pow( 2, failed - 1 ) ) * (0.5 + Random.Shared.NextDouble());

	/// <summary>
	/// Attempt to connect until it works, or we run out of tries or time. <paramref name="connect"/> sets <see cref="System"/>.
	/// </summary>
	internal static async Task<ConnectResult> ConnectWithRetries( string error, string connecting, int retries, double timeout, bool backOff, Action connect, CancellationToken token )
	{
		string failureReason = null;
		var timer = Stopwatch.StartNew();
		var count = 0;

		while ( count < retries )
		{
			Log.Info( connecting );
			lock ( NetworkThreadLock )
			{
				connect();
			}

			var attemptSystem = System;
			var success = await AwaitSuccessfulConnection( token, timeout );
			if ( success ) return ConnectResult.Ok;

			if ( !ReferenceEquals( System, attemptSystem ) )
				return ConnectResult.Interrupted;

			count++;
			failureReason = attemptSystem?.FailureReason;

			var delay = backOff ? RetryDelay( count ) : 0;
			if ( count >= retries || timer.Elapsed.TotalSeconds + delay >= ConnectRetryTime )
			{
				Disconnect();
				break;
			}

			Log.Info( $"Couldn't connect, retrying in {delay:0.0}s ({count}/{retries})" );

			// The failed attempt stays current while we wait, so leaving or joining something else still interrupts us
			if ( !await WaitToRetry( attemptSystem, delay, token ) )
				return ConnectResult.Interrupted;

			Disconnect();
		}

		failureReason ??= "No initial game handshake was received.";
		return ConnectResult.Fail( $"{error} after {count} {(count == 1 ? "attempt" : "attempts")}. {failureReason}" );
	}

	/// <summary>
	/// False if something else took over from the failed attempt while we waited.
	/// </summary>
	static async Task<bool> WaitToRetry( NetworkSystem attempt, double delay, CancellationToken token )
	{
		var timer = Stopwatch.StartNew();
		while ( timer.Elapsed.TotalSeconds < delay )
		{
			try
			{
				await Task.Delay( 100, token );
			}
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
			{
				if ( ReferenceEquals( System, attempt ) ) Disconnect( handoffHost: false );
				throw;
			}

			if ( !ReferenceEquals( System, attempt ) ) return false;
		}

		return true;
	}

	/// <summary>
	/// Seconds to give one attempt. Steam gives up sooner, after 10 seconds without an answer and 10 more without a route,
	/// and tells the server when it does. If we give up first the server isn't told, and keeps answering an attempt that's
	/// gone. With enough players retrying, that stops anyone getting through.
	/// </summary>
	internal const double InitialConnectionTimeout = 30;

	static async Task<bool> AwaitSuccessfulConnection( CancellationToken token, double timeout )
	{
		var system = System;
		var timer = global::System.Diagnostics.Stopwatch.StartNew();
		while ( timer.Elapsed.TotalSeconds < timeout )
		{
			try
			{
				await Task.Delay( 100, token );
				token.ThrowIfCancellationRequested();
			}
			catch ( OperationCanceledException ) when ( system?.FailureReason is not null )
			{
				// Reporting a real failure also tears down/cancels the connection. Preserve
				// that reason instead of mistaking the resulting cancellation for a user cancel.
				return false;
			}
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
			{
				if ( system is not null && ReferenceEquals( System, system ) ) Disconnect( handoffHost: false );
				throw;
			}

			if ( system is null || !ReferenceEquals( System, system ) || system.IsDisconnected || system.FailureReason is not null )
				return false;

			if ( Connection.Local?.State > Connection.ChannelState.Unconnected )
				return true;
		}

		return false;
	}

	public static Task<bool> TryConnectSteamId( SteamId steamId, int retries = 30 ) => TryConnectSteamId( steamId, retries, default );

	internal static async Task<bool> TryConnectSteamId( SteamId steamId, int retries, CancellationToken token )
	{
		var request = Api.Activity.PendingRequest;
		var result = ConnectResult.Interrupted;
		using var joining = JoinScope();
		try
		{
			result = await TryConnectSteamIdInternal( steamId, retries, token );
		}
		finally
		{
			if ( !result.Success && !IsMatchmaking ) Api.Activity.CancelRequest( request );
		}

		if ( result.Status == ConnectStatus.Failed ) IGameInstanceDll.Current.Disconnect( result.Error );
		return result.Success;
	}

	static async Task<ConnectResult> TryConnectSteamIdInternal( SteamId steamId, int retries, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		LeaveCurrentGame();

		SentrySdk.AddBreadcrumb( $"Connect to '{steamId}'", "network.connect" );
		Assert.IsNull( System );

		LoadingScreen.IsVisible = true;
		LoadingScreen.Media = null;
		LoadingScreen.Title = "Connecting";

		LastConnectionString = steamId.ToString();
		OnTryConnect( LastConnectionString );
		token.ThrowIfCancellationRequested();

		if ( steamId.AccountType == SteamId.AccountTypes.Lobby )
		{
			lobbyCts?.Cancel();
			lobbyCts = CancellationTokenSource.CreateLinkedTokenSource( token );

			return await JoinSteamLobbyServer( steamId, retries, lobbyCts.Token );
		}

		return await ConnectWithRetries( "Could not establish a Steam connection", $"Connecting to {steamId}..", retries, InitialConnectionTimeout, true, () =>
		{
			System = new( "steamclient", IGameInstanceDll.Current.TypeLibrary );
			System.Connect( new SteamNetwork.IdConnection( steamId, 77 ) );
		}, token );
	}

	static readonly SemaphoreSlim _lobbyJoinLock = new( 1, 1 );

	static async Task<ConnectResult> JoinSteamLobbyServer( ulong steamid, int retries, CancellationToken token = default )
	{
		// Steam's join request cannot be cancelled. Finish cleaning up an obsolete request
		// before retrying: leaving its lobby late could otherwise evict the new attempt.
		try
		{
			await _lobbyJoinLock.WaitAsync( token );
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			return ConnectResult.Interrupted;
		}

		try
		{
			return await JoinSteamLobbyServerCore( steamid, retries, token );
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			return ConnectResult.Interrupted;
		}
		finally
		{
			_lobbyJoinLock.Release();
		}
	}

	static async Task<ConnectResult> JoinSteamLobbyServerCore( ulong steamid, int retries, CancellationToken token )
	{
		SteamLobbySocket lobbySocket = null;

		// attempt to join the lobby, allowing for the possibility that the lobby doesn't exist yet because the host is still setting up.
		// in future when lobbies persist thru map changes etc, we should be able to remove this retry logic and just attempt to join once.
		var count = 0;
		while ( count < retries )
		{
			var result = await SteamLobbySocket.Join( steamid, token );

			if ( token.IsCancellationRequested )
			{
				result.Socket?.Dispose();
				return ConnectResult.Interrupted;
			}

			if ( result.Response == RoomEnter.Success )
			{
				// ok!
				lobbySocket = result.Socket;
				break;
			}

			if ( result.Response != RoomEnter.DoesntExist )
			{
				// the lobby exists, but we failed to join for some reason. no point in retrying.
				return ConnectResult.Fail( result.Error ?? $"Steam could not join the lobby: {result.Response}." );
			}

			Log.Info( $"Couldn't join lobby ({result.Response}), retrying ({count}/{retries})" );
			count++;

			// the lobby doesn't exist, it might be because the host is still setting up.
			// let's wait a bit and retry.

			try
			{
				await Task.Delay( 2000, token );
			}
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
			{
				return ConnectResult.Interrupted;
			}

			if ( token.IsCancellationRequested )
				return ConnectResult.Interrupted;
		}

		if ( lobbySocket is null )
			return ConnectResult.Fail( $"Steam could not find the lobby after {retries} attempts. The host may have closed it or created a new lobby." );

		Log.Trace( $"Joined Lobby {steamid}" );
		LoadingScreen.Title = "Joined lobby";

		if ( System is not null )
		{
			Log.Warning( "Network is already active - leaving lobby" );
			lobbySocket?.Dispose();
			return ConnectResult.Interrupted;
		}

		// Don't load no weird maps
		LaunchArguments.Reset();

		// This lobby should tell us what to do
		lock ( NetworkThreadLock )
		{
			System = new( "lobbyclient", IGameInstanceDll.Current.TypeLibrary );
			System.AddSocket( lobbySocket );
		}

		var attemptSystem = System;
		var timer = global::System.Diagnostics.Stopwatch.StartNew();
		var success = await AwaitSuccessfulConnection( token, InitialConnectionTimeout );
		if ( success ) return ConnectResult.Ok;

		if ( attemptSystem.FailureReason is { } reportedFailure )
			return ConnectResult.Fail( reportedFailure );

		// An older attempt must not disconnect a newer one or replace its error.
		token.ThrowIfCancellationRequested();
		if ( !ReferenceEquals( System, attemptSystem ) )
			return ConnectResult.Interrupted;

		var error = lobbySocket.DescribeConnectionFailure( timer.Elapsed.TotalSeconds );
		Disconnect();
		return ConnectResult.Fail( error );
	}

	static void OnTryConnect( string address )
	{
		// if we're a non-leader in a party and we're connecting to a server that isn't what the leader is on, leave the party.
		if ( PartyRoom.Current is { } party && !party.Owner.IsMe )
		{
			string partyAddress = party.GameAddress;
			if ( string.IsNullOrEmpty( partyAddress ) || partyAddress != address )
			{
				party.Leave();
			}
		}
	}

	/// <summary>
	/// The client has been told to reconnect to the server. Pause while the server restarts, then attempt to reconnect.
	/// </summary>
	internal static async Task<bool> ClientReconnect( ReconnectMsg data )
	{
		var sameGame = data.Game is null || string.Equals( Game.Ident?.Split( '#' )[0], data.Game.Split( '#' )[0], StringComparison.OrdinalIgnoreCase );
		Api.Activity.GameRequested( new( sameGame ? "reload" : "game", data.Game ) );

		// Everyone's told at once. The more of us there are, the more we spread out.
		var spread = Math.Min( 5, (System?.ConnectionInfo.All.Count ?? 0) * 0.1 );

		LeaveCurrentGame();

		string address = LastConnectionString;
		if ( string.IsNullOrWhiteSpace( address ) )
		{
			IGameInstanceDll.Current.Disconnect( "Reconnect failed, missing target address." );
			return false;
		}

		Log.Info( $"Reconnecting to {address}" );

		LoadingScreen.IsVisible = true;
		LoadingScreen.Media = null;
		LoadingScreen.Title = "Server Restarting";
		await Task.Delay( TimeSpan.FromSeconds( 4 + Random.Shared.NextDouble() * spread ) ); // pause to allow server to restart

		return await TryConnect( address );
	}

	/// <summary>
	/// Are we currently matchmaking?
	/// We want to suppress user-facing join errors in this case, and silently keep trying lobbies until we find one that works.
	/// </summary>
	internal static bool IsMatchmaking { get; private set; }

	internal static IDisposable MatchmakingScope()
	{
		IsMatchmaking = true;

		return new DisposeAction( () =>
		{
			IsMatchmaking = false;
		} );
	}
}
