using Sandbox.Internal;

namespace SceneTests.Components;

/// <summary>
/// Tests for the update dispatch in Component.Update.cs. OnUpdate/OnFixedUpdate
/// overrides only run when the component also implements the matching
/// IUpdateSubscriber / IFixedUpdateSubscriber marker (codegen adds these
/// automatically in game code; here we implement them by hand). Plain
/// components can still take part in the update loop through the
/// OnComponentUpdate / OnComponentFixedUpdate action properties.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ComponentUpdateTest : SceneTest
{
	/// <summary>
	/// A component implementing IUpdateSubscriber gets exactly one OnUpdate call
	/// per game tick.
	/// </summary>
	[TestMethod]
	public void OnUpdateRunsOncePerGameTick()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<UpdateProbeComponent>();

		Assert.AreEqual( 0, comp.UpdateCalls );

		scene.GameTick();
		Assert.AreEqual( 1, comp.UpdateCalls );

		scene.GameTick();
		Assert.AreEqual( 2, comp.UpdateCalls );
	}

	/// <summary>
	/// OnStart runs exactly once, and always before the first OnUpdate.
	/// </summary>
	[TestMethod]
	public void OnStartRunsOnceBeforeFirstUpdate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<UpdateProbeComponent>();

		scene.GameTick();
		scene.GameTick();

		Assert.AreEqual( 1, comp.StartCalls );
		Assert.IsTrue( comp.StartedBeforeFirstUpdate );
	}

	/// <summary>
	/// Disabling a component stops its OnUpdate from being called; re-enabling
	/// it resumes updates.
	/// </summary>
	[TestMethod]
	public void OnUpdateStopsWhenDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<UpdateProbeComponent>();

		scene.GameTick();
		Assert.AreEqual( 1, comp.UpdateCalls );

		comp.Enabled = false;
		scene.GameTick();
		Assert.AreEqual( 1, comp.UpdateCalls );

		comp.Enabled = true;
		scene.GameTick();
		Assert.AreEqual( 2, comp.UpdateCalls );
	}

	/// <summary>
	/// Re-enabling a started component, or reactivating its GameObject, doesn't start it
	/// again or leave it queued for a start that never happens.
	/// </summary>
	[TestMethod]
	public void ReenabledComponentIsNotQueuedToStartAgain()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<UpdateProbeComponent>();

		scene.GameTick();
		Assert.AreEqual( 0, scene.pendingStartComponents.Count );

		comp.Enabled = false;
		comp.Enabled = true;
		Assert.AreEqual( 0, scene.pendingStartComponents.Count );

		go.Enabled = false;
		go.Enabled = true;
		Assert.AreEqual( 0, scene.pendingStartComponents.Count );

		scene.GameTick();
		Assert.AreEqual( 1, comp.StartCalls );
	}

	/// <summary>
	/// A component implementing IFixedUpdateSubscriber gets OnFixedUpdate calls
	/// during the game tick, and stops getting them while disabled.
	/// </summary>
	[TestMethod]
	public void OnFixedUpdateRunsDuringGameTick()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<FixedUpdateProbeComponent>();

		Assert.AreEqual( 0, comp.FixedUpdateCalls );

		scene.GameTick();
		Assert.IsTrue( comp.FixedUpdateCalls > 0 );

		var countWhenDisabled = comp.FixedUpdateCalls;
		comp.Enabled = false;

		scene.GameTick();
		Assert.AreEqual( countWhenDisabled, comp.FixedUpdateCalls );
	}

	/// <summary>
	/// Assigning OnComponentUpdate on a plain component (no IUpdateSubscriber)
	/// subscribes it to the update loop; clearing the action unsubscribes it.
	/// </summary>
	[TestMethod]
	public void OnComponentUpdateActionSubscribesPlainComponent()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<PlainTickComponent>();

		var calls = 0;
		comp.OnComponentUpdate = () => calls++;

		scene.GameTick();
		Assert.AreEqual( 1, calls );

		comp.OnComponentUpdate = null;

		scene.GameTick();
		Assert.AreEqual( 1, calls );
	}

	/// <summary>
	/// An OnComponentUpdate action assigned while the component is disabled
	/// doesn't run, but starts running once the component is enabled.
	/// </summary>
	[TestMethod]
	public void OnComponentUpdateActionSetWhileDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<PlainTickComponent>( false );

		var calls = 0;
		comp.OnComponentUpdate = () => calls++;

		scene.GameTick();
		Assert.AreEqual( 0, calls );

		comp.Enabled = true;

		scene.GameTick();
		Assert.AreEqual( 1, calls );
	}

	/// <summary>
	/// The OnComponentStart action runs once on the first tick after the
	/// component becomes active, and never again.
	/// </summary>
	[TestMethod]
	public void OnComponentStartActionRunsOnce()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<PlainTickComponent>();

		var calls = 0;
		comp.OnComponentStart = () => calls++;

		scene.GameTick();
		Assert.AreEqual( 1, calls );

		scene.GameTick();
		Assert.AreEqual( 1, calls );
	}

	/// <summary>
	/// Assigning OnComponentFixedUpdate on a plain component subscribes it to
	/// the fixed update loop; clearing the action unsubscribes it.
	/// </summary>
	[TestMethod]
	public void OnComponentFixedUpdateActionSubscribesPlainComponent()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var comp = go.Components.Create<PlainTickComponent>();

		var calls = 0;
		comp.OnComponentFixedUpdate = () => calls++;

		scene.GameTick();
		Assert.IsTrue( calls > 0 );

		var countWhenCleared = calls;
		comp.OnComponentFixedUpdate = null;

		scene.GameTick();
		Assert.AreEqual( countWhenCleared, calls );
	}

	/// <summary>
	/// A component whose parent GameObject is disabled by an earlier component's OnStart, while it's
	/// still waiting for its own, doesn't start or update until it's active again. It then starts
	/// once, before its first update.
	/// </summary>
	[TestMethod]
	public void PendingStartWaitsWhileParentIsDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		// Created first, so it starts before the component it disables
		var disabler = scene.CreateObject().Components.Create<DisableOnStartComponent>();
		var parent = scene.CreateObject();
		var comp = new GameObject( parent, true, "Child" ).Components.Create<UpdateProbeComponent>();
		disabler.Target = parent;

		var fixedUpdates = 0;
		var startsAtFirstFixedUpdate = -1;
		comp.OnComponentFixedUpdate = () =>
		{
			if ( fixedUpdates++ == 0 ) startsAtFirstFixedUpdate = comp.StartCalls;
		};

		// Both have to be waiting in the same pass, in this order
		Assert.AreEqual( 2, scene.pendingStartComponents.Count );
		Assert.AreSame( disabler, scene.pendingStartComponents.List[0] );
		Assert.AreSame( comp, scene.pendingStartComponents.List[1] );

		for ( int i = 0; i < 2; i++ )
		{
			scene.GameTick();
			Assert.AreEqual( 1, disabler.StartCalls );
			Assert.IsTrue( comp.Enabled );
			Assert.IsFalse( comp.Active );
			Assert.AreEqual( 0, comp.StartCalls, "started while inactive" );
			Assert.AreEqual( 0, fixedUpdates, "got a fixed update while inactive" );
			Assert.AreEqual( 0, comp.UpdateCalls, "got an update while inactive" );
		}

		parent.Enabled = true;
		scene.GameTick();
		Assert.IsTrue( comp.Active );
		Assert.AreEqual( 1, comp.StartCalls );
		Assert.IsTrue( fixedUpdates > 0 );
		Assert.AreEqual( 1, startsAtFirstFixedUpdate, "didn't start before its first fixed update" );
		Assert.AreEqual( 1, comp.UpdateCalls );
		Assert.IsTrue( comp.StartedBeforeFirstUpdate );

		scene.GameTick();
		Assert.AreEqual( 1, comp.StartCalls );
		Assert.AreEqual( 2, comp.UpdateCalls );
	}

	/// <summary>
	/// A component whose OnStart disables its GameObject or parent doesn't get its OnComponentStart action,
	/// which would run after OnDisabled. It has started, so re-enabling it only resumes its updates.
	/// </summary>
	[TestMethod]
	public void NoStartActionAfterStartDisablesGameObject()
	{
		foreach ( var disableParent in new[] { false, true } )
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var parent = scene.CreateObject();
			var child = new GameObject( parent, true, "Child" );
			var comp = child.Components.Create<SelfDisablingStartComponent>();
			comp.Target = disableParent ? parent : child;

			var actions = 0;
			comp.OnComponentStart = () => actions++;

			scene.GameTick();
			AssertDisabledByStart( comp );
			Assert.AreEqual( 0, actions, "the start action ran after OnDisabled" );

			comp.Target.Enabled = true;
			Assert.AreEqual( 0, scene.pendingStartComponents.Count );

			scene.GameTick();
			Assert.IsTrue( comp.Active );
			Assert.AreEqual( 1, comp.StartCalls, "started again when re-enabled" );
			Assert.AreEqual( 0, actions, "the start action ran without a start" );
			Assert.AreEqual( 1, comp.DisabledCalls );
			Assert.IsTrue( comp.FixedUpdateCalls > 0 );
			Assert.AreEqual( 1, comp.UpdateCalls );
		}
	}

	/// <summary>
	/// A component spawned by another's OnStart misses that pass of pending starts, so it starts right before
	/// its first OnUpdate. If its OnStart disables its GameObject or parent, it doesn't get that OnUpdate.
	/// </summary>
	[TestMethod]
	public void NoUpdateAfterInlineStartDisablesGameObject()
	{
		foreach ( var disableParent in new[] { false, true } )
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();
			var spawned = SpawnFromPendingStart( scene, disableParent );

			// No time passes, so there's no fixed update to start anything before the update does
			scene.GameTick( 0 );
			var comp = spawned();
			AssertDisabledByStart( comp );

			comp.Target.Enabled = true;
			scene.GameTick( 0 );
			Assert.IsTrue( comp.Active );
			Assert.AreEqual( 1, comp.StartCalls );
			Assert.AreEqual( 1, comp.UpdateCalls );
		}
	}

	/// <summary>
	/// The same for a component that starts right before its first OnFixedUpdate.
	/// </summary>
	[TestMethod]
	public void NoFixedUpdateAfterInlineStartDisablesGameObject()
	{
		foreach ( var disableParent in new[] { false, true } )
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();
			var spawned = SpawnFromPendingStart( scene, disableParent );

			// Fixed updates run first in the tick, so the first of them starts both components
			scene.GameTick();
			var comp = spawned();
			AssertDisabledByStart( comp );

			comp.Target.Enabled = true;
			scene.GameTick();
			Assert.IsTrue( comp.Active );
			Assert.AreEqual( 1, comp.StartCalls );
			Assert.IsTrue( comp.FixedUpdateCalls > 0 );
		}
	}

	/// <summary>
	/// Adds a component that, when it starts, spawns one that disables its GameObject or parent from its own OnStart.
	/// Returns a getter for the spawned component, which is null until then.
	/// </summary>
	static System.Func<SelfDisablingStartComponent> SpawnFromPendingStart( Scene scene, bool disableParent )
	{
		SelfDisablingStartComponent spawned = null;

		var spawner = scene.CreateObject().Components.Create<PlainTickComponent>();
		spawner.OnComponentStart = () =>
		{
			var parent = scene.CreateObject();
			var child = new GameObject( parent, true, "Child" );
			spawned = child.Components.Create<SelfDisablingStartComponent>();
			spawned.Target = disableParent ? parent : child;
		};

		return () => spawned;
	}

	static void AssertDisabledByStart( SelfDisablingStartComponent comp )
	{
		Assert.IsNotNull( comp, "nothing was spawned" );
		Assert.AreEqual( 1, comp.StartCalls );
		Assert.AreEqual( 1, comp.DisabledCalls );
		Assert.IsTrue( comp.Enabled );
		Assert.IsFalse( comp.Active );
		Assert.AreEqual( 0, comp.FixedUpdateCalls, "got a fixed update after OnDisabled" );
		Assert.AreEqual( 0, comp.UpdateCalls, "got an update after OnDisabled" );
	}

	/// <summary>
	/// A component whose OnUpdate disables its GameObject or parent doesn't get that frame's
	/// OnComponentUpdate action, which would run after OnDisabled. Both run again once it's re-enabled.
	/// </summary>
	[TestMethod]
	public void NoUpdateActionAfterUpdateDisablesGameObject()
	{
		foreach ( var disableParent in new[] { false, true } )
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var parent = scene.CreateObject();
			var child = new GameObject( parent, true, "Child" );
			var comp = child.Components.Create<SelfDisablingUpdateComponent>();

			var actions = 0;
			comp.OnComponentUpdate = () => actions++;

			scene.GameTick();
			Assert.AreEqual( 1, comp.UpdateCalls );
			Assert.AreEqual( 1, actions );

			var target = disableParent ? parent : child;
			comp.DisableInUpdate = target;
			scene.GameTick();
			Assert.IsTrue( comp.Enabled );
			Assert.IsFalse( comp.Active );
			Assert.AreEqual( 1, comp.DisabledCalls );
			Assert.AreEqual( 2, comp.UpdateCalls );
			Assert.AreEqual( 1, actions, "the update action ran after OnDisabled" );

			target.Enabled = true;
			scene.GameTick();
			Assert.AreEqual( 3, comp.UpdateCalls );
			Assert.AreEqual( 2, actions );
		}
	}

	/// <summary>
	/// The same for OnFixedUpdate and the OnComponentFixedUpdate action.
	/// </summary>
	[TestMethod]
	public void NoFixedUpdateActionAfterFixedUpdateDisablesGameObject()
	{
		foreach ( var disableParent in new[] { false, true } )
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var parent = scene.CreateObject();
			var child = new GameObject( parent, true, "Child" );
			var comp = child.Components.Create<SelfDisablingUpdateComponent>();

			var actions = 0;
			comp.OnComponentFixedUpdate = () => actions++;

			// A tick can run several fixed updates, so compare against the counts before each one
			scene.GameTick();
			Assert.IsTrue( actions > 0 );
			Assert.AreEqual( comp.FixedUpdateCalls, actions );

			var before = actions;
			var target = disableParent ? parent : child;
			comp.DisableInFixedUpdate = target;
			scene.GameTick();
			Assert.IsTrue( comp.Enabled );
			Assert.IsFalse( comp.Active );
			Assert.AreEqual( 1, comp.DisabledCalls );
			Assert.AreEqual( before + 1, comp.FixedUpdateCalls );
			Assert.AreEqual( before, actions, "the fixed update action ran after OnDisabled" );

			target.Enabled = true;
			scene.GameTick();
			Assert.IsTrue( actions > before );
			Assert.AreEqual( comp.FixedUpdateCalls - 1, actions );
		}
	}
}

