using System;
using System.Collections.Generic;

namespace SceneTests.GameObjects;

/// <summary>
/// Pins the collision and trigger event pipeline: ICollisionListener start, update
/// and stop, ITriggerListener and the OnObjectTrigger actions, the
/// CollisionEventsEnabled switch, exit events on collider disable, and
/// velocity-based impact damage.
/// </summary>
[TestClass]
public class CollisionEventTest
{
	/// <summary>
	/// Counts ICollisionListener callbacks and remembers the last start collision.
	/// </summary>
	public sealed class CollisionProbe : Component, Component.ICollisionListener
	{
		public int Starts { get; private set; }
		public int Updates { get; private set; }
		public int Stops { get; private set; }
		public Collision LastStart { get; private set; }

		public void OnCollisionStart( Collision collision )
		{
			Starts++;
			LastStart = collision;
		}

		public void OnCollisionUpdate( Collision collision ) => Updates++;

		public void OnCollisionStop( CollisionStop collision ) => Stops++;
	}

	/// <summary>
	/// Counts ITriggerListener callbacks for both the collider and object overloads.
	/// </summary>
	public sealed class TriggerProbe : Component, Component.ITriggerListener
	{
		public List<Collider> ColliderEnters { get; } = new();
		public List<Collider> ColliderExits { get; } = new();
		public List<GameObject> ObjectEnters { get; } = new();
		public List<GameObject> ObjectExits { get; } = new();

		public void OnTriggerEnter( Collider self, Collider other ) => ColliderEnters.Add( other );
		public void OnTriggerExit( Collider self, Collider other ) => ColliderExits.Add( other );
		public void OnTriggerEnter( Collider self, GameObject other ) => ObjectEnters.Add( other );
		public void OnTriggerExit( Collider self, GameObject other ) => ObjectExits.Add( other );
	}

	/// <summary>
	/// Accumulates damage dealt to the object through IDamageable.
	/// </summary>
	public sealed class DamageProbe : Component, Component.IDamageable
	{
		public float TotalDamage { get; private set; }
		public DamageInfo Last { get; private set; }

		public void OnDamage( in DamageInfo damage )
		{
			TotalDamage += damage.Damage;
			Last = damage;
		}
	}

	static GameObject CreateFloor( Scene scene )
	{
		var floor = scene.CreateObject();
		floor.Name = "Floor";
		floor.WorldPosition = new Vector3( 0, 0, -50 );

		var box = floor.Components.Create<BoxCollider>();
		box.Scale = new Vector3( 1000, 1000, 100 );
		box.Static = true;

		return floor;
	}

	static (GameObject go, Rigidbody rb, BoxCollider collider) CreateBody( Scene scene, Vector3 position )
	{
		var go = scene.CreateObject();
		go.Name = "Body";
		go.WorldPosition = position;

		var rb = go.Components.Create<Rigidbody>();
		var collider = go.Components.Create<BoxCollider>();
		collider.Scale = new Vector3( 10 );

		return (go, rb, collider);
	}

	/// <summary>
	/// A body falling onto a floor raises OnCollisionStart, OnCollisionUpdate
	/// while resting (when update events are enabled), and OnCollisionStop when
	/// the contact ends.
	/// </summary>
	[TestMethod]
	public void CollisionStartUpdateStop()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var floor = CreateFloor( scene );
		var (go, rb, collider) = CreateBody( scene, new Vector3( 0, 0, 20 ) );
		rb.CollisionUpdateEventsEnabled = true;
		var probe = go.Components.Create<CollisionProbe>();

		for ( int i = 0; i < 60; i++ ) scene.GameTick();

		Assert.IsTrue( probe.Starts >= 1, $"start should have fired: {probe.Starts}" );
		Assert.IsTrue( probe.Updates >= 1, $"update should have fired: {probe.Updates}" );
		Assert.AreEqual( floor, probe.LastStart.Other.GameObject );
		Assert.AreEqual( collider, probe.LastStart.Self.Collider );

