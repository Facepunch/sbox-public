using Sandbox;
using Sandbox.DataModel;
using Sandbox.Modals;
using MenuProject.Platform;
using MenuProject.MenuUI.Front;
using System.Threading;
using MenuPanel = MenuProject.UI.MenuPanel;

public static class MenuHelpers
{
	/// <summary>
	/// One hash for everything in <paramref name="items"/>, in order - for a BuildHash, instead of joining them into a
	/// string every frame
	/// </summary>
	public static int HashOf<T>( IEnumerable<T> items )
	{
		var hash = new HashCode();

		if ( items is not null )
			foreach ( var item in items ) hash.Add( item );

		return hash.ToHashCode();
	}

	/// <summary>
	/// One hash for what <paramref name="pick"/> takes from each of <paramref name="items"/>, in order. Pass a static
	/// lambda, so it isn't made again every frame.
	/// </summary>
	public static int HashOf<T, TValue>( IEnumerable<T> items, Func<T, TValue> pick )
	{
		var hash = new HashCode();

		if ( items is not null )
			foreach ( var item in items ) hash.Add( pick( item ) );

		return hash.ToHashCode();
	}

	/// <summary>
	/// Your avatar - a page up out of the dock, from a game too
	/// </summary>
	public static void OpenAvatarEditor() => MenuProject.Platform.PlatformRoot.Instance?.OpenShelf( MenuProject.Platform.PlatformShelf.Avatar );

	/// <summary>
	/// Whether the player can start a game or join a server on behalf of the party.
	/// </summary>
	public static bool HasAuthority => PartyRoom.Current?.Owner.IsMe ?? true;

	/// <summary>
	/// General-purpose method to play a game package. Handles quickplay, dedicated servers,
	/// create-game modal, VR-only checks, default map fetching, and direct launch.
	/// <para>
	/// A game with something to set up first is set up in the game setup modal - or by
	/// <paramref name="openSetup"/>, where that's somewhere else (the platform menu's own page).
	/// </para>
	/// </summary>
	public static void PlayGame( Package package, string map = null, bool fitChecked = false, Action<Package> openSetup = null )
	{
		_ = MenuUtility.RunGameLaunch( token => PlayGameAsync( package, map, fitChecked, openSetup, token ) );
	}

	static async Task PlayGameAsync( Package package, string map, bool fitChecked, Action<Package> openSetup, CancellationToken token )
	{
		// List results (hover cards, shelves) come without the package's meta - LaunchMode, MaxPlayers - so get the
		// full package before deciding how to launch it
		if ( package.IsRemote )
			package = await Package.FetchAsync( package.FullIdent, false ).WaitAsync( token ) ?? package;

		// Your party isn't what it's made for - say so, and only go on if you want to. On your own it always is, so
		// its workshop item's only asked about for a party.
		if ( !fitChecked && MenuProject.PlayerModes.PartySize > 1 )
		{
			var id = MenuUtility.KnownWorkshopId( package );
			var page = id == 0 ? null : await new Storage.Query { FileIds = [id] }.Run( token );
			var workshop = page?.Items.FirstOrDefault();
			if ( !ConfirmPartyFit( package, () => PlayGame( package, map, fitChecked: true, openSetup ), workshop ) )
				return;
		}

		// VR-only game but not in VR
		if ( package.Info.IsVrOnly && !Application.IsVR )
			return;

		var solo = IsSoloPartyLaunch( package );

		// QuickPlay: try to join an existing lobby first - not for a game played on your own, whatever its launch mode
		if ( package.Info.IsQuickPlay && !IsSingleplayer( package ) )
		{
			await PrepareForLoad( "#menu.games.finding_game", "#menu.games.please_wait_while_we_find_a_game_for_you_to_join", token );

			if ( await MenuUtility.TryJoinLobby( package.FullIdent, token, PlatformMenu.SelectionSource ) )
				return;

			Log.Info( $"Couldn't join a lobby - making a game" );
			LoadingScreen.IsVisible = false;
		}
		else if ( package.Info.IsDedicatedServerOnly )
		{
			// Dedicated server only: show server list
			Game.Overlay.ShowServerList( new ServerListConfig( package.FullIdent ) );
			return;
		}

		// Something to set up first - on its game page, then started from there, the play reported then
		if ( NeedsSetup( package ) )
		{
			if ( openSetup is not null ) openSetup( package );
			else ModalSystem.Instance?.SetUpGame( package, map );
			return;
		}

		// Already on its own menu, with no map to load it with - it's started from there, by the game
		if ( map is null && string.IsNullOrWhiteSpace( package.Info.DefaultMap ) && Game.IsOnMenu && MenuUtility.GamePackage?.FullIdent == package.FullIdent )
			return;

		// Direct launch
		Discovery.Launching( package, "play", PlatformMenu.SelectionSource );

		await PrepareForLoad( token: token );

		map ??= package.Info.DefaultMap;

		if ( PartyRoom.Current is { } currentParty ) LaunchArguments.ServerName = currentParty.Name;

		await MenuUtility.OpenGameAsync( package.FullIdent, map, null, solo, token );
	}

