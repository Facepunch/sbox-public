namespace Sandbox.Platform;

partial class Chat
{
	/// <summary>
	/// Players muted with <see cref="SetMuted"/>, loaded on first use.
	/// </summary>
	private static MuteList Muted => field ??= new( MuteList.SocialCookies, "chat.muted" );

	/// <summary>
	/// Has the local player muted this connection's chat messages? Players blocked on Steam are always muted.
	/// You're never muted to yourself. Muted messages aren't shown, in any game or in party chat.
	/// </summary>
	public static bool IsMuted( Connection connection ) => Muted.Contains( connection );

	/// <summary>
	/// Has the local player muted this player's chat messages? Players blocked on Steam are always muted.
	/// You're never muted to yourself.
	/// </summary>
	/// <remarks>
	/// Internal so games can only ask about players in their session, through <see cref="IsMuted(Connection)"/>.
	/// </remarks>
	internal static bool IsMuted( SteamId id ) => Muted.Contains( id );

	/// <summary>
	/// Mute or unmute this player's chat messages for the local player, remembered between sessions. You can't mute yourself.
	/// </summary>
	/// <remarks>
	/// Internal so only the menu, through <c>MenuUtility</c>, can mute people - never game code.
	/// </remarks>
	internal static void SetMuted( SteamId id, bool muted ) => Muted.Set( id, muted );
}
