using Sandbox.Internal;
using System.Linq;
using System.Text.Json.Nodes;

namespace SceneTests;

/// <summary>
/// A scene file loaded from its JSON keeps the parsed nodes of its objects instead of copies of them: they read as the
/// file's text does, upgraded or not, and can go into another tree.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SceneFileLoadTests
{
	TypeLibrary _oldTypeLibrary;

	[TestInitialize]
	public void TestInitialize()
	{
		_oldTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.Engine;
		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );
	}

	[TestCleanup]
	public void Cleanup() => Game.TypeLibrary = _oldTypeLibrary;

	const string OldScene = """
	{
		"Id": "a4889b20-837d-4244-83bd-0447c0aeaf71",
		"Title": "Old scene",
		"SceneProperties": { "FixedUpdateFrequency": 50 },
		"GameObjects": [
			{ "Id": "b58c23e1-9467-4a50-aeef-3a304aac2726", "Name": "No flags" },
			{ "__guid": "c6d92f14-8e37-42a1-b5d3-9f21c8a8f982", "Name": "Flagged", "Flags": 2, "Children": [ { "Name": "Child" } ] }
		]
	}
	""";

	const string CurrentScene = """
	{
		"__version": 3,
		"__guid": "a4889b20-837d-4244-83bd-0447c0aeaf71",
		"SceneProperties": { "FixedUpdateFrequency": 50 },
		"GameObjects": [
			{ "__guid": "b58c23e1-9467-4a50-aeef-3a304aac2726", "Name": "First", "Flags": 0, "Children": [], "Components": [] },
			{ "__guid": "c6d92f14-8e37-42a1-b5d3-9f21c8a8f982", "Name": "Second", "Flags": 2, "Children": [], "Components": [] }
		]
	}
	""";

	[TestMethod]
	public void AnUpgradedSceneReadsAsItsTextWould()
	{
		var scene = new SceneFile();
		scene.LoadFromJson( OldScene );

		// The scene information object the upgrade adds, then the file's
		Assert.AreEqual( 3, scene.GameObjects.Length );
		var noFlags = scene.GameObjects.Single( x => (string)x["Name"] == "No flags" );

		// What the upgraders wrote reads as parsed text: an int as a long, a Guid as a string
		Assert.AreEqual( 0L, (long)noFlags["Flags"] );
		Assert.AreEqual( "b58c23e1-9467-4a50-aeef-3a304aac2726", (string)noFlags["__guid"] );
		var information = scene.GameObjects.Single( x => (string)x["Name"] == "Scene Information" );
		Assert.IsTrue( (bool)information["Enabled"] );
		Assert.IsTrue( System.Guid.TryParse( (string)information["Id"], out _ ) );
		Assert.AreEqual( "Old scene", (string)scene.SceneProperties["Metadata"]["Title"] );
		Assert.AreEqual( 2L, (long)scene.GameObjects.Single( x => (string)x["Name"] == "Flagged" )["Flags"] );
	}

	[TestMethod]
	public void TakenNodesCanGoIntoAnotherTree()
	{
		var scene = new SceneFile();
		scene.LoadFromJson( CurrentScene );

		Assert.AreEqual( 2, scene.GameObjects.Length );
		Assert.AreEqual( "First", (string)scene.GameObjects[0]["Name"] );
		Assert.AreEqual( 2L, (long)scene.GameObjects[1]["Flags"] );
		Assert.AreEqual( 50, (int)scene.SceneProperties["FixedUpdateFrequency"] );

		// Detached from the parsed file, so they can be added elsewhere
		foreach ( var gameObject in scene.GameObjects )
			Assert.IsNull( gameObject.Parent );
		Assert.IsNull( scene.SceneProperties.Parent );
		var tree = new JsonArray( scene.GameObjects.Cast<JsonNode>().ToArray() );
		Assert.AreEqual( 2, tree.Count );
	}

	[TestMethod]
	public void ASceneSerializesAsItLoaded()
	{
		var scene = new SceneFile();
		scene.LoadFromJson( CurrentScene );
		var saved = scene.Serialize();

		var again = new SceneFile();
		again.LoadFromJson( saved.ToJsonString() );
		Assert.AreEqual( 2, again.GameObjects.Length );
		Assert.AreEqual( "Second", (string)again.GameObjects[1]["Name"] );
	}
}
