using Sandbox.SteamApi;

namespace NetworkTests;

[TestClass]
public class FriendBlockedTests
{
	// Steam's "Blocked" is only an ignored friend request, its "Ignored" is really blocking someone
	[TestMethod]
	public void OnlyBlockingSomeoneCountsAsBlocked()
	{
		Assert.IsTrue( Friend.IsBlockedRelationship( Relationship.Ignored ) );
		Assert.IsTrue( Friend.IsBlockedRelationship( Relationship.IgnoredFriend ) );
		Assert.IsFalse( Friend.IsBlockedRelationship( Relationship.Blocked ) );
		Assert.IsFalse( Friend.IsBlockedRelationship( Relationship.None ) );
		Assert.IsFalse( Friend.IsBlockedRelationship( Relationship.Friend ) );
	}
}