/// <summary>
/// Disables a GameObject, its own or a parent, from its OnUpdate or OnFixedUpdate, once.
/// </summary>
public class SelfDisablingUpdateComponent : Component, IUpdateSubscriber, IFixedUpdateSubscriber
{
	public GameObject DisableInUpdate;
	public GameObject DisableInFixedUpdate;
	public int DisabledCalls;
	public int UpdateCalls;
	public int FixedUpdateCalls;

	protected override void OnDisabled() => DisabledCalls++;

	protected override void OnUpdate()
	{
		UpdateCalls++;
		Disable( ref DisableInUpdate );
	}

	protected override void OnFixedUpdate()
	{
		FixedUpdateCalls++;
		Disable( ref DisableInFixedUpdate );
	}

	static void Disable( ref GameObject target )
	{
		if ( target is null ) return;

		target.Enabled = false;
		target = null;
	}
}

/// <summary>
/// Disables <see cref="Target"/>, its own GameObject or a parent, from its OnStart.
/// </summary>
public class SelfDisablingStartComponent : Component, IUpdateSubscriber, IFixedUpdateSubscriber
{
	public GameObject Target;
	public int StartCalls;
	public int DisabledCalls;
	public int UpdateCalls;
	public int FixedUpdateCalls;

	protected override void OnStart()
	{
		StartCalls++;
		Target.Enabled = false;
	}

