using Sandbox.Engine;
using Sandbox.Engine.Settings;
using Sandbox.Modals;
using Sandbox.Platform;
using Sandbox.Services;
using System;
using System.Net;

namespace Sandbox;


[Hide]
public static partial class MenuUtility
{
	public static Action Tick { get; set; }

	/// <summary>
	/// The menu's own TypeLibrary. <see cref="Game.TypeLibrary"/> is always the game's.
	/// </summary>
	public static Sandbox.Internal.TypeLibrary TypeLibrary => GlobalContext.Menu.TypeLibrary;

	/// <summary>Whether higher-resolution texture data is currently downloading.</summary>
	public static bool IsTextureWebStreamingActive => NativeGlue.Resources.IsTextureWebStreamingActive();

	public static void SetModalSystem( IModalSystem system )
	{
		IModalSystem.Current = system;
	}

	static event Action<LogEvent> MenuLoggers;

	public static void AddLogger( Action<LogEvent> logger )
	{
		MenuLoggers += logger;

		Sandbox.Diagnostics.Logging.OnMessage -= DispatchToMenuLoggers;
		Sandbox.Diagnostics.Logging.OnMessage += DispatchToMenuLoggers;
	}

	public static void RemoveLogger( Action<LogEvent> logger )
	{
		MenuLoggers -= logger;
	}

	internal static void ClearLoggers()
	{
		MenuLoggers = null;
	}

	/// <summary>
	/// Messages arrive in whatever context logged them, usually the game's. Menu loggers are menu code - they
	/// create menu panels - so run them in the menu's context, not against the game's TypeLibrary and UI.
	/// </summary>
	static void DispatchToMenuLoggers( LogEvent e )
	{
		var loggers = MenuLoggers;
		if ( loggers is null )
			return;

		e.Exception = null;
		e.Arguments = null;

		using var scope = GlobalContext.MenuScope();
		loggers( e );
	}

	public static void AddChatListener( Action<ChatMessageEvent> listener )
	{
		Platform.Chat.OnMessage += listener;
	}

	public static void RemoveChatListener( Action<ChatMessageEvent> listener )
	{
		Platform.Chat.OnMessage -= listener;
	}

	public static void AddVoiceChatListener( Action<VoiceChat.PacketEvent> listener )
	{
		Platform.VoiceChat.OnPacket += listener;
	}

	public static void RemoveVoiceChatListener( Action<VoiceChat.PacketEvent> listener )
	{
		Platform.VoiceChat.OnPacket -= listener;
	}

	/// <summary>
	/// Have we muted this player's voice? Players blocked on Steam are always muted, and you never are.
	/// </summary>
	public static bool IsVoiceMuted( SteamId id ) => Platform.VoiceChat.IsMuted( id );

	/// <summary>
	/// Mute or unmute this player's voice, in every game and in party voice chat. Remembered between sessions.
	/// Blocking someone on Steam mutes them regardless.
	/// </summary>
	public static void SetVoiceMuted( SteamId id, bool muted ) => Platform.VoiceChat.SetMuted( id, muted );

	/// <summary>
	/// Have we muted this player's chat messages? Players blocked on Steam are always muted, and you never are.
	/// </summary>
	public static bool IsChatMuted( SteamId id ) => Platform.Chat.IsMuted( id );

	/// <summary>
	/// Mute or unmute this player's chat messages, in every game and in party chat. Remembered between
	/// sessions. Blocking someone on Steam mutes them regardless.
	/// </summary>
	public static void SetChatMuted( SteamId id, bool muted ) => Platform.Chat.SetMuted( id, muted );

	/// <summary>
	/// Collect the subtitle lines being spoken right now, from the running game's
	/// scene (or the menu's own scene when not in a game). Used by the menu's
	/// subtitle overlay.
	/// </summary>
	public static void GetSubtitles( List<SubtitlesGameObjectSystem.Line> lines )
	{
		// We're called from the menu context, but the active scene has to be
		// resolved in the game's - Game.ActiveScene is per-context, and the menu
		// context's is the menu background scene, not the game the player is in
		Scene scene;

		using ( GlobalContext.GameScope() )
		{
			scene = Application.GetActiveScene();
		}

		if ( !scene.IsValid() )
			return;

		scene.GetSystem<SubtitlesGameObjectSystem>()?.GetActive( lines );
	}

