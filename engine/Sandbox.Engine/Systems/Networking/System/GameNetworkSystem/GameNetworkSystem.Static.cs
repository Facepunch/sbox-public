using NativeEngine;
using Sandbox.Engine;
using Sandbox.SteamApi;
using System.Diagnostics;
using System.Threading;

namespace Sandbox.Network;

public abstract partial class GameNetworkSystem
{
	//
	// The local network Id
	//
	// 1. Server Network Id should exist and persist before the network system
	//    - We want people to be able to play, and then turn multiplayer on
	//    - The local network ids associated with created objects should still be valid
	// 2. Client network id should be assigned by the host
	//    - If they're re-joining the host might want to give them the same id
	//    - Should be assigned as part of the handshake
	// 3. Possibly when loading a save in the future, the local Ids should restore
	//

	/// <summary>
	/// True if we can be considered the host of this session. Either we're not connected to a server, or we are and we are the host.
	/// </summary>
	[System.Obsolete( "Moved to Networking.IsHost" )]
	public static bool IsHost => Networking.IsHost;

	/// <summary>
	/// True if we're connected to a server and not the host.
	/// </summary>
	[System.Obsolete( "Moved to Networking.IsClient" )]
	public static bool IsClient => Networking.IsClient;

	/// <summary>
	/// True if we're currently connecting to the server
	/// </summary>
	[System.Obsolete( "Moved to Networking.IsConnecting" )]
	public static bool IsConnecting => Networking.IsConnecting;

	/// <summary>
	/// True if we're currently connected etc
	/// </summary>
	[System.Obsolete( "Moved to Networking.IsActive" )]
	public static bool IsActive => Networking.IsActive;

	[System.Obsolete( "Moved to Networking.CreateLobby" )]
	public static void CreateLobby() => Networking.CreateLobby( new() );

	[System.Obsolete( "Moved to Networking.QueryLobbies" )]
	public static Task<List<LobbyInformation>> QueryLobbies() => QueryLobbies( Application.GameIdent );

	[System.Obsolete( "Moved to Networking.QueryLobbies" )]
	internal async static Task<List<LobbyInformation>> QueryLobbies( string gameIdent )
	{
		return await Networking.QueryLobbies( gameIdent );
	}

	[Obsolete( "Moved to Networking.Disconnect" )]
	public static void Disconnect() => Networking.Disconnect();

	[Obsolete( "Moved to Networking.Connect" )]
	public static void Connect( ulong steamid ) => Networking.Connect( steamid );

	[Obsolete( "Moved to Networking.Connect" )]
	public static void Connect( string target ) => Networking.Connect( target );

	[Obsolete( "Moved to Networking.Connect" )]
	public static Task<bool> TryConnectSteamId( ulong steamId ) => Networking.TryConnectSteamId( steamId );

	internal static string CurrentSceneName { get; set; }

	/// <summary>
	/// Called after we've loaded a new scene.
	/// </summary>
	internal static void OnLoadedScene( string sceneName )
	{
		if ( Networking.System is null )
			return;

		if ( Networking.IsConnecting )
			return;

		DedicatedServer.MapName = Application.Map?.Title ?? sceneName;

		// The server list reads the map from this tag
		var mapIdent = Application.Map?.Text ?? string.Empty;
		if ( Application.IsDedicatedServer && DedicatedServer.GetData( "mapident" ) != mapIdent )
			DedicatedServer.SetData( "mapident", mapIdent );

		Networking.System.OnSceneLoaded();
		CurrentSceneName = sceneName;
	}
}

public struct LobbyInformation
{
	public ulong LobbyId;
	public ulong OwnerId;

	public int Members;
	public int MaxMembers;

	public string Name;
	public string Map;
	public string Game;

	// Where a dedicated server answers queries - its addons are asked for there (Networking.QueryServerAddons)
	internal uint QueryAddress;
	internal int QueryPort;

	/// <summary>
	/// Round-trip latency in milliseconds, or -1 if unknown. Steam lobbies use a relay-route estimate.
	/// </summary>
	public int Ping;

	/// <summary>
	/// True when Ping is estimated from Steam relay locations rather than measured from a server query.
	/// </summary>
	public bool IsPingEstimated;

	public Dictionary<string, string> Data;

	/// <summary>
	/// True if this lobby is full (Members >= MaxMembers).
	/// </summary>
	public bool IsFull => Members >= MaxMembers;

