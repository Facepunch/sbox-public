namespace Sandbox.Platform;

partial class VoiceChat
{
	private static CookieContainer Cookies => field ??= new( "social", noexpire: true, EngineFileSystem.Config );

	private const string MutedCookieName = "voice.muted";

	/// <summary>
	/// Players muted with <see cref="SetMuted"/>, loaded from <see cref="Cookies"/> on first use.
	/// </summary>
	private static HashSet<SteamId> Muted => field ??= Cookies.Get<HashSet<SteamId>>( MutedCookieName, null ) ?? new();

	/// <summary>
	/// Has the local player muted this connection's voice? Players blocked on Steam are always muted.
	/// You're never muted to yourself. Muted voices aren't played, in any game or in party voice chat.
	/// </summary>
	public static bool IsMuted( Connection connection )
	{
		if ( connection is null || connection == Connection.Local ) return false;

		return IsMuted( connection.SteamId );
	}

	/// <summary>
	/// Has the local player muted this player's voice? Players blocked on Steam are always muted.
	/// You're never muted to yourself.
	/// </summary>
	/// <remarks>
	/// Internal so games can only ask about players in their session, through <see cref="IsMuted(Connection)"/>.
	/// </remarks>
	internal static bool IsMuted( SteamId id )
	{
		var friend = new Friend( id );

		if ( friend.IsMe ) return false;
		if ( friend.IsBlocked ) return true;

		return Muted.Contains( id );
	}

	/// <summary>
	/// Mute or unmute this player's voice for the local player, remembered between sessions. You can't mute yourself.
	/// </summary>
	/// <remarks>
	/// Internal so only the menu, through <c>MenuUtility</c>, can mute people - never game code.
	/// </remarks>
	internal static void SetMuted( SteamId id, bool muted )
	{
		if ( new Friend( id ).IsMe ) return;

		var changed = muted ? Muted.Add( id ) : Muted.Remove( id );
		if ( !changed ) return;

		Cookies.Set( MutedCookieName, Muted );
		Cookies.Save();
	}
}
