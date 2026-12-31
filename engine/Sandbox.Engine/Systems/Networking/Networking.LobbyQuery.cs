using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Services;
using Sandbox.SteamApi;
using System.Globalization;
using System.Threading;

namespace Sandbox;

public static partial class Networking
{
	/// <summary>
	/// Get public lobbies and friends-only lobbies hosted by Steam friends for the current game.
	/// </summary>
	public static Task<List<LobbyInformation>> QueryLobbies( CancellationToken ct = default ) => QueryLobbies( Application.GameIdent, ct );

	/// <summary>
	/// Get all lobbies for a specific game.
	/// </summary>
	public static Task<List<LobbyInformation>> QueryLobbies( string gameIdent, CancellationToken ct = default ) =>
		QueryLobbies( new Dictionary<string, string> { { "game", gameIdent } }, true, ct );

	/// <summary>
	/// Get all lobbies for a specific game and map.
	/// </summary>
	public static Task<List<LobbyInformation>> QueryLobbies( string gameIdent, string mapIdent, CancellationToken ct = default ) =>
		QueryLobbies( new Dictionary<string, string> { { "game", gameIdent }, { "map", mapIdent } }, true, ct );

	/// <summary>
	/// Dedicated servers for a specific game on the local network.
	/// </summary>
	public static async Task<List<LobbyInformation>> QueryLanServers( string gameIdent, CancellationToken ct = default )
	{
		// Steam is trusted to say when it's done looking, but nothing should wait on it forever
		using var cts = CancellationTokenSource.CreateLinkedTokenSource( ct );
		cts.CancelAfter( TimeSpan.FromSeconds( 10 ) );

		return await QueryServers( gameIdent, null, new Dictionary<string, string>(), cts.Token, lan: true );
	}

	/// <summary>
	/// The Workshop ids of the addons a server runs, comma separated. A lobby has them in its data; a dedicated
	/// server is asked for its rules, since its listing has no room for them.
	/// </summary>
	internal static async Task<string> QueryServerAddons( LobbyInformation server )
	{
		if ( server.QueryPort == 0 )
			return server.Get( "addons" );

		return DedicatedServer.ReadAddons( await ServerList.QueryRules( server.QueryAddress, server.QueryPort ) );
	}

