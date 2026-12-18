using Sandbox.Internal;

namespace SceneTests.GameObjects;

using static GlobalGameNamespace;

/// <summary>
/// Impact sounds of a networked object we simulate are replicated whichever side of the physics pair it is on.
/// The physics engine decides the order of Self and Other, so a dropped item can be either one.
/// </summary>
[TestClass]
public class CollisionSoundNetworkingTest
{
	private TypeLibrary _oldTypeLibrary;

	[TestInitialize]
	public void TestInitialize()
	{
		_oldTypeLibrary = Game.TypeLibrary;

		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;

		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Game.TypeLibrary = _oldTypeLibrary;
	}

	static BoxCollider CreateFloor( Scene scene )
	{
		var floor = scene.CreateObject();
		floor.Name = "Floor";

		var box = floor.Components.Create<BoxCollider>();
		box.Scale = new Vector3( 1000, 1000, 100 );
		box.Static = true;

		return box;
	}

	static BoxCollider CreateItem( Scene scene )
	{
		var item = scene.CreateObject();
		item.Name = "Item";
		item.WorldPosition = new Vector3( 0, 0, 100 );

		item.Components.Create<Rigidbody>();

		var box = item.Components.Create<BoxCollider>();
		box.Scale = new Vector3( 10 );

		return box;
	}

	/// <summary>
	/// One side of a contact, built the way the physics world builds it from a shape.
	/// </summary>
	static CollisionSource Source( Collider collider )
	{
		Assert.AreNotEqual( 0, collider.Shapes.Count, $"{collider.GameObject.Name} has no physics shape" );

		var shape = collider.Shapes[0];
		return new CollisionSource( new PhysicsContact.Target( shape.Body, shape, shape.Surface ) );
	}

	static readonly PhysicsContact Impact = new( Vector3.Zero, Vector3.Up, 300.0f, 0.0f );

	/// <summary>
	/// The host simulates the item: its impact on the world is networked when it's Other, and also when it's Self.
	/// </summary>
	[TestMethod]
	public void SimulatedObjectIsNetworkedOnEitherSide()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var floor = CreateFloor( scene );
		var item = CreateItem( scene );

		item.GameObject.NetworkSpawn();
		Assert.IsFalse( item.GameObject.IsProxy );

		Assert.IsTrue( CollisionSoundSystem.IsNetworked( new Collision( Source( floor ), Source( item ), Impact ) ), "item as Other" );
		Assert.IsTrue( CollisionSoundSystem.IsNetworked( new Collision( Source( item ), Source( floor ), Impact ) ), "item as Self" );
	}

	/// <summary>
	/// A proxy is simulated by its owner, who replicates the sound, so here it stays local on either side.
	/// </summary>
	[TestMethod]
	public void ProxyObjectStaysLocalOnEitherSide()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var floor = CreateFloor( scene );
		var item = CreateItem( scene );

		item.GameObject.NetworkSpawn( clientAndHost.Client );
		Assert.IsTrue( item.GameObject.IsProxy );

		Assert.IsFalse( CollisionSoundSystem.IsNetworked( new Collision( Source( floor ), Source( item ), Impact ) ), "proxy as Other" );
		Assert.IsFalse( CollisionSoundSystem.IsNetworked( new Collision( Source( item ), Source( floor ), Impact ) ), "proxy as Self" );
	}

	/// <summary>
	/// Objects that aren't networked keep their impact sounds local.
	/// </summary>
	[TestMethod]
	public void UnnetworkedObjectsStayLocal()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var floor = CreateFloor( scene );
		var item = CreateItem( scene );

		Assert.IsFalse( CollisionSoundSystem.IsNetworked( new Collision( Source( floor ), Source( item ), Impact ) ) );
		Assert.IsFalse( CollisionSoundSystem.IsNetworked( new Collision( Source( item ), Source( floor ), Impact ) ) );
	}
}