		// Teleport away - the contact ends. The resting body may have fallen
		// asleep, and a sleeping body doesn't report the separation, so wake it.
		go.WorldPosition = new Vector3( 0, 0, 500 );
		rb.Velocity = Vector3.Zero;
		rb.Sleeping = false;
		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		Assert.IsTrue( probe.Stops >= 1, $"stop should have fired: {probe.Stops}" );
	}

	/// <summary>
	/// Each side of a collision gets the normal pointing from itself toward the other, whichever way the physics
	/// engine's own contact normal points.
	/// </summary>
	[TestMethod]
	public void CollisionNormalPointsFromSelfToOther()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var floor = CreateFloor( scene );
		var floorProbe = floor.Components.Create<CollisionProbe>();
		var (go, _, _) = CreateBody( scene, new Vector3( 0, 0, 20 ) );
		var bodyProbe = go.Components.Create<CollisionProbe>();

		for ( int i = 0; i < 60; i++ ) scene.GameTick();

		Assert.IsTrue( bodyProbe.Starts >= 1 && floorProbe.Starts >= 1 );
		Assert.IsTrue( bodyProbe.LastStart.Normal.z < -0.9f, $"The body's normal points down to the floor: {bodyProbe.LastStart.Normal}" );
		Assert.IsTrue( floorProbe.LastStart.Normal.z > 0.9f, $"The floor's normal points up to the body: {floorProbe.LastStart.Normal}" );
		Assert.AreEqual( bodyProbe.LastStart.Contact.Normal, floorProbe.LastStart.Contact.Normal, "The contact itself is shared" );
	}

	/// <summary>
	/// OnCollisionUpdate only fires while the collision is awake: updates stop when
	/// the body falls asleep, resume on wake, and the sleep transition raises
	/// neither a stop nor a new start.
	/// </summary>
	[TestMethod]
	public void CollisionUpdatesStopWhileSleeping()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );
		var (go, rb, _) = CreateBody( scene, new Vector3( 0, 0, 20 ) );
		rb.CollisionUpdateEventsEnabled = true;
		var probe = go.Components.Create<CollisionProbe>();

		for ( int i = 0; i < 300 && !rb.Sleeping; i++ ) scene.GameTick();
		Assert.IsTrue( rb.Sleeping, "the body should have fallen asleep" );

		var startsAtSleep = probe.Starts;
		var updatesAtSleep = probe.Updates;
		Assert.IsTrue( updatesAtSleep >= 1, "updates should have fired while settling" );

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.AreEqual( updatesAtSleep, probe.Updates, "a sleeping contact should not send updates" );
		Assert.AreEqual( 0, probe.Stops, "falling asleep should not end the touch" );

		rb.Sleeping = false;
		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		Assert.IsTrue( probe.Updates > updatesAtSleep, "updates should resume after waking" );
		Assert.AreEqual( startsAtSleep, probe.Starts, "waking should not re-fire start" );
		Assert.AreEqual( 0, probe.Stops, "the contact should still be alive" );
	}

	/// <summary>
	/// Touch events are pair-level: as long as the other collider has them enabled
	/// the listener still hears the contact, so silencing a collision needs
	/// CollisionEventsEnabled off on both bodies before their shapes are built.
	/// </summary>
	[TestMethod]
	public void CollisionEventsCanBeDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		// A keyframed floor with touch events off - a plain static collider would
		// keep the contact pair alive with its own enabled shapes
		var floor = scene.CreateObject();
		floor.WorldPosition = new Vector3( 0, 0, -50 );
		var floorRb = floor.Components.Create<Rigidbody>();
		floorRb.MotionEnabled = false;
		floorRb.CollisionEventsEnabled = false;
		floor.Components.Create<BoxCollider>().Scale = new Vector3( 1000, 1000, 100 );

		// The flag must be set before the collider creates its shapes - it's
		// baked into the shapes when they're configured
		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 0, 0, 20 );
		var rb = go.Components.Create<Rigidbody>();
		rb.CollisionEventsEnabled = false;
		go.Components.Create<BoxCollider>().Scale = new Vector3( 10 );
		var probe = go.Components.Create<CollisionProbe>();

		for ( int i = 0; i < 60; i++ ) scene.GameTick();

		Assert.IsTrue( go.WorldPosition.z > 0f, "the body still collides physically" );
		Assert.AreEqual( 0, probe.Starts, "no collision events should fire" );
	}

	/// <summary>
	/// A trigger reports a body entering and leaving through ITriggerListener
	/// components and the OnObjectTriggerEnter/Exit actions.
	/// </summary>
	[TestMethod]
	public void TriggerListenersAndObjectEvents()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var triggerGo = scene.CreateObject();
		triggerGo.Name = "Trigger";
		var trigger = triggerGo.Components.Create<BoxCollider>();
		trigger.Scale = new Vector3( 100 );
		trigger.IsTrigger = true;
		var probe = triggerGo.Components.Create<TriggerProbe>();

		var objectEnters = 0;
		var objectExits = 0;
		trigger.OnObjectTriggerEnter = _ => objectEnters++;
		trigger.OnObjectTriggerExit = _ => objectExits++;

		var (bodyGo, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;

		for ( int i = 0; i < 5; i++ ) scene.GameTick();

		Assert.AreEqual( 1, objectEnters, "the object enter action should have fired" );
		CollectionAssert.Contains( probe.ColliderEnters, bodyCollider );
		CollectionAssert.Contains( probe.ObjectEnters, bodyGo );

		bodyGo.WorldPosition = new Vector3( 1000, 0, 0 );
		for ( int i = 0; i < 5; i++ ) scene.GameTick();

		Assert.AreEqual( 1, objectExits, "the object exit action should have fired" );
		CollectionAssert.Contains( probe.ColliderExits, bodyCollider );
		CollectionAssert.Contains( probe.ObjectExits, bodyGo );
	}

	/// <summary>
	/// Disabling a collider that's inside a trigger fires the exit events
	/// immediately, without waiting for physics to notice.
	/// </summary>
	[TestMethod]
	public void TriggerExitFiresOnColliderDisable()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var triggerGo = scene.CreateObject();
		var trigger = triggerGo.Components.Create<BoxCollider>();
		trigger.Scale = new Vector3( 100 );
		trigger.IsTrigger = true;

		var enters = 0;
		var exits = 0;
		trigger.OnTriggerEnter = _ => enters++;
		trigger.OnTriggerExit = _ => exits++;

		var (_, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.AreEqual( 1, enters );

		bodyCollider.Enabled = false;

		Assert.AreEqual( 1, exits, "disabling the collider should fire the exit" );
		Assert.IsFalse( trigger.Touching.Any() );
	}

	/// <summary>
	/// A rigidbody disabled inside a trigger, like a player sitting in a chair on a ladder, doesn't keep
	/// touching it after it's enabled somewhere else.
	/// </summary>
	[TestMethod]
	public void RigidbodyForgetsTriggerWhenDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var triggerGo = scene.CreateObject();
		var trigger = triggerGo.Components.Create<BoxCollider>();
		trigger.Scale = new Vector3( 100 );
		trigger.IsTrigger = true;

		var (bodyGo, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.IsTrue( rb.Touching.Contains( trigger ) );

		rb.Enabled = false;
		bodyCollider.Enabled = false;
		bodyGo.WorldPosition = new Vector3( 1000, 0, 0 );
		rb.Enabled = true;
		bodyCollider.Enabled = true;

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.IsFalse( rb.Touching.Contains( trigger ) );
	}

	/// <summary>
	/// Every trigger touching a collider sees the exit when it's disabled, and a trigger that was
	/// disabled first doesn't hear about it at all.
	/// </summary>
	[TestMethod]
	public void TriggerExitFiresForEveryTriggerOnColliderDisable()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var exits = new List<Collider>[3];
		var triggers = new BoxCollider[3];
		for ( int i = 0; i < triggers.Length; i++ )
		{
			var list = exits[i] = new List<Collider>();
			triggers[i] = scene.CreateObject().Components.Create<BoxCollider>();
			triggers[i].Scale = new Vector3( 100 );
			triggers[i].IsTrigger = true;
			triggers[i].OnTriggerExit = c => list.Add( c );
		}

		var (_, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.IsTrue( triggers.All( t => t.Touching.Contains( bodyCollider ) ), "every trigger should be touching" );

		triggers[2].Enabled = false;
		bodyCollider.Enabled = false;

		// The overlapping triggers also see each other, only count the body
		Assert.AreEqual( 1, exits[0].Count( c => c == bodyCollider ) );
		Assert.AreEqual( 1, exits[1].Count( c => c == bodyCollider ) );
		Assert.AreEqual( 0, exits[2].Count, "a disabled trigger shouldn't see exits" );
	}

	/// <summary>
	/// A GameObject with two colliders in a trigger enters once, and only exits once both colliders left.
	/// </summary>
	[TestMethod]
	public void ObjectExitWaitsForTheLastCollider()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var trigger = scene.CreateObject().Components.Create<BoxCollider>();
		trigger.Scale = new Vector3( 100 );
		trigger.IsTrigger = true;
		var probe = trigger.Components.Create<TriggerProbe>();

		var (bodyGo, rb, first) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;
		var second = bodyGo.Components.Create<BoxCollider>();
		second.Scale = new Vector3( 10 );
		second.Center = new Vector3( 40, 0, 0 );

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.AreEqual( 2, probe.ColliderEnters.Count );
		Assert.AreEqual( 1, probe.ObjectEnters.Count );

		// Only the second collider leaves
		bodyGo.WorldPosition = new Vector3( 30, 0, 0 );
		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		CollectionAssert.AreEqual( new[] { second }, probe.ColliderExits );
		Assert.AreEqual( 0, probe.ObjectExits.Count, "still touching through the first collider" );
		CollectionAssert.AreEquivalent( new[] { first }, trigger.Touching.ToArray() );

		bodyGo.WorldPosition = new Vector3( 500, 0, 0 );
		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.AreEqual( 2, probe.ColliderExits.Count );
		CollectionAssert.AreEqual( new[] { bodyGo }, probe.ObjectExits );
		Assert.IsFalse( trigger.Touching.Any() );
	}

	/// <summary>
	/// Disabling, re-enabling and disabling a collider in a trigger fires a matching exit every time.
	/// </summary>
	[TestMethod]
	public void TriggerExitFiresAgainAfterReenable()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var trigger = scene.CreateObject().Components.Create<BoxCollider>();
		trigger.Scale = new Vector3( 100 );
		trigger.IsTrigger = true;
		var probe = trigger.Components.Create<TriggerProbe>();

		var (_, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;

		for ( int cycle = 1; cycle <= 2; cycle++ )
		{
			for ( int i = 0; i < 5; i++ ) scene.GameTick();
			Assert.AreEqual( cycle, probe.ColliderEnters.Count, $"enter {cycle}" );

			bodyCollider.Enabled = false;
			Assert.AreEqual( cycle, probe.ColliderExits.Count, $"exit {cycle}" );
			Assert.IsFalse( trigger.Touching.Any() );

			bodyCollider.Enabled = true;
		}
	}

	/// <summary>
	/// A pooled bullet: a rigidbody trigger disabled from its own enter callback, teleported back to the start and
	/// enabled again, enters the same collider again without having to exit it first (sbox-public #10235). Covers
	/// disabling the collider from the collider and object enter callbacks, and disabling the whole GameObject.
	/// </summary>
	[TestMethod]
	public void PooledTriggerEntersAgainAfterDisableInEnter()
	{
		foreach ( var mode in new[] { "collider", "object", "gameobject" } )
		{
			var scene = new Scene();
			using var sceneScope = scene.Push();

			var target = scene.CreateObject().Components.Create<BoxCollider>();
			target.Scale = new Vector3( 100 );

			var start = new Vector3( -500, 0, 0 );
			var (bulletGo, rb, bullet) = CreateBody( scene, start );
			rb.Gravity = false;
			bullet.IsTrigger = true;

			void Disable()
			{
				if ( mode == "gameobject" ) bulletGo.Enabled = false;
				else bullet.Enabled = false;
			}

			var enters = 0;
			var objectEnters = 0;
			bullet.OnObjectTriggerEnter = _ => { objectEnters++; if ( mode == "object" ) Disable(); };
			bullet.OnTriggerEnter = _ => { enters++; if ( mode != "object" ) Disable(); };

			for ( int pass = 1; pass <= 2; pass++ )
			{
				for ( int i = 0; i < 3; i++ ) scene.GameTick();
				Assert.AreEqual( pass - 1, enters, $"{mode}: nothing to enter at the start" );

				bulletGo.WorldPosition = Vector3.Zero;
				for ( int i = 0; i < 5 && enters < pass; i++ ) scene.GameTick();

				Assert.AreEqual( pass, enters, $"{mode}: collider enter {pass}" );
				Assert.AreEqual( pass, objectEnters, $"{mode}: object enter {pass}" );
				Assert.IsFalse( rb.Touching.Contains( target ), $"{mode}: the disabled bullet shouldn't keep touching the target" );

				// Back to the pool's start and enabled again
				bulletGo.WorldPosition = start;
				if ( mode == "gameobject" ) bulletGo.Enabled = true;
				else bullet.Enabled = true;
			}
		}
	}

	/// <summary>
	/// Disabling one of a body's trigger colliders keeps the contact the other one has with the same target, re-enabling
	/// it enters again without a new object enter, and the object enters again once its last contact went away.
	/// </summary>
	[TestMethod]
	public void DisablingOneTriggerKeepsTheOthersContact()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var target = scene.CreateObject().Components.Create<BoxCollider>();
		target.Scale = new Vector3( 100 );

		var (bulletGo, rb, first) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;
		first.IsTrigger = true;
		var second = bulletGo.Components.Create<BoxCollider>();
		second.Scale = new Vector3( 10 );
		second.Center = new Vector3( 20, 0, 0 );
		second.IsTrigger = true;
		var probe = bulletGo.Components.Create<TriggerProbe>();

		var firstEnters = 0;
		var secondEnters = 0;
		first.OnTriggerEnter = _ => firstEnters++;
		second.OnTriggerEnter = _ => secondEnters++;

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.AreEqual( 1, firstEnters );
		Assert.AreEqual( 1, secondEnters );
		Assert.AreEqual( 1, probe.ObjectEnters.Count( x => x == target.GameObject ) );

		first.Enabled = false;
		Assert.IsTrue( rb.Touching.Contains( target ), "the second collider still touches the target" );

		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.IsTrue( rb.Touching.Contains( target ) );
		Assert.AreEqual( 0, probe.ObjectExits.Count, "still touching the object through the second collider" );

		first.Enabled = true;
		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.AreEqual( 2, firstEnters, "the re-enabled collider should enter again" );
		Assert.AreEqual( 1, secondEnters );
		Assert.AreEqual( 1, probe.ObjectEnters.Count( x => x == target.GameObject ), "the object never stopped being touched" );

		first.Enabled = false;
		second.Enabled = false;
		Assert.IsFalse( rb.Touching.Any() );

		first.Enabled = true;
		second.Enabled = true;
		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.AreEqual( 3, firstEnters );
		Assert.AreEqual( 2, secondEnters );
		Assert.AreEqual( 2, probe.ObjectEnters.Count( x => x == target.GameObject ), "the object enters again after its last contact went away" );
	}

	/// <summary>
	/// A pickup style trigger that turns itself off from its object enter callback doesn't break event dispatch.
	/// </summary>
	[TestMethod]
	public void TriggerCanDisableItselfOnObjectEnter()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var messages = new List<string>();
		void OnMessage( LogEvent e ) => messages.Add( e.Message );
		Sandbox.Diagnostics.Logging.OnMessage += OnMessage;

		try
		{
			var trigger = scene.CreateObject().Components.Create<BoxCollider>();
			trigger.Scale = new Vector3( 100 );
			trigger.IsTrigger = true;
			var enters = 0;
			trigger.OnObjectTriggerEnter = _ =>
			{
				enters++;
				trigger.Enabled = false;
			};
			var colliderEnters = 0;
			trigger.OnTriggerEnter = _ => colliderEnters++;

			var (_, rb, _) = CreateBody( scene, Vector3.Zero );
			rb.Gravity = false;

			for ( int i = 0; i < 5; i++ ) scene.GameTick();

			Assert.AreEqual( 1, enters );
			Assert.AreEqual( 1, colliderEnters, "the collider enter still fires, like before" );
			Assert.AreEqual( 0, messages.Count, string.Join( "\n", messages ) );
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnMessage -= OnMessage;
		}
	}

	/// <summary>
	/// A throwing disable callback on the collider doesn't keep it touching the trigger.
	/// </summary>
	[TestMethod]
	public void TriggerExitFiresDespiteAThrowingDisableCallback()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var trigger = scene.CreateObject().Components.Create<BoxCollider>();
		trigger.Scale = new Vector3( 100 );
		trigger.IsTrigger = true;
		var exits = 0;
		trigger.OnTriggerExit = _ => exits++;

		var (_, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;
		for ( int i = 0; i < 5; i++ ) scene.GameTick();
		Assert.IsTrue( trigger.Touching.Contains( bodyCollider ) );

		bodyCollider.OnComponentDisabled += () => throw new InvalidOperationException( "callback failed" );
		try { bodyCollider.Enabled = false; }
		catch ( InvalidOperationException ) { }

		Assert.AreEqual( 1, exits );
		Assert.IsFalse( trigger.Touching.Any() );
	}

	sealed class ThrowingTriggerListener : Component, Component.ITriggerListener
	{
		public void OnTriggerExit( Collider self, Collider other ) => throw new InvalidOperationException( "listener failed" );
	}

	/// <summary>
	/// A listener throwing on exit doesn't stop the other triggers from seeing the exit when a collider is disabled.
	/// </summary>
	[TestMethod]
	public void ThrowingExitListenerDoesntBlockOtherTriggers()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var probes = new List<TriggerProbe>();
		for ( int i = 0; i < 3; i++ )
		{
			var trigger = scene.CreateObject().Components.Create<BoxCollider>();
			trigger.Scale = new Vector3( 100 );
			trigger.IsTrigger = true;
			probes.Add( trigger.Components.Create<TriggerProbe>() );
			if ( i == 1 ) trigger.Components.Create<ThrowingTriggerListener>();
		}

		var (_, rb, bodyCollider) = CreateBody( scene, Vector3.Zero );
		rb.Gravity = false;
		for ( int i = 0; i < 5; i++ ) scene.GameTick();

		bodyCollider.Enabled = false;

		foreach ( var probe in probes )
			Assert.AreEqual( 1, probe.ColliderExits.Count( c => c == bodyCollider ), "every trigger should see the exit" );
	}

	sealed class SceneCollisionProbe : Component, ISceneCollisionEvents
	{
		public List<Collision> Starts { get; } = new();
		public void OnCollisionStart( Collision collision ) => Starts.Add( collision );
	}

	/// <summary>
	/// One contact reaches the scene listeners, both colliders' listeners and the physics body callback, each with
	/// the right side as Self.
	/// </summary>
	[TestMethod]
	public void ContactReachesEveryListenerWithTheRightSides()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var sceneProbe = scene.CreateObject().Components.Create<SceneCollisionProbe>();
		var floor = CreateFloor( scene );
		var floorCollider = floor.Components.Get<BoxCollider>();
		var floorProbe = floor.Components.Create<CollisionProbe>();

		var (bodyGo, rb, bodyCollider) = CreateBody( scene, new Vector3( 0, 0, 20 ) );
		var bodyProbe = bodyGo.Components.Create<CollisionProbe>();

		var bodyIntersections = new List<PhysicsIntersection>();
		rb.PhysicsBody.OnIntersectionStart = bodyIntersections.Add;

		for ( int i = 0; i < 60 && bodyProbe.Starts == 0; i++ ) scene.GameTick();

		Assert.AreEqual( 1, bodyProbe.Starts );
		Assert.AreEqual( bodyCollider, bodyProbe.LastStart.Self.Collider );
		Assert.AreEqual( floorCollider, bodyProbe.LastStart.Other.Collider );
		Assert.AreEqual( floor, bodyProbe.LastStart.Other.GameObject );

		Assert.AreEqual( 1, floorProbe.Starts );
		Assert.AreEqual( floorCollider, floorProbe.LastStart.Self.Collider );
		Assert.AreEqual( bodyCollider, floorProbe.LastStart.Other.Collider );
		Assert.AreEqual( bodyProbe.LastStart.Contact.Point, floorProbe.LastStart.Contact.Point );

		Assert.AreEqual( 1, sceneProbe.Starts.Count );
		var sceneCollision = sceneProbe.Starts[0];
		CollectionAssert.AreEquivalent( new Collider[] { bodyCollider, floorCollider }, new[] { sceneCollision.Self.Collider, sceneCollision.Other.Collider } );

		Assert.AreEqual( 1, bodyIntersections.Count );
		Assert.AreEqual( rb.PhysicsBody, bodyIntersections[0].Self.Body );
		Assert.AreEqual( bodyCollider, bodyIntersections[0].Self.Shape.Collider );
		Assert.AreEqual( floorCollider, bodyIntersections[0].Other.Shape.Collider );
		Assert.AreEqual( bodyProbe.LastStart.Other.Surface, bodyIntersections[0].Other.Surface );
	}

	sealed class ThrowingSceneCollisionListener : Component, ISceneCollisionEvents
	{
		public const string Message = "scene collision listener failed";
		public void OnCollisionStart( Collision collision ) => throw new InvalidOperationException( Message );
	}

	/// <summary>
	/// A log listener that throws while a failed scene collision listener is being logged doesn't interrupt the contact: the
	/// rest of it is still dispatched, so the body's own listeners hear about it.
	/// </summary>
	[TestMethod]
	public void ThrowingLogListenerDoesntInterruptContactDispatch()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		scene.CreateObject().Components.Create<ThrowingSceneCollisionListener>();
		CreateFloor( scene );
		var (go, _, _) = CreateBody( scene, new Vector3( 0, 0, 20 ) );
		var probe = go.Components.Create<CollisionProbe>();

		// Only the listener's own failure throws here, not what the physics callback would log after it. Exceptions leaving
		// the callback itself are covered below.
		var thrown = 0;
		void OnMessage( LogEvent e )
		{
			if ( e.Message != ThrowingSceneCollisionListener.Message ) return;

			thrown++;
			throw new InvalidOperationException( "log listener failed" );
		}

		Sandbox.Diagnostics.Logging.OnMessage += OnMessage;
		try
		{
			for ( int i = 0; i < 60 && thrown == 0; i++ ) scene.GameTick();
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnMessage -= OnMessage;
		}

		Assert.AreEqual( 1, thrown, "the log listener should have thrown for the contact" );
		Assert.AreEqual( 1, probe.Starts, "the body should still hear about the contact" );
	}

	sealed class ThrowingCollisionListener : Component, Component.ICollisionListener
	{
		public Exception Failure;
		public int Starts;

		public void OnCollisionStart( Collision collision )
		{
			Starts++;
			if ( Failure is not null ) throw Failure;
		}
	}

	sealed class BrokenMessageException : Exception
	{
		public override string Message => throw new InvalidOperationException( "message failed" );
	}

	static Exception Catch( Action action )
	{
		try { action(); }
		catch ( Exception e ) { return e; }

		return null;
	}

	/// <summary>
	/// Hands the intersection callback two contacts whose collision listeners both throw. The callback's own catch is the
	/// first to see each failure: it has to log it and go on to the next contact.
	/// </summary>
	static void AssertFailuresStayInTheCallback( Exception failure, Action onFailureLogged )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );
		var listeners = new List<ThrowingCollisionListener>();
		foreach ( var y in new[] { -50, 50 } )
		{
			var (go, _, _) = CreateBody( scene, new Vector3( 0, y, 20 ) );
			listeners.Add( go.Components.Create<ThrowingCollisionListener>() );
		}

		// Nothing fails while they land, which gives the world two good contacts from one step
		for ( int i = 0; i < 60 && listeners.All( x => x.Starts == 0 ); i++ ) scene.PhysicsWorld.Step( 1f / 60 );
		Assert.IsTrue( listeners.All( x => x.Starts == 1 ), "both bodies should land in the same step" );

		foreach ( var listener in listeners ) listener.Failure = failure;

		var logged = 0;
		void OnMessage( LogEvent e )
		{
			if ( !ReferenceEquals( e.Exception, failure ) ) return;

			logged++;
			onFailureLogged?.Invoke();
		}

		// The world keeps a step's contacts until the next step, so this calls the callback with the same two and does nothing
		// else. Native's crash reporting ends the game on an exception that leaves the callback. It's not installed in tests,
		// so here the exception carries on through native and gets caught.
		var world = (PhysicsWorld3d)scene.PhysicsWorld._world;
		Exception escaped;
		Sandbox.Diagnostics.Logging.OnMessage += OnMessage;
		try
		{
			escaped = Catch( world.ProcessIntersections );
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnMessage -= OnMessage;
		}

		Assert.IsNull( escaped, $"nothing should leave the callback: {escaped}" );
		Assert.IsTrue( listeners.All( x => x.Starts == 2 ), "the contact after the failed one should still be processed" );
		Assert.AreEqual( 2, logged, "both failures should be logged" );
	}

	/// <summary>
	/// A log listener throwing while the physics callback logs a failed collision listener doesn't throw into native.
	/// </summary>
	[TestMethod]
	public void ThrowingLogListenerDoesntEscapeTheIntersectionCallback()
	{
		AssertFailuresStayInTheCallback( new InvalidOperationException( "collision listener failed" ),
			() => throw new InvalidOperationException( "log listener failed" ) );
	}

	/// <summary>
	/// A collision listener's exception whose message throws is logged by the physics callback, not thrown into native.
	/// </summary>
	[TestMethod]
	public void ThrowingExceptionMessageDoesntEscapeTheIntersectionCallback()
	{
		AssertFailuresStayInTheCallback( new BrokenMessageException(), null );
	}

	/// <summary>
	/// A high-speed impact deals damage through IDamageable to both sides, with the
	/// impacted object taking more than the impacting body, tagged "impact".
	/// </summary>
	[TestMethod]
	public void ImpactDamageOnHighSpeedImpact()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var floor = CreateFloor( scene );
		var floorProbe = floor.Components.Create<DamageProbe>();

		var (go, rb, _) = CreateBody( scene, new Vector3( 0, 0, 30 ) );
		var bodyProbe = go.Components.Create<DamageProbe>();
		rb.ImpactDamage = 50f;
		rb.MinImpactDamageSpeed = 0f; // falls back to the 500 default
		rb.Velocity = new Vector3( 0, 0, -1500 );

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.IsTrue( bodyProbe.TotalDamage > 0f, "the impacting body should damage itself" );
		Assert.IsTrue( floorProbe.TotalDamage > bodyProbe.TotalDamage,
			$"the impacted object takes 1.2x damage: {floorProbe.TotalDamage} vs {bodyProbe.TotalDamage}" );
		Assert.IsTrue( bodyProbe.Last.Tags.Has( "impact" ) );
	}

	/// <summary>
	/// With no explicit ImpactDamage the damage is derived from the body's mass.
	/// </summary>
	[TestMethod]
	public void ImpactDamageDefaultsFromMass()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var floor = CreateFloor( scene );
		var floorProbe = floor.Components.Create<DamageProbe>();

		var (_, rb, _) = CreateBody( scene, new Vector3( 0, 0, 30 ) );
		rb.Velocity = new Vector3( 0, 0, -1500 );

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.IsTrue( floorProbe.TotalDamage > 0f, "mass-derived impact damage should apply" );
	}

	/// <summary>
	/// Impacting something that isn't damageable still damages the body itself.
	/// </summary>
	[TestMethod]
	public void ImpactDamageIgnoresNonDamageables()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );

		var (go, rb, _) = CreateBody( scene, new Vector3( 0, 0, 30 ) );
		var bodyProbe = go.Components.Create<DamageProbe>();
		rb.Velocity = new Vector3( 0, 0, -1500 );

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.IsTrue( bodyProbe.TotalDamage > 0f, "the body should still damage itself" );
	}

	/// <summary>
	/// EnableImpactDamage false suppresses impact damage entirely.
	/// </summary>
	[TestMethod]
	public void ImpactDamageCanBeDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var floor = CreateFloor( scene );
		var floorProbe = floor.Components.Create<DamageProbe>();

		var (go, rb, _) = CreateBody( scene, new Vector3( 0, 0, 30 ) );
		var bodyProbe = go.Components.Create<DamageProbe>();
		rb.EnableImpactDamage = false;
		rb.Velocity = new Vector3( 0, 0, -1500 );

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.AreEqual( 0f, floorProbe.TotalDamage );
		Assert.AreEqual( 0f, bodyProbe.TotalDamage );
	}
}
