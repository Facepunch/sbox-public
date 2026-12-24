using System;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SceneTests.Components;

/// <summary>
/// Tests for Component.Serialize.cs - what a component writes into JSON, which
/// flags suppress serialization entirely, and how deserialization applies (or
/// preserves) values.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ComponentSerializeTest : SceneTest
{
	/// <summary>
	/// Serialize writes the type/id/enabled/flags header and every [Property]
	/// member - including public fields and private setters - while skipping
	/// [JsonIgnore] members and plain properties without [Property].
	/// </summary>
	[TestMethod]
	public void SerializeWritesHeaderAndProperties()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<SerializeDataComponent>();

		comp.Number = 5;
		comp.Text = "hello";
		comp.Position = new Vector3( 1, 2, 3 );
		comp.Counter = 9;
		comp.SetSecret( 42 );
		comp.Ignored = 4;
		comp.NotAProperty = 4;

		var json = (JsonObject)comp.Serialize();

		StringAssert.Contains( (string)json["__type"], "SerializeDataComponent" );
		Assert.AreEqual( comp.Id, (Guid)json["__guid"] );
		Assert.IsTrue( (bool)json["__enabled"] );

		Assert.AreEqual( 5, (int)json["Number"] );
		Assert.AreEqual( "hello", (string)json["Text"] );
		Assert.AreEqual( 9, (int)json["Counter"] );
		Assert.AreEqual( 42, (int)json["Secret"] );

		Assert.IsFalse( json.ContainsKey( "Ignored" ) );
		Assert.IsFalse( json.ContainsKey( "NotAProperty" ) );
	}

	/// <summary>
	/// Components flagged NotSaved or NotCloned serialize to null - they are
	/// omitted entirely from saved scenes and clones.
	/// </summary>
	[TestMethod]
	public void SerializeReturnsNullForSuppressedFlags()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		var notSaved = go.Components.Create<SerializeDataComponent>();
		notSaved.Flags |= ComponentFlags.NotSaved;
		Assert.IsNull( notSaved.Serialize() );

		var notCloned = go.Components.Create<SerializeDataComponent>();
		notCloned.Flags |= ComponentFlags.NotCloned;
		Assert.IsNull( notCloned.Serialize() );
	}

	/// <summary>
	/// With SkipNulls the serializer omits null reference properties instead of
	/// writing explicit nulls; without it the key is present.
	/// </summary>
	[TestMethod]
	public void SerializeSkipNullsOmitsNullProperties()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<SerializeDataComponent>();
		comp.Text = null;
		comp.Number = 5;

		var plain = (JsonObject)comp.Serialize();
		Assert.IsTrue( plain.ContainsKey( "Text" ) );

		var skipped = (JsonObject)comp.Serialize( new GameObject.SerializeOptions { SkipNulls = true } );
		Assert.IsFalse( skipped.ContainsKey( "Text" ) );
		Assert.AreEqual( 5, (int)skipped["Number"] );
	}

	/// <summary>
	/// A serialized component can be deserialized into a fresh instance,
	/// restoring its id, enabled state and every [Property] member - including
	/// public fields and properties with private setters.
	/// </summary>
	[TestMethod]
	public void RoundTripRestoresProperties()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<SerializeDataComponent>();

		comp.Number = 5;
		comp.Text = "hello";
		comp.Position = new Vector3( 1, 2, 3 );
		comp.Counter = 9;
		comp.SetSecret( 42 );

		var originalId = comp.Id;
		var json = (JsonObject)comp.Serialize();

		// free the id so the deserialized copy can claim it
		comp.Destroy();

		var go2 = scene.CreateObject();
		var copy = go2.Components.Create<SerializeDataComponent>( false );
		copy.DeserializeImmediately( json );

		Assert.AreEqual( originalId, copy.Id );
		Assert.IsTrue( copy.Enabled );
		Assert.AreEqual( 5, copy.Number );
		Assert.AreEqual( "hello", copy.Text );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), copy.Position );
		Assert.AreEqual( 9, copy.Counter );
		Assert.AreEqual( 42, copy.Secret );
	}

	/// <summary>
	/// Properties absent from the JSON are left at their current value - older
	/// save files must not clobber newer code-defined defaults.
	/// </summary>
	[TestMethod]
	public void DeserializePreservesValuesForAbsentKeys()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<SerializeDataComponent>();
		comp.Text = "from json";

		var json = (JsonObject)comp.Serialize();
		json.Remove( "Number" );

		comp.Destroy();

		var go2 = scene.CreateObject();
		var copy = go2.Components.Create<SerializeDataComponent>( false );
		copy.Number = 42;
		copy.DeserializeImmediately( json );

		Assert.AreEqual( 42, copy.Number );
		Assert.AreEqual( "from json", copy.Text );
	}

	/// <summary>
	/// A disabled component round-trips its enabled state - the deserialized
	/// copy comes back disabled.
	/// </summary>
	[TestMethod]
	public void DeserializeAppliesEnabledState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<SerializeDataComponent>( false );

		var json = (JsonObject)comp.Serialize();
		Assert.IsFalse( (bool)json["__enabled"] );

		comp.Destroy();

		var go2 = scene.CreateObject();
		var copy = go2.Components.Create<SerializeDataComponent>( false );
		copy.DeserializeImmediately( json );

		Assert.IsFalse( copy.Enabled );
		Assert.IsFalse( copy.Active );
	}

	/// <summary>
	/// One property setter throwing during deserialization must not abort the
	/// whole component - the remaining properties are still applied.
	/// </summary>
	[TestMethod]
	public void DeserializeSurvivesThrowingSetter()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<ThrowingSetterComponent>();

		var json = (JsonObject)comp.Serialize();
		json["Bad"] = 5;
		json["Good"] = 7;

		comp.Destroy();

		var go2 = scene.CreateObject();
		var copy = go2.Components.Create<ThrowingSetterComponent>( false );
		copy.DeserializeImmediately( json );

		Assert.AreEqual( 7, copy.Good );
	}

	/// <summary>
	/// Only whitelisted flags survive a round trip: ShowAdvancedProperties is
	/// restored from JSON, transient flags like Hidden are not.
	/// </summary>
	[TestMethod]
	public void FlagsRoundTripOnlySavedFlags()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<SerializeDataComponent>();
		comp.Flags |= ComponentFlags.ShowAdvancedProperties | ComponentFlags.Hidden;

		var json = (JsonObject)comp.Serialize();
		comp.Destroy();

		var go2 = scene.CreateObject();
		var copy = go2.Components.Create<SerializeDataComponent>( false );
		copy.DeserializeImmediately( json );

		Assert.IsTrue( copy.Flags.HasFlag( ComponentFlags.ShowAdvancedProperties ) );
		Assert.IsFalse( copy.Flags.HasFlag( ComponentFlags.Hidden ) );
	}

	/// <summary>
	/// The inspector lists the [Property] members of a component's serialized object. A derived
	/// component must offer an inherited event there, just like an inherited field or property.
	/// </summary>
	[TestMethod]
	public void DerivedComponentKeepsInheritedEventProperty()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var library = Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary;

		foreach ( var comp in new[] { go.Components.Create<EventPropertyComponent>(), go.Components.Create<DerivedEventPropertyComponent>() } )
		{
			var typeName = comp.GetType().Name;
			var so = library.GetSerializedObject( comp );
			var shown = so.Where( x => x.HasAttribute<PropertyAttribute>() ).Select( x => x.Name ).ToArray();

			Assert.AreEqual( 1, shown.Count( x => x == "ActionField" ), $"{typeName} field" );
			Assert.AreEqual( 1, shown.Count( x => x == "ActionProperty" ), $"{typeName} property" );
			Assert.AreEqual( 1, shown.Count( x => x == "ActionEvent" ), $"{typeName} event" );

			Assert.IsTrue( ((JsonObject)comp.Serialize()).ContainsKey( "ActionEvent" ), $"{typeName} json" );

			int calls = 0;
			so.GetProperty( "ActionEvent" ).SetValue<Action>( () => calls++ );
			comp.Raise();
			Assert.AreEqual( 1, calls, $"{typeName} event set from the inspector" );
		}
	}

	/// <summary>
	/// Handlers subscribed from code can't be saved like an action graph. A component that inherits an event must
	/// still serialize and clone with them attached, treating the event the same way as the type that declares it.
	/// </summary>
	[TestMethod]
	public void InheritedEventWithCodeHandlersSerializesAndClones()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var library = Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary;
		var inherited = scene.CreateObject().Components.Create<DerivedEventPropertyComponent>();
		Assert.IsTrue( library.GetSerializedObject( inherited ).Any( x => x.Name == "ActionEvent" ), "derived component is missing the event" );

		// The delegate converter needs a node library, which this assembly doesn't set up by default
		var oldNodeLibrary = Game.NodeLibrary;
		Game.NodeLibrary = SharedTypeLibrary.EngineAndTestsNodes;

		try
		{
			foreach ( var handlers in new[] { 1, 2 } )
			{
				Check( scene.CreateObject().Components.Create<EventPropertyComponent>(), handlers );
				Check( scene.CreateObject().Components.Create<DerivedEventPropertyComponent>(), handlers );
			}
		}
		finally
		{
			Game.NodeLibrary = oldNodeLibrary;
		}

		static void Check( EventPropertyComponent comp, int handlers )
		{
			var name = $"{comp.GetType().Name} with {handlers} handler(s)";
			int calls = 0;

			for ( int i = 0; i < handlers; i++ )
			{
				comp.ActionEvent += () => calls++;
				comp.ActionField += () => calls++;
			}

			// The field holds the same kind of delegate, so the event has to be written the same way
			var json = (JsonObject)comp.Serialize();
			Assert.AreEqual( comp.Id, (Guid)json["__guid"], name );
			Assert.AreEqual( json.ContainsKey( "ActionField" ), json.ContainsKey( "ActionEvent" ), $"{name} json key" );
			Assert.IsTrue( JsonNode.DeepEquals( json["ActionField"], json["ActionEvent"] ), $"{name} json value" );

			var clone = comp.GameObject.Clone().GetComponent<EventPropertyComponent>();
			Assert.IsNotNull( clone, $"{name} clone" );
			Assert.AreEqual( comp.GetType(), clone.GetType(), $"{name} clone type" );

			clone.Raise();
			Assert.AreEqual( 0, calls, $"{name} clone must not call the original's handlers" );

			int cloneCalls = 0;
			clone.ActionEvent += () => cloneCalls++;
			clone.Raise();
			Assert.AreEqual( 1, cloneCalls, $"{name} clone accepts its own handler" );

			comp.Raise();
			Assert.AreEqual( handlers, calls, $"{name} original keeps its handlers" );
		}
	}

	/// <summary>
	/// Game types expose the events other game types declare, but an engine event's storage stays private to the engine.
	/// That can't depend on whether the engine type is registered, or was registered under a different private member rule.
	/// </summary>
	[TestMethod]
	public void InheritedEngineEventStaysHiddenFromGameTypes()
	{
		foreach ( var engineRegistered in new[] { true, false } )
		{
			foreach ( var ruleChanges in new[] { true, false } )
			{
				var library = new Sandbox.Internal.TypeLibrary();

				if ( engineRegistered )
				{
					library.AddTypes( [typeof( Component ), typeof( BaseInventoryComponent )], false );
					Assert.AreEqual( 0, Count( typeof( BaseInventoryComponent ), "ActiveItemChanged" ), "engine type" );
				}

				if ( ruleChanges ) ReplaceRule();
				library.AddTypes( [typeof( EventInventoryComponent )], true );

				if ( ruleChanges ) ReplaceRule();
				library.AddTypes( [typeof( DerivedEventInventoryComponent )], true );

				foreach ( var type in new[] { typeof( EventInventoryComponent ), typeof( DerivedEventInventoryComponent ) } )
				{
					var name = $"{type.Name}, engine registered: {engineRegistered}, rule changes: {ruleChanges}";
					Assert.AreEqual( 0, Count( type, "ActiveItemChanged" ), $"{name}, engine event" );
					Assert.AreEqual( 1, Count( type, "GameEvent" ), $"{name}, game event" );
				}

				int Count( Type type, string field ) => library.GetType( type ).Fields.Count( x => x.Name == field );

				// Descriptions are only reused under the same delegate. Capturing a local makes a new one each time.
				void ReplaceRule()
				{
					bool expose = false;
					library.ShouldExposePrivateMember = _ => expose;
				}
			}
		}
	}
}

