using NativeEngine;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.SteamApi;

namespace Sandbox;

/// <summary>
/// Per-party rate limiter and decline list for incoming friend join requests.
/// </summary>
internal sealed class PartyJoinRequestFilter
{
	public const float CooldownSeconds = 30f;

	readonly Dictionary<ulong, float> _cooldowns = new();
	readonly HashSet<ulong> _declined = new();

	public bool CanAccept( ulong steamId, bool isOwner, int memberCount, int maxMembers, bool isMember, bool isFriend, bool isBlocked, float now )
	{
		if ( steamId == 0 || !isOwner || memberCount >= maxMembers || isMember || !isFriend || isBlocked )
			return false;

		if ( _declined.Contains( steamId ) )
			return false;

		if ( _cooldowns.TryGetValue( steamId, out var until ) && now < until )
			return false;

		return true;
	}

	public bool TryReceive( ulong steamId, bool isOwner, int memberCount, int maxMembers, bool isMember, bool isFriend, bool isBlocked, float now )
	{
		if ( !CanAccept( steamId, isOwner, memberCount, maxMembers, isMember, isFriend, isBlocked, now ) )
			return false;

		_cooldowns[steamId] = now + CooldownSeconds;
		return true;
	}

	public void MarkDeclined( ulong steamId )
	{
		if ( steamId != 0 )
			_declined.Add( steamId );
	}

	public void Clear()
	{
		_cooldowns.Clear();
		_declined.Clear();
	}
}

partial class PartyRoom
{
	internal const int JoinRequestChannel = 1;
	const float PendingJoinRequestTimeoutSeconds = 60f;

	readonly PartyJoinRequestFilter _joinRequests = new();
	static (ulong PartyId, float ExpiresAt) _pendingJoinRequest;

	bool CanAcceptJoinRequestFrom( ulong steamId )
	{
		if ( Current != this || !Owner.IsMe || MemberCount >= MaxMembers )
			return false;

		var friend = new Friend( steamId );
		return _joinRequests.CanAccept( steamId, Owner.IsMe, MemberCount, MaxMembers, isMember: false, friend.IsFriend, friend.IsBlocked, RealTime.Now );
	}

	unsafe void TickJoinRequests()
	{
		if ( !SteamNative.NetworkingMessages.IsAvailable() )
			return;

		const int batchSize = 8;
		nint* messages = stackalloc nint[batchSize];

		while ( true )
		{
			var count = SteamNative.NetworkingMessages.ReceiveMessagesOnChannel( JoinRequestChannel, (nint)messages, batchSize );
			if ( count <= 0 )
				break;

			try
			{
				for ( int i = 0; i < count; i++ )
				{
					var buffer = SteamNative.NetworkingMessages.GetMessageData( messages[i], out var size, out _, out var steamId );
					if ( steamId != 0 )
					{
						// Close immediately so a non-member session never stays open after asking.
						if ( LobbyManager.HasSessionMember( steamId ) )
							SteamNative.NetworkingMessages.CloseChannelWithUser( steamId, JoinRequestChannel );
						else
							SteamNative.NetworkingMessages.CloseSessionWithUser( steamId );
					}

					if ( steamId == 0 || Current != this || !Owner.IsMe || MemberCount >= MaxMembers )
						continue;

					if ( size < sizeof( int ) + sizeof( MessageIdentity ) + sizeof( ulong ) )
						continue;

					using var data = new ByteStream( (byte*)buffer, size );
					if ( data.Read<int>() != ProtocolIdentity )
						continue;

					if ( data.Read<MessageIdentity>() != MessageIdentity.JoinRequest )
						continue;

					var requestedPartyId = data.Read<ulong>();
					if ( requestedPartyId != Id.ValueUnsigned )
						continue;

					var friend = new Friend( steamId );
					var isMember = steamLobby.GetMemberIds().Contains( steamId );
					if ( !_joinRequests.TryReceive( steamId, Owner.IsMe, MemberCount, MaxMembers, isMember, friend.IsFriend, friend.IsBlocked, RealTime.Now ) )
						continue;

					if ( IMenuSystem.Current is null )
						continue;

					using ( IMenuDll.Current?.PushScope() )
					{
						IMenuSystem.Current.OnPartyJoinRequest( friend,
							() =>
							{
								if ( Current == this && Owner.IsMe && MemberCount < MaxMembers )
									InviteFriend( friend.Id );
							},
							() => _joinRequests.MarkDeclined( steamId ) );
					}
				}
			}
			finally
			{
				SteamNative.NetworkingMessages.ReleaseMessages( (nint)messages, count );
			}
		}
	}

	internal static unsafe bool RequestJoin( ulong partyId, ulong ownerSteamId )
	{
		if ( partyId == 0 || ownerSteamId == 0 || !SteamNative.NetworkingMessages.IsAvailable() )
			return false;

		if ( ownerSteamId == SteamClient.SteamId.ValueUnsigned || Current?.Id.ValueUnsigned == partyId )
			return false;

		if ( PendingJoinRequestPartyId == partyId )
			return false;

		var owner = new Friend( ownerSteamId );
		if ( !owner.IsFriend || owner.IsBlocked )
			return false;

		using var bs = ByteStream.Create( 32 );
		bs.Write( ProtocolIdentity );
		bs.Write( MessageIdentity.JoinRequest );
		bs.Write( partyId );

		Result result;
		fixed ( byte* pData = bs.ToSpan() )
		{
			result = SteamNative.NetworkingMessages.SendMessageToUser( ownerSteamId, (IntPtr)pData, bs.Length, NetFlags.Reliable, JoinRequestChannel );
		}

		if ( result != Result.OK )
			return false;

		_pendingJoinRequest = (partyId, RealTime.Now + PendingJoinRequestTimeoutSeconds);
		return true;
	}

	internal static ulong PendingJoinRequestPartyId => GetPendingJoinRequestPartyId( RealTime.Now );

	internal static ulong GetPendingJoinRequestPartyId( float now ) => now < _pendingJoinRequest.ExpiresAt ? _pendingJoinRequest.PartyId : 0;

	internal static bool TryConsumePendingJoinRequest( ulong partyId ) => TryConsumePendingJoinRequest( partyId, RealTime.Now );

	internal static bool TryConsumePendingJoinRequest( ulong partyId, float now )
	{
		if ( partyId == 0 || GetPendingJoinRequestPartyId( now ) != partyId )
			return false;

		_pendingJoinRequest = default;
		return true;
	}

	internal static void SetPendingJoinRequestForTest( ulong partyId, float expiresAt ) => _pendingJoinRequest = (partyId, expiresAt);

	internal static void ClearPendingJoinRequest() => _pendingJoinRequest = default;
}
