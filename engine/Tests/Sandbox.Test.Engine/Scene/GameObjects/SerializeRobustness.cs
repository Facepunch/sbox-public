using System;
using System.Text.Json.Nodes;
using Sandbox.Internal;

namespace SceneTests.GameObjects;

/// <summary>
/// Pins how deserialization behaves with bad input: unknown components are preserved
/// rather than dropped, type resolution falls back to the short class name, missing
/// prefabs warn instead of crashing, and one broken component doesn't take down the
/// rest of the object.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SerializeRobustnessTest : SceneTest
{
	/// <summary>
	/// A component whose type can't be resolved becomes a missing-component
	/// placeholder, and the original json is preserved through a serialize round
	/// trip - user data must not be silently dropped on save.
	/// </summary>
	[TestMethod]
	public void UnknownComponentSurvivesRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var json = Json.ParseToJsonObject( $$"""
			{
				"__guid": "{{Guid.NewGuid()}}",
				"Name": "Mystery",
				"Components": [
					{
						"__type": "Totally.Unknown.ComponentType",
						"__guid": "{{Guid.NewGuid()}}",
						"SomeSetting": 42
					}
				]
			}
			""" );

		var go = new GameObject();
		go.Deserialize( json );

		Assert.AreEqual( "Mystery", go.Name );
		Assert.AreEqual( 1, go.Components.Count, "the unknown component should exist as a placeholder" );

		var serialized = go.Serialize().ToJsonString();
		StringAssert.Contains( serialized, "Totally.Unknown.ComponentType" );
		StringAssert.Contains( serialized, "SomeSetting" );
	}

	/// <summary>
	/// The binary data of a component whose type can't be resolved goes wherever it's saved, like
	/// another scene file, without what it was loaded from. So does a clone's.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void UnknownComponentKeepsItsBinaryData( bool cloned )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var data = BlobDataSerializer.Pack( [(Guid.NewGuid(), [1, 0, 0, 0, 42])] );
		var id = BlobDataSerializer.ParseFile( data ).Keys.Single();
		var json = Json.ParseToJsonObject( $$"""
			{
				"__guid": "{{Guid.NewGuid()}}",
				"Name": "Mystery",
				"Components": [ { "__type": "Totally.Unknown.ComponentType", "__guid": "{{Guid.NewGuid()}}", "Painted": { "$blob": "{{id}}" } } ]
			}
			""" );
		var loaded = json["Components"].ToJsonString();

		var go = new GameObject();
		using ( BlobDataSerializer.LoadFromMemory( data ) ) go.Deserialize( json );
		Assert.AreEqual( loaded, json["Components"].ToJsonString(), "what it's loaded from isn't changed" );
		if ( cloned ) go = go.Clone();

		using ( var capture = BlobDataSerializer.Capture( forFile: true ) )
		{
			var saved = go.Serialize()["Components"][0]["Painted"].AsObject();
			Assert.AreEqual( id, (Guid)saved["$blob"] );
			Assert.AreEqual( 1, saved.Count, "the data isn't in the file's json" );
			CollectionAssert.AreEqual( data, capture.ToByteArray() );
		}

		// On its own, like one that's copied, and back again
		var copied = go.Serialize();
		Assert.IsNotNull( copied["Components"][0]["Painted"]["$data"] );
		var pasted = new GameObject();
		pasted.Deserialize( (JsonObject)copied.DeepClone() );
		using ( var capture = BlobDataSerializer.Capture( forFile: true ) )
		{
			Assert.AreEqual( 1, pasted.Serialize()["Components"][0]["Painted"].AsObject().Count );
			CollectionAssert.AreEqual( data, capture.ToByteArray() );
		}

		// Clients are missing it too
		using ( var capture = BlobDataSerializer.Capture() )
		{
			var sent = go.Serialize( new GameObject.SerializeOptions { SingleNetworkObject = true } );
			StringAssert.Contains( sent.ToJsonString(), id.ToString() );
			Assert.IsNull( capture.ToByteArray() );
		}
	}

	/// <summary>Its data is found wherever it's referred to from, as it is when a file is saved.</summary>
	[TestMethod]
	[DataRow( """{ "AsText": "{ \"Storage\": { \"$blob\": \"ID\" } }" }""" )]
	[DataRow( """{ "Painted": { "$blob": 5, "Inside": { "$blob": "ID" } } }""" )]
	public void UnknownComponentFindsAllItsBinaryData( string properties )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var data = BlobDataSerializer.Pack( [(Guid.NewGuid(), [1, 0, 0, 0, 42])] );
		var json = Json.ParseToJsonObject( properties.Replace( "ID", BlobDataSerializer.ParseFile( data ).Keys.Single().ToString() ) );
		json["__type"] = "Totally.Unknown.ComponentType";
		MissingComponent missing;
		using ( BlobDataSerializer.LoadFromMemory( data ) ) missing = new MissingComponent( json );

		using var capture = BlobDataSerializer.Capture( forFile: true );
		Assert.AreEqual( json.ToJsonString(), missing.GetJsonWithData().ToJsonString() );
		CollectionAssert.AreEqual( data, capture.ToByteArray() );
	}

	/// <summary>
	/// Opening a prefab with a component type that no longer exists warns with the
	/// prefab's path, so you can tell which prefab is broken.
	/// </summary>
	[TestMethod]
	public void MissingComponentWarningNamesPrefabFile()
	{
		const string prefabPath = "prefabs/tests/missing_component_source.prefab";

		using var registered = Helpers.RegisterPrefabFromJson( prefabPath, $$"""
			{
				"__guid": "{{Guid.NewGuid()}}",
				"Name": "Root",
				"Children": [
					{
						"__guid": "{{Guid.NewGuid()}}",
						"Name": "Mystery",
						"Components": [ { "__type": "Totally.Unknown.PrefabComponentType", "__guid": "{{Guid.NewGuid()}}" } ]
					}
				]
			}
			""" );

		var prefabFile = PrefabFile.Load( prefabPath );
		Assert.IsNotNull( prefabFile );

		var messages = new System.Collections.Generic.List<string>();
		void OnMessage( LogEvent e ) => messages.Add( e.Message );

		Sandbox.Diagnostics.Logging.OnMessage += OnMessage;

		try
		{
			var prefabScene = PrefabScene.CreateForEditing();
			prefabScene.Load( prefabFile );
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnMessage -= OnMessage;
		}

		var warning = messages.FirstOrDefault( x => x.Contains( "Totally.Unknown.PrefabComponentType" ) );
		Assert.IsNotNull( warning, "expected a missing component warning" );
		StringAssert.Contains( warning, prefabPath );
	}

	/// <summary>
	/// When the full type name doesn't resolve, deserialization falls back to the
	/// short class name - so a component that moved namespaces still loads.
	/// </summary>
	[TestMethod]
	public void ComponentTypeFallsBackToShortName()
	{
		var oldTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;

		try
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var json = Json.ParseToJsonObject( $$"""
				{
					"__guid": "{{Guid.NewGuid()}}",
					"Name": "Renamed",
					"Components": [
						{
							"__type": "Some.Old.Namespace.WellKnownComponent",
							"__guid": "{{Guid.NewGuid()}}",
							"Value": 7
						}
					]
				}
				""" );

			var go = new GameObject();
			go.Deserialize( json );

			var component = go.Components.Get<WellKnownComponent>( true );
			Assert.IsNotNull( component, "short-name fallback should have resolved the component" );
			Assert.AreEqual( 7, component.Value );
		}
		finally
		{
			Game.TypeLibrary = oldTypeLibrary;
		}
	}

	/// <summary>
	/// A component whose constructor throws during deserialization is logged and
	/// skipped - the rest of the object still loads.
	/// </summary>
	[TestMethod]
	public void ThrowingComponentDoesNotBreakSiblings()
	{
		var oldTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;

		try
		{
			ExplodingComponent.Explode = true;

			var scene = new Scene();
			using var sceneScope = scene.Push();

			var json = Json.ParseToJsonObject( $$"""
				{
					"__guid": "{{Guid.NewGuid()}}",
					"Name": "Survivor",
					"Components": [
						{
							"__type": "{{typeof( ExplodingComponent ).FullName}}",
							"__guid": "{{Guid.NewGuid()}}"
						},
						{
							"__type": "{{typeof( WellKnownComponent ).FullName}}",
							"__guid": "{{Guid.NewGuid()}}",
							"Value": 5
						}
					]
				}
				""" );

			var go = new GameObject();
			go.Deserialize( json );

			var survivor = go.Components.Get<WellKnownComponent>( true );
			Assert.IsNotNull( survivor, "the healthy component should have loaded" );
			Assert.AreEqual( 5, survivor.Value );
		}
		finally
		{
			ExplodingComponent.Explode = false;
			Game.TypeLibrary = oldTypeLibrary;
		}
	}

	public class WellKnownComponent : Component
	{
		[Property] public int Value { get; set; }
	}

	public class ExplodingComponent : Component
	{
		public static bool Explode;

		public ExplodingComponent()
		{
			if ( Explode )
				throw new InvalidOperationException( "intentional test constructor failure" );
		}
	}
}
