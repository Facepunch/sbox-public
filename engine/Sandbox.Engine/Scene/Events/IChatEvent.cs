namespace Sandbox;

/// <summary>
/// A chat message event. Handlers can set <see cref="Suppress"/> to true
/// to prevent the message from being delivered, or set <see cref="RecipientFilter"/>
/// to control per-connection visibility.
/// </summary>
[Expose]
public class ChatMessageEvent
{
	/// <summary>
	/// The chat message text.
	/// </summary>
	public string Message { get; set; }

	/// <summary>
	/// The connection that sent this message. Null for system messages.
	/// </summary>
	public Connection Sender { get; init; }

	/// <summary>
	/// The icon of a notice - a server setting changed, say - from <see cref="Sandbox.Platform.Chat.AddNotice"/>. Null for anything else.
	/// </summary>
	public string Icon { get; init; }

	/// <summary>
	/// Set to true to prevent this message from being delivered.
	/// </summary>
	public bool Suppress { get; set; } = false;

	/// <summary>
	/// Optional per-connection visibility predicate. Return false to
	/// prevent a specific connection from receiving the message.
	/// </summary>
	public Func<Connection, bool> RecipientFilter { get; set; }
}

[Expose]
public interface IChatEvent : ISceneEvent<IChatEvent>
{
	/// <summary>
	/// Called when a chat message is received. Set <paramref name="e"/>.Suppress to true
	/// to prevent the message from being shown or relayed, or set <paramref name="e"/>.RecipientFilter
	/// to control per-connection visibility.
	/// </summary>
	/// <remarks>
	/// The host gets this for every message, even from players it has muted, as it decides who else sees them.
	/// Check <see cref="Platform.Chat.IsMuted(Connection)"/> before showing one in your own chat UI.
	/// </remarks>
	void OnChatMessage( ChatMessageEvent e ) { }
}
