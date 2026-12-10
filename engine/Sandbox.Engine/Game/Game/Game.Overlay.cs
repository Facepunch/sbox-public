using Sandbox.Engine;
using Sandbox.Modals;

namespace Sandbox;

public static partial class Game
{
	/// <summary>
	/// Provides static methods for displaying various modal overlays in the game UI.
	/// <para>
	/// The <see cref="Overlay"/> class allows you to open modals for packages, maps, news, organizations, friends lists, server lists, settings, input bindings, and player profiles.
	/// It serves as a central point for invoking user interface overlays that interact with core game and community features.
	/// </para>
	/// </summary>
	/// <example>
	/// <code>
	/// // Show a modal for a specific game package
	/// Game.Overlay.ShowGameModal("facepunch.sandbox");
	///
	/// // Check if any overlay is currently open
	/// if (Game.Overlay.IsOpen)
	/// {
	///     // Pause game logic or input
	/// }
	/// </code>
	/// </example>
	public partial class Overlay
	{
		/// <summary>
		/// Opens a modal for the specified game package
		/// </summary>
		/// <param name="packageIdent"></param>
		public static void ShowGameModal( string packageIdent )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Game( packageIdent );
		}

		/// <summary>
		/// Opens the details of a Workshop map or local map project.
		/// </summary>
		/// <param name="map">The Workshop item ID or local project's primary asset path.</param>
		public static void ShowMapModal( string map )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Map( map );
		}

		/// <summary>
		/// Opens a modal for the specified package
		/// </summary>
		/// <param name="ident"></param>
		public static void ShowPackageModal( string ident )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Package( ident, "" );
		}

		/// <summary>
		/// Opens a modal for the specified package on the specified page
		/// </summary>
		/// <param name="ident"></param>
		/// <param name="page"></param>
		public static void ShowPackageModal( string ident, string page )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Package( ident, page );
		}

		/// <summary>
		/// Opens a modal for the news item
		/// </summary>
		public static void ShowNewsModal( Sandbox.Services.News newsitem )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.News( newsitem );
		}

		/// <summary>
		/// Used to open a modal for the specified organization. There isn't one any more - this does nothing.
		/// </summary>
		[Obsolete( "Organizations no longer have a modal - this does nothing." )]
		public static void ShowOrganizationModal( Package.Organization org )
		{
		}

		/// <summary>
		/// Retained for addons that opened the former package review form.
		/// </summary>
		[Obsolete( "Written package reviews are no longer supported." )]
		public static void ShowReviewModal( Package package )
		{
		}

		/// <summary>
		/// Retained for addons that opened the former package report form.
		/// </summary>
		[Obsolete( "Package reports are no longer supported." )]
		public static void ShowReportModal( string packageIdent )
		{
		}

		/// <summary>
		/// Opens a modal for selecting a package
		/// </summary>
		public static void ShowPackageSelector( string query, Action<Package> onSelect, Action<string> onFilterChanged = null )
		{
			onSelect = InCallerContext( onSelect );
			onFilterChanged = InCallerContext( onFilterChanged );

			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.PackageSelect( query, onSelect, onFilterChanged );
		}

		/// <summary>
		/// Opens a modal for selecting a map.
		/// This can be either a map package from the workshop (an ident), or a scene from a mount (a path)
		/// </summary>
		public static void ShowMapSelector( Action<string> onSelect, string selected = null )
		{
			onSelect = InCallerContext( onSelect );

			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.MapSelect( onSelect, selected );
		}

		[Obsolete( "Use ShowFriendsList with FriendsListModalOptions instead." )]
		public static void ShowFriendsList() => ShowFriendsList( new() );

		/// <summary>
		/// Opens a modal that shows the user's friends list
		/// </summary>
		/// <param name="options"></param>
		public static void ShowFriendsList( in FriendsListModalOptions options )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.FriendsList( options );
		}

		/// <summary>
		/// Opens a modal that shows a list of active servers
		/// </summary>
		public static void ShowServerList( in ServerListConfig config )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.ServerList( config );
		}

		/// <summary>
		/// Opens the settings. In the menu that's a tab; in a game it goes up over the top.
		/// Optionally, you can specify a category to open directly to: "display", "graphics",
		/// "audio", "controls", "keybinds", "game", "storage", "developer", "about".
		/// The old page names "video" and "input" still work, and land on display and controls.
		/// </summary>
		public static void ShowSettingsModal( string page = "" )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Settings( page );
		}

		/// <summary>
		/// Shows modal to edit the streaming settings
		/// </summary>
		public static void ShowServiceConnector()
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.ServiceConnector();
		}

		/// <summary>
		/// Opens a modal that lets you view and rebind game input actions.
		/// </summary>
		public static void ShowBinds()
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Settings( "keybinds" );
		}

		/// <summary>
		/// Opens a modal to create a game with a bunch of settings. We use this in the menu when you click "Create Game"
		/// and the game has options.
		/// </summary>
		public static void CreateGame( in CreateGameOptions options )
		{
			if ( options.Package is not null && !IsEnginePackage( options.Package ) )
			{
				Log.Warning( "CreateGame: needs a package from Package.FetchAsync" );
				return;
			}

			var safe = options;
			safe.OnComplete = InCallerContext( options.OnComplete );

			if ( options.InitialSettings is { } initial )
			{
				initial.GameSettings = initial.GameSettings is null ? null : new Dictionary<string, string>( initial.GameSettings );
				safe.InitialSettings = initial;
			}

			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.CreateGame( safe );
		}

		/// <summary>
		/// View a selected user's profile
		/// </summary>
		public static void ShowPlayer( SteamId steamid, string page = "" )
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.Player( steamid, IsPageName( page ) ? page : "" );
		}

		// The menu opens it under the player's signed-in sbox.game profile
		static bool IsPageName( string page ) => page is not null && page.All( c => char.IsAsciiLetterOrDigit( c ) || c is '-' or '_' );

		/// <summary>
		/// Show a player's card where the mouse is - who they are and what they're up to, with ways to invite,
		/// add them as a friend, or mute their voice (see <see cref="Platform.VoiceChat.IsMuted(Connection)"/>).
		/// Games can't mute players themselves, so this is how a scoreboard should let people do it.
		/// Only one is open at a time - showing another replaces it. Close it with <see cref="ClosePlayerCard"/>.
		/// </summary>
		public static void ShowPlayerCard( SteamId steamid )
		{
			// The real cursor - the menu's own idea of where the mouse is goes stale while the game's UI has it
			var position = InputRouter.MouseCursorPosition;

			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.PlayerCard( steamid, position );
		}

		/// <summary>
		/// Close the card <see cref="ShowPlayerCard"/> opened, if it's still open - when what it was opened from goes
		/// away, like a scoreboard that's only up while a key is held.
		/// </summary>
		public static void ClosePlayerCard()
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.ClosePlayerCard();
		}

		/// <summary>
		/// Open a modal that shows a list of players currently in the game
		/// </summary>
		public static void ShowPlayerList()
		{
			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.PlayerList();
		}

		/// <summary>
		/// Open a modal that prompts the user to publish content to the workshop
		/// </summary>
		public static void WorkshopPublish( in WorkshopPublishOptions options )
		{
			var safe = options;
			safe.OnComplete = InCallerContext( options.OnComplete );
			safe.KeyValues = options.KeyValues is null ? null : new Dictionary<string, string>( options.KeyValues );
			safe.Tags = options.Tags is null ? null : new HashSet<string>( options.Tags );
			safe.Categories = new();

			if ( options.Categories?.Keys.Except( (options.CategoryFactories ?? []).Select( x => x.Label ) ).Any() == true )
				Log.Warning( "WorkshopPublish: only categories added with AddCategory are shown" );

			// Only categories from AddCategory, rebuilt by the engine over our copy of the keyvalues
			foreach ( var (label, enumType, create) in options.CategoryFactories ?? [] )
			{
				if ( UsesGameAttributes( enumType ) )
				{
					Log.Warning( $"WorkshopPublish: skipping category {label}, its enum uses attributes from game code" );
					continue;
				}

				safe.KeyValues ??= [];
				safe.Categories[label] = create( safe.KeyValues );
			}

			using var scope = GlobalContext.MenuScope();
			IModalSystem.Current?.WorkshopPublish( safe );
		}

		/// <summary>
		/// Starts a local benchmark run from within the game. The results panel is shown when all packages complete.
		/// </summary>
		/// <param name="packageFilter">Package names to include (null = all configured packages)</param>
		/// <param name="testFilter">Individual test names to run (null = all). Passed to packages via the benchmark.tests game setting.</param>
		public static void RunLocalBenchmarks( string[] packageFilter = null, string[] testFilter = null )
		{
			BenchmarkOrchestrator.Run( packageFilter, testFilter );
		}

		/// <summary>
		/// Opens the benchmark results modal with the given batch ID and per-test summaries.
		/// </summary>
		public static void ShowBenchmarkResults( Guid batchId, IReadOnlyList<BenchmarkTestSummary> summaries )
		{
			var copy = summaries?.ToArray() ?? [];

			using var scope = GlobalContext.MenuScope();
			IModalSystem.Current?.BenchmarkResults( batchId, copy );
		}

		/// <summary>
		/// Opens the pause menu overlay. This is the same menu that appears when pressing Escape,
		/// or Shift+Escape in editor play mode.
		/// </summary>
		public static void ShowPauseMenu()
		{
			if ( IModalSystem.Current?.IsModalOpen == true )
				return;

			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.PauseMenu();
		}

		/// <summary>
		/// Closes the top overlay if one exists
		/// </summary>
		public static void Close()
		{
			if ( IModalSystem.Current?.IsModalOpen != true )
				return;

			IModalSystem.Current?.PauseMenu();
		}

		/// <summary>
		/// Close all open overlays
		/// </summary>
		/// <param name="immediate">If <see langword="true"/>, will skip any outros</param>
		public static void CloseAll( bool immediate = false )
		{
			IModalSystem.Current?.CloseAll( immediate );
		}

		/// <summary>
		/// Returns true if any overlay is open
		/// </summary>
		public bool IsOpen => IModalSystem.Current?.IsModalOpen ?? false;

		/// <summary>
		/// Returns true if the pause menu overlay is open
		/// </summary>
		public bool IsPauseMenuOpen => IModalSystem.Current?.IsPauseMenuOpen ?? false;

		/// <summary>
		/// Opens a Steam Workshop item's page in the default browser, or in the Steam overlay
		/// when <paramref name="steamOverlay"/> is true and the overlay is available.
		/// In the editor, the page always opens in the default browser.
		/// </summary>
		public static void ViewWorkshopItem( long itemId, bool steamOverlay )
		{
			if ( itemId <= 0 )
				return;

			OpenSteamPage( Storage.GetWorkshopUrl( (ulong)itemId ), steamOverlay );
		}

		internal static void OpenSteamPage( string url, bool steamOverlay )
		{
			if ( Application.IsHeadless || Application.IsDedicatedServer )
				return;

			if ( steamOverlay && Sandbox.SteamApi.SteamFriends.OpenWebOverlay( url ) )
				return;

			using var browser = System.Diagnostics.Process.Start( new System.Diagnostics.ProcessStartInfo( url )
			{
				UseShellExecute = true
			} );
		}

		/// <summary>
		/// Asks the user whether they want to open this web page in their browser.
		/// Only http and https links are allowed.
		/// </summary>
		/// <example>
		/// <code>
		/// Game.Overlay.OpenUrl( "https://discord.gg/sbox" );
		/// </code>
		/// </example>
		public static void OpenUrl( string url )
		{
			if ( !TryGetExternalUrl( url, out var safeUrl ) )
			{
				Log.Warning( $"Game.Overlay.OpenUrl: not an http(s) url: {url}" );
				return;
			}

			using var scope = GlobalContext.MenuScope();

			IModalSystem.Current?.OpenUrl( safeUrl );
		}

		// A subclass from anywhere else would run its overrides in the menu
		static bool IsEnginePackage( Package package ) => package?.GetType().Assembly == typeof( Package ).Assembly;

		// The menu builds the enum's description, which constructs its attributes, and a game's would run game code there
		static bool UsesGameAttributes( Type enumType )
		{
			return enumType.GetCustomAttributesData()
				.Concat( enumType.GetFields().SelectMany( x => x.GetCustomAttributesData() ) )
				.Any( x => Sandbox.Internal.IsolatedAssemblyContext.IsPackageType( x.AttributeType ) );
		}

		internal static Action<T> InCallerContext<T>( Action<T> callback )
		{
			if ( callback is null ) return null;

			var context = GlobalContext.Current;
			return value =>
			{
				using var scope = new GlobalContext.GlobalContextScope( context );
				callback( value );
			};
		}

		/// <summary>
		/// Checks that <paramref name="url"/> is an absolute http(s) link with a host and no user info,
		/// and gives it back normalized, with the host in punycode so look-alike domains are visible.
		/// </summary>
		internal static bool TryGetExternalUrl( string url, out string safeUrl )
		{
			safeUrl = null;

			if ( string.IsNullOrWhiteSpace( url ) || url.Length > 2048 )
				return false;

			if ( !Uri.TryCreate( url, UriKind.Absolute, out var uri ) )
				return false;

			if ( uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps )
				return false;

			if ( !string.IsNullOrEmpty( uri.UserInfo ) || string.IsNullOrEmpty( uri.Host ) )
				return false;

			// A host can parse but still not be valid IDN (e.g. a lone zero width joiner), which throws here
			try
			{
				safeUrl = new UriBuilder( uri ) { Host = uri.IdnHost }.Uri.AbsoluteUri;
				return true;
			}
			catch ( UriFormatException )
			{
				return false;
			}
		}
	}
}
