using System.Linq;

namespace NetworkTests;

/// <summary>
/// The <c>kick</c> command finds who to kick by Steam Id, else whole name, else a part of a name that only one player has.
/// </summary>
[TestClass]
public class KickTargetTests
{
	// Bobby is listed before Bob on purpose: "kick Bob" used to take the first name containing it
	static readonly (string Name, string SteamId)[] Players =
	[
		("Bobby", "76561198000000002"),
		("Bob", "76561198000000001"),
		("Roberta", "76561198000000003"),
		("Alice", "76561198000000004"),
	];

	static string[] Find( string id ) => Networking.FindKickTargets( Players, id, p => p.SteamId, p => p.Name ).Select( p => p.Name ).ToArray();

	[TestMethod]
	public void SteamIdPicksThatPlayer()
	{
		CollectionAssert.AreEqual( new[] { "Bobby" }, Find( "76561198000000002" ) );
	}

	[TestMethod]
	public void WholeNameWinsOverNamesThatContainIt()
	{
		CollectionAssert.AreEqual( new[] { "Bob" }, Find( "Bob" ) );
		CollectionAssert.AreEqual( new[] { "Bob" }, Find( "bob" ) );
	}

	[TestMethod]
	public void UniquePartOfANameFindsThePlayer()
	{
		CollectionAssert.AreEqual( new[] { "Alice" }, Find( "lic" ) );
	}

	[TestMethod]
	public void PartSharedByPlayersFindsAllOfThem()
	{
		CollectionAssert.AreEquivalent( new[] { "Bobby", "Bob", "Roberta" }, Find( "b" ) );
	}

	[TestMethod]
	public void NoMatchFindsNobody()
	{
		Assert.AreEqual( 0, Find( "Charlie" ).Length );
	}
}
