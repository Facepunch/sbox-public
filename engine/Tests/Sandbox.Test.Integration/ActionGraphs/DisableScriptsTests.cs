using System;
using System.Text.Json.Nodes;
using Facepunch.ActionGraphs;
using Sandbox.Internal;

namespace ActionGraphTests;

public class ScriptHolder : Component
{
}

public class ResourceHolder : Component
{
	[Sandbox.Property] public ExampleResource Resource { get; set; }
	[Sandbox.Property] public PrefabFile Prefab { get; set; }
}

// Game code can deserialize player data after an await, where the network message's script guard has already ended
[TestClass]
[DoNotParallelize]
public class DisableScriptsTests : ActionGraphTestBase
{
	TypeLibrary _oldTypeLibrary;

	[TestInitialize]
	public void SetTypeLibrary()
	{
		_oldTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = TypeLibrary;
	}

	[TestCleanup]
	public void RestoreTypeLibrary() => Game.TypeLibrary = _oldTypeLibrary;

	static JsonObject ObjectWithScript()
	{
		var source = new GameObject( false );
		source.Components.Create<ScriptHolder>();
		var json = source.Serialize();
		source.Destroy();

		json["Components"][0][nameof( Component.OnComponentStart )] = new JsonObject();
		return json;
	}

	static Action Load( JsonObject json, bool disableScripts )
	{
		var go = new GameObject( false );
		go.Deserialize( json, new GameObject.DeserializeOptions { DisableScripts = disableScripts } );
		return go.Components.Get<ScriptHolder>( true ).OnComponentStart;
	}

	[TestMethod]
	public void ScriptsAreRefusedWhenDisabled()
	{
		using var scope = new Scene().Push();

		Assert.IsNull( Load( ObjectWithScript(), disableScripts: true ) );
	}

	// Inside an outer batch the components' properties are read when the batch ends, after Deserialize returned
	[TestMethod]
	public void ScriptsAreRefusedWhenDisabledInsideABatch()
	{
		using var scope = new Scene().Push();

		var go = new GameObject( false );
		using ( CallbackBatch.Batch() )
		{
			go.Deserialize( ObjectWithScript(), new GameObject.DeserializeOptions { DisableScripts = true } );
		}

		Assert.IsNull( go.Components.Get<ScriptHolder>( true ).OnComponentStart );
	}

	const string PrefabPath = "disable_scripts_test.prefab";

	static IDisposable RegisterPrefab() => SceneTests.Helpers.RegisterPrefabFromJson( PrefabPath, new JsonObject
	{
		{ "Id", Guid.NewGuid() },
		{ "Name", "Holder" },
		{ "Enabled", true },
		{ "Components", new JsonArray( new JsonObject { { "__type", typeof( ScriptHolder ).FullName }, { "__guid", Guid.NewGuid() } } ) }
	}.ToJsonString() );

	// A prefab instance pushes its prefab's ActionGraph options, which must not replace the disabled mode
	[TestMethod]
	public void PrefabInstanceScriptsAreRefusedWhenDisabled()
	{
		using var scope = new Scene().Push();
		using var prefab = RegisterPrefab();

		var json = ObjectWithScript();
		json[GameObject.JsonKeys.NetworkedPrefabInstance] = PrefabPath;

		Assert.IsNull( Load( json, disableScripts: true ) );
	}

	[TestMethod]
	public void PrefabInstanceScriptsAreRefusedWhenDisabledInsideABatch()
	{
		using var scope = new Scene().Push();
		using var prefab = RegisterPrefab();

		var json = ObjectWithScript();
		json[GameObject.JsonKeys.NetworkedPrefabInstance] = PrefabPath;

		var go = new GameObject( false );
		using ( CallbackBatch.Batch() )
		{
			go.Deserialize( json, new GameObject.DeserializeOptions { DisableScripts = true } );
		}

		Assert.IsNull( go.Components.Get<ScriptHolder>( true ).OnComponentStart );
	}

	// Network messages from untrusted senders hold the disabled scope around the handler, which flushes its own batch
	[TestMethod]
	public void PrefabInstanceScriptsAreRefusedInsideAnUntrustedMessage()
	{
		using var scope = new Scene().Push();
		using var prefab = RegisterPrefab();

		var json = ObjectWithScript();
		json[GameObject.JsonKeys.NetworkedPrefabInstance] = PrefabPath;

		var go = new GameObject( false );
		using ( Json.DisableScriptDeserialization() )
		using ( CallbackBatch.Batch() )
		{
			go.Deserialize( json );
		}

		Assert.IsNull( go.Components.Get<ScriptHolder>( true ).OnComponentStart );
	}

	[TestMethod]
	public void PrefabInstanceScriptsLoadByDefault()
	{
		using var scope = new Scene().Push();
		using var prefab = RegisterPrefab();

		var json = ObjectWithScript();
		json[GameObject.JsonKeys.NetworkedPrefabInstance] = PrefabPath;

		Assert.IsNotNull( Load( json, disableScripts: false ) );
	}

