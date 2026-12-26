using Sandbox.Engine;

namespace Sandbox.Platform;

/// <summary>
/// Platform-level text chat system. Provides an API for sending and receiving chat messages to users.
/// </summary>
[Expose]
public static partial class Chat
{
	/// <summary>
	/// The rate limit between chat messages per user.
	/// </summary>
	internal static float RateLimit => 0.66f;

	/// <summary>
	/// Whether chat is enabled for the current game.
	/// </summary>
	public static bool Enabled => ProjectSettings.Platform.ChatEnabled;

	/// <summary>
	/// Whether the built-in chat UI overlay should be shown.
	/// Defaults to <see cref="PlatformSettings.ChatShowUI"/> and can be overridden at runtime
	/// for the active game session (for example by an addon implementing a custom chat UI).
	/// </summary>
	public static bool ShowUI
	{
		get => GlobalContext.Game.ChatShowUIOverride ?? ProjectSettings.Platform.ChatShowUI;
		set => GlobalContext.Game.ChatShowUIOverride = value;
	}

	/// <summary>
	/// Reset any runtime <see cref="ShowUI"/> override back to <see cref="PlatformSettings.ChatShowUI"/>.
	/// </summary>
	internal static void Reset()
	{
		GlobalContext.Game.ChatShowUIOverride = null;
	}

	/// <summary>
	/// Maximum length of a single chat message.
	/// </summary>
	public static int MaxMessageLength => ProjectSettings.Platform.ChatMaxMessageLength;

	/// <summary>
	/// Fired locally when a chat message is received or sent. Used by the menu overlay system.
	/// Game code should use <see cref="IChatEvent"/> scene events instead.
	/// </summary>
	internal static event Action<ChatMessageEvent> OnMessage;

	[ConCmd( "say", ConVarFlags.Protected, Help = "Send a message in the chat" )]
	static void SayCmd( params string[] words ) => Say( string.Join( ' ', words ) );

	/// <summary>
	/// Says a message in chat. This will be sent to the host, validated, then filtered to clients.
	/// </summary>
	public static void Say( string message )
	{
		if ( !Enabled ) return;

		if ( string.IsNullOrWhiteSpace( message ) ) return;

		message = SanitizeMessage( message );

		if ( string.IsNullOrWhiteSpace( message ) ) return;

		if ( message.Length > MaxMessageLength )
			message = message[..MaxMessageLength];

		if ( Networking.IsHost )
		{
			// The chat overlay calls Say from menu scope. Clients' messages reach OnHostReceive via the
			// network handler in game scope, but the host's own is handled right here - so without this
			// IChatEvent would dispatch to the menu's scene and the game would never see (or suppress) it.
			using ( GlobalContext.GameScope() )
			{
				OnHostReceive( new ChatMsg { Message = message }, Connection.Host, Connection.Host.Id );
			}

			return;
		}

		Connection.Host?.SendMessage( new ChatMsg { Message = message } );
	}

	/// <summary>
	/// Dispatch a message locally. Applies Steam chat filter, fires the scene event, then the callback.
	/// </summary>
	internal static void Message( Connection sender, string message )
	{
		if ( sender is not null )
		{
			if ( IsMuted( sender ) )
				return;

			message = Utility.Steam.FilterChat( message, sender.SteamId );
		}

		var e = new ChatMessageEvent
		{
			Message = message,
			Sender = sender
		};

		DispatchSceneEvent( e );

		if ( e.Suppress )
			return;

		Log.Info( $"{sender?.Name ?? "Server"}: {e.Message}" );

		OnMessage?.Invoke( e );
	}

	/// <summary>
	/// Add a notification to the chat. This is local-only and has no sender.
	/// </summary>
	public static void AddText( string message )
	{
		if ( !Enabled ) return;

		AddNotice( null, message );
	}

	/// <summary>
	/// Add a notice to the chat and the console, drawn apart from what players say, with an icon of
	/// its own - a material icon's name. Local only, and still in the console for a game without chat.
	/// </summary>
	public static void AddNotice( string icon, string message )
	{
		if ( string.IsNullOrWhiteSpace( message ) ) return;

		var e = new ChatMessageEvent { Message = message, Icon = icon };
		if ( Enabled ) DispatchSceneEvent( e );

		if ( e.Suppress )
			return;

		Log.Info( $"{e.Message}" );

		if ( Enabled ) OnMessage?.Invoke( e );
	}

	/// <summary>
	/// Broadcast a system notification to all connected clients. Host-only.
	/// </summary>
	internal static void BroadcastText( string message )
	{
		if ( !Networking.IsHost ) return;
		if ( string.IsNullOrWhiteSpace( message ) ) return;

		var broadcast = new ChatBroadcastMsg
		{
			Message = message,
			SenderId = Guid.Empty
		};

		Networking.System?.Broadcast( broadcast );

		// Show locally on the host too
		AddText( message );
	}

	/// <summary>
	/// Register network message handlers on the given network system.
	/// Called once during NetworkSystem construction.
	/// </summary>
	internal static void NetworkInitialize( SceneNetworkSystem system )
	{
		system.AddHandler<ChatMsg>( OnHostReceive );
		system.AddHandler<ChatBroadcastMsg>( OnClientReceive );
		system.AddHandler<ChatPlayerNotificationMsg>( OnClientReceivePlayerNotification );
	}