	/// <summary>
	/// True if this lobby should be hidden from server lists.
	/// </summary>
	public bool IsHidden => Data.TryGetValue( "hdn", out var value ) && value == "1";

	/// <summary>
	/// True if you need a password to join this lobby or server.
	/// </summary>
	public bool IsPasswordProtected => Data.TryGetValue( "pw", out var value ) && value == "1";

	/// <summary>
	/// The host's engine API version, or 0 if unknown. Informational for retail games; developer hosts require an exact match.
	/// </summary>
	public int ApiVersion => Data is not null && Data.TryGetValue( "api", out var value ) && int.TryParse( value, out var api ) ? api : 0;

	/// <summary>
	/// The network protocol it talks - 0 if it doesn't say.
	/// </summary>
	public int NetworkProtocol => Data is not null && Data.TryGetValue( "protocol", out var value ) && int.TryParse( value, out var protocol ) ? protocol : 0;

	bool IsDeveloperLobby => Data is not null && Data.TryGetValue( "dev", out var value ) && value == "1";

	/// <summary>
	/// True if the host advertises an incompatible network protocol, or a different engine API version on a developer host.
	/// If unknown, the handshake checks compatibility.
	/// </summary>
	public bool IsOutdated
	{
		get
		{
			var protocol = NetworkProtocol;
			if ( protocol != 0 && protocol != Protocol.Network )
				return true;

			if ( !IsDeveloperLobby )
				return false;

			var api = ApiVersion;
			return api != 0 && api != Protocol.Api;
		}
	}

	/// <summary>
	/// True if it's <see cref="IsOutdated"/> because the host is on a newer version than this client.
	/// </summary>
	public bool IsNewerVersion
	{
		get
		{
			var protocol = NetworkProtocol;
			if ( protocol != 0 && protocol != Protocol.Network )
				return protocol > Protocol.Network;

			return IsDeveloperLobby && ApiVersion > Protocol.Api;
		}
	}

	/// <summary>
	/// True for a dedicated server that isn't using a Steam game server token. Nothing ties it to an owner and its
	/// Steam ID changes every time it starts, so it's ranked after the others. Never true for a player's lobby.
	/// </summary>
	public bool IsAnonymousServer => new SteamId( LobbyId ).AccountType == SteamId.AccountTypes.AnonGameServer;

	/// <summary>
	/// Which to try first when picking one to join, lowest first: those with players, then those with players but no
	/// server token, then the empty ones.
	/// </summary>
	internal int JoinOrder => Members <= 0 ? 2 : IsAnonymousServer ? 1 : 0;

	public string Get( string key, string defaultValue = "" )
	{
		return Data.GetValueOrDefault( key, defaultValue );
	}
}

internal static class DedicatedServer
{
	// A rule's value is short, so the ids go out a few to a rule: addons0, addons1 and so on, ended by an empty one
	const int AddonsPerRule = 10;

	/// <summary>
	/// The Workshop ids of the addons it runs, comma separated - what a rules query on it answers with.
	/// </summary>
	internal static void SetAddons( string ids )
	{
		var rules = ids.Split( ',', StringSplitOptions.RemoveEmptyEntries ).Chunk( AddonsPerRule ).Select( chunk => string.Join( ',', chunk ) ).Append( "" );

		foreach ( var (rule, index) in rules.Select( ( rule, index ) => (rule, index) ) )
			SteamNative.GameServer.SetKeyValue( $"addons{index}", rule );
	}

	/// <summary>
	/// The ids <see cref="SetAddons"/> put in a server's rules, comma separated again.
	/// </summary>
	internal static string ReadAddons( Dictionary<string, string> rules )
	{
		var found = new List<string>();

		while ( rules?.GetValueOrDefault( $"addons{found.Count}" ) is { Length: > 0 } rule )
			found.Add( rule );

		return string.Join( ',', found );
	}

	internal static SteamNetwork.IpListenSocket IpSocket { get; private set; }
	internal static SteamNetwork.IdListenSocket IdSocket { get; private set; }

	private static bool IsGameServerActive { get; set; }
	private static TaskCompletionSource<bool> _steamLogOn;

	/// <summary>
	/// How long to wait for the game server to log on in pumped frame time. A first logon with nothing cached
	/// can take over a minute, and the server's Workshop items can't be queried or downloaded before it's done.
	/// </summary>
	internal static readonly TimeSpan LogOnTimeout = TimeSpan.FromSeconds( 120 );