	public static ConCmdAttribute.AutoCompleteResult[] AutoComplete( string text, int maxCount )
	{
		return ConVarSystem.GetAutoComplete( text, maxCount );
	}

	public static void SkipAllTransitions()
	{
		IMenuDll.Current?.RunEvent( "ui.skiptransitions" );
	}

	public static async Task<bool> RefreshAccountInfo()
	{
		await AccountInformation.Update();
		return Api.IsConnected;
	}

	/// <summary>
	/// If current game is active, return the package
	/// </summary>
	public static Package GamePackage => Application.GamePackage;

	/// <summary>
	/// How long the current game session has been running, or zero when there isn't one.
	/// </summary>
	public static TimeSpan SessionTime => TimeSpan.FromSeconds( Api.Activity.SessionSeconds );


	public static SceneWorld CreateSceneWorld()
	{
		return new SceneWorld { IsTransient = false };
	}

#nullable enable
	/// <summary>
	/// Open an 'open file' dialog
	/// </summary>
	public static string? OpenFileDialog()
	{
		var r = NativeEngine.WindowsGlue.FindFile();
		if ( string.IsNullOrEmpty( r ) ) return null;
		return r;
	}
#nullable disable

	/// <summary>
	/// The text on the clipboard - null if there isn't any. The menu's alone: games don't get to read what's been copied.
	/// </summary>
	public static string GetClipboardText()
	{
		if ( !Borealis.Sdl.SdlApi.HasClipboardText() ) return null;

		return Borealis.Sdl.SdlApi.GetClipboardText();
	}

	/// <summary>
	/// Open a folder
	/// </summary>
	public static void OpenFolder( string path )
	{
		// UNC paths would connect to the remote share and leak the user's NTLM hash
		if ( string.IsNullOrWhiteSpace( path ) || !System.IO.Path.IsPathFullyQualified( path ) || path.StartsWith( @"\\" ) || path.StartsWith( "//" ) || !System.IO.Directory.Exists( path ) )
		{
			Log.Warning( $"MenuUtility.OpenFolder: not a folder: {path}" );
			return;
		}

		System.Diagnostics.Process.Start( new System.Diagnostics.ProcessStartInfo()
		{
			FileName = path,
			UseShellExecute = true,
			Verb = "open"
		} );
	}

	/// <summary>
	/// Open a url
	/// </summary>
	public static void OpenUrl( string path )
	{
		if ( !TryGetOpenableUrl( path, out var url ) )
		{
			Log.Warning( $"MenuUtility.OpenUrl: not an http(s) or steam url: {path}" );
			return;
		}

		System.Diagnostics.Process.Start( new System.Diagnostics.ProcessStartInfo()
		{
			FileName = url,
			UseShellExecute = true,
			Verb = "open"
		} );
	}

