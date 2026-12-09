using System;
using System.Collections.Generic;

namespace NetworkTests;

/// <summary>
/// Who may open a Steam messaging session with us.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LobbySessionTests
{
	const ulong LobbyId = 31;
	const ulong Member = 1001;
	const ulong Stranger = 1002;

	sealed class FakeLobby( bool usesSessions ) : ILobby
	{
		public ulong Id => LobbyId;
		public void OnMemberEnter( Friend friend ) { }
		public void OnMemberLeave( Friend friend ) { }
		public void OnMemberUpdated( Friend friend ) { }
		public void OnLobbyUpdated() { }

		bool ILobby.AcceptsSessionFrom( ulong steamId ) => usesSessions && steamId == Member;
		IEnumerable<ulong> ILobby.GetSessionMembers() => usesSessions ? [Member, Stranger] : [Member];
	}

	sealed class ChatOnlyLobby : ILobby
	{
		public ulong Id => LobbyId;
		public void OnMemberEnter( Friend friend ) { }
		public void OnMemberLeave( Friend friend ) { }
		public void OnMemberUpdated( Friend friend ) { }
		public void OnLobbyUpdated() { }
	}

	static bool Ask( ILobby lobby, bool entered, ulong steamId )
	{
		var previousAccept = LobbyManager.AcceptSession;
		LobbyManager.AcceptSession = _ => { };
		LobbyManager.Register( lobby );
		if ( entered ) LobbyManager.OnEntered( LobbyId );

		try
		{
			return Sandbox.SteamApi.Callbacks.ShouldAcceptSession( steamId );
		}
		finally
		{
			LobbyManager.ActiveLobbies.Remove( LobbyId );
			LobbyManager.Unregister( lobby );
			LobbyManager.AcceptSession = previousAccept;
		}
	}

	static List<ulong> CaptureAccepted( Action<List<ulong>> act, ILobby lobby )
	{
		var accepted = new List<ulong>();
		var previousAccept = LobbyManager.AcceptSession;
		LobbyManager.AcceptSession = accepted.Add;

		try
		{
			act( accepted );
			return accepted;
		}
		finally
		{
			LobbyManager.ActiveLobbies.Remove( LobbyId );
			LobbyManager.Unregister( lobby );
			LobbyManager.AcceptSession = previousAccept;
		}
	}

	[TestMethod]
	public void LobbySession_FromMember_IsAccepted()
	{
		// Arrange
		var lobby = new FakeLobby( usesSessions: true );

		// Act
		var accepted = Ask( lobby, entered: true, Member );

		// Assert
		Assert.IsTrue( accepted );
	}

	[TestMethod]
	public void LobbySession_FromStranger_IsRefused()
	{
		// Arrange
		var lobby = new FakeLobby( usesSessions: true );

		// Act
		var accepted = Ask( lobby, entered: true, Stranger );

		// Assert
		Assert.IsFalse( accepted );
	}

	[TestMethod]
	public void LobbySession_WithNoLobby_IsRefused()
	{
		// Arrange: nothing registered

		// Act
		var accepted = Sandbox.SteamApi.Callbacks.ShouldAcceptSession( Member );

		// Assert
		Assert.IsFalse( accepted );
	}

	/// <summary>
	/// A lobby has to opt in, so one that only chats can't be used to reach its members.
	/// </summary>
	[TestMethod]
	public void LobbySession_FromChatOnlyLobbyMember_IsRefused()
	{
		// Arrange
		var lobby = new ChatOnlyLobby();

		// Act
		var accepted = Ask( lobby, entered: true, Member );

		// Assert
		Assert.IsFalse( accepted );
	}

	[TestMethod]
	public void LobbySession_FromLobbyWeAreNotIn_IsRefused()
	{
		// Arrange
		var lobby = new FakeLobby( usesSessions: true );

		// Act
		var accepted = Ask( lobby, entered: false, Member );

		// Assert
		Assert.IsFalse( accepted );
	}

	[TestMethod]
	public void LobbySession_RegisterAfterEntered_AcceptsExistingMembers()
	{
		// Arrange
		var lobby = new FakeLobby( usesSessions: true );

		// Act
		var accepted = CaptureAccepted( _ =>
		{
			LobbyManager.OnEntered( LobbyId );
			LobbyManager.Register( lobby );
		}, lobby );

		// Assert
		CollectionAssert.AreEqual( new[] { Member }, accepted );
	}

	[TestMethod]
	public void LobbySession_EnteredAfterRegister_AcceptsExistingMembers()
	{
		// Arrange
		var lobby = new FakeLobby( usesSessions: true );

		// Act
		var accepted = CaptureAccepted( _ =>
		{
			LobbyManager.Register( lobby );
			LobbyManager.OnEntered( LobbyId );
		}, lobby );

		// Assert
		CollectionAssert.AreEqual( new[] { Member }, accepted );
	}

	[TestMethod]
	public void LobbySession_ChatOnlyLobbyOnJoin_DoesNotAcceptSessions()
	{
		// Arrange
		var lobby = new ChatOnlyLobby();

		// Act
		var accepted = CaptureAccepted( _ =>
		{
			LobbyManager.OnEntered( LobbyId );
			LobbyManager.Register( lobby );
		}, lobby );

		// Assert
		Assert.AreEqual( 0, accepted.Count );
	}

	[TestMethod]
	public void LobbySession_OnMemberEntered_AcceptsOnlyAllowedMembers()
	{
		// Arrange
		var lobby = new FakeLobby( usesSessions: true );

		// Act
		var accepted = CaptureAccepted( list =>
		{
			LobbyManager.OnEntered( LobbyId );
			LobbyManager.Register( lobby );
			list.Clear();

			LobbyManager.OnMemberEntered( LobbyId, Member );
			LobbyManager.OnMemberEntered( LobbyId, Stranger );
		}, lobby );

		// Assert
		CollectionAssert.AreEqual( new[] { Member }, accepted );
	}

	[TestMethod]
	public void PartyJoinRequestFilter_AllowsUnblockedFriendWhenOwnerAndOpen()
	{
		var filter = new PartyJoinRequestFilter();

		Assert.IsTrue( filter.TryReceive( Member, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 10f ) );
	}

	[TestMethod]
	public void PartyJoinRequestFilter_RejectsNonFriendBlockedNonOwnerFullAndMember()
	{
		var filter = new PartyJoinRequestFilter();

		Assert.IsFalse( filter.CanAccept( Stranger, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: false, isBlocked: false, now: 10f ) );
		Assert.IsFalse( filter.CanAccept( Stranger, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: true, now: 10f ) );
		Assert.IsFalse( filter.CanAccept( Member, isOwner: false, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 10f ) );
		Assert.IsFalse( filter.CanAccept( Member, isOwner: true, memberCount: 4, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 10f ) );
		Assert.IsFalse( filter.CanAccept( Member, isOwner: true, memberCount: 2, maxMembers: 4, isMember: true, isFriend: true, isBlocked: false, now: 10f ) );
	}

	[TestMethod]
	public void PartyJoinRequestFilter_EnforcesCooldownAndDeclined()
	{
		var filter = new PartyJoinRequestFilter();

		Assert.IsTrue( filter.TryReceive( Member, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 10f ) );
		Assert.IsFalse( filter.CanAccept( Member, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 15f ) );
		Assert.IsTrue( filter.CanAccept( Member, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 10f + PartyJoinRequestFilter.CooldownSeconds ) );

		filter.MarkDeclined( Member );
		Assert.IsFalse( filter.CanAccept( Member, isOwner: true, memberCount: 1, maxMembers: 4, isMember: false, isFriend: true, isBlocked: false, now: 100f ) );
	}

	[TestMethod]
	public void PartyRoom_TryConsumePendingJoinRequest_MatchesAndConsumesOnce()
	{
		try
		{
			PartyRoom.SetPendingJoinRequestForTest( LobbyId, expiresAt: 50f );

			Assert.IsFalse( PartyRoom.TryConsumePendingJoinRequest( LobbyId + 1, now: 20f ) );
			Assert.IsFalse( PartyRoom.TryConsumePendingJoinRequest( LobbyId, now: 60f ) );
			Assert.AreEqual( LobbyId, PartyRoom.GetPendingJoinRequestPartyId( now: 20f ) );
			Assert.IsTrue( PartyRoom.TryConsumePendingJoinRequest( LobbyId, now: 20f ) );
			Assert.IsFalse( PartyRoom.TryConsumePendingJoinRequest( LobbyId, now: 20f ) );
		}
		finally
		{
			PartyRoom.ClearPendingJoinRequest();
		}
	}

	[TestMethod]
	public void LobbySession_HasSessionMember_MatchesActiveSessionLobbyMembersOnly()
	{
		var lobby = new FakeLobby( usesSessions: true );
		var chatOnly = new ChatOnlyLobby();
		var previousAccept = LobbyManager.AcceptSession;
		LobbyManager.AcceptSession = _ => { };

		try
		{
			LobbyManager.Register( lobby );
			Assert.IsFalse( LobbyManager.HasSessionMember( Member ) );

			LobbyManager.OnEntered( LobbyId );
			Assert.IsTrue( LobbyManager.HasSessionMember( Member ) );
			Assert.IsFalse( LobbyManager.HasSessionMember( 9999 ) );

			LobbyManager.ActiveLobbies.Remove( LobbyId );
			LobbyManager.Unregister( lobby );

			LobbyManager.Register( chatOnly );
			LobbyManager.OnEntered( LobbyId );
			Assert.IsFalse( LobbyManager.HasSessionMember( Member ) );
		}
		finally
		{
			LobbyManager.ActiveLobbies.Remove( LobbyId );
			LobbyManager.Unregister( lobby );
			LobbyManager.Unregister( chatOnly );
			LobbyManager.AcceptSession = previousAccept;
		}
	}
}
