using System;
using System.Text.Json.Nodes;
using Sandbox.Internal;

namespace ActionGraphTests;

public class ScriptHolder : Component
{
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

	[TestMethod]
	public void ScriptsLoadByDefault()
	{
		using var scope = new Scene().Push();

		Assert.IsNotNull( Load( ObjectWithScript(), disableScripts: false ) );
	}
}
