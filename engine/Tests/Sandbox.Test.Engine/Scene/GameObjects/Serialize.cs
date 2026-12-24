using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using Sandbox.Internal;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace SceneTests.GameObjects;

[TestClass]
[DoNotParallelize]
public class SerializeTest : SceneTest
{
	TypeLibrary TypeLibrary;
	NodeLibrary NodeLibrary;

	private TypeLibrary _oldTypeLibrary;
	private NodeLibrary _oldNodeLibrary;

	[TestInitialize]
	public void TestInitialize()
	{
		// Replace TypeLibrary / NodeLibrary with mocked ones, store the originals

		_oldTypeLibrary = Game.TypeLibrary;
		_oldNodeLibrary = Game.NodeLibrary;

		// Engine + this assembly, built once and shared
		TypeLibrary = SharedTypeLibrary.EngineAndTests;
		JsonUpgrader.UpdateUpgraders( TypeLibrary );

		NodeLibrary = SharedTypeLibrary.EngineAndTestsNodes;

		Game.TypeLibrary = TypeLibrary;
		Game.NodeLibrary = NodeLibrary;
	}

	[TestCleanup]
	public void Cleanup()
	{
		// Make sure our mocked TypeLibrary / NodeLibrary doesn't leak out, restore old ones

		Game.TypeLibrary = _oldTypeLibrary;
		Game.NodeLibrary = _oldNodeLibrary;
	}

	/// <summary>
	/// Fails the test if type library isn't initialized, or doesn't contain the given types.
	/// </summary>
	private void AssertTypeLibraryReady( params Type[] expectedTypes )
	{
		Assert.IsNotNull( TypeLibrary, "TypeLibrary hasn't been mocked" );

		foreach ( var type in expectedTypes )
		{
			Assert.IsNotNull( TypeLibrary.GetType( type ), "TypeLibrary hasn't been given the game assembly" );
		}
	}

	#region Cloning

	[TestMethod]
	public void CloneWithReferences()
	{
		AssertTypeLibraryReady( typeof( ModelRenderer ), typeof( ComponentIdTest ) );

		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "My Game Object";

		var go1comp1 = go1.Components.Create<ComponentIdTest>();
		var go1comp2 = go1.Components.Create<ComponentIdTest>();
		var go1comp3 = go1.Components.Create<ComponentIdTest>();

		go1comp1.Other = go1comp3;
		go1comp2.Other = go1comp1;
		go1comp3.Other = go1comp2;

		var go2 = go1.Clone();

		var go2comps = go2.Components.GetAll<ComponentIdTest>().ToArray();
		Assert.AreEqual( 3, go2comps.Length );

		var go2comp1 = go2comps[0];
		var go2comp2 = go2comps[1];
		var go2comp3 = go2comps[2];

		Assert.IsNotNull( go2comp1 );
		Assert.IsNotNull( go2comp2 );
		Assert.IsNotNull( go2comp3 );

		// The copies must get fresh ids, not share them with the source components
		Assert.AreNotEqual( go1comp1.Id, go2comp1.Id );
		Assert.AreNotEqual( go1comp2.Id, go2comp2.Id );
		Assert.AreNotEqual( go1comp3.Id, go2comp3.Id );

		Assert.IsNotNull( go2comp1.Other );
		Assert.IsNotNull( go2comp2.Other );
		Assert.IsNotNull( go2comp3.Other );

		Assert.AreEqual( go2comp3.Id, go2comp1.Other.Id );
		Assert.AreEqual( go2comp1.Id, go2comp2.Other.Id );
		Assert.AreEqual( go2comp2.Id, go2comp3.Other.Id );
	}

	/// <summary>
	/// Cloned components need a deep copy of reference type properties. Here, the source
	/// object has a <see cref="List{T}"/>, and its clone shouldn't reference the same
	/// list. Otherwise, after cloning, when the clone modifies its list, the source
	/// object would see those changes.
	/// </summary>
	[TestMethod]
	public void CloneReferenceTypeProperty()
	{
		AssertTypeLibraryReady( typeof( ComponentWithListProperty ) );

		using var scope = new Scene().Push();

		var source = new GameObject( true, "Source" );
		var sourceComp = source.AddComponent<ComponentWithListProperty>();

		sourceComp.List = [1, 2, 3];

		var clone = source.Clone();
		var cloneComp = clone.GetComponent<ComponentWithListProperty>();

		Assert.IsNotNull( cloneComp?.List );

		// Critical test: lists can't be the same reference
		Assert.AreNotSame( sourceComp.List, cloneComp!.List );

		Assert.AreEqual( sourceComp.List.Count, cloneComp.List.Count );
		Assert.AreEqual( sourceComp.List[1], cloneComp.List[1] );
	}