	protected override void OnDisabled() => DisabledCalls++;
	protected override void OnUpdate() => UpdateCalls++;
	protected override void OnFixedUpdate() => FixedUpdateCalls++;
}

/// <summary>
/// Disables <see cref="Target"/> from its own OnStart.
/// </summary>
public class DisableOnStartComponent : Component
{
	public GameObject Target;
	public int StartCalls;

	protected override void OnStart()
	{
		StartCalls++;
		Target.Enabled = false;
	}
}

/// <summary>
/// Component subscribed to per-frame updates via the IUpdateSubscriber marker,
/// recording OnStart/OnUpdate calls and their relative order.
/// </summary>
public class UpdateProbeComponent : Component, IUpdateSubscriber
{
	public int StartCalls;
	public int UpdateCalls;
	public bool StartedBeforeFirstUpdate;

	/// <summary>
	/// Counts OnStart invocations.
	/// </summary>
	protected override void OnStart()
	{
		StartCalls++;
	}

	/// <summary>
	/// Counts OnUpdate invocations and records whether OnStart ran first.
	/// </summary>
	protected override void OnUpdate()
	{
		if ( UpdateCalls == 0 )
		{
			StartedBeforeFirstUpdate = StartCalls == 1;
		}

		UpdateCalls++;
	}
}

/// <summary>
/// Component subscribed to fixed updates via the IFixedUpdateSubscriber marker.
/// </summary>
public class FixedUpdateProbeComponent : Component, IFixedUpdateSubscriber
{
	public int FixedUpdateCalls;

	/// <summary>
	/// Counts OnFixedUpdate invocations.
	/// </summary>
	protected override void OnFixedUpdate()
	{
		FixedUpdateCalls++;
	}
}

/// <summary>
/// Component with no update overrides and no subscriber markers - it only
/// takes part in the update loop via the OnComponent* action properties.
/// </summary>
public class PlainTickComponent : Component
{
}