	[TestMethod]
	public void ScriptsLoadByDefault()
	{
		using var scope = new Scene().Push();

		Assert.IsNotNull( Load( ObjectWithScript(), disableScripts: false ) );
	}

	JsonObject HolderWithGraph( string title )
	{
		var graph = ActionGraph.CreateDelegate<Action>( Nodes );
		graph.Graph.Title = title;

		var go = new GameObject( false );
		go.Components.Create<ScriptHolder>().OnComponentStart = graph;
		var json = go.Serialize();
		go.Destroy();

		return json;
	}

	static void NewIds( JsonObject json )
	{
		json["__guid"] = Guid.NewGuid();
		json["Components"][0]["__guid"] = Guid.NewGuid();
	}

	static string GraphTitle( GameObject go ) => go.Components.Get<ScriptHolder>( true ).OnComponentStart?.GetActionGraphInstance()?.Graph.Title;

	// What another client sends when it spawns the prefab: its components in full, graphs included
	JsonObject SpawnedPrefab( string path, out IDisposable prefab )
	{
		var json = HolderWithGraph( "Trusted" );
		prefab = SceneTests.Helpers.RegisterPrefabFromJson( path, json.ToJsonString() );

		NewIds( json );
		json[GameObject.JsonKeys.NetworkedPrefabInstance] = path;
		return json;
	}

	static GameObject ReceiveUntrusted( JsonObject json )
	{
		var go = new GameObject( false );
		using ( Json.DisableScriptDeserialization() )
		using ( CallbackBatch.Batch() )
		{
			go.Deserialize( json );
		}

		return go;
	}

	// The receiver binds the graphs of its own copy of the prefab, so client-spawned prefabs keep their behaviour
	[TestMethod]
	public void NetworkedPrefabTakesGraphsFromTheLocalPrefab()
	{
		using var scope = new Scene().Push();
		var json = SpawnedPrefab( "disable_scripts_spawned.prefab", out var prefab );
		using var _ = prefab;

		Assert.AreEqual( "Trusted", GraphTitle( ReceiveUntrusted( json ) ) );
	}

	[TestMethod]
	public void NetworkedPrefabIgnoresTheSentGraphBody()
	{
		using var scope = new Scene().Push();
		var json = SpawnedPrefab( "disable_scripts_tampered.prefab", out var prefab );
		using var _ = prefab;

		json["Components"][0][nameof( Component.OnComponentStart )]["UserData"]["Title"] = "Sent";

		Assert.AreEqual( "Trusted", GraphTitle( ReceiveUntrusted( json ) ) );
	}

	[TestMethod]
	public void NetworkedPrefabRefusesGraphsItDoesNotHave()
	{
		using var scope = new Scene().Push();
		var json = SpawnedPrefab( "disable_scripts_unknown.prefab", out var prefab );
		using var _ = prefab;

		json["Components"][0][nameof( Component.OnComponentStart )]["__guid"] = Guid.NewGuid();

		Assert.IsNull( GraphTitle( ReceiveUntrusted( json ) ) );
	}

	[TestMethod]
	public void BatchedNetworkedPrefabsTakeGraphsFromTheLocalPrefab()
	{
		using var scope = new Scene().Push();
		var json = SpawnedPrefab( "disable_scripts_batched.prefab", out var prefab );
		using var _ = prefab;

		var second = json.DeepClone().AsObject();
		NewIds( second );

		var a = new GameObject( false );
		var b = new GameObject( false );
		using ( Json.DisableScriptDeserialization() )
		using ( CallbackBatch.Batch() )
		{
			a.Deserialize( json );
			b.Deserialize( second );
		}

		Assert.AreEqual( "Trusted", GraphTitle( a ) );
		Assert.AreEqual( "Trusted", GraphTitle( b ) );
	}

	[TestMethod]
	public void NetworkedPrefabRefreshKeepsTheLocalPrefabGraphs()
	{
		using var scope = new Scene().Push();
		var json = SpawnedPrefab( "disable_scripts_refresh.prefab", out var prefab );
		using var _ = prefab;

		var go = ReceiveUntrusted( json.DeepClone().AsObject() );

		json["Components"][0][nameof( Component.OnComponentStart )]["__guid"] = Guid.NewGuid();

		using ( Json.DisableScriptDeserialization() )
		using ( CallbackBatch.Batch() )
		{
			go.NetworkRefresh( json, false );
		}

		Assert.AreEqual( "Trusted", GraphTitle( go ) );
	}