	/// <summary>
	/// Cloned components can contain user type properties, which themselves can contain
	/// <see cref="GameObject"/> references.
	/// </summary>
	/// <param name="selfReference">
	/// If true, the cloned object contains a reference to itself. Otherwise, it references
	/// an external object in the scene.
	/// </param>
	[TestMethod]
	[DataRow( true ), DataRow( false )]
	public void CloneUserTypeWithReference( bool selfReference )
	{
		AssertTypeLibraryReady( typeof( ComponentWithNestedReference ) );

		using var scope = new Scene().Push();

		var source = new GameObject( true, "Source" );
		var sourceComp = source.AddComponent<ComponentWithNestedReference>();

		var referenced = selfReference ? source : new GameObject( true, "Referenced" );

		sourceComp.UserType = new UserTypeWithReference( referenced );

		var clone = source.Clone();
		var cloneComp = clone.GetComponent<ComponentWithNestedReference>();

		var expectedReference = selfReference ? clone : referenced;

		Assert.AreSame( expectedReference, cloneComp?.UserType?.Reference );
	}

	/// <summary>
	/// If we clone a Component with a property using [RequireComponent].
	/// The cloned Go should also have a reference to the cloned counterpart of the required component.
	/// Even if the property is not marked with [Property] or [JsonInclude].
	/// </summary>
	[TestMethod]
	public void CloneRquiredComponentProperty()
	{
		AssertTypeLibraryReady( typeof( ModelRenderer ), typeof( ComponentIdTest ) );

		using var scope = new Scene().Push();

		var original = new GameObject();
		original.Name = "My Game Object";

		var originalComp = original.Components.Create<ComponentWithRequiredComponent>();

		var clone = original.Clone();

		var cloneComp = clone.GetComponent<ComponentWithRequiredComponent>();

		Assert.IsNotNull( cloneComp );
		Assert.AreNotEqual( originalComp.Id, cloneComp.Id );

		// The reference must point at the clone's own required component, not the original's
		Assert.IsNotNull( cloneComp.RequiredComponent );
		Assert.AreNotSame( originalComp.RequiredComponent, cloneComp.RequiredComponent );
		Assert.AreSame( clone.GetComponent<ComponentIdTest>(), cloneComp.RequiredComponent );
	}

	/// <summary>
	/// Cloned components can contain delegates implemented as action graphs. These delegates contain a
	/// reference to the <see cref="GameObject"/> that contains them, equivalent to a "this" parameter.
	/// Clones of these delegates need to be retargeted to the cloned object.
	/// </summary>
	[TestMethod]
	public void CloneActionGraphProperty()
	{
		AssertTypeLibraryReady( typeof( ComponentWithActionGraph ) );

		using var sceneScope = new Scene().Push();

		var source = new GameObject( true, "Source" );
		var sourceComp = source.AddComponent<ComponentWithActionGraph>();

		var action = CreateActionGraphDelegateWithTarget<Func<string>>( source );
		var graph = action.Graph;

		sourceComp.Func = action.Delegate;

		RewireGraphToReturnNameOfObject( graph.TargetOutput! );

		var clone = source.Clone( Transform.Zero, name: "Clone" );
		var cloneComp = clone.GetComponent<ComponentWithActionGraph>();

		var cloneAction = cloneComp.Func.GetActionGraphInstance();

		// Clone should be re-using the same graph instance...
		Assert.AreSame( graph, cloneAction!.Graph );

		// ...but should return its own name
		Assert.AreEqual( "Source", sourceComp.Func() );
		Assert.AreEqual( "Clone", cloneComp.Func() );
	}

	/// <summary>
	/// Cloned components can contain delegates implemented as action graphs. These graphs can contain
	/// GameObject / Component references (scene.ref nodes), which should be accounted for when cloning the GameObject
	/// containing the graphs. We should handle them the same as GameObject references in Component properties.
	/// </summary>
	/// <param name="selfReference">
	/// If true, the cloned object contains a reference to itself. Otherwise, it references an external object in the scene.
	/// </param>
	[TestMethod]
	[DataRow( true ), DataRow( false )]
	public void CloneActionGraphSceneReference( bool selfReference )
	{
		AssertTypeLibraryReady( typeof( ComponentWithActionGraph ) );

		using var sceneScope = new Scene().Push();

		var source = new GameObject( true, "Source" );
		var sourceComp = source.AddComponent<ComponentWithActionGraph>();

		var referenced = selfReference ? source : new GameObject( true, "Referenced" );

		var action = CreateActionGraphDelegateWithTarget<Func<string>>( source );
		var graph = action.Graph;

		sourceComp.Func = action.Delegate;

		// Create a scene.ref node that references a GameObject

		var sceneRef = graph.AddNode( "scene.ref" );

		sceneRef.Properties["gameobject"].Value = GameObjectReference.FromInstance( referenced );

		RewireGraphToReturnNameOfObject( sceneRef.Outputs.Result );

		var clone = source.Clone( Transform.Zero, name: "Clone" );
		var cloneComp = clone.GetComponent<ComponentWithActionGraph>();

		var expectedReference = selfReference ? clone : referenced;

		var cloneAction = cloneComp.Func.GetActionGraphInstance();

		// Clone should be re-using the same graph instance...
		Assert.AreSame( graph, cloneAction!.Graph );

		// ...but should return the correct name of the referenced object
		Assert.AreEqual( referenced.Name, sourceComp.Func() );
		Assert.AreEqual( expectedReference.Name, cloneComp.Func() );
	}

