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
			return LobbyManager.ShouldAcceptSession( steamId );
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
		var accepted = LobbyManager.ShouldAcceptSession( Member );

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
}