	static readonly System.Text.RegularExpressions.Regex SteamUrl = new( @"^steam://(store/\d+|install/\d+|url/CommunityFilePage/\d+)/?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant );

	static bool TryGetOpenableUrl( string path, out string url )
	{
		if ( Game.Overlay.TryGetExternalUrl( path, out url ) )
			return true;

		url = path;
		return path is not null && SteamUrl.IsMatch( path );
	}

	static List<Friend> _friendList;

	/// <summary>
	/// Get all friends.
	/// </summary>
	public static IEnumerable<Friend> Friends
	{
		get
		{
			//
			// querying this once should be enough, unless they add a new friend or something
			//
			if ( _friendList is null )
			{
				_friendList = Sandbox.SteamApi.SteamFriends.GetFriendIds().Select( id => new Friend( id ) ).ToList();
			}

			return _friendList;
		}
	}


	/// <summary>
	/// Number of seconds escape has been held down
	/// </summary>
	public static float EscapeTime => InputRouter.EscapeTime;

	/// <summary>
	/// Join the game a friend is in
	/// </summary>
	public static void JoinFriendGame( Friend friend )
	{
		var connectString = friend.GetRichPresence( "connect" );
		if ( string.IsNullOrWhiteSpace( connectString ) ) return;

		Api.Activity.GameRequested( new( "friend" ) );

		connectString = connectString.Replace( "+connect", "" );
		connectString = connectString.Replace( " ", "" );

		// Should be left with a Steam Id but otherwise try connecting by IP.
		if ( ulong.TryParse( connectString, out ulong lobbySteamId ) )
		{
			RunCommand( $"connect {lobbySteamId}" );
		}
		else
		{
			var ipAddress = IPEndPoint.Parse( connectString );
			RunCommand( $"connect {ipAddress}" );
		}
	}

	/// <summary>
	/// Are we in a game we can invite friends to?
	/// </summary>
	public static bool CanInviteToGame => !string.IsNullOrWhiteSpace( Networking.GetInviteConnectString() );

	/// <summary>
	/// Invite a friend to the current game.
	/// </summary>
	public static bool InviteFriendGame( Friend friend )
	{
		var connectString = Networking.GetInviteConnectString();
		if ( string.IsNullOrWhiteSpace( connectString ) ) return false;

		// Private games only let in who they're told to
		Networking.AllowJoin( friend.Id );

		return friend.InviteToGame( connectString );
	}

	/// <summary>
	/// We might be running the game from sbox.game, so we want the menu system to open the game immediately
	/// </summary>
	public static string StartupGameIdent => Utility.CommandLine.GetSwitch( "-rungame", null );

	/// <summary>The external hostname carried by the website's Play button, when the browser supplied one.</summary>
	public static string StartupWebReferrer => Api.Activity.NormalizeWebReferrer( Utility.CommandLine.GetSwitch( "-webreferrer", null ) );

	/// <summary>
	/// This is called when the cancel button is pressed when loading. 
	/// We should disconnect and leave the game.
	/// </summary>
	public static void CancelLoading()
	{
		_gameLaunch?.Cancel();
		Api.Activity.CancelRequest( Api.Activity.PendingRequest );
		IGameInstanceDll.Current.Disconnect();
	}

	/// <summary>
	/// Set a console variable. Unlike ConsoleSystem.*, this is unprotected and allows any console variable to be changed.
	/// </summary>
	public static void SetConsoleVariable( string name, object value )
	{
		ConVarSystem.SetValue( name, value?.ToString(), true );
	}

	/// <summary>
	/// Get a console variable. Unlike ConsoleSystem.*, this can read protected console variables.
	/// </summary>
	public static string GetConsoleVariable( string name, string defaultValue = null )
	{
		return ConVarSystem.GetValue( name, defaultValue, true );
	}

	/// <summary>
	/// Run a console command. Unlike ConsoleSystem.*, this can run protected commands.
	/// </summary>
	public static void RunCommand( string command, params object[] arguments )
	{
		ConsoleSystem.RunCommand( command, arguments, true );
	}

	/// <summary>
	/// Access to the client's render settings
	/// </summary>
	public static RenderSettings RenderSettings => Sandbox.Engine.Settings.RenderSettings.Instance;

	/// <summary>
	/// The graphics preset this machine should start on.
	/// </summary>
	public static GraphicsPreset DetectGraphicsPreset() => Sandbox.Engine.Settings.RenderSettings.DetectPreset();

	/// <summary>
	/// What a graphics preset writes, keyed by setting name. Lets the settings menu tell which
	/// preset unsaved edits add up to without keeping its own copy of the preset tables.
	/// </summary>
	public static IReadOnlyDictionary<string, string> GraphicsPresetValues( GraphicsPreset preset ) =>
		Sandbox.Engine.Settings.RenderSettings.SettingsFor( preset );

	/// <summary>What a post-processing preset writes, keyed by setting name.</summary>
	public static IReadOnlyDictionary<string, string> PostProcessPresetValues( PostProcessQuality preset ) =>
		Sandbox.Engine.Settings.RenderSettings.SettingsFor( preset );

	/// <summary>
	/// Listen to the voice
	/// </summary>
	[Obsolete( $"Use {nameof( PartyRoom.SetBroadcastVoice )}" )]
	public static void SetVoiceListen( bool b )
	{
		if ( b )
		{
			PartyRoom.Current?.SetBroadcastVoice();
		}
	}

	/// <summary>
	/// Dedicated servers, the internet's or the local network's. <paramref name="found"/> is called with all of them so
	/// far each time more have responded. Gives up waiting on Steam after 30 seconds.
	/// </summary>
	public static async Task<List<Network.LobbyInformation>> QueryServers( string game, string map, bool lan, Action<IReadOnlyList<Network.LobbyInformation>> found )
	{
		using var timeout = new CancellationTokenSource( TimeSpan.FromSeconds( 30 ) );
		return await Networking.QueryServers( game, lan ? null : map, new Dictionary<string, string>(), timeout.Token, lan, includeOutdated: !lan, found );
	}

	public static void CheckServerPlayers( IEnumerable<Network.LobbyInformation> servers, string game, CancellationToken ct = default )
	{
		if ( game is not null ) servers = servers.Where( x => x.Game == game );
		_ = ServerPlayerChecks.Shared.CheckAsync( servers, includeEmpty: game is not null, ct: ct );
	}

	public static int PlayerChecksRevision => ServerPlayerChecks.Shared.Revision;
	public static bool PlayerQueryFailed( Network.LobbyInformation server ) => ServerPlayerChecks.Shared.Failed( server );
	public static bool ExcludeServer( Network.LobbyInformation server ) => ServerPlayerChecks.Shared.Excluded( server );

	/// <summary>
	/// The Workshop ids of the addons a server runs, comma separated. A dedicated server is asked for them.
	/// </summary>
	public static Task<string> QueryServerAddons( Network.LobbyInformation server ) => Networking.QueryServerAddons( server );

	/// <summary>
	/// Connect to a lobby and close all open modals.
	/// </summary>
	public static void Connect( ulong lobbyId )
	{
		_ = RunGameLaunch( async token =>
		{
			CloseAllModals();
			Api.Activity.GameRequested( new( "server" ) );
			await Networking.TryConnectSteamId( lobbyId, 30, token );
		}, requirePartyLeader: false );
	}

	/// <summary>
	/// Try to join one lobby, e.g. an open session on a map.
	/// </summary>
	public static Task<bool> TryJoinLobby( ulong lobbyId )
	{
		Api.Activity.GameRequested( new( "quickplay" ), replace: false );
		return Networking.TryConnectSteamId( lobbyId );
	}

	/// <summary>
	/// Close every open modal
	/// </summary>
	public static void CloseAllModals()
	{
		IModalSystem.Current?.CloseAll();
	}

	/// <summary>
	/// Get the player's friend activity feed
	/// </summary>
	public static Task<Feed[]> GetPlayerFeed( int take = 20 ) => Feed.GetFeed( take );

	/// <summary>
	/// How many notifications does the player have?
	/// </summary>
	public static Task<int> GetNotificationCount() => Notification.GetCount();

	/// <summary>
	/// Mark the player's notifications as all read. Call when viewing notifications.
	/// </summary>
	public static Task<int> MarkNotificationsRead() => Notification.MarkRead();

	/// <summary>
	/// Get a list of notifications
	/// </summary>
	public static Task<Notification[]> GetNotifications( int count ) => Notification.Get( count );

	/// <summary>
	/// Get a list of recent achievement progress
	/// </summary>
	public static Task<AchievementOverview[]> GetAchievementOverviews( int count ) => AchievementOverview.GetFeed( count );

	/// <summary>
	/// Wear the outfit immediately and sync it when connected.
	/// </summary>
	public static void SaveAvatar( ClothingContainer container )
	{
		container.RemoveUnownedItems();
		Avatar.Save( container.Serialize() );
	}

	/// <summary>
	/// Delete avatar in slot x
	/// </summary>
	public static Task DeleteAvatar( int slot )
	{
		return Backend.Storage.Delete( (long)Utility.Steam.SteamId, "facepunch.avatar", "avatar", $"{slot}" );
	}

	/// <summary>
	/// Delete all avatars, return to default
	/// </summary>
	public static async Task DeleteAvatars()
	{
		await Backend.Storage.Drop( (long)Utility.Steam.SteamId, "facepunch.avatar", "avatar" );
		await Backend.Storage.Drop( (long)Utility.Steam.SteamId, "facepunch.avatar", "avatar.active" );
	}

	/// <summary>
	/// Invite someone to the current party. If one exists
	/// </summary>
	public static void InviteToParty( SteamId steamid )
	{
		PartyRoom.Current?.InviteFriend( steamid );
	}

	/// <summary>
	/// Ask the leader of a friend's party if you can join.
	/// </summary>
	public static bool RequestJoinParty( ulong partyId, ulong ownerSteamId )
	{
		return PartyRoom.RequestJoin( partyId, ownerSteamId );
	}

	/// <summary>
	/// The party id we currently have an unanswered join request for, or 0 if none.
	/// </summary>
	public static ulong PendingPartyJoinRequestId => PartyRoom.PendingJoinRequestPartyId;

	/// <summary>
	/// The party members shared by this friend, including people outside our friends list.
	/// Older clients may not share a roster. Requests missing Steam names as they are encountered.
	/// </summary>
	public static Friend[] GetPartyMembers( Friend friend )
	{
		if ( string.IsNullOrEmpty( friend.GetRichPresence( "party_id" ) ) ) return [];
		var members = (friend.GetRichPresence( "party_members" ) ?? "").Split( ',' ).Take( 12 )
			.Select( x => ulong.TryParse( x, out var id ) ? id : 0 ).Where( x => x != 0 ).Distinct()
			.Select( x => new Friend( x ) ).ToArray();
		foreach ( var member in members )
			Sandbox.SteamApi.SteamFriends.RequestUserInformation( member.Id );
		return members;
	}

	/// <summary>
	/// Whether this friend can be invited to your current (or about-to-be-created) party -
	/// ie. not you, and not already in it. Offline doesn't rule them out: people set to appear
	/// offline in Steam are often really there, and still get the invite.
	/// </summary>
	public static bool CanInviteToParty( Friend friend )
	{
		if ( friend.IsMe ) return false;
		if ( PartyRoom.Current is not null && PartyRoom.Current.Members.Contains( friend ) ) return false;

		return true;
	}

	/// <summary>
	/// Opens the invite overlay
	/// </summary>
	public static void InviteOverlayToParty()
	{
		PartyRoom.Current?.InviteFriend();
	}

	/// <summary>
	/// Completes without submitting a package review.
	/// </summary>
	[Obsolete( "Written package reviews are no longer supported." )]
	public static Task PostReview( string packageIdent, Sandbox.Services.Review.ReviewScore score, string content, Sandbox.Services.Review.PositiveTags positives, Sandbox.Services.Review.NegativeTags negatives )
		=> Task.CompletedTask;

	/// <summary>
	/// Begin linking a third-party service to the player's account (eg "Twitch"). Returns a URL
	/// to open in a browser, where the player authorizes the service. Completion is delivered
	/// asynchronously to <see cref="IBackendListener.OnServiceLinked"/>, so there's no need to
	/// poll - just refresh <see cref="ListServices"/> when notified.
	/// </summary>
	public static async Task<string> BeginServiceLink( string service )
	{
		var result = await Backend.Account.BeginServiceLink( service );
		return result.Url;
	}

	/// <summary>
	/// List the player's linked services with their public info (name, avatar). Contains no tokens.
	/// </summary>
	public static async Task<List<LinkedService>> ListServices()
	{
		var services = await Backend.Account.ListServices();
		return services.Select( x => new LinkedService( x.Type, x.Id, x.Name, x.Avatar ) ).ToList();
	}

	/// <summary>
	/// Mount or unmount a game and save the player's preference outside the editor.
	/// </summary>
	public static Task SetMountState( string name, bool state )
	{
		return Sandbox.Mounting.Directory.SetMountState( name, state, savePreference: !Application.IsEditor );
	}

	/// <summary>
	/// Allows async tasks to wait to be executed in the menu context
	/// </summary>
	public static void RunTask( Func<Task> func )
	{
		// Post the *whole* function into the target context
		MenuDll.AsyncContext.Post( async _ =>
		{
			await func().ConfigureAwait( true );

		}, null );
	}

	/// <summary>
	/// Kept for menus built against it: the startup splash no longer waits for anything but the shell
	/// (<see cref="MarkStartupMenuFrame"/>), so this holds nothing up.
	/// </summary>
	public static IDisposable HoldStartupScreen( string status ) => NoHold.Instance;

	sealed class NoHold : IDisposable
	{
		public static readonly NoHold Instance = new();
		public void Dispose() { }
	}

	/// <summary>
	/// The engine is waiting for the first usable platform menu frame: the startup splash covers the window until then.
	/// </summary>
	public static bool WaitingForStartupMenu => StartupReadiness.IsCovering || Bootstrap.StartupMenu is not null;

	/// <summary>
	/// The platform dock is visible and accepts input on this frame: the startup splash goes, and this frame is the first shown.
	/// </summary>
	public static void MarkStartupMenuFrame()
	{
		StartupReadiness.MarkShellReady( Application.FrameCount );
		Bootstrap.StartupMenu?.ShellReady( Application.FrameCount );
	}
}

/// <summary>
/// Public, token-free info about a third-party service account (eg Twitch) linked to the player.
/// This is the menu-facing proxy for the backend's service link data.
/// </summary>
public record struct LinkedService( string Service, string Id, string Name, string Avatar );

public class StoragePublish
{
	Storage.Publisher item;

