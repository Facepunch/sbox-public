using System.Linq;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class ServerTokenTests
{
	// One of each kind of Steam ID, by its account type
	const ulong WithToken = 85568392937134436;
	const ulong NoToken = 90300423135554577;
	const ulong Lobby = 109775240917155882;
	const ulong Player = 76561197960265770;

	[TestMethod]
	public void OnlyDedicatedServersWithNoTokenAreAnonymous()
	{
		Assert.IsTrue( new LobbyInformation { LobbyId = NoToken, OwnerId = NoToken }.IsAnonymousServer );
		Assert.IsFalse( new LobbyInformation { LobbyId = WithToken, OwnerId = WithToken }.IsAnonymousServer );
		Assert.IsFalse( new LobbyInformation { LobbyId = Lobby, OwnerId = Player }.IsAnonymousServer );
		Assert.IsFalse( default( LobbyInformation ).IsAnonymousServer );
	}

	[TestMethod]
	public void JoiningTriesServersWithNoTokenAfterTheOthersButBeforeEmptyOnes()
	{
		LobbyInformation[] servers =
		[
			new() { Name = "empty", LobbyId = WithToken },
			new() { Name = "busy, no token", LobbyId = NoToken, Members = 100 },
			new() { Name = "empty, no token", LobbyId = NoToken },
			new() { Name = "quiet", LobbyId = WithToken, Members = 1 },
			new() { Name = "lobby", LobbyId = Lobby, OwnerId = Player, Members = 3 },
		];

		var names = servers.OrderBy( x => x.JoinOrder ).ThenByDescending( x => x.Members ).Select( x => x.Name ).ToArray();

		CollectionAssert.AreEqual( new[] { "lobby", "quiet", "busy, no token", "empty", "empty, no token" }, names );
	}

	[TestMethod]
	public void QuickPlayTriesWhereFriendsAreFirst()
	{
		LobbyInformation[] servers =
		[
			new() { Name = "doesn't answer", LobbyId = WithToken + 1, Members = 200 },
			new() { Name = "busy", LobbyId = WithToken, Members = 100 },
			new() { Name = "busy, no token", LobbyId = NoToken, Members = 150 },
			new() { Name = "with a friend", LobbyId = Lobby, OwnerId = Player, Members = 2 },
			new() { Name = "with a friend, no token", LobbyId = NoToken + 1, Members = 50 },
		];

		var names = Networking.QuickPlayOrder( servers, [Lobby, NoToken + 1], x => x.LobbyId == WithToken + 1 ).Select( x => x.Name ).ToArray();

		CollectionAssert.AreEqual( new[] { "with a friend", "with a friend, no token", "busy", "busy, no token", "doesn't answer" }, names );
	}
}