	#endregion

	[TestMethod]
	public void SerializeWithComponentIds()
	{
		AssertTypeLibraryReady( typeof( ModelRenderer ), typeof( ComponentIdTest ) );

		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "My Game Object";

		var go1comp1 = go1.Components.Create<ComponentIdTest>();
		var go1comp2 = go1.Components.Create<ComponentIdTest>();
		var go1comp3 = go1.Components.Create<ComponentIdTest>();

		go1comp1.Other = go1comp3;
		go1comp2.Other = go1comp1;
		go1comp3.Other = go1comp2;

		var node = go1.Serialize();

		System.Console.WriteLine( node );
		SceneUtility.MakeIdGuidsUnique( node );

		var go2 = new GameObject();
		go2.Deserialize( node );

		var go2comps = go2.Components.GetAll<ComponentIdTest>().ToArray();
		Assert.AreEqual( 3, go2comps.Length );

		var go2comp1 = go2comps[0];
		var go2comp2 = go2comps[1];
		var go2comp3 = go2comps[2];

		Assert.IsNotNull( go2comp1 );
		Assert.IsNotNull( go2comp2 );
		Assert.IsNotNull( go2comp3 );

		// The copies must get fresh ids, not share them with the source components
		Assert.AreNotEqual( go1comp1.Id, go2comp1.Id );
		Assert.AreNotEqual( go1comp2.Id, go2comp2.Id );
		Assert.AreNotEqual( go1comp3.Id, go2comp3.Id );

		Assert.IsNotNull( go2comp1.Other );
		Assert.IsNotNull( go2comp2.Other );
		Assert.IsNotNull( go2comp3.Other );

		Assert.AreEqual( go2comp3.Id, go2comp1.Other.Id );
		Assert.AreEqual( go2comp1.Id, go2comp2.Other.Id );
		Assert.AreEqual( go2comp2.Id, go2comp3.Other.Id );
	}

	[TestMethod]
	public void SerializeWithChildren()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var timer = new ScopeTimer( "Creation" );
		var go1 = new GameObject();
		go1.Name = "My Game Object";
		go1.LocalTransform = new Transform( Vector3.Up, Rotation.Identity, 10 );

		int childrenCount = 15000;

		for ( int i = 0; i < childrenCount; i++ )
		{
			var child = new GameObject();
			child.Name = $"Child {i}";
			child.LocalTransform = new Transform( Vector3.Random * 1000 );
			child.Parent = go1;

			child.Components.Create<ComponentIdTest>();
		}

		timer.Dispose();
		timer = new ScopeTimer( "Serialize" );

		var node = go1.Serialize();


		timer.Dispose();

		using ( new ScopeTimer( "MakeGameObjectsUnique" ) )
		{
			SceneUtility.MakeIdGuidsUnique( node );
		}

		timer = new ScopeTimer( "Deserialize" );
		//System.Console.WriteLine( node );

		var go2 = new GameObject();
		go2.Deserialize( node );

		timer.Dispose();

		Assert.AreNotEqual( go1.Id, go2.Id );
		Assert.AreEqual( go1.Name, go2.Name );
		Assert.AreEqual( go1.Enabled, go2.Enabled );
		Assert.AreEqual( go1.LocalTransform, go2.LocalTransform );
		Assert.AreEqual( go2.Children.Count, childrenCount );

