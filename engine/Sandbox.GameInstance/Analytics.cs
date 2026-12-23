using Sandbox.Diagnostics;
using Sandbox.Network;
using System;
using System.Collections.Generic;
using static Sandbox.Diagnostics.PerformanceStats;

internal static class Analytics
{
	static RealTimeUntil timeUntilNextUpdate;

	static string gameIdent;
	static string gameVersion;
	static string mapIdent;
	static Dictionary<string, object> net;

	static RealTimeUntil timeUntilThink;


	internal static void Tick()
	{
		if ( timeUntilThink > 0 ) return;

		// must be a tool or something?
		if ( Application.IsHeadless ) return;

		timeUntilThink = Random.Shared.Float( 2, 4 );

		// Package identity is available during installation. Only a ready host or activated client
		// has reached gameplay; failed downloads must never open an activity session.
		var ready = IGameInstance.Current is { IsLoading: false }
			&& (!Networking.IsActive || Networking.IsHost || Connection.Local?.State == Connection.ChannelState.Connected);
		var nextGame = ready && !Game.IsOnMenu ? Application.GameIdent : null;
		var gameChanged = gameIdent != nextGame;
		if ( gameChanged ) Api.Activity.GameplayChanged( nextGame );
		Api.Activity.CheckPlaytime();

		var nextMap = Application.Map?.Text ?? "";
		var mapChanged = mapIdent != nextMap;
		gameIdent = nextGame;
		gameVersion = VersionText( Application.GamePackage?.Revision?.VersionId );
		mapIdent = nextMap;

		// Steam counts the workshop items' playtime from what the backend's told - games and maps alike
		if ( ready && !Application.IsEditor && !Application.IsDedicatedServer )
			Storage.SetPlaying( Application.GamePackage?.WorkshopId ?? 0, Application.Map?.WorkshopId ?? 0 );
		else
			Storage.SetPlaying();

		if ( gameChanged ) timeUntilNextUpdate = 0;
		else if ( mapChanged ) timeUntilNextUpdate = 1.0f;

		TryUpdateActivity();
	}

	static long? lastVersionId;
	static string lastVersionText = "";

	// The game's version as text, made again only when it changes
	static string VersionText( long? versionId )
	{
		if ( versionId != lastVersionId )
		{
			lastVersionId = versionId;
			lastVersionText = versionId?.ToString() ?? "";
		}

		return lastVersionText;
	}

	internal static void TryUpdateActivity()
	{
		if ( timeUntilNextUpdate > 0.0f )
			return;

		timeUntilNextUpdate = 60.0f * 1.0f;
		net = SampleNetwork();

		var serverAddons = Application.IsDedicatedServer
			? PackageManager.ActivePackages.Where( x => x.Package is RemotePackage ).Select( x => x.Package.FullIdent ).ToArray()
			: null;

		Api.Activity.QueueUpdate( gameIdent, gameVersion, mapIdent, serverAddons, net );
	}

	internal static void GameClosed()
	{
		if ( Application.IsHeadless || Application.IsEditor || Application.IsDedicatedServer ) return;
		Api.Activity.GameplayChanged( null );
		Api.Activity.CheckPlaytime();
		gameIdent = null;
		timeUntilThink = 0;
		Api.Activity.QueueUpdate( null, null, null, null );
	}

	/// <summary>
	/// Solo, hosting or joined, and how many others were there - playing alone is the norm for new players.
	/// And how many are in our party, 0 without one, and which dedicated server we're on.
	/// </summary>
	static Dictionary<string, object> SampleNetwork()
	{
		var party = PartyRoom.Current?.MemberCount ?? 0;

		if ( !Networking.IsActive )
			return new() { ["mode"] = "solo", ["players"] = 1, ["max"] = 1, ["party"] = party };

		return new()
		{
			["mode"] = Networking.IsHost ? "host" : "client",
			["players"] = Connection.All.Count( x => x.State == Connection.ChannelState.Connected ),
			["max"] = Networking.MaxPlayers,
			["party"] = party,
			["server"] = SampleServer(),
		};
	}

	static object SampleServer()
	{
		if ( !AccountInformation.UseAnalytics ) return null;

		return Connection.Host switch
		{
			SteamNetwork.IdConnection host => DescribeServer( host.ConnectedSteamId, null, Networking.ServerName ),
			SteamNetwork.IpConnection host => DescribeServer( host.HostSteamId, host.Address, Networking.ServerName ),
			_ => null
		};
	}

	/// <summary>
	/// The dedicated server we've joined, null for anything else. With an <paramref name="address"/> we joined by that,
	/// and the Steam ID is only what the server says it is. Without one, Steam connected us to that ID.
	/// The name is always the server's word. One on the player's own network isn't anyone else's business.
	/// </summary>
	internal static object DescribeServer( SteamId steamId, string address, string name )
	{
		var isServer = steamId.AccountType is SteamId.AccountTypes.GameServer or SteamId.AccountTypes.AnonGameServer;
		if ( !isServer && address is null ) return null;
		if ( address is not null && System.Net.IPEndPoint.TryParse( address, out var endpoint ) && endpoint.Address.IsPrivate() ) return null;

		// The longest name Steam lists. The server picks it, and it's sent every minute.
		const int maxName = 64;

		return new
		{
			id = isServer ? steamId.ToString() : null,
			address,
			name = name?.Length > maxName ? name[..maxName] : name,
		};
	}
}