	public ulong ItemId => item?.ItemId ?? 0;

	public string Title { get; set; }
	public string Description { get; set; }
	public string Metadata { get; set; }
	public Storage.Visibility Visibility { get; set; } = Storage.Visibility.Public;
	public Dictionary<string, string> KeyValues { get; set; }
	public HashSet<string> Tags { get; set; }
	public Bitmap Thumbnail { get; set; }
	public BaseFileSystem FileSystem { get; set; }

	/// <summary>
	/// If set, update this existing workshop item instead of creating a new one.
	/// </summary>
	public ulong PublishedFileId { get; set; }

	public async Task Submit()
	{
		var preview = Thumbnail?.ToPng();
		var extension = "png";
		if ( preview?.Length >= Storage.MaxPreviewBytes )
		{
			preview = Storage.EncodePreviewJpeg( Thumbnail ) ?? throw new InvalidOperationException( "Workshop preview exceeds Steam's 1 MiB limit." );
			extension = "jpg";
		}

		item = await Storage.OpenPublisherAsync( PublishedFileId )
			?? throw new InvalidOperationException( "Couldn't create the Workshop item." );

		string _imagePath = null;
		string _dataPath = null;

		item.SetTitle( Title );
		item.SetDescription( Description );
		item.SetMetaData( Metadata );
		item.SetVisibility( Visibility );

		if ( KeyValues != null )
		{
			foreach ( var kv in KeyValues )
			{
				item.SetKeyValue( kv.Key, kv.Value );
			}
		}

		if ( Tags != null )
		{
			foreach ( var tag in Tags )
			{
				item.SetTag( tag );
			}
		}

		item.SetKeyValue( "package", Game.Ident ); // TODO - walk the stack to determine what called it?
		item.SetKeyValue( "version", Application.Version );

		try
		{
			// Save thumbnail to a temp file
			if ( preview != null )
			{
				_imagePath = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"{Guid.NewGuid()}.{extension}" );
				System.IO.File.WriteAllBytes( _imagePath, preview );
				item.SetPreviewImage( _imagePath );
			}

			// Copy files from virtual filesystem to a temp folder
			if ( FileSystem != null )
			{
				_dataPath = System.IO.Path.GetTempPath() + "/" + System.Guid.NewGuid().ToString();
				var files = FileSystem.FindFile( "/", "*", true );

				foreach ( var file in files )
				{
					var srcPath = System.IO.Path.Combine( "/", file );
					var destPath = System.IO.Path.Combine( _dataPath, file );

					System.IO.Directory.CreateDirectory( System.IO.Path.GetDirectoryName( destPath ) );
					System.IO.File.WriteAllBytes( destPath, FileSystem.ReadAllBytes( srcPath ) );
				}

				item.SetContentFile( _dataPath );
			}

			// Throws saying why if Steam doesn't accept it
			await item.Submit();
		}
		finally
		{
			if ( _imagePath != null ) System.IO.File.Delete( _imagePath );
			if ( _dataPath != null && System.IO.Directory.Exists( _dataPath ) ) System.IO.Directory.Delete( _dataPath, true );
		}
	}

	public float PercentComplete => item?.PercentComplete ?? 0f;
	public bool IsPublishing => item?.IsPublishing ?? false;
	public bool IsFinished => item?.IsFinished ?? false;
}
