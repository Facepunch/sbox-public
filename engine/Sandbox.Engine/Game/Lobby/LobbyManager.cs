using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.SteamApi;
using System.Collections.Concurrent;
using System.Threading;

namespace Sandbox;

interface ILobby
{
	ulong Id { get; }
	void OnMemberEnter( Friend friend );
	void OnMemberLeave( Friend friend );
	void OnMemberUpdated( Friend friend );
	void OnLobbyUpdated();
	void OnMemberMessage( Friend friend, ByteStream stream ) { }

	/// <summary>
	/// Whether this lobby talks to this member over Steam messaging sessions. Lobbies that only chat don't.
	/// </summary>
	bool AcceptsSessionFrom( ulong steamId ) => false;

	/// <summary>
	/// Current members of this lobby that may already have a pending Steam messaging session when we join.
	/// </summary>
	IEnumerable<ulong> GetSessionMembers() => [];
}


/// <summary>
/// A class to orchestrate lobbies, globally.
/// </summary>
internal static class LobbyManager
{
	static Logger log = new Logger( "LobbyManager" );

	/// <summary>
	/// A low level list of lobbies we're in
	/// </summary>
	public static HashSet<ulong> ActiveLobbies { get; } = new HashSet<ulong>();

	static List<WeakReference<ILobby>> _lobbies = new();

	internal static Action<ulong> AcceptSession { get; set; } = static steamId => SteamNative.NetworkingMessages.AcceptSessionWithUser( steamId );

	internal static void Register( ILobby lobby )
	{
		_lobbies.Add( new WeakReference<ILobby>( lobby ) );

		if ( ActiveLobbies.Contains( lobby.Id ) )
		{
			AcceptPendingSessions( lobby );
		}
	}

	internal static void Unregister( ILobby lobby )
	{
		_lobbies.RemoveAll( x => !x.TryGetTarget( out var l ) || l == lobby );
	}

	// Several friend lobbies can time out on worker threads while Steam delivers updates on the main thread.
	static readonly ConcurrentDictionary<ulong, TaskCompletionSource<bool>> _refreshAwaiters = new();
	internal static async Task<bool> Refresh( Lobby lobby )
	{
		if ( !SteamNative.Matchmaking.RequestLobbyData( lobby.Id ) )
			return false;

		var awaiter = _refreshAwaiters.GetOrAdd( lobby.Id, static _ => new TaskCompletionSource<bool>() );

		// wait 5s for a success, otherwise fail
		using var cts = new CancellationTokenSource( TimeSpan.FromSeconds( 5 ) );
		cts.Token.Register( () =>
		{
			if ( _refreshAwaiters.TryRemove( new KeyValuePair<ulong, TaskCompletionSource<bool>>( lobby.Id, awaiter ) ) )
				awaiter.TrySetResult( false );
		} );

		return await awaiter.Task;
	}

	internal static void OnDataUpdate( ulong lobbyid, ulong targetid )
	{
		if ( lobbyid == targetid )
		{
			if ( _refreshAwaiters.TryRemove( lobbyid, out var awaiter ) )
			{
				awaiter.TrySetResult( true );
			}

			foreach ( var lobby in EnumerateLobbies( lobbyid ) )
			{
				lobby.OnLobbyUpdated();
			}
		}
		else
		{
			foreach ( var lobby in EnumerateLobbies( lobbyid ) )
			{
				lobby.OnMemberUpdated( new Friend( targetid ) );
			}
		}
	}

	internal static void OnChatMessage( ulong lobbyid, ulong memberid, ReadOnlySpan<byte> message )
	{
		using var data = ByteStream.CreateReader( message );

		foreach ( var lobby in EnumerateLobbies( lobbyid ) )
		{
			lobby.OnMemberMessage( new Friend( memberid ), data );
		}
	}

	internal static void OnEntered( ulong lobbyid )
	{
		ActiveLobbies.Add( lobbyid );

		foreach ( var lobby in EnumerateLobbies( lobbyid ) )
		{
			AcceptPendingSessions( lobby );
		}
	}