/// <summary>
/// A game type that declares an event and inherits <see cref="BaseInventoryComponent.ActiveItemChanged"/> from the engine.
/// </summary>
public class EventInventoryComponent : BaseInventoryComponent
{
	public event Action GameEvent;

	/// <summary>
	/// Raises the event, which only the declaring type can do.
	/// </summary>
	public void Raise() => GameEvent?.Invoke();
}

/// <summary>
/// Inherits one event from the game and one from the engine.
/// </summary>
public class DerivedEventInventoryComponent : EventInventoryComponent
{
}

/// <summary>
/// Declares the same delegate as an event, a field and a property.
/// </summary>
public class EventPropertyComponent : Component
{
	[Property]
	public event Action ActionEvent;

	[Property]
	public Action ActionField;

	[Property]
	public Action ActionProperty { get; set; }

	/// <summary>
	/// Raises the event, which only the declaring type can do.
	/// </summary>
	public void Raise() => ActionEvent?.Invoke();
}

/// <summary>
/// Inherits every delegate without declaring anything.
/// </summary>
public class DerivedEventPropertyComponent : EventPropertyComponent
{
}

/// <summary>
/// Component covering the serializable member shapes: plain properties, a
/// public field, a private setter, a [JsonIgnore] property and a property
/// without [Property].
/// </summary>
public class SerializeDataComponent : Component
{
	[Property]
	public int Number { get; set; }

	[Property]
	public string Text { get; set; }

	[Property]
	public Vector3 Position { get; set; }

	[Property]
	public int Counter;

	[Property]
	public int Secret { get; private set; }

	[Property, JsonIgnore]
	public int Ignored { get; set; }

	public int NotAProperty { get; set; }

	/// <summary>
	/// Sets the private-setter property from test code.
	/// </summary>
	public void SetSecret( int value ) => Secret = value;
}

/// <summary>
/// Component whose Bad property throws from its setter, to prove
/// deserialization isolates per-property failures.
/// </summary>
public class ThrowingSetterComponent : Component
{
	[Property]
	public int Bad { get => 0; set => throw new InvalidOperationException( "setter exploded" ); }

	[Property]
	public int Good { get; set; }
}