	/// <summary>
	/// Dedicated servers. <paramref name="found"/> is called with all of them so far each time more have responded.
	/// </summary>
	internal static async Task<List<LobbyInformation>> QueryServers( string gameIdent, string mapIdent, IReadOnlyDictionary<string, string> filters, CancellationToken ct, bool lan = false, bool includeOutdated = false, Action<IReadOnlyList<LobbyInformation>> found = null )
	{
		var list = new List<LobbyInformation>();
		var read = 0;

		try
		{
			using var serverList = new ServerList( includeOutdated );

			if ( !string.IsNullOrEmpty( mapIdent ) )
				serverList.AddFilter( "gametagsand", $"mapident:{mapIdent}" );

			if ( !string.IsNullOrEmpty( gameIdent ) )
				serverList.AddFilter( "gametagsand", $"gameident:{gameIdent}" );

			if ( filters is not null )
			{
				foreach ( var (k, v) in filters )
				{
					if ( k == "hidden" || k == "hdn" ) continue;

					serverList.AddFilter( "gametagsand", $"{k}:{v}" );
				}

				if ( filters.TryGetValue( "hidden", out var hdn ) && hdn.ToBool() == true )
				{
					// include hidden servers
				}
				else
				{
					// Hide hidden servers by default
					serverList.AddFilter( "gametagsand", "hdn:0" );
				}
			}

			if ( lan ) serverList.QueryLan();
			else serverList.Query();

			// The servers that have responded since the last look
			void ReadResponses()
			{
				if ( read == serverList.Count ) return;

				for ( ; read < serverList.Count; read++ )
				{
					var e = serverList[read];
					var lobby = new LobbyInformation
					{
						LobbyId = e.SteamId,
						OwnerId = e.SteamId,
						Game = e.Game,
						Name = e.Name,
						Map = e.Map,
						Members = e.Players,
						MaxMembers = e.MaxPlayers,
						Ping = e.Ping,
						QueryAddress = e.QueryAddress,
						QueryPort = e.QueryPort,
						Data = new()
					};

					foreach ( var t in e.Tags )
					{
						if ( string.IsNullOrEmpty( t ) )
							continue;

						// On the first colon only - a map can be a mount:// path
						var split = t.Split( ':', 2 );
						if ( split.Length != 2 )
							continue;

						var key = split[0];
						var value = split[1];

						switch ( key )
						{
							case "mapident":
								lobby.Map = value;
								break;
							case "gameident":
								lobby.Game = value;
								break;
						}

						lobby.Data.Add( key, value );
					}

					// Steam can truncate the tags before the protocol.
					if ( includeOutdated && !lobby.Data.ContainsKey( "protocol" ) )
						continue;

					// Steam's own flag, not a tag - same key as a lobby's
					lobby.Data["pw"] = e.HasPassword ? "1" : "0";

					list.Add( lobby );
				}

				found?.Invoke( list );
			}

			while ( serverList.IsQuerying )
			{
				// Stop waiting on the server list if the caller timed out/cancelled, and return what's answered so far
				if ( ct.IsCancellationRequested )
					break;

				ReadResponses();
				await Task.Yield();
			}

			ReadResponses();
		}
		catch ( OperationCanceledException )
		{
			// Caller cancelled, return whatever we gathered instead of bubbling the exception
			return list;
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return list;
	}

	/// <summary>
	/// Get all lobbies that match the specified filters.
	/// </summary>
	public static Task<List<LobbyInformation>> QueryLobbies( Dictionary<string, string> filters, bool includeServers = true, CancellationToken ct = default ) =>
		QueryLobbies( filters, includeServers, false, ct );

	/// <summary>
	/// Get lobbies and servers that match the specified filters and a supported protocol, including
	/// friends-only lobbies advertised by their hosts. Set <paramref name="includeOutdated"/>
	/// to also list unsupported protocols (see <see cref="LobbyInformation.IsOutdated"/>).
	/// Developer lobbies also require a matching API version. Dedicated servers without a protocol tag are omitted.
	/// </summary>
	public static Task<List<LobbyInformation>> QueryLobbies( Dictionary<string, string> filters, bool includeServers, bool includeOutdated, CancellationToken ct = default ) =>
		QueryLobbies( filters, includeServers, includeOutdated, includeFriends: true, ct );

	// Automatic matchmaking should only join public games.
	internal static Task<List<LobbyInformation>> QueryPublicLobbies( string gameIdent, CancellationToken ct = default ) =>
		QueryLobbies( new() { ["game"] = gameIdent }, includeServers: true, includeOutdated: false, includeFriends: false, ct );

	static async Task<List<LobbyInformation>> QueryLobbies( Dictionary<string, string> filters, bool includeServers, bool includeOutdated, bool includeFriends, CancellationToken ct )
	{
		if ( Application.IsDedicatedServer )
		{
			Log.Warning( "Networking.QueryLobbies: unable to query lobbies on a dedicated server." );
			return [];
		}

		using var cts = CancellationTokenSource.CreateLinkedTokenSource( ct );
		cts.CancelAfter( TimeSpan.FromSeconds( 30 ) );

		ct = cts.Token;

		Task<List<LobbyInformation>> serverListTask = Task.FromResult( new List<LobbyInformation>() );

		if ( includeServers )
		{
			serverListTask = QueryServers( filters.GetValueOrDefault( "game" ), filters.GetValueOrDefault( "map" ), filters.Without( "game" ).Without( "map" ), ct, includeOutdated: includeOutdated );
		}

		var q = CreateLobbyQuery( filters );
		if ( !includeOutdated )
		{
			q = q.WithKeyValue( "protocol", $"{Protocol.Network}" );
			if ( filters.TryGetValue( "dev", out var dev ) && dev == "1" && !filters.ContainsKey( "api" ) )
				q = q.WithKeyValue( "api", $"{Protocol.Api}" );
		}

		if ( includeFriends && SteamClient.IsValid && !ThreadSafe.IsMainThread )
			await MainThread.Wait();

		// Start the metadata requests alongside the public search, while we're on the main thread.
		var friends = includeFriends && !ct.IsCancellationRequested ? RefreshFriendLobbies() : [];
		var lobbies = await q.RequestAsync( ct ).ConfigureAwait( false );

		var found = new List<LobbyInformation>();

		try
		{
			var servers = await serverListTask.ConfigureAwait( false );
			if ( servers is not null && servers.Any() )
			{
				found.AddRange( servers );
			}
		}
		catch ( OperationCanceledException )
		{
			return found;
		}

		foreach ( var lobby in lobbies )
		{
			friends.Remove( lobby.Id );
			AddLobbyResult( found, q, ReadLobby( lobby ), includeOutdated );
		}

		foreach ( var (id, (friendId, refresh)) in friends )
		{
			if ( await refresh.WaitAsync( ct ).ConfigureAwait( false ) )
				AddLobbyResult( found, q, ReadLobby( new Lobby( id ) ), includeOutdated, friendId );
		}

		return found;
	}

	static LobbyInformation ReadLobby( Lobby lobby )
	{
		return new LobbyInformation
		{
			LobbyId = lobby.Id,
			OwnerId = lobby.Owner.Id,
			MaxMembers = lobby.MaxMembers,
			Members = lobby.MemberCount,
			Data = lobby.Data.ToDictionary( x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase )
		};
	}

	internal static void AddLobbyResult( List<LobbyInformation> found, LobbyQuery query, LobbyInformation item, bool includeOutdated, ulong friendId = 0 )
	{
		if ( !includeOutdated && (item.NetworkProtocol == 0 || item.IsOutdated) )
			return;

		if ( friendId != 0 )
		{
			// Presence can be stale after migration. Check the current host and privacy before listing it.
			if ( item.OwnerId != friendId || item.Get( "access_level" ) != nameof( LobbyPrivacy.FriendsOnly ) )
				return;

			if ( item.IsFull || !query.Matches( item.Data ) )
				return;
		}

		item.Ping = LobbyPing.Estimate( item.OwnerId, item.Get( LobbyPing.MetadataKey ) );
		item.IsPingEstimated = item.Ping >= 0;
		item.Data.Remove( "name", out item.Name );
		item.Data.Remove( "map", out item.Map );
		item.Data.Remove( "game", out item.Game );

		if ( string.IsNullOrEmpty( item.Name ) ) item.Name = $"{item.LobbyId}";
		if ( string.IsNullOrEmpty( item.Map ) ) item.Map = "";
		if ( string.IsNullOrEmpty( item.Game ) ) item.Game = "";

		found.Add( item );
	}

	internal static LobbyQuery CreateLobbyQuery( Dictionary<string, string> filters )
	{
		var q = SteamMatchmaking.LobbyList.WithKeyValue( "lobby_type", "scene" );
		foreach ( var (key, value) in filters )
		{
			if ( value is null || key is "hidden" or "hdn" ) continue;
			q = q.WithKeyValue( key, value );
		}

		if ( !filters.TryGetValue( "hidden", out var hidden ) || !hidden.ToBool() )
			q = q.WithKeyValue( "hdn", "0" );

		return q.WithMaxResults( 1000 );
	}

	/// <summary>
	/// The order Quick Play tries them in: where friends are, then the ones that don't answer last, then
	/// <see cref="LobbyInformation.JoinOrder"/> and the busiest.
	/// </summary>
	internal static IEnumerable<LobbyInformation> QuickPlayOrder( IEnumerable<LobbyInformation> lobbies, HashSet<ulong> withFriends, Func<LobbyInformation, bool> failed ) =>
		lobbies.OrderByDescending( x => withFriends.Contains( x.LobbyId ) )
			.ThenBy( failed )
			.ThenBy( x => x.JoinOrder )
			.ThenByDescending( x => x.Members );

	/// <summary>
	/// The lobbies and servers friends say they're in. Private ones aren't said.
	/// </summary>
	internal static HashSet<ulong> LobbiesWithFriends()
	{
		var lobbies = new HashSet<ulong>();

		foreach ( var id in SteamFriends.GetFriendIds() )
		{
			var friend = new Friend( id );
			if ( friend.IsPlayingThisGame && ulong.TryParse( friend.GetRichPresence( "steam_player_group" ), NumberStyles.None, CultureInfo.InvariantCulture, out var lobby ) )
				lobbies.Add( lobby );
		}

		return lobbies;
	}

	// Steam leaves friends-only lobbies out of searches. Only their host advertises a connect string.
	static Dictionary<ulong, (ulong FriendId, Task<bool> Refresh)> RefreshFriendLobbies()
	{
		Dictionary<ulong, (ulong, Task<bool>)> lobbies = new();
		if ( !SteamMatchmaking.IsAvailable ) return lobbies;

		foreach ( var id in SteamFriends.GetFriendIds() )
		{
			var friend = new Friend( id );
			if ( !friend.IsPlayingThisGame ) continue;

			if ( !TryGetFriendLobbyId( friend.GetRichPresence( "connect" ), friend.GetRichPresence( "steam_player_group" ), out var lobbyId ) )
				continue;

			if ( lobbies.ContainsKey( lobbyId ) ) continue;
			lobbies.Add( lobbyId, (id, new Lobby( lobbyId ).Refresh()) );
		}

		return lobbies;
	}

	internal static bool TryGetFriendLobbyId( string connect, string group, out ulong lobbyId )
	{
		lobbyId = 0;
		const string prefix = "+connect ";
		if ( connect is null || !connect.StartsWith( prefix, StringComparison.Ordinal ) ) return false;

		// Public lobbies use their lobby id as the group, so Steam already lists them.
		var target = connect.AsSpan( prefix.Length );
		return !target.SequenceEqual( group ) && ulong.TryParse( target, NumberStyles.None, CultureInfo.InvariantCulture, out lobbyId )
			&& new SteamId( lobbyId ).AccountType == SteamId.AccountTypes.Lobby;
	}
}