		// Left to the finalizer, its 30,000 components would tear down during some later test
		scene.Destroy();
	}

	[TestMethod]
	public void VersionedComponent()
	{
		AssertTypeLibraryReady( typeof( OldVersioningComponent ), typeof( NewVersioningComponent ) );

		var scene = new Scene();

		using var scope = scene.Push();

		var go1 = new GameObject();
		go1.Name = "My Game Object";
		go1.LocalTransform = new Transform( Vector3.Up, Rotation.Identity, 10 );

		var versioning = go1.Components.Create<OldVersioningComponent>( true );
		versioning.OldProperty = "My Value";

		var node = go1.Serialize();

		System.Console.WriteLine( "Before adjusting JSON" );
		System.Console.WriteLine( node );

		// This json parsing bit is a bit of a nightmare to work with
		// But basically all I'm doing is changing the type of the first component (defined above) to NewVersioningComponent
		// Then we can test a proper upgrade cycle.

		node.Remove( "Components", out var componentArrayNode );
		var componentNode = componentArrayNode as JsonArray;

		var versioningComponentNode = componentNode.First();
		versioningComponentNode["__type"] = "NewVersioningComponent";

		// Replace the first component array node with our new node.
		// I'm using RemoveAt and Add because you can't use the array indexer on JsonObjects otherwise 
		// it'll cry about the node already having a parent.
		componentNode.RemoveAt( 0 );
		componentNode.Add( versioningComponentNode );

		// Replace the component array too.
		node["Components"] = componentNode;

		SceneUtility.MakeIdGuidsUnique( node );

		var go2 = new GameObject();
		go2.Deserialize( node );

		var node2 = go2.Serialize();

		System.Console.WriteLine( node2 );

		var go2ComponentNode = node2["Components"] as JsonArray;
		var go2versioningComponentNode = go2ComponentNode.First();

		Assert.IsTrue( go2versioningComponentNode["OldProperty"] is null );
		Assert.IsTrue( go2versioningComponentNode["MyProperty"].ToString() == "My Value" );
	}

	[TestMethod]
	public void DeserializeMissingFieldShouldRespectCodeInitializer()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "My Game Object";
		go1.LocalTransform = new Transform( Vector3.Up, Rotation.Identity, 10 );

		var go1comp1 = go1.Components.Create<ComponentWithInitializer>();

		// JSON with missing fields
		var node = go1.Serialize();

		node["Components"].AsArray()[0].AsObject().Remove( "ReferenceTypeWithIntializer" );
		node["Components"].AsArray()[0].AsObject().Remove( "ValueTypeWithIntializer" );
		node["Components"].AsArray()[0].AsObject().Remove( "TypeWithCustomJsonPopulator" );

		System.Console.WriteLine( node );
		SceneUtility.MakeIdGuidsUnique( node );

		var go2 = new GameObject();
		go2.Deserialize( node );

		var go2comp1 = go2.Components.Get<ComponentWithInitializer>();

		// Both the comp created via code and the one created from json should have the
		// code defined initializer set
		Assert.AreEqual( ComponentWithInitializer.TestReferenceType, go1comp1.ReferenceTypeWithIntializer );
		Assert.AreEqual( ComponentWithInitializer.TestReferenceType, go2comp1.ReferenceTypeWithIntializer );

		Assert.AreEqual( ComponentWithInitializer.TestValueType, go1comp1.ValueTypeWithIntializer );
		Assert.AreEqual( ComponentWithInitializer.TestValueType, go2comp1.ValueTypeWithIntializer );

		Assert.AreEqual( ComponentWithInitializer.TestRotation, go1comp1.TypeWithCustomJsonPopulator );
		Assert.AreEqual( ComponentWithInitializer.TestRotation, go2comp1.TypeWithCustomJsonPopulator );
	}

	[TestMethod]
	public void DeserializeNullFields()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "My Game Object";
		go1.LocalTransform = new Transform( Vector3.Up, Rotation.Identity, 10 );

		var go1comp1 = go1.Components.Create<ComponentWithInitializer>();
		go1comp1.ReferenceTypeWithIntializer = null;

		var node = go1.Serialize();

		System.Console.WriteLine( node );
		SceneUtility.MakeIdGuidsUnique( node );

		var go2 = new GameObject();
		go2.Deserialize( node );

		var go2comp1 = go2.Components.Get<ComponentWithInitializer>();

		// The deserialized component's field should be null, not the initializer value
		Assert.IsNotNull( go2comp1 );
		Assert.AreEqual( null, go2comp1.ReferenceTypeWithIntializer );
	}

	[TestMethod]
	public void DeserializeNullFieldsIntoExistingObject()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "My Game Object";
		go1.LocalTransform = new Transform( Vector3.Up, Rotation.Identity, 10 );

		var go1comp1 = go1.Components.Create<ComponentWithInitializer>();
		go1comp1.ReferenceTypeWithIntializer = null;

		var node = go1.Serialize();

		System.Console.WriteLine( node );
		SceneUtility.MakeIdGuidsUnique( node );

		var go2 = new GameObject();
		go2.Name = "My Game Object";
		go2.LocalTransform = new Transform( Vector3.Up, Rotation.Identity, 10 );

		var go2comp2 = go2.Components.Create<ComponentWithInitializer>();
		// make sure field is not null
		go2comp2.ReferenceTypeWithIntializer = ComponentWithInitializer.TestReferenceType;

		// desserialize data with null field into existing object
		go2.Deserialize( node );

		go2comp2 = go2.Components.Get<ComponentWithInitializer>();

		// Known divergence from the fresh-component path (DeserializeNullFields above):
		// deserializing into an EXISTING component does NOT apply the explicit null -
		// the old value is kept. Pinned so a behavior change here is deliberate.
		Assert.AreEqual( ComponentWithInitializer.TestReferenceType, go2comp2.ReferenceTypeWithIntializer );
	}

	[TestMethod]
	public void DeserializeEventOrder()
	{
		AssertTypeLibraryReady( typeof( OrderTestComponent ) );

		JsonObject SceneSerialized = null;

		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var go = scene.CreateObject();
			var o = go.Components.Create<OrderTestComponent>( false );

			SceneSerialized = scene.Serialize();
		}

		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			scene.Deserialize( SceneSerialized );

			var o = scene.GetAllObjects( true ).Select( x => x.GetComponent<OrderTestComponent>( true ) ).Where( x => x.IsValid() ).First();

			Assert.AreEqual( 1, o.AwakeCalls );
			Assert.AreEqual( 0, o.EnabledCalls );
			Assert.AreEqual( 0, o.DisabledCalls );
		}
	}

	/// <summary>
	/// A member hidden with `new` on a generic base shares its name with the member hiding it.
	/// Only the hiding member should be serialized, so the key isn't written twice and the
	/// hidden member isn't overwritten on load.
	/// https://github.com/Facepunch/sbox-public/issues/2581
	/// </summary>
	[TestMethod]
	public void SerializesOnlyTheMemberHidingABaseMember()
	{
		AssertTypeLibraryReady( typeof( HiddenMemberDog ), typeof( HiddenMemberAnimal ) );

		var warnings = new List<string>();
		void OnEmitted( LogEvent e )
		{
			if ( e.Level >= LogLevel.Warn ) lock ( warnings ) warnings.Add( e.Message );
		}

		JsonObject sceneJson;
		Guid dogId, derivedFriendId;

		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var dog = scene.CreateObject().Components.Create<HiddenMemberDog>();
			var derivedFriend = scene.CreateObject().Components.Create<HiddenMemberDog>();
			var baseFriend = scene.CreateObject().Components.Create<HiddenMemberAnimal>();

			dog.Friends.Add( derivedFriend );
			((HiddenMemberAnimal)dog).Friends.Add( baseFriend );

			dogId = dog.Id;
			derivedFriendId = derivedFriend.Id;

			JsonObject dogJson;
			Sandbox.Diagnostics.Logging.OnEmitted += OnEmitted;
			try
			{
				dogJson = dog.Serialize().AsObject();
				sceneJson = scene.Serialize();
			}
			finally
			{
				Sandbox.Diagnostics.Logging.OnEmitted -= OnEmitted;
			}

			lock ( warnings )
			{
				Assert.IsFalse( warnings.Any( x => x.Contains( "same key" ) ), string.Join( " | ", warnings ) );
				Assert.IsFalse( warnings.Any( x => x.Contains( "Error when serializing" ) ), string.Join( " | ", warnings ) );
			}

			var friends = dogJson["Friends"].AsArray();
			Assert.AreEqual( 1, friends.Count );
			Assert.AreEqual( derivedFriendId, Guid.Parse( friends[0]["component_id"].GetValue<string>() ) );
		}

		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			scene.Deserialize( sceneJson );

			var dog = scene.Directory.FindComponentByGuid( dogId ) as HiddenMemberDog;
			Assert.IsNotNull( dog );

			var friend = dog.Friends.Single();
			Assert.IsNotNull( friend );
			Assert.AreEqual( derivedFriendId, friend.Id );
			Assert.AreSame( scene.Directory.FindComponentByGuid( derivedFriendId ), friend );
			Assert.AreEqual( 0, ((HiddenMemberAnimal)dog).Friends.Count );
		}
	}

	/// <summary>
	/// Cloning copies members directly rather than through name-keyed JSON, so both the
	/// hiding member and the member it hides keep their own values on the clone.
	/// https://github.com/Facepunch/sbox-public/issues/2581
	/// </summary>
	[TestMethod]
	public void ClonesBothTheHidingAndTheHiddenMember()
	{
		AssertTypeLibraryReady( typeof( HiddenMemberDog ), typeof( HiddenMemberAnimal ) );

		var scene = new Scene();
		using var sceneScope = scene.Push();

		var dog = scene.CreateObject().Components.Create<HiddenMemberDog>();
		var derivedFriend = scene.CreateObject().Components.Create<HiddenMemberDog>();
		var baseFriend = scene.CreateObject().Components.Create<HiddenMemberAnimal>();

		dog.Friends.Add( derivedFriend );
		((HiddenMemberAnimal)dog).Friends.Add( baseFriend );

		var clone = dog.GameObject.Clone().GetComponent<HiddenMemberDog>();
		Assert.IsNotNull( clone );
		Assert.AreNotSame( dog, clone );

		Assert.AreSame( derivedFriend, clone.Friends.Single() );
		Assert.AreSame( baseFriend, ((HiddenMemberAnimal)clone).Friends.Single() );

		// Original is untouched
		Assert.AreSame( derivedFriend, dog.Friends.Single() );
		Assert.AreSame( baseFriend, ((HiddenMemberAnimal)dog).Friends.Single() );
	}

	[TestMethod]
	public void SerializesInheritedProperties()
	{
		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "GameObject With Inherited Property Component";
		var baseClassComponent = go1.Components.Create<InheritedPropertyComponentBase>();
		baseClassComponent.SetPrivateFlag( true );

		var derivedComponent = go1.Components.Create<InheritedPropertyComponent>();
		derivedComponent.SetPrivateFlag( true );

		var node1 = go1.Serialize();

		var componentsArray1 = node1["Components"].AsArray();
		var baseComponentJson = componentsArray1[0].AsObject();
		var derivedComponentJson = componentsArray1[1].AsObject();

		Assert.IsTrue( baseComponentJson.GetPropertyValue( "Flag", false ) );
		Assert.IsTrue( derivedComponentJson.GetPropertyValue( "Flag", false ) );

		SceneUtility.MakeIdGuidsUnique( node1 );

		// Hack: pretend we're from dynamic assembly so that setting private
		// properties will be allowed.
		var type1 = Game.TypeLibrary.GetType<InheritedPropertyComponentBase>();
		var type2 = Game.TypeLibrary.GetType<InheritedPropertyComponent>();
		type1.IsDynamicAssembly = true;
		type2.IsDynamicAssembly = true;

		var go2 = new GameObject();
		go2.Deserialize( node1 );

		var baseComp1 = go2.GetComponent<InheritedPropertyComponentBase>();
		var baseComp2 = go2.GetComponent<InheritedPropertyComponent>();

		Assert.IsTrue( baseComp1.Flag );
		Assert.IsTrue( baseComp2.Flag );
	}

	/// <summary>
	/// Non-public members declared on a constructed generic base component must deserialize
	/// with their concrete types, not the open generic ones (sbox-public #1474).
	/// </summary>
	[TestMethod]
	public void DeserializesNonPublicMembersFromConstructedGenericBase()
	{
		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Components.Create<IntGenericBaseComponent>().SetValues( [1, 2, 3], 4 );

		var node = go1.Serialize();
		SceneUtility.MakeIdGuidsUnique( node );

		// Pretend the generic base is from a dynamic assembly so its non-public setter is allowed,
		// as it would be for game code.
		var baseType = Game.TypeLibrary.GetType( typeof( GenericBaseComponent<> ) );
		Assert.IsNotNull( baseType );
		var wasDynamic = baseType.IsDynamicAssembly;
		baseType.IsDynamicAssembly = true;

		try
		{
			var go2 = new GameObject();
			go2.Deserialize( node );

			var comp = go2.GetComponent<IntGenericBaseComponent>();
			Assert.IsNotNull( comp );
			CollectionAssert.AreEqual( new[] { 1, 2, 3 }, comp.GetValues() );
			Assert.AreEqual( 4, comp.GetField() );
		}
		finally
		{
			baseType.IsDynamicAssembly = wasDynamic;
		}
	}

	[TestMethod]
	public void SerializesComponentEnabledFlag()
	{
		AssertTypeLibraryReady( typeof( ModelRenderer ) );

		using var scope = new Scene().Push();

		var go1 = new GameObject();
		go1.Name = "Game Object With Enabled and Disabled Component";
		var enabledComponent = go1.Components.Create<ComponentIdTest>( true );
		var disabledComponent = go1.Components.Create<ComponentIdTest>( false );

		// Ensure the component is enabled
		Assert.IsTrue( enabledComponent.Enabled );

		var node1 = go1.Serialize();

		// Verify enabled flag is in JSON and set to true
		var componentsArray1 = node1["Components"].AsArray();
		var componentJson1 = componentsArray1[0].AsObject();
		Assert.IsTrue( componentJson1.ContainsKey( Component.JsonKeys.Enabled ), "Enabled flag missing for enabled component" );
		Assert.AreEqual( true, componentJson1[Component.JsonKeys.Enabled].GetValue<bool>() );

		// Ensure the component is disabled
		Assert.IsFalse( disabledComponent.Enabled );

		// Verify enabled flag is in JSON and set to false
		var componentsArray2 = node1["Components"].AsArray();
		var componentJson2 = componentsArray2[1].AsObject();
		Assert.IsTrue( componentJson2.ContainsKey( Component.JsonKeys.Enabled ), "Enabled flag missing for disabled component" );
		Assert.AreEqual( false, componentJson2[Component.JsonKeys.Enabled].GetValue<bool>() );
	}

	[TestMethod]
	public void SkipNullsOmitsNullPropertiesFromJson()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		var go = new GameObject();
		var comp = go.Components.Create<ComponentWithInitializer>();
		comp.ReferenceTypeWithIntializer = null;

		// SkipNulls should omit the null reference-type property entirely.
		var options = new GameObject.SerializeOptions { SkipNulls = true };
		var node = go.Serialize( options );

		var compJson = node["Components"].AsArray()[0].AsObject();
		Assert.IsFalse( compJson.ContainsKey( "ReferenceTypeWithIntializer" ),
			"Null reference-type property should be absent from JSON when SkipNulls is true" );

		// Value types are never null, so they must still be present.
		Assert.IsTrue( compJson.ContainsKey( "ValueTypeWithIntializer" ),
			"Value-type property must always be present even when SkipNulls is true" );
	}

	[TestMethod]
	public void SkipNullsKeepsNonNullPropertiesInJson()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		var go = new GameObject();
		var comp = go.Components.Create<ComponentWithInitializer>();
		// Leave ReferenceTypeWithIntializer at its non-null default.

		var options = new GameObject.SerializeOptions { SkipNulls = true };
		var node = go.Serialize( options );

		var compJson = node["Components"].AsArray()[0].AsObject();
		Assert.IsTrue( compJson.ContainsKey( "ReferenceTypeWithIntializer" ),
			"Non-null property must still appear in JSON when SkipNulls is true" );
	}

	[TestMethod]
	public void ClearAbsentFieldsDeserializeClearsPropertiesAbsentFromJson()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		// Sender side: component has null, serialized with SkipNulls
		var senderGo = new GameObject();
		var senderComp = senderGo.Components.Create<ComponentWithInitializer>();
		senderComp.ReferenceTypeWithIntializer = null;

		var compJson = senderGo.Serialize( new GameObject.SerializeOptions { SkipNulls = true } )
			["Components"].AsArray()[0].AsObject().DeepClone().AsObject();

		// Sanity: SkipNulls caused the key to be omitted.
		Assert.IsFalse( compJson.ContainsKey( "ReferenceTypeWithIntializer" ),
			"SkipNulls should have omitted the null property from the serialized JSON" );

		// Receiver side: component has a stale non-null value
		var receiverGo = new GameObject();
		var receiverComp = receiverGo.Components.Create<ComponentWithInitializer>();
		receiverComp.ReferenceTypeWithIntializer = ComponentWithInitializer.TestReferenceType;

		// ClearAbsentFields deserialization must clear the stale value even though the key is absent.
		receiverComp.DeserializeInternal( compJson, true );
		receiverComp.PostDeserialize();

		Assert.IsNull( receiverComp.ReferenceTypeWithIntializer,
			"ClearAbsentFields deserialization must clear a property that was absent (null/omitted) in the JSON" );
	}

	[TestMethod]
	public void ClearAbsentFieldsOnDeserializeOptionsDeserializeClearsPropertiesAbsentFromJson()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		// Serialize a component with a null value using SkipNulls â€” the key is omitted from JSON.
		var go = new GameObject();
		var comp = go.Components.Create<ComponentWithInitializer>();
		comp.ReferenceTypeWithIntializer = null;

		var goJson = go.Serialize( new GameObject.SerializeOptions { SkipNulls = true } ).DeepClone().AsObject();

		// Sanity: the key was omitted.
		var compJson = goJson["Components"].AsArray()[0].AsObject();
		Assert.IsFalse( compJson.ContainsKey( "ReferenceTypeWithIntializer" ),
			"SkipNulls should have omitted the null property from the serialized JSON" );

		// Without ClearAbsentFields: a freshly created component runs its initializer, and because the
		// key is absent from JSON it keeps the initializer value.
		var goWithout = new GameObject();
		goWithout.Deserialize( goJson.DeepClone().AsObject() );
		Assert.IsNotNull( goWithout.Components.Get<ComponentWithInitializer>().ReferenceTypeWithIntializer,
			"Without ClearAbsentFields, the component initializer value must be preserved when the key is absent" );

		// With ClearAbsentFields: even the initializer value must be cleared for absent keys,
		// mirroring the network create/snapshot receive path.
		var goWith = new GameObject();
		goWith.Deserialize( goJson, new GameObject.DeserializeOptions { ClearAbsentFields = true } );
		Assert.IsNull( goWith.Components.Get<ComponentWithInitializer>().ReferenceTypeWithIntializer,
			"DeserializeOptions.ClearAbsentFields must clear the initializer value when the key is absent from JSON" );
	}

	[TestMethod]
	public void NormalDeserializeDoesNotClearPropertiesAbsentFromJson()
	{
		AssertTypeLibraryReady( typeof( ComponentWithInitializer ) );

		using var scope = new Scene().Push();

		var go = new GameObject();
		var comp = go.Components.Create<ComponentWithInitializer>();
		comp.ReferenceTypeWithIntializer = ComponentWithInitializer.TestReferenceType;

		// Build JSON without the property key.
		var compJson = go.Serialize()["Components"].AsArray()[0].AsObject().DeepClone().AsObject();
		compJson.Remove( "ReferenceTypeWithIntializer" );

		// Normal deserialize should leave the existing value untouched.
		comp.Deserialize( compJson );
		comp.PostDeserialize();

		Assert.AreEqual( ComponentWithInitializer.TestReferenceType, comp.ReferenceTypeWithIntializer,
			"Normal deserialization must preserve an existing value when the key is absent from JSON" );
	}

	#region Action Graph Helpers

	/// <summary>
	/// Creates an action graph that implements a delegate of type <typeparamref name="T"/>, which has
	/// a target parameter that references <paramref name="target"/> (like a "this" parameter in C#).
	/// </summary>
	private ActionGraphDelegate<T> CreateActionGraphDelegateWithTarget<T>( GameObject target )
		where T : Delegate
	{
		var graph = ActionGraph.CreateEmpty( NodeLibrary );

		// Copy parameters from T, but include a target parameter that defaults to the target game object
		graph.SetParameters( NodeBinding.FromDelegateType( typeof( T ), NodeLibrary )
			.With( InputDefinition.Target( typeof( GameObject ), target ) ) );

		// Add input (entry point) / output (return) nodes to the graph
		graph.AddRequiredNodes();

		return graph.CreateDelegate<T>();
	}

	/// <summary>
	/// Given <paramref name="gameObjectOutput"/>, which is a value output in an <see cref="ActionGraph"/>,
	/// rewire the graph so it returns the name of whatever that game object is.
	/// </summary>
	private void RewireGraphToReturnNameOfObject( Node.Output gameObjectOutput )
	{
		var graph = gameObjectOutput.Node.ActionGraph;

		// Create node to get the name of whatever GameObject is in gameObjectOutput

		var getName = graph.AddNode( NodeLibrary.Property );

		getName.Properties.Type.Value = typeof( GameObject );
		getName.Properties.Name.Value = nameof( GameObject.Name );
		getName.Inputs.Target.SetLink( gameObjectOutput );

		// Return that name right after the graph entry point node (InputNode)

		graph.PrimaryOutputNode!.Inputs.Signal.SetLink( graph.InputNode!.Outputs.Signal );
		graph.PrimaryOutputNode.Inputs.Result.SetLink( getName.Outputs.Result );
	}

	#endregion
}