	internal static Task StartConfiguredGame( Package package, CreateGameResults settings ) =>
		MenuUtility.RunGameLaunch( token => StartConfiguredGameAsync( package, settings, token ) );

	static async Task StartConfiguredGameAsync( Package package, CreateGameResults settings, CancellationToken token )
	{
		await PrepareForLoad( token: token );

		// Room for the whole party, whoever's in it by now - as far as the game goes
		var serverSlots = GameSetup.ClampServerSlots( package, Math.Max( settings.MaxPlayers, MenuProject.PlayerModes.PartySize ) );

		Discovery.Launching( package, "setup", PlatformMenu.SelectionSource );
		LaunchArguments.MaxPlayers = serverSlots;

		if ( !string.IsNullOrEmpty( settings.ServerName ) ) LaunchArguments.ServerName = settings.ServerName;
		LaunchArguments.Privacy = settings.Privacy;

		// A party's copy of the setup leaves the password out - it's in the leader's own
		LaunchArguments.Password = settings.Password ?? GameSetup.GetInitialSettings( package ).Password;
		await MenuUtility.OpenGameAsync( package.FullIdent, settings.Map, settings.GameSettings ?? new(), IsSoloPartyLaunch( package ), token );
	}

	/// <summary>
	/// Whether your party's what the game's made for - true to go straight on. If it isn't, pops up why,
	/// with a choice to continue (which runs <paramref name="playAnyway"/>) or return, and gives false. Its
	/// <paramref name="workshop"/> item says how it's played, for one on the workshop.
	/// </summary>
	public static bool ConfirmPartyFit( Package package, Action playAnyway, Storage.QueryItem workshop = null )
	{
		var size = MenuProject.PlayerModes.PartySize;
		if ( size <= 1 ) return true;

		var solo = IsSoloPartyLaunch( package );
		var modes = MenuProject.PlayerModes.For( package, workshop );
		if ( !solo && modes is { Solo: true, Multiplayer: false } ) modes = MenuProject.PlayerModes.For( package );
		var (fit, why) = modes.FitFor( size );
		if ( !solo && fit != MenuProject.PlayerModes.FitKind.Poor ) return true;

		var tooSmall = modes.RecommendedMin > size && (modes.MaxPlayers <= 0 || size <= modes.MaxPlayers);

		ModalSystem.Instance?.Open( new MenuProject.Modals.QuestionModal
		{
			Color = Color.Parse( "#f5a623" ) ?? Color.Orange,
			Title = solo ? "#menu.games.this_game_is_singleplayer" : tooSmall ? "#menu.games.your_party_is_too_small" : "#menu.games.your_party_is_too_big",
			Message = solo ? "#menu.games.you_can_play_solo_and_stay_in_the_party" : why,
			ConfirmText = solo ? "#menu.games.play_solo" : "#menu.games.play_anyway",
			ConfirmIcon = "play_arrow",
			CancelText = "#menu.games.return",
			OnConfirm = playAnyway
		} );

		return false;
	}

