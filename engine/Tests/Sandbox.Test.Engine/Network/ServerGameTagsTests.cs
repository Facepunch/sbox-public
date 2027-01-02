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
