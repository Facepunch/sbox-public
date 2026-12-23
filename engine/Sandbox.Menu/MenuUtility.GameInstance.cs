using Sandbox.Engine;
using Sandbox.Modals;
using System;

namespace Sandbox;

public static partial class MenuUtility
{
	/// <summary>
	/// Wait for the next engine frame so the menu can draw before loading begins.
	/// </summary>
	public static Task WaitForNextFrame( CancellationToken token ) => FrameStartWaiters.Next().WaitAsync( token );

	/// <summary>
	/// A game has been opened. Load the game. If allowLaunchOverride then special launch conditions will be obeyed.
	/// For example, we might join a lobby instead of loading the game, or we might open the launcher.
	/// </summary>
	public static void OpenGame( string ident, bool allowLaunchOverride = true, Dictionary<string, string> gameSettings = null )
		=> _ = OpenGameInternalAsync( ident, allowLaunchOverride, gameSettings, solo: false, default );

	/// <summary>
	/// Open a game and keep the caller's launch active until loading completes.
	/// </summary>
	public static Task OpenGameAsync( string ident, string map, Dictionary<string, string> gameSettings, bool solo, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		LaunchArguments.Map = string.IsNullOrWhiteSpace( map ) ? null : map;
		return OpenGameInternalAsync( ident, LaunchArguments.Map is null, gameSettings, solo, token );
	}

	static Task OpenGameInternalAsync( string ident, bool allowLaunchOverride, Dictionary<string, string> gameSettings,
		bool solo, CancellationToken token )
	{
		CloseAllModals();
		Api.Activity.GameRequested( new( "menu", ident ), replace: false );

		if ( gameSettings is not null ) LaunchArguments.SetTrustedGameSettings( gameSettings );
		return LoadAsync( ident, allowLaunchOverride, ct: token, solo: solo );
	}

	/// <summary>
	/// A game has been opened. Load the game.
	/// </summary>
	public static void OpenGameWithMap( string gameident, string mapName, Dictionary<string, string> gameSettings = null )
	{
		LaunchArguments.Map = mapName;
		if ( gameSettings is not null ) LaunchArguments.SetTrustedGameSettings( gameSettings );

		OpenGame( gameident, false );
	}

	/// <summary>
	/// Start changing map to <paramref name="map"/>, as the map chooser has it - a path, or a Workshop item as
	/// <c>workshop://{id}</c>.
	/// </summary>
	public static void ChangeMap( string map )
	{
		using ( GlobalContext.GameScope() )
		{
			_ = Game.ChangeSceneAsync( map );
		}
	}

	/// <summary>
	/// The map the game's on, as the map chooser has it - a path, or a Workshop item as <c>workshop://{id}</c>.
	/// </summary>
	public static string CurrentMap => Application.Map?.Target;

	/// <summary>
	/// Searching for a Quick Play session or joining someone else's game.
	/// </summary>
	public static bool IsJoining => Networking.IsJoining || _isJoiningLobby;

	/// <summary>
	/// Load a game onto its menu scene. It starts when it changes scene. Returns false if it didn't load - it failed, a
	/// newer load took over, or we're <see cref="IsJoining"/>, since loading would leave the session being joined. Leaves
	/// the modals to the caller, which might want to keep a notice up, such as why a join failed.
	/// </summary>
	public static async Task<bool> OpenGameMenu( string ident )
	{
		if ( IsJoining )
		{
			Log.Info( $"Not opening {ident}'s menu while joining a game" );
			return false;
		}

		Api.Activity.GameRequested( new( "menu", ident ), replace: false );

		return await LoadAsync( ident, false, GameLoadingFlags.Menu );
	}

	static async Task<bool> LoadAsync( string ident, bool allowLaunchOverride, GameLoadingFlags extraFlags = default, CancellationToken ct = default, bool solo = false )
	{
		ThreadSafe.AssertIsMainThread();
		LoadingScreen.IsVisible = true;
		LoadingScreen.Media = null;
		LoadingScreen.Title = null;

		var flags = GameLoadingFlags.Host | GameLoadingFlags.Reload | extraFlags;
		if ( Application.IsEditor ) flags |= GameLoadingFlags.Developer; // todo - is the package we're loading a local package

		return await IGameInstanceDll.Current.LoadGamePackageAsync( ident, flags, ct, solo );
	}

	static bool _isJoiningLobby;
	static CancellationTokenSource _gameLaunch;
	static PartyRoom _launchParty;
	static int? _launchOwnerRevision;

	/// <summary>
	/// A menu launch, join or load is already in progress.
	/// </summary>
	public static bool IsGameLaunchInProgress => _gameLaunch is not null || IsJoining || LoadingScreen.IsVisible;

	/// <summary>
	/// Run a menu launch once, through any setup and lobby search. Cancel it if the
	/// player backs out or their party changes.
	/// </summary>
	public static Task RunGameLaunch( Func<CancellationToken, Task> launch ) => RunGameLaunch( launch, requirePartyLeader: true );