	// A prefab first loaded inside an untrusted read is a trusted file and keeps every graph for later clones
	GameObject CloneOuterPrefab( string name, bool firstLoadUntrusted )
	{
		var holder = HolderWithGraph( "Outer" );
		var graph = holder["Components"][0][nameof( Component.OnComponentStart )];
		holder["Components"][0][nameof( Component.OnComponentStart )] = null;

		var innerPath = $"{name}_inner.prefab";
		var outerPath = $"{name}_outer.prefab";
		using var inner = SceneTests.Helpers.RegisterPrefabFromJson( innerPath, holder.ToJsonString() );

		var patch = new JsonObject
		{
			{ "AddedObjects", new JsonArray() },
			{ "RemovedObjects", new JsonArray() },
			{ "MovedObjects", new JsonArray() },
			{ "PropertyOverrides", new JsonArray( new JsonObject
			{
				{ "Target", new JsonObject { { "Type", "Component" }, { "IdValue", holder["Components"][0]["__guid"].DeepClone() } } },
				{ "Property", nameof( Component.OnComponentStart ) },
				{ "Value", graph.DeepClone() }
			} ) }
		};

		using var outer = SceneTests.Helpers.RegisterPrefabFromJson( outerPath, new JsonObject
		{
			{ "__guid", Guid.NewGuid() },
			{ "Name", "Outer" },
			{ "Enabled", true },
			{ "Children", new JsonArray( new JsonObject
			{
				{ "__guid", Guid.NewGuid() },
				{ "__version", 1 },
				{ "__Prefab", innerPath },
				{ "__PrefabInstancePatch", patch },
				{ "__PrefabIdToInstanceId", new JsonObject() }
			} ) }
		}.ToJsonString() );

		if ( firstLoadUntrusted )
		{
			using ( Json.DisableScriptDeserialization() )
			{
				GameObject.GetPrefab( outerPath );
			}
		}

		return GameObject.Clone( outerPath ).Children[0];
	}

	[TestMethod]
	public void PrefabFirstLoadedInsideAnUntrustedReadKeepsItsGraphs()
	{
		using var scope = new Scene().Push();

		Assert.AreEqual( "Outer", GraphTitle( CloneOuterPrefab( "disable_scripts_first_untrusted", firstLoadUntrusted: true ) ) );
	}

	[TestMethod]
	public void PrefabFirstLoadedNormallyKeepsItsGraphs()
	{
		using var scope = new Scene().Push();

		Assert.AreEqual( "Outer", GraphTitle( CloneOuterPrefab( "disable_scripts_first_trusted", firstLoadUntrusted: false ) ) );
	}

	static ResourceHolder LoadEmbedded( string property, JsonObject embedded, bool disableScripts )
	{
		var source = new GameObject( false );
		source.Components.Create<ResourceHolder>();
		var json = source.Serialize();
		source.Destroy();

		json["Components"][0][property] = embedded;

		var go = new GameObject( false );
		go.Deserialize( json, new GameObject.DeserializeOptions { DisableScripts = disableScripts } );
		return go.Components.Get<ResourceHolder>( true );
	}

	static JsonObject Embed( JsonObject data, string type = null ) => new()
	{
		{ "$compiler", "embed" },
		{ "$type", type },
		{ "data", data }
	};

	// An embedded resource pushes its own ActionGraph options, which must not replace the disabled mode
	[TestMethod]
	public void EmbeddedResourceScriptsAreRefusedWhenDisabled()
	{
		using var scope = new Scene().Push();

		var holder = LoadEmbedded( nameof( ResourceHolder.Resource ), Embed( new JsonObject { { nameof( ExampleResource.DoSomething ), new JsonObject() } } ), disableScripts: true );

		Assert.IsNull( holder.Resource?.DoSomething );
	}

	[TestMethod]
	public void EmbeddedResourceScriptsLoadByDefault()
	{
		using var scope = new Scene().Push();

		var holder = LoadEmbedded( nameof( ResourceHolder.Resource ), Embed( new JsonObject { { nameof( ExampleResource.DoSomething ), new JsonObject() } } ), disableScripts: false );

		Assert.IsNotNull( holder.Resource?.DoSomething );
	}

	// A prefab loads its scripts as a trusted file, so one can't arrive embedded in a payload
	[TestMethod]
	public void PrefabsCannotBeEmbedded()
	{
		using var scope = new Scene().Push();

		var holder = LoadEmbedded( nameof( ResourceHolder.Prefab ), Embed( new JsonObject { { "RootObject", ObjectWithScript() } } ), disableScripts: true );

		Assert.IsNull( holder.Prefab );
	}

	[TestMethod]
	public void EmbeddedResourceTypeMustFitTheProperty()
	{
		using var scope = new Scene().Push();

		var holder = LoadEmbedded( nameof( ResourceHolder.Resource ), Embed( new JsonObject(), typeof( SoundEvent ).FullName ), disableScripts: true );

		Assert.IsInstanceOfType<ExampleResource>( holder.Resource );
	}
}
