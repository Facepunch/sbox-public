namespace SceneTests.Core;

/// <summary>
/// Pins RunEvent dispatch: events reach enabled components implementing the
/// interface, respect the FindMode, and GameObject.RunEvent scopes to the subtree.
/// </summary>
[TestClass]
public class SceneEventTest
{
	public interface IPokeEvent
	{
		void Poke();
	}

	public class PokeReceiver : Component, IPokeEvent
	{
		public int Pokes;
		public void Poke() => Pokes++;
	}

	public class PhysicsReceiver : Component, IScenePhysicsEvents
	{
		public int Steps;
		public Rigidbody SleepingBody;
		public Rigidbody OutOfBoundsBody;

		public void OnFellAsleep( Rigidbody body ) => SleepingBody = body;
		public void OnOutOfBounds( Rigidbody body ) => OutOfBoundsBody = body;
		public void PostPhysicsStep() => Steps++;
	}

	[TestMethod]
	public void PhysicsEventsStayInOwningSceneWhenAnotherSceneIsActive()
	{
		var owner = new Scene();
		using var ownerScope = owner.Push();
		var other = new Scene();
		try
		{
			var receiver = owner.CreateObject().Components.Create<PhysicsReceiver>();
			var go = owner.CreateObject();
			var body = go.Components.Create<Rigidbody>();
			go.Components.Create<BoxCollider>();
			var world = owner.GetSystem<ScenePhysicsSystem>().PhysicsWorld;

			using var otherScope = other.Push();
			var unrelated = other.CreateObject().Components.Create<PhysicsReceiver>();
			Assert.AreSame( other, Game.ActiveScene );

			world.OnBodyFellAsleep( body.PhysicsBody );
			world.OnBodyOutOfBounds( body.PhysicsBody );
			IScenePhysicsEvents.PostStep( owner );

			Assert.AreSame( body, receiver.SleepingBody );
			Assert.AreSame( body, receiver.OutOfBoundsBody );
			Assert.AreEqual( 1, receiver.Steps );
			Assert.IsNull( unrelated.SleepingBody );
			Assert.IsNull( unrelated.OutOfBoundsBody );
			Assert.AreEqual( 0, unrelated.Steps );
		}
		finally
		{
			other.Destroy();
			owner.Destroy();
		}
	}

	[TestMethod]
	public void PhysicsEventsSkipRigidbodiesAndTrackEnabledListeners()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var body = scene.CreateObject().Components.Create<Rigidbody>();
		var receiver = scene.CreateObject().Components.Create<PhysicsReceiver>();
		Assert.IsTrue( scene.GetAll<IScenePhysicsEvents>().Contains( body ) );

		var dispatchedToBody = false;
		scene.RunBodyEvent( null, ( listener, _ ) => dispatchedToBody |= listener is Rigidbody );
		Assert.IsFalse( dispatchedToBody );

		receiver.Enabled = false;
		IScenePhysicsEvents.PostStep( scene );
		Assert.AreEqual( 0, receiver.Steps );

		receiver.Enabled = true;
		IScenePhysicsEvents.PostStep( scene );
		Assert.AreEqual( 1, receiver.Steps );
	}

	/// <summary>
	/// Scene.RunEvent reaches every enabled component implementing the interface,
	/// and skips disabled ones by default.
	/// </summary>
	[TestMethod]
	public void SceneWideDispatch()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var enabled = scene.CreateObject().Components.Create<PokeReceiver>();
		var disabled = scene.CreateObject().Components.Create<PokeReceiver>();
		disabled.Enabled = false;

		scene.RunEvent<IPokeEvent>( x => x.Poke() );

		Assert.AreEqual( 1, enabled.Pokes );
		Assert.AreEqual( 0, disabled.Pokes );
	}

	/// <summary>
	/// Scene.RunEvent and GameObject.RunEvent both honor the FindMode, so scene-wide
	/// and subtree dispatches can include disabled components.
	/// </summary>
	[TestMethod]
	public void DispatchWithDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var root = scene.CreateObject();
		var disabled = new GameObject( root ).Components.Create<PokeReceiver>();
		disabled.Enabled = false;

		// Scene-wide dispatch honors the FindMode
		scene.RunEvent<IPokeEvent>( x => x.Poke(),
			FindMode.Enabled | FindMode.Disabled | FindMode.InSelf | FindMode.InDescendants );
		Assert.AreEqual( 1, disabled.Pokes );

		// Subtree dispatch honors the FindMode
		root.RunEvent<IPokeEvent>( x => x.Poke(),
			FindMode.Enabled | FindMode.Disabled | FindMode.InSelf | FindMode.InDescendants );
		Assert.AreEqual( 2, disabled.Pokes );
	}

	/// <summary>
	/// Scene.RunEvent with EverythingInSelfAndDescendants reaches components on
	/// disabled GameObjects, each exactly once (issue #11555).
	/// </summary>
	[TestMethod]
	public void SceneRunEventEverythingReachesDisabledGameObject()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var active = scene.CreateObject().Components.Create<PokeReceiver>();
		var hidden = scene.CreateObject().Components.Create<PokeReceiver>();
		hidden.GameObject.Enabled = false;

		scene.RunEvent<IPokeEvent>( x => x.Poke(), FindMode.EverythingInSelfAndDescendants );

		Assert.AreEqual( 1, active.Pokes );
		Assert.AreEqual( 1, hidden.Pokes );
	}

	/// <summary>
	/// GameObject.RunEvent only dispatches within that object's subtree.
	/// </summary>
	[TestMethod]
	public void SubtreeDispatch()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var root = scene.CreateObject();
		var inside = new GameObject( root ).Components.Create<PokeReceiver>();
		var outside = scene.CreateObject().Components.Create<PokeReceiver>();

		root.RunEvent<IPokeEvent>( x => x.Poke() );

		Assert.AreEqual( 1, inside.Pokes );
		Assert.AreEqual( 0, outside.Pokes );
	}
}