	static async Task RunGameLaunch( Func<CancellationToken, Task> launch, bool requirePartyLeader )
	{
		ThreadSafe.AssertIsMainThread();
		if ( IsGameLaunchInProgress ) return;
		if ( requirePartyLeader && PartyRoom.Current?.Owner.IsMe == false ) return;

		using var cancellation = new CancellationTokenSource();
		_gameLaunch = cancellation;
		_launchParty = PartyRoom.Current;
		_launchOwnerRevision = _launchParty?.Owner.IsMe == true ? _launchParty.OwnerRevision : null;

		try
		{
			await launch( cancellation.Token );
			cancellation.Token.ThrowIfCancellationRequested();
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			if ( !Networking.IsJoining ) LoadingScreen.IsVisible = false;
		}
		catch ( Exception e )
		{
			Log.Error( e, "Menu launch failed" );
			if ( !Networking.IsJoining ) LoadingScreen.IsVisible = false;
			IModalSystem.Current?.Notice( "#menu.games.couldn_t_start_game", e.Message, "error" );
		}
		finally
		{
			_gameLaunch = null;
			_launchParty = null;
		}
	}

	internal static void CheckGameLaunchAuthority()
	{
		if ( _gameLaunch is not { IsCancellationRequested: false } launch ) return;
		var party = PartyRoom.Current;

		// A member's direct join only changes authority if that member becomes the leader.
		var authorityChanged = _launchOwnerRevision is { } revision
			? party?.OwnerRevision != revision
			: party?.Owner.IsMe == true;
		if ( _launchParty != party || authorityChanged )
			launch.Cancel();
	}

	/// <summary>
	/// Try to join any lobby for this game.
	/// </summary>
	public static Task<bool> TryJoinLobby( string ident ) => TryJoinLobby( ident, default );

	/// <summary>
	/// Search for a lobby and join it for a cancellable menu launch.
	/// </summary>
	public static async Task<bool> TryJoinLobby( string ident, CancellationToken token, string source = null )
	{
		if ( _isJoiningLobby )
			return false;
		CheckGameLaunchAuthority();
		token.ThrowIfCancellationRequested();

		using var scope = Networking.MatchmakingScope();

		// What the search found and where it ended up, so an empty or failed search can be told apart
		// from a join. Without a join the caller usually starts its own server.
		var report = new Api.Events.EventRecord( "quickplay" );
		report.SetValue( "ident", ident );
		report.StartTimer( "ms" );
		var tried = 0;
		int? joinedMembers = null;
		// A miss can still launch locally or open setup. Keep the click until a lobby accepts us.
		var context = Discovery.ContextFor( ident );
		var activity = Discovery.OriginFor( context, ident, "quickplay", "quickplay", source );
		Api.Activity.GameRequested( activity, replace: false );

		try
		{
			_isJoiningLobby = true;

			// Leave the game we're in before looking, the loading screen stays up for the search
			if ( Game.InGame )
			{
				IGameInstanceDll.Current.CloseGame();
				LoadingScreen.IsVisible = true;
			}

			Log.Info( "Searching for games.." );
			var lobbies = await Networking.QueryPublicLobbies( ident, token ).WaitAsync( token );
			CheckGameLaunchAuthority();
			token.ThrowIfCancellationRequested();
			Log.Info( $"..found {lobbies.Count} available matches" );

			report.SetValue( "found", lobbies.Count );
			report.SetValue( "open", lobbies.Count( x => !x.IsFull ) );

			var orderedLobbies = lobbies.Where( x => !x.IsFull && !x.IsPasswordProtected )
				.OrderBy( PlayerQueryFailed )
				.ThenBy( lobby => lobby.ContainsFriends )
				.ThenBy( lobby => lobby.JoinOrder )
				.ThenByDescending( lobby => lobby.Members );

			await foreach ( var lobby in Services.ServerPlayerChecks.Shared.QuickPlayCandidates( orderedLobbies, token ) )
			{
				// We might be in a game now
				if ( Game.InGame ) return false;

				Log.Info( $"Attempting to join available lobby {lobby.LobbyId}" );

				// Try to join this one
				tried++;
				var joined = await Networking.TryConnectSteamId( lobby.LobbyId, 30, token );
				CheckGameLaunchAuthority();
				token.ThrowIfCancellationRequested();
				if ( joined )
				{
					joinedMembers = lobby.Members;
					CloseAllModals();
					return true;
				}
			}

			return false;
		}
		finally
		{
			_isJoiningLobby = false;
			if ( joinedMembers is null )
				Api.Activity.CancelRequest( activity );
			else if ( context is not null && ReferenceEquals( context, Discovery.ContextFor( ident ) ) )
				Discovery.Shutdown();

			report.FinishTimer( "ms" );
			report.SetValue( "tried", tried );
			report.SetValue( "joined", joinedMembers is not null );
			if ( joinedMembers is { } members ) report.SetValue( "members", members );
			report.Submit();
		}
	}
}