	/// <summary>
	/// Maximum elapsed time credited to a single callback-pump step so a main-thread stall (such as cold JIT
	/// or synchronous map loading) does not exhaust <see cref="LogOnTimeout"/> while callbacks cannot run.
	/// </summary>
	internal static readonly TimeSpan LogOnMaxFrameStep = TimeSpan.FromMilliseconds( 250 );

	/// <summary>
	/// Hard wall-clock upper bound on waiting for Steam logon even across repeated main-thread stalls.
	/// Callbacks are always pumped and checked before this cap trips.
	/// </summary>
	internal static readonly TimeSpan LogOnMaxWallTime = TimeSpan.FromMinutes( 10 );

	private static readonly TimeSpan LogOnPollInterval = TimeSpan.FromMilliseconds( 50 );

	private static Dictionary<string, string> _data = new();
	private static string _mapName;
	private static string _name;
	private static bool _passwordProtected;

	/// <summary>
	/// All metadata for this dedicated server.
	/// </summary>
	public static IReadOnlyDictionary<string, string> Data => _data;

	/// <summary>
	/// The current name of the dedicated server.
	/// </summary>
	public static string Name
	{
		get => _name;
		set
		{
			if ( !SteamNative.GameServer.IsAvailable() || !Networking.IsHost )
			{
				_name = value;
				return;
			}

			if ( _name == value )
				return;

			SteamNative.GameServer.SetServerName( value );
			SteamNative.GameServer.SetAdvertiseServerActive( true );

			_name = value;
		}
	}

	/// <summary>
	/// Whether the server browser shows this server needs a password (sv_password).
	/// </summary>
	public static bool PasswordProtected
	{
		get => _passwordProtected;
		set
		{
			if ( !SteamNative.GameServer.IsAvailable() || !Networking.IsHost )
			{
				_passwordProtected = value;
				return;
			}

			if ( _passwordProtected == value )
				return;

			SteamNative.GameServer.SetPasswordProtected( value );
			SteamNative.GameServer.SetAdvertiseServerActive( true );

			_passwordProtected = value;
		}
	}

	/// <summary>
	/// The current map name of the dedicated server.
	/// </summary>
	public static string MapName
	{
		get => _mapName;
		set
		{
			if ( !SteamNative.GameServer.IsAvailable() || !Networking.IsHost )
			{
				_mapName = value;
				return;
			}

			if ( _mapName == value )
				return;

			SteamNative.GameServer.SetMapName( value );
			SteamNative.GameServer.SetAdvertiseServerActive( true );

			_mapName = value;
		}
	}

	static string GameTags => string.Join( ",", _data.Select( kv => $"{kv.Key}:{kv.Value}" ) );

	/// <summary>
	/// Set data for this dedicated server. This data is used when querying or filtering servers. Uses game tags
	/// internally, which the native wrapper limits to the Steam UTF-8 buffer size.
	/// </summary>
	public static void SetData( string key, string value )
	{
		_data[key] = value;
		if ( Networking.IsHost && SteamNative.GameServer.IsAvailable() )
			SteamNative.GameServer.SetGameTags( GameTags );
	}

	/// <summary>
	/// Get data for this dedicated server. This data is used when querying or filtering servers.
	/// </summary>
	public static string GetData( string key )
	{
		return _data.TryGetValue( key, out var value ) ? value : string.Empty;
	}