public class InheritedPropertyComponentBase : Component
{
	[Sandbox.Property] public bool Flag { get; private set; }

	public void SetPrivateFlag( bool value )
	{
		Flag = value;
	}
}

public sealed class InheritedPropertyComponent : InheritedPropertyComponentBase
{
}

public class GenericBaseComponent<T> : Component
{
	[Sandbox.Property] protected List<T> Values { get; set; } = new();
	[Sandbox.Property] protected T Field;

	public void SetValues( List<T> values, T field )
	{
		Values = values;
		Field = field;
	}

	public List<T> GetValues() => Values;
	public T GetField() => Field;
}

public sealed class IntGenericBaseComponent : GenericBaseComponent<int>
{
}

public class ComponentIdTest : Component
{
	[Sandbox.Property] public ComponentIdTest Other { get; set; }
}

public class OldVersioningComponent : Component
{
	[Sandbox.Property] public string OldProperty { get; set; }

	public override int ComponentVersion => 0;
}

public class NewVersioningComponent : Component
{
	[Sandbox.Property] public string MyProperty { get; set; }

	public override int ComponentVersion => 1;

	[JsonUpgrader( typeof( NewVersioningComponent ), 1 )]
	public static void MyPropertyUpgrade( JsonObject json )
	{
		System.Console.WriteLine( "Running MyPropertyUpgrade" );

		if ( json.Remove( "OldProperty", out var newNode ) )
		{
			json["MyProperty"] = newNode;
		}
		else
		{
			Assert.IsTrue( false, "Couldn't remove OldProperty from OldVersioningComponent data. Fix this!" );
		}
	}
}