	/// <summary>
	/// Note there's not a callback for this afaik, so we call this manually
	/// </summary>
	internal static void OnLeave( ulong lobbyid )
	{
		log.Trace( $"Left Lobby [{lobbyid}]" );
		ActiveLobbies.Remove( lobbyid );

		// The menu may have released matchmaking before the game disposes its lobby socket.
		if ( SteamMatchmaking.IsAvailable )
		{
			SteamNative.Matchmaking.LeaveLobby( lobbyid );
		}
	}

	internal static void OnMemberLeave( ulong lobbyid, ulong memberid )
	{
		foreach ( var lobby in EnumerateLobbies( lobbyid ) )
		{
			lobby.OnMemberLeave( new Friend( memberid ) );
		}
	}

	internal static void OnMemberEntered( ulong lobbyid, ulong memberid )
	{
		// Their first message can get here before Steam tells us they joined, so take a session we ignored
		if ( memberid != 0 && ShouldAcceptSession( memberid ) )
		{
			AcceptSession( memberid );
		}

		foreach ( var lobby in EnumerateLobbies( lobbyid ) )
		{
			lobby.OnMemberEnter( new Friend( memberid ) );
		}
	}

	static void AcceptPendingSessions( ILobby lobby )
	{
		foreach ( var memberId in lobby.GetSessionMembers() )
		{
			if ( memberId != 0 && lobby.AcceptsSessionFrom( memberId ) )
			{
				AcceptSession( memberId );
			}
		}
	}

	/// <summary>
	/// Anyone can ask for a Steam messaging session with us. Only take them from members of a lobby we're
	/// in that uses them, so nobody else can send us anything.
	/// </summary>
	internal static bool ShouldAcceptSession( ulong steamId )
	{
		foreach ( var reference in _lobbies )
		{
			if ( !reference.TryGetTarget( out var lobby ) ) continue;
			if ( ActiveLobbies.Contains( lobby.Id ) && lobby.AcceptsSessionFrom( steamId ) ) return true;
		}

		return false;
	}

	internal static bool HasSessionMember( ulong steamId )
	{
		foreach ( var reference in _lobbies )
		{
			if ( !reference.TryGetTarget( out var lobby ) ) continue;
			if ( ActiveLobbies.Contains( lobby.Id ) && lobby.GetSessionMembers().Contains( steamId ) ) return true;
		}

		return false;
	}

	static readonly LobbyInviteFilter _invites = new();

	internal static void OnLobbyInvite( ulong lobbyid, ulong memberid )
	{
		Log.Info( $"Got invite to lobby {lobbyid} from {memberid}" );

		if ( IMenuSystem.Current is null )
			return;

		// Before the repeat filter, so it doesn't hold back someone else's invite to the same party
		var friend = new Friend( memberid );
		if ( friend.IsBlocked )
			return;

		if ( ActiveLobbies.Contains( lobbyid ) || !_invites.TryReceive( lobbyid, RealTime.Now ) )
			return;

		if ( PartyRoom.TryConsumePendingJoinRequest( lobbyid ) )
		{
			_ = PartyRoom.Join( new Sandbox.SteamApi.Lobby( lobbyid ) );
			return;
		}

		var lobby = new Sandbox.SteamApi.Lobby( lobbyid );

		// Up to the menu how it's shown - see IMenuSystem.OnPartyInvite
		using ( IMenuDll.Current?.PushScope() )
		{
			IMenuSystem.Current.OnPartyInvite( friend, () => _ = PartyRoom.Join( lobby ), null );
		}
	}

	static IEnumerable<ILobby> EnumerateLobbies( ulong id )
	{
		_lobbies.RemoveAll( x => !x.TryGetTarget( out var _ ) );

		return _lobbies.Select( x => x.TryGetTarget( out var l ) ? l : null ).Where( x => x is not null && x.Id == id ).ToArray();
	}
}
