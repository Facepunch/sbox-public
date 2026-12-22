using System.Text.Json.Nodes;
using Sandbox.Internal;

namespace SceneTests.GameObjects;

// An owner's refresh only reaches its own network object; the host's can restructure anything, as before
[TestClass]
[DoNotParallelize]
public class NetworkRefreshContainmentTest
{
	TypeLibrary _oldTypeLibrary;

	[TestInitialize]
	public void TestInitialize()
	{
		_oldTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
	}

	[TestCleanup]
	public void TestCleanup() => Game.TypeLibrary = _oldTypeLibrary;

	static ObjectRefreshMsg RefreshAdding( GameObject root, GameObject child )
	{
		var msg = root._net.GetRefreshMessage();
		var json = JsonNode.Parse( msg.JsonData ).AsObject();

		if ( json[GameObject.JsonKeys.Children] is not JsonArray children )
			json[GameObject.JsonKeys.Children] = children = new JsonArray();

		children.Add( child.Serialize() );
		msg.JsonData = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes( json );
		return msg;
	}

	[TestMethod]
	public void OwnerRefreshLeavesNestedNetworkObjectsAlone()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var clientAndHost = new ClientAndHost( SharedTypeLibrary.EngineAndTests );
		clientAndHost.BecomeHost();

		var outer = new GameObject( scene, true, "Outer" );
		outer.NetworkSpawn( clientAndHost.Client );

		var nested = new GameObject( outer, true, "Nested" );
		nested.NetworkSpawn( clientAndHost.Host );
		var inner = new GameObject( nested, true, "Inner" );

		outer._net.OnRefreshMessage( clientAndHost.Client, RefreshAdding( outer, inner ) );

		Assert.AreEqual( nested, inner.Parent, "The owner of the outer object took a part of a nested network object it doesn't own" );
	}

	[TestMethod]
	public void HostRefreshCanMoveObjectsIn()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var clientAndHost = new ClientAndHost( SharedTypeLibrary.EngineAndTests );
		clientAndHost.BecomeHost();

		var root = new GameObject( scene, true, "Root" );
		root.NetworkSpawn( clientAndHost.Host );

		var elsewhere = new GameObject( scene, true, "Elsewhere" );
		var moved = new GameObject( elsewhere, true, "Moved" );

		root._net.OnRefreshMessage( clientAndHost.Host, RefreshAdding( root, moved ) );

		Assert.AreEqual( root, moved.Parent );
	}

	[TestMethod]
	public void OwnerRefreshCantMoveObjectsIn()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var clientAndHost = new ClientAndHost( SharedTypeLibrary.EngineAndTests );
		clientAndHost.BecomeHost();

		var root = new GameObject( scene, true, "Root" );
		root.NetworkSpawn( clientAndHost.Client );

		var elsewhere = new GameObject( scene, true, "Elsewhere" );
		var moved = new GameObject( elsewhere, true, "Moved" );

		root._net.OnRefreshMessage( clientAndHost.Client, RefreshAdding( root, moved ) );

		Assert.AreEqual( elsewhere, moved.Parent );
	}

	[TestMethod]
	public void HandoffMergeMovesHostOnlyObjectsBetweenParents()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var clientAndHost = new ClientAndHost( SharedTypeLibrary.EngineAndTests );
		clientAndHost.BecomeHost();

		var from = new GameObject( scene, true, "From" ) { NetworkMode = NetworkMode.Never };
		var to = new GameObject( scene, true, "To" ) { NetworkMode = NetworkMode.Never };
		var moved = new GameObject( from, true, "Moved" ) { NetworkMode = NetworkMode.Never };

		var fromJson = from.Serialize();
		fromJson[GameObject.JsonKeys.Children] = new JsonArray();
		var toJson = to.Serialize();
		toJson[GameObject.JsonKeys.Children] = new JsonArray( moved.Serialize() );

		using ( CallbackBatch.Batch() )
		{
			SceneNetworkSystem.MergeLocalObjects( scene, new JsonArray( fromJson, toJson ), null );
		}

		Assert.IsTrue( moved.IsValid(), "The host's handoff lost a host-only object it moved" );
		Assert.AreEqual( to, moved.Parent );
	}
}