public class ComponentWithInitializer : Component
{
	public static string TestReferenceType = "intialized";

	public static int TestValueType = 42;

	public static Rotation TestRotation = Rotation.Identity; // 0,0,0,1

	[Sandbox.Property] public string ReferenceTypeWithIntializer = TestReferenceType;

	[Sandbox.Property] public int ValueTypeWithIntializer = TestValueType;

	[Sandbox.Property] public Rotation TypeWithCustomJsonPopulator = TestRotation;
}

public class ComponentWithListProperty : Component
{
	[Sandbox.Property] public List<int> List { get; set; }
}

public record UserTypeWithReference( GameObject Reference );

public class ComponentWithNestedReference : Component
{
	[Sandbox.Property]
	public UserTypeWithReference UserType { get; set; }
}

public class ComponentWithActionGraph : Component
{
	[Sandbox.Property]
	public Func<string> Func { get; set; }
}
public class ComponentWithRequiredComponent : Component
{
	[RequireComponent]
	public ComponentIdTest RequiredComponent { get; set; }
}


// https://github.com/Facepunch/sbox-public/issues/2480
public class ComponentWithPrefabList : Component
{
	[Sandbox.Property] public readonly List<PrafbEntry> Decorations = new();
	public class PrafbEntry
	{
		// Variables called Prefab caused issues when remapping prefabs to gameobject ids during cloning
		[KeyProperty]
		public GameObject Prefab { get; set; }

		[Range( 0, 1 ), KeyProperty]
		public float Probability { get; set; } = 1;
	}
}

// https://github.com/Facepunch/sbox-public/issues/2581
public class HiddenMemberAnimal : Component
{
	[Sandbox.Property] public List<HiddenMemberAnimal> Friends = new();
}

public abstract class HiddenMemberAnimal<T> : HiddenMemberAnimal where T : HiddenMemberAnimal<T>
{
	[Sandbox.Property] public new List<T> Friends = new();
}

public class HiddenMemberDog : HiddenMemberAnimal<HiddenMemberDog>
{
}