	public static async Task<bool> Start( LobbyConfig config )
	{
		if ( !IsGameServerActive )
		{
			// Without a Steam game server there are no sockets to listen on: say so, rather than run on unjoinable
			if ( !await LogOnToSteamAsync() )
			{
				var noSteamClient = !SteamNative.GameServer.IsAvailable();
				Log.Error( noSteamClient && OperatingSystem.IsLinux()
					? "Couldn't start the Steam game server, so no one can join: steamclient.so wasn't found. Put bin/linuxsteamrt64 on LD_LIBRARY_PATH, or link it at ~/.steam/sdk64/steamclient.so."
					: "Couldn't start the Steam game server, so no one can join." );
				Shutdown();
				return false;
			}

			Networking.Bootstrap();

			// Conna: we can abstract this stuff out later, but for now we only use Steam networking for dedicated servers.
			if ( Networking.HideAddress )
			{
				SteamNative.NetworkingSockets.BeginAsyncRequestFakeIP();
			}
		}

		await Task.Delay( 1000 );

		var gameTitle = Application.GamePackage?.Title ?? "s&box";
		var mapName = Application.Map?.Title ?? GameNetworkSystem.CurrentSceneName ?? gameTitle;

		try
		{
			var hostname = Networking.ServerName;

			if ( string.IsNullOrWhiteSpace( hostname ) )
				hostname = config.Name;

			if ( string.IsNullOrWhiteSpace( hostname ) )
				hostname = $"{gameTitle} Dedicated Server";

			_data = new()
			{
				{ "revision", Application.GamePackage?.Revision?.VersionId.ToString() ?? string.Empty },
				{ "protocol", Protocol.Network.ToString() },
				{ "gameident", Application.GameIdent },
				{ "buildid", Application.Version },
				{ "hdn", config.Hidden ? "1" : "0" },
				{ "api", Protocol.Api.ToString() }
			};

			// Add any user-set data
			foreach ( var kvp in Networking.ServerData )
			{
				_data[kvp.Key] = kvp.Value;
			}

			// Last - it can be a long path, and Steam cuts the tags short
			_data["mapident"] = Application.Map?.Text ?? string.Empty;

			var passwordProtected = Networking.System?.Access.HasPassword ?? false;
			SteamNative.GameServer.SetAdvertisement( gameTitle, hostname, mapName, config.MaxPlayers, passwordProtected, GameTags );
			SetAddons( WorkshopItems.Current?.AddonIds ?? "" );

			Networking.UpdateServerName( hostname );
			Networking.MaxPlayers = config.MaxPlayers;
			Networking.IsDedicatedServer = Application.IsDedicatedServer;

			_mapName = mapName;
			_name = hostname;
			_passwordProtected = passwordProtected;

			if ( !await LogOnToSteamAsync() ) return false;

			SteamNative.GameServer.SetAdvertiseServerActive( true );

			IpSocket ??= new SteamNetwork.IpListenSocket
			{
				AutoDispose = false
			};

			IdSocket ??= new SteamNetwork.IdListenSocket( 77 )
			{
				AutoDispose = false
			};

			IsGameServerActive = true;

			return true;
		}
		catch ( Exception e )
		{
			if ( e is TaskCanceledException )
				Log.Warning( "Unable to connect to Steam in a reasonable time!" );
			else
				Log.Error( e );

			Shutdown();

			return false;
		}
	}

	/// <summary>
	/// Bring up the Steam game server and log on. The server's packages install from the workshop
	/// before the server is started, so they call this too. Returns false if we couldn't log on.
	/// </summary>
	internal static async Task<bool> LogOnToSteamAsync()
	{
		if ( !ThreadSafe.IsMainThread ) await MainThread.Wait();
		if ( _steamLogOn is { } pending ) return await pending.Task;

		if ( !SteamNative.GameServer.IsAvailable() )
		{
			SteamNative.GameServer.Initialize( Networking.Port, Networking.QueryPort, "1.0.0.0" );
			if ( !SteamNative.GameServer.IsAvailable() ) return false;

			EngineFileSystem.DownloadedFiles.CreateDirectory( "/workshop" );
			if ( !SteamNative.Workshop.InitWorkshopForGameServer( EngineFileSystem.DownloadedFiles.GetFullPath( "/workshop" ) ) )
				Log.Warning( "Couldn't initialize the workshop for the game server" );

			SteamNative.GameServer.ConfigureDedicatedServer( Application.GamePackage?.Title ?? "s&box" );
		}

		if ( SteamNative.GameServer.IsLoggedOn() ) return true;

		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		_steamLogOn = completion;

		try
		{
			if ( string.IsNullOrWhiteSpace( Networking.GameServerToken ) )
				Log.Info( "No Steam game server token, so this server is listed after those with one. Create one at https://steamcommunity.com/dev/managegameservers and start the server with +net_game_server_token <token>." );

			SteamNative.GameServer.LogOn( Networking.GameServerToken );

			var (connected, timedOut, pumpedSeconds, wallSeconds) = await WaitForLogOnAsync(
				completion,
				SteamNative.Runtime.RunCallbacks,
				SteamNative.GameServer.IsLoggedOn,
				static () => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency,
				static async task =>
				{
					await Task.WhenAny( task, Task.Delay( LogOnPollInterval ) );
					if ( !ThreadSafe.IsMainThread ) await MainThread.Wait();
				},
				LogOnTimeout,
				LogOnMaxFrameStep,
				LogOnMaxWallTime );

			if ( timedOut )
				Log.Warning( $"Timed out waiting for Steam game server logon after {pumpedSeconds:0.0}s of pumped time ({wallSeconds:0.0}s elapsed)." );

			return connected;
		}
		finally
		{
			completion.TrySetResult( false );
			if ( _steamLogOn == completion ) _steamLogOn = null;
		}
	}

