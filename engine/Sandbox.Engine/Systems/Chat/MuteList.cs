namespace Sandbox.Platform;

/// <summary>
/// Players the local player has muted in one kind of chat, remembered between sessions.
/// </summary>
internal sealed class MuteList( CookieContainer cookies, string cookieName )
{
	/// <summary>
	/// Shared by every list, as each container writes its whole file when it saves.
	/// </summary>
	internal static CookieContainer SocialCookies => field ??= new( "social", noexpire: true, EngineFileSystem.Config );

	private readonly HashSet<SteamId> _muted = cookies.Get<HashSet<SteamId>>( cookieName, null ) ?? new();

	/// <summary>
	/// Is this player muted? Players blocked on Steam always are, and you never are.
	/// </summary>
	public bool Contains( SteamId id )
	{
		var friend = new Friend( id );

		if ( friend.IsMe ) return false;
		if ( friend.IsBlocked ) return true;

		return _muted.Contains( id );
	}

	/// <inheritdoc cref="Contains(SteamId)"/>
	public bool Contains( Connection connection )
	{
		if ( connection is null || connection == Connection.Local ) return false;

		return Contains( connection.SteamId );
	}

	/// <summary>
	/// Mute or unmute this player. You can't mute yourself.
	/// </summary>
	public void Set( SteamId id, bool muted )
	{
		if ( new Friend( id ).IsMe ) return;

		var changed = muted ? _muted.Add( id ) : _muted.Remove( id );
		if ( !changed ) return;

		cookies.Set( cookieName, _muted );
		cookies.Save();
	}
}