	internal static void BroadcastPlayerJoin( Connection player ) => BroadcastPlayerNotification( player, joined: true );
	internal static void BroadcastPlayerLeave( Connection player ) => BroadcastPlayerNotification( player, joined: false );
	static void BroadcastPlayerNotification( Connection player, bool joined )
	{
		if ( !Networking.IsHost ) return;
		if ( player is null ) return;

		var msg = new ChatPlayerNotificationMsg
		{
			SenderId = player.Id,
			Joined = joined
		};

		Networking.System?.Broadcast( msg );

		// Show locally on the host too
		OnClientReceivePlayerNotification( msg, Connection.Host, Connection.Host.Id );
	}

	static void OnClientReceivePlayerNotification( ChatPlayerNotificationMsg msg, Connection source, Guid guid )
	{
		if ( source is null || !source.IsHost ) return;

		var name = Connection.Find( msg.SenderId )?.Name ?? "Unknown Player";

		AddText( msg.Joined
			? $"👋 {name} has joined the game"
			: $"👋 {name} left the game" );
	}

	/// <summary>
	/// Strip control characters, zero-width, bidi, and other invisible/naughty characters.
	/// I wonder if this should maybe be a general utility method?
	/// </summary>
	static string SanitizeMessage( string message )
	{
		if ( string.IsNullOrEmpty( message ) )
			return message;

		var sb = new System.Text.StringBuilder( message.Length );

		foreach ( var c in message )
		{
			// Control chars (U+0000–U+001F, U+007F)
			if ( c <= '\u001F' || c == '\u007F' ) continue;

			// Zero-width and bidi overrides (U+200B–U+200F, U+202A–U+202E)
			if ( c >= '\u200B' && c <= '\u200F' ) continue;
			if ( c >= '\u202A' && c <= '\u202E' ) continue;

			// Line/paragraph separators (U+2028–U+2029)
			if ( c == '\u2028' || c == '\u2029' ) continue;

			// BOM (U+FEFF)
			if ( c == '\uFEFF' ) continue;

			sb.Append( c );
		}

		return sb.ToString().Trim();
	}

	/// <summary>
	/// Received on the host — validates and broadcasts to all other clients (given a filter)
	/// </summary>
	static void OnHostReceive( ChatMsg msg, Connection source, Guid guid )
	{
		if ( !Enabled ) return;
		if ( string.IsNullOrWhiteSpace( msg.Message ) ) return;

		if ( source is not null )
		{
			var lastChat = source.Get<RealTimeSince>( "LastTimeTalked" );
			if ( lastChat < RateLimit ) return;
			source.Set<RealTimeSince>( "LastTimeTalked", 0 );
		}

		var message = SanitizeMessage( msg.Message );
		if ( string.IsNullOrWhiteSpace( message ) ) return;

		if ( message.Length > MaxMessageLength )
			message = message[..MaxMessageLength];

		var e = new ChatMessageEvent
		{
			Message = message,
			Sender = source
		};

		DispatchSceneEvent( e );

		if ( e.Suppress )
			return;

		var broadcast = new ChatBroadcastMsg
		{
			Message = e.Message,
			SenderId = source?.Id ?? Guid.Empty
		};

		Connection.Filter? filter = e.RecipientFilter is not null
			? new Connection.Filter( Connection.Filter.FilterType.Include, c => e.RecipientFilter( c ) )
			: null;

		Networking.System?.Broadcast( broadcast, filter: filter );

		// Dedicated servers don't receive the broadcast, so log it to console here
		if ( Application.IsDedicatedServer )
		{
			Log.Info( $"{source?.Name ?? "Server"}: {e.Message}" );
		}
		else if ( source is not null )
		{
			// Everyone else still gets it, only the host has muted them
			if ( IsMuted( source ) )
				return;

			// Filter the host's local copy after sending, so clients use their own preferences.
			e.Message = Utility.Steam.FilterChat( e.Message, source.SteamId );
		}

		OnMessage?.Invoke( e );
	}

	/// <summary>
	/// Received on clients — dispatches the message locally.
	/// </summary>
	static void OnClientReceive( ChatBroadcastMsg msg, Connection source, Guid guid )
	{
		if ( source is null || !source.IsHost ) return;

		var sender = Connection.Find( msg.SenderId );
		Message( sender, msg.Message );
	}

	/// <summary>
	/// Dispatch IChatEvent to the active game scene.
	/// </summary>
	static void DispatchSceneEvent( ChatMessageEvent e )
	{
		var scene = Application.GetActiveScene();
		if ( !scene.IsValid() ) return;

		scene.RunEvent<IChatEvent>( x => x.OnChatMessage( e ) );
	}
}

/// <summary>
/// Net message sent from a client to the host when they want to chat.
/// </summary>
[Expose]
internal struct ChatMsg
{
	public string Message { get; set; }
}

/// <summary>
/// Net message broadcast from the host to all clients with a validated chat message.
/// </summary>
[Expose]
internal struct ChatBroadcastMsg
{
	public string Message { get; set; }
	public Guid SenderId { get; set; }
}

/// <summary>
/// Net message broadcast from the host to all clients about a specific player joining/leaving.
/// This is used so clients can individually resolve the player's name (for things like streamer mode)
/// </summary>
[Expose]
internal struct ChatPlayerNotificationMsg
{
	public Guid SenderId { get; set; }
	public bool Joined { get; set; }
}