	/// <summary>
	/// Close the modals and give the menu a frame to draw the loading screen before starting the load.
	/// </summary>
	public static async Task PrepareForLoad( string title = "#menu.common.loading_dots", string subtitle = "", CancellationToken token = default )
	{
		MenuUtility.CloseAllModals();

		LoadingScreen.IsVisible = true;
		LoadingScreen.Title = title;
		LoadingScreen.Subtitle = subtitle;

		await MenuUtility.WaitForNextFrame( token );
		token.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// Played on your own - one player at most, or made for one (its RecommendedMaxPlayers, coop and versus, or failing
	/// those its tags - PlayerModes). Never a lobby search or a server's settings, whatever its launch mode or player
	/// count says.
	/// </summary>
	public static bool IsSingleplayer( Package package )
		=> package.Info.MaxPlayers <= 1 || IsSoloPartyLaunch( package );

	static bool IsSoloPartyLaunch( Package package )
	{
		// One-player metadata opts the launch out of party follow.
		if ( package.GetMeta( "MaxPlayers", 0 ) == 1 ) return true;

		var modes = MenuProject.PlayerModes.For( package );
		return modes.Solo && !modes.Multiplayer;
	}

	static bool NeedsSetup( Package package )
	{
		if ( !IsSingleplayer( package ) && (package.Tags.Contains( "multiplayer" ) || package.Info.MaxPlayers > 1) )
			return true;

		if ( package.Info.UsesCreateGameModal )
			return true;

		if ( MenuUtility.GetGameSettings( package.FullIdent, MenuUtility.KnownWorkshopId( package ) ) is { Count: > 0 } )
			return true;

		return false;
	}


	public record GameDetails( string Title, string Thumb, IEnumerable<string> Tags );

	static readonly Dictionary<string, GameDetails> games = new( StringComparer.OrdinalIgnoreCase );

	public static GameDetails CachedGame( string ident ) => string.IsNullOrEmpty( ident ) ? null : games.GetValueOrDefault( ident );
	public static string CachedTitle( string ident ) => CachedGame( ident )?.Title ?? ident;

	public static Task FetchGames( IEnumerable<string> idents ) =>
		FetchAll( idents.Where( x => !string.IsNullOrEmpty( x ) && !games.ContainsKey( x ) ), FetchGame, fetchingGames );

	static async Task FetchGame( string ident )
	{
		if ( Package.TryGetCached( ident, out var package ) )
		{
			games[ident] = new( package.Title, package.Thumb, package.Tags );
			return;
		}

		if ( ident.StartsWith( "local.", StringComparison.OrdinalIgnoreCase ) ) return;

		var (item, failed) = await MenuUtility.FindServerGameAsync( ident );

		// A miss is kept too, so an ident Workshop doesn't know isn't asked for again on every refresh. One Steam
		// couldn't be asked about is tried again next time.
		if ( item is not null || !failed )
			games[ident] = item is null ? null : new( item.Title, item.Thumbnail, item.Tags );
	}

	static readonly Dictionary<string, (string Title, string Thumb)> maps = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A map's title, or the map itself if it hasn't been fetched - <see cref="FetchMaps"/> fetches them
	/// </summary>
	public static string MapTitle( string map ) => CachedMap( map ).Title ?? map;

	/// <summary>
	/// A map's picture, if it's been fetched and has one. A mount map's comes from its game, so only when that's installed.
	/// </summary>
	public static string MapThumb( string map ) => MapMount( map ) is { Installed: true } ? $"thumb:{map}" : CachedMap( map ).Thumb;

	/// <summary>
	/// The game a mount map needs, and whether it's installed - null for any other map. One we don't have a mount for
	/// at all goes by its ident.
	/// </summary>
	public static (string Title, bool Installed)? MapMount( string map )
	{
		if ( !Sandbox.Mounting.MountUtility.TryParse( map, out var ident ) ) return null;

		var mount = Sandbox.Mounting.Directory.Get( ident );
		return (mount?.Title ?? ident, mount?.IsInstalled == true);
	}

	static (string Title, string Thumb) CachedMap( string map ) => !string.IsNullOrEmpty( map ) && maps.TryGetValue( map, out var found ) ? found : default;

	/// <summary>
	/// Fetches these maps' names and art for <see cref="MapTitle"/> and <see cref="MapThumb"/>
	/// </summary>
	public static Task FetchMaps( IEnumerable<string> mapsToFetch ) =>
		FetchAll( mapsToFetch.Where( x => !string.IsNullOrEmpty( x ) && !maps.ContainsKey( x ) ), FetchMap, fetchingMaps );

	// Server rows use identifiers until their titles and artwork arrive.
	public static int ServerDetailsRevision { get; private set; }

	// Being fetched now - a server list asks again as more servers come in, before the first answers are back
	static readonly HashSet<string> fetchingGames = new( StringComparer.OrdinalIgnoreCase );
	static readonly HashSet<string> fetchingMaps = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// How many Steam's asked about in a frame. Each takes the main thread the best part of a millisecond to start, and
	/// a server list has dozens at once - all in the one frame is a hitch as it opens.
	/// </summary>
	const int FetchesPerFrame = 4;

	static async Task FetchAll( IEnumerable<string> idents, Func<string, Task> fetch, HashSet<string> fetching )
	{
		async Task FetchDetail( string ident )
		{
			try
			{
				await fetch( ident );
				ServerDetailsRevision++;
			}
			finally
			{
				fetching.Remove( ident );
			}
		}

		try
		{
			var started = new List<Task>();

			foreach ( var ident in idents.Where( fetching.Add ).ToArray() )
			{
				started.Add( FetchDetail( ident ) );

				if ( started.Count % FetchesPerFrame == 0 )
					await MenuUtility.WaitForNextFrame( default );
			}

			await Task.WhenAll( started );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Couldn't fetch server details: {e.Message}" );
		}
	}

	static async Task FetchMap( string map )
	{
		var details = await MenuUtility.FetchMapDetailsAsync( map );

		// A Workshop map Steam couldn't be asked about is tried again next time
		if ( details.Title is not null || details.Thumb is not null )
			maps[map] = (details.Title, details.Thumb);
	}

	/// <summary>
	/// A style setting an image as the background - empty without one
	/// </summary>
	public static string BackgroundImage( string url ) => url is { Length: > 0 } ? $"background-image: url( {url} );" : "";

	static (string Key, Dictionary<string, List<Friend>> ByGame, Dictionary<ulong, List<Friend>> ByLobby) friendsPlaying = ("", new(), new());
	static RealTimeSince friendsPlayingChecked = 10;

	/// <summary>
	/// Your friends playing a game - not in the editor - by game and by server, from their presence, and a key that
	/// changes when any of them move. Looked at again at most once a second.
	/// </summary>
	public static (string Key, Dictionary<string, List<Friend>> ByGame, Dictionary<ulong, List<Friend>> ByLobby) FriendsPlaying
	{
		get
		{
			if ( friendsPlayingChecked < 1 ) return friendsPlaying;
			friendsPlayingChecked = 0;

			var playing = MenuUtility.Friends
				.Where( x => !x.IsMe && x.IsOnline && x.IsPlayingThisGame && x.GetRichPresence( "in_editor" ) != "1" )
				.Select( x => (Friend: x, Game: x.GetRichPresence( "gamename" ), Lobby: x.GetRichPresence( "steam_player_group" )) )
				.Where( x => !string.IsNullOrEmpty( x.Game ) )
				.OrderBy( x => x.Friend.Id )
				.ToList();

			var key = string.Join( ",", playing.Select( x => $"{x.Friend.Id}:{x.Game}:{x.Lobby}" ) );
			if ( key == friendsPlaying.Key ) return friendsPlaying;

			friendsPlaying = (key,
				playing.GroupBy( x => x.Game ).ToDictionary( x => x.Key, x => x.Select( y => y.Friend ).ToList() ),
				playing.Where( x => ulong.TryParse( x.Lobby, out var id ) && id != 0 )
					.GroupBy( x => ulong.Parse( x.Lobby ) )
					.ToDictionary( x => x.Key, x => x.Select( y => y.Friend ).ToList() ));
			return friendsPlaying;
		}
	}

	/// <summary>
	/// The servers of a game you've joined from the menu, the latest first
	/// </summary>
	public static List<ulong> ServerHistory( string game ) => Game.Cookies.Get<List<ulong>>( $"platform.history.{game}", null ) ?? new();

	/// <summary>
	/// Into a server - remembered in its game's history first
	/// </summary>
	public static void JoinServer( Sandbox.Network.LobbyInformation server )
	{
		if ( !PlatformMenu.CanChangeGame || MenuUtility.IsGameLaunchInProgress ) return;

		if ( !string.IsNullOrEmpty( server.Game ) )
		{
			var history = ServerHistory( server.Game );
			history.Remove( server.LobbyId );
			history.Insert( 0, server.LobbyId );
			Game.Cookies.Set( $"platform.history.{server.Game}", history.Take( 50 ).ToList() );
		}

		PlatformRoot.Instance?.CloseShelfAndResume();
		MenuUtility.Connect( server.LobbyId );
	}

	public static void ConfirmQuit() => ModalSystem.Instance?.Open( new MenuProject.Modals.QuestionModal
	{
		Color = Color.Parse( "#ff5d6a" ) ?? Color.Red,
		Title = "#menu.home.quit_to_desktop",
		Message = "#menu.home.are_you_sure_you_want_to_close_s_box",
		ConfirmText = "#menu.quit",
		ConfirmIcon = "power_settings_new",
		OnConfirm = () => MenuUtility.RunCommand( "quit" )
	} );

	/// <summary>
	/// Facepunch's Steam account - what it publishes is ours
	/// </summary>
	const long VerifiedOwner = 76561198611402165;

	/// <summary>
	/// One of ours - published by Facepunch's account, so marked verified wherever its maker's shown
	/// </summary>
	public static bool IsVerified( Storage.QueryItem item ) => item?.OwnerId == VerifiedOwner;

	/// <summary>
	/// A drop's waiting in <paramref name="state"/> - one to open, or this week's earned and not over yet. The rail's
	/// and the dock's pip.
	/// </summary>
	public static bool RewardReady( RewardState state )
	{
		var window = state?.Windows.FirstOrDefault();
		return state?.Pending is not null || (window?.IsEligible == true && (window.EndsAt == default || window.EndsAt > DateTimeOffset.UtcNow));
	}

	/// <summary>
	/// How a ping's holding up, for its colour (the platform-ping mixin) - good, okay or bad, or unknown when there isn't
	/// one (under 0). The server list's and the players'.
	/// </summary>
	public static string PingClass( float ms ) => ms < 0 ? "unknown" : ms < 50 ? "good" : ms < 100 ? "okay" : "bad";

	/// <summary>
	/// Asks before leaving the game - it's the game's unsaved progress - then <paramref name="leave"/>s
	/// </summary>
	public static void ConfirmLeave( Action leave ) => ModalSystem.Instance?.Open( new MenuProject.Modals.QuestionModal
	{
		Color = Color.Parse( "#ff5d6a" ) ?? Color.Red,
		Title = "#menu.pause.leave_game_label",
		Message = "#menu.pause.any_unsaved_progress_will_be_lost",
		ConfirmText = "#menu.pause.leave",
		ConfirmIcon = "logout",
		OnConfirm = leave
	} );

	/// <summary>
	/// How much of its votes are up, as a whole percent - null if nobody's voted
	/// </summary>
	public static int? Rating( int up, int down ) => up + down > 0 ? up * 100 / (up + down) : null;

	/// <summary>
	/// Whole days since <paramref name="time"/>, formatted compactly - e.g. "1d", "7d", "764d".
	/// </summary>
	public static string DaysAgo( System.DateTimeOffset time )
	{
		var days = (int)System.Math.Floor( (System.DateTimeOffset.UtcNow - time).TotalDays );
		if ( days < 0 ) days = 0;
		return $"{days}d";
	}

	/// <summary>
	/// How long something's been played - in minutes under an hour, hours to a decimal place past that,
	/// Steam's way: "Under a minute", "23 minutes", "4.6 hours".
	/// </summary>
	public static string PlayTime( System.TimeSpan time )
	{
		if ( time.TotalHours >= 1 )
		{
			var hours = System.Math.Floor( time.TotalHours * 10 ) / 10;
			return $"{hours:0.#} hour{(hours == 1 ? "" : "s")}";
		}

		var minutes = (int)time.TotalMinutes;
		if ( minutes < 1 ) return "Under a minute";
		return $"{minutes} minute{(minutes == 1 ? "" : "s")}";
	}

	public static string FormatSize( long bytes )
	{
		var formatted = bytes.FormatBytes();
		var suffixLength = bytes >= 1024 ? 2 : 1;
		return $"{formatted[..^suffixLength]} {formatted[^suffixLength..].ToUpperInvariant()}";
	}

	/// <summary>
	/// "3 days ago", "2 weeks ago", "5 months ago", "2 years ago" - the biggest unit that fits, so
	/// half a year reads as months, not 26 weeks.
	/// </summary>
	public static string TimeAgo( System.DateTimeOffset time )
	{
		var span = System.DateTimeOffset.UtcNow - time;
		if ( span.TotalSeconds < 0 ) span = System.TimeSpan.Zero;

		static string Plural( int n, string unit ) => $"{n} {unit}{(n == 1 ? "" : "s")} ago";

		if ( span.TotalMinutes < 1 ) return Language.GetPhrase( "menu.common.just_now" );
		if ( span.TotalHours < 1 ) return Plural( (int)span.TotalMinutes, "minute" );
		if ( span.TotalDays < 1 ) return Plural( (int)span.TotalHours, "hour" );
		if ( span.TotalDays < 7 ) return Plural( (int)span.TotalDays, "day" );
		if ( span.TotalDays < 30 ) return Plural( (int)(span.TotalDays / 7), "week" );
		if ( span.TotalDays < 365 ) return Plural( System.Math.Max( (int)(span.TotalDays / 30.44), 1 ), "month" );
		return Plural( (int)(span.TotalDays / 365.25), "year" );
	}

	/// <summary>
	/// <see cref="TimeAgo(System.DateTimeOffset)"/> for a UTC <see cref="System.DateTime"/>.
	/// </summary>
	public static string TimeAgo( System.DateTime utc ) => TimeAgo( new System.DateTimeOffset( System.DateTime.SpecifyKind( utc, System.DateTimeKind.Utc ) ) );

	/// <summary>
	/// Opens a game's menu page, or launches it directly in VR.
	/// </summary>
	public static void LaunchGame( string gameIdent )
	{
		// alex: in VR we don't show modals properly (this needs some thought as to how we're going to do it)
		// so for the purposes of being able to play tech jam games, we'll just launch games directly
		if ( Application.IsVR )
		{
			MenuUtility.OpenGame( gameIdent, true );
			return;
		}

		Game.Overlay.ShowGameModal( gameIdent );
	}
}