	/// <summary>
	/// Waits for <paramref name="completion"/> or <paramref name="isLoggedOn"/> while pumping Steam callbacks.
	/// Counts pumped frame time (each step clamped to <paramref name="maxFrameStep"/>) against
	/// <paramref name="pumpedTimeout"/> with a hard wall-clock ceiling of <paramref name="maxWallTime"/>,
	/// always pumping callbacks before tripping either timeout.
	/// </summary>
	internal static async Task<(bool Connected, bool TimedOut, double PumpedSeconds, double WallSeconds)> WaitForLogOnAsync(
		TaskCompletionSource<bool> completion,
		Action runCallbacks,
		Func<bool> isLoggedOn,
		Func<double> getTimeSeconds,
		Func<Task, Task> waitForNextStep,
		TimeSpan pumpedTimeout,
		TimeSpan maxFrameStep,
		TimeSpan maxWallTime )
	{
		var startTime = getTimeSeconds();
		var lastTick = startTime;
		var pumpedSeconds = 0.0;
		var timeoutSeconds = pumpedTimeout.TotalSeconds;
		var maxStepSeconds = maxFrameStep.TotalSeconds;
		var maxWallSeconds = maxWallTime.TotalSeconds;

		while ( true )
		{
			// Pump callbacks before evaluating timeout so an already-completed native logon is observed
			// even immediately after a long main-thread stall.
			runCallbacks();

			if ( completion.Task.IsCompleted )
			{
				var wall = Math.Max( 0.0, getTimeSeconds() - startTime );
				return (await completion.Task, false, pumpedSeconds, wall);
			}

			if ( isLoggedOn() )
			{
				completion.TrySetResult( true );
				var wall = Math.Max( 0.0, getTimeSeconds() - startTime );
				return (true, false, pumpedSeconds, wall);
			}

			var now = getTimeSeconds();
			var delta = Math.Max( 0.0, now - lastTick );
			lastTick = now;
			pumpedSeconds += Math.Min( delta, maxStepSeconds );
			var wallSeconds = Math.Max( 0.0, now - startTime );

			if ( pumpedSeconds >= timeoutSeconds || wallSeconds >= maxWallSeconds )
				return (false, true, pumpedSeconds, wallSeconds);

			await waitForNextStep( completion.Task );
		}
	}

	internal static void OnConnected()
	{
		_steamLogOn?.TrySetResult( true );
		Log.Info( "Connected to Steam" );

		Utility.Steam.InitializeClient();
	}

	internal static void OnDisconnected( Result result )
	{
		_steamLogOn?.TrySetResult( false );
		Log.Warning( $"Connection to Steam Disconnected: {result}" );
	}

	internal static void OnConnectionFailed( Result result, bool stillRetrying )
	{
		if ( !stillRetrying ) _steamLogOn?.TrySetResult( false );
		Log.Warning( $"Connection to Steam Failed: {result} (retrying: {stillRetrying})" );
	}

	public static void Hide()
	{
		if ( !IsGameServerActive )
			return;


		if ( SteamNative.GameServer.IsAvailable() )
		{
			SteamNative.GameServer.SetAdvertiseServerActive( false );
		}
	}

	public static void Shutdown()
	{
		_steamLogOn?.TrySetResult( false );
		_steamLogOn = null;

		if ( !IsGameServerActive && !SteamNative.GameServer.IsAvailable() )
			return;

		IdSocket?.Dispose();
		IdSocket = null;

		IpSocket?.Dispose();
		IpSocket = null;

		try
		{


			if ( SteamNative.GameServer.IsAvailable() )
			{
				SteamNative.GameServer.LogOff();
			}
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		if ( Application.IsDedicatedServer )
			Storage.CancelDownloads();

		SteamNative.GameServer.Shutdown();
		IsGameServerActive = false;
	}
}
