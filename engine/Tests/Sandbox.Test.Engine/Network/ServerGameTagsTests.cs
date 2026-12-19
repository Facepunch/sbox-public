using Sandbox.Network;
using System.Collections.Generic;

namespace NetworkTests;

/// <summary>
/// Dedicated server data goes to Steam as game tags, which can't be longer than 127 bytes.
/// </summary>
[TestClass]
public class ServerGameTagsTests
{
	[TestMethod]
	public void ShortDataIsKeptWhole()
	{
		var dropped = new List<string>();
		var tags = DedicatedServer.FitGameTags( new Dictionary<string, string> { { "protocol", "12" }, { "hdn", "0" } }, dropped );

		Assert.AreEqual( "protocol:12,hdn:0", tags );
		Assert.AreEqual( 0, dropped.Count );
	}

	[TestMethod]
	public void EntriesPastTheLimitAreDroppedWhole()
	{
		var data = new List<KeyValuePair<string, string>>
		{
			new( "gameident", new string( 'a', 100 ) ),
			new( "beat", "1234567890123456789012345" ),
			new( "hdn", "0" ),
		};

		var dropped = new List<string>();
		var tags = DedicatedServer.FitGameTags( data, dropped );

		Assert.AreEqual( $"gameident:{new string( 'a', 100 )}", tags );
		CollectionAssert.AreEqual( new[] { "beat", "hdn" }, dropped );
	}

	[TestMethod]
	public void ServerListEntriesGoFirst()
	{
		// The engine's own entries for a game with a 31-character ident and a 27-character scene path come to 138 bytes.
		// In the order they're set, the last two (hdn and api) wouldn't fit, and the server list, which asks Steam for
		// hdn:0, would never show the server.
		var data = new Dictionary<string, string>
		{
			{ "revision", "462339" },
			{ "protocol", "1134" },
			{ "gameident", "studio.a_long_game_name_example" },
			{ "mapident", "scenes/a_long_level01.scene" },
			{ "buildid", "26.12.18" },
			{ "hdn", "0" },
			{ "api", "40" },
		};

		var dropped = new List<string>();
		var tags = DedicatedServer.FitGameTags( DedicatedServer.InTagOrder( data ), dropped );

		Assert.AreEqual( "protocol:1134,hdn:0,gameident:studio.a_long_game_name_example,mapident:scenes/a_long_level01.scene,revision:462339", tags );
		CollectionAssert.AreEqual( new[] { "buildid", "api" }, dropped );
	}

	[TestMethod]
	public void GameDataKeepsItsOrderAfterTheServerListEntries()
	{
		var data = new Dictionary<string, string>
		{
			{ "zeta", "1" },
			{ "gameident", "org.game" },
			{ "alpha", "2" },
			{ "hdn", "0" },
		};

		var keys = new List<string>();
		foreach ( var kv in DedicatedServer.InTagOrder( data ) )
			keys.Add( kv.Key );

		CollectionAssert.AreEqual( new[] { "hdn", "gameident", "zeta", "alpha" }, keys );
	}

	[TestMethod]
	public void ExactlyTheLimitFits()
	{
		// "k:" plus 125 characters is 127 bytes
		var dropped = new List<string>();
		var tags = DedicatedServer.FitGameTags( new Dictionary<string, string> { { "k", new string( 'x', 125 ) } }, dropped );

		Assert.AreEqual( DedicatedServer.MaxGameTagBytes, tags.Length );
		Assert.AreEqual( 0, dropped.Count );
	}

	[TestMethod]
	public void LimitCountsUtf8Bytes()
	{
		// 60 two-byte characters are 120 bytes, so "k:" plus them is 122 and a second entry no longer fits
		var data = new List<KeyValuePair<string, string>>
		{
			new( "k", new string( 'é', 60 ) ),
			new( "map", "gm_flat" ),
		};

		var dropped = new List<string>();
		var tags = DedicatedServer.FitGameTags( data, dropped );

		Assert.AreEqual( $"k:{new string( 'é', 60 )}", tags );
		CollectionAssert.AreEqual( new[] { "map" }, dropped );
	}
}
