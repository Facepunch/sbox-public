using System;
using System.Collections.Generic;

namespace SceneTests.Components;

[TestClass]
public class RadiusDamageTests
{
	// Each target's push is varied by up to this much
	const float Variation = 0.151f;

	public sealed class Victim : Component, Component.IDamageable
	{
		public int Hits;
		public float Amount;
		public Vector3? Impulse;
		public Action Callback;

		public void OnDamage( in DamageInfo damage )
		{
			Hits++;
			Amount = damage.Damage;
			Impulse = damage.Impulse;
			Callback?.Invoke();
		}
	}

	static Victim CreateVictim( Scene scene, Vector3 position )
	{
		var go = scene.CreateObject();
		go.WorldPosition = position;
		// Exclude the victims themselves from occlusion without excluding them from the query.
		go.Tags.Add( "debris" );
		var box = go.Components.Create<BoxCollider>();
		box.Static = true;
		box.Scale = new Vector3( 4 );
		return go.Components.Create<Victim>();
	}

	static Rigidbody CreateBody( Scene scene, Vector3 position, float mass )
	{
		var go = scene.CreateObject();
		go.WorldPosition = position;
		go.Components.Create<BoxCollider>().Scale = new Vector3( 4 );
		var body = go.Components.Create<Rigidbody>();
		body.Gravity = false;
		body.MassOverride = mass;
		return body;
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void MultipleShapesPushOnceAndDamageTheirSharedParentOnce( bool occlusion )
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var parent = scene.CreateObject();
		parent.WorldPosition = new Vector3( 50, 0, 0 );
		var victim = parent.Components.Create<Victim>();
		var body = CreateBody( scene, parent.WorldPosition, 75 );
		body.GameObject.SetParent( parent, true );
		body.GameObject.Tags.Add( "debris" );
		body.GameObject.Components.Create<SphereCollider>().Radius = 3;
		var child = CreateVictim( scene, new Vector3( 60, 0, 0 ) );
		child.GameObject.SetParent( parent, true );

		RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), new DamageInfo { Damage = 100 }, occlusion: occlusion );

		Assert.AreEqual( 200f, body.Velocity.x, 200f * Variation );
		Assert.AreEqual( 1, victim.Hits );
		Assert.AreEqual( 1, child.Hits );
	}

	[TestMethod]
	public void PushIsMomentumFromDamageAtDistance()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var person = CreateBody( scene, new Vector3( 50, 0, 0 ), 75 );
		var light = CreateBody( scene, new Vector3( 0, 50, 0 ), 7.5f );

		RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), new DamageInfo { Damage = 100 }, occlusion: false );

		Assert.AreEqual( 200f, person.Velocity.x, 200f * Variation );
		Assert.AreEqual( 2000f, light.Velocity.y, 2000f * Variation );
	}

	[TestMethod]
	public void PushLandsOnTheSideFacingTheBlast()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var body = CreateBody( scene, new Vector3( 50, 0, 0 ), 75 );
		body.GameObject.Components.Get<BoxCollider>().Scale = new Vector3( 16 );
		body.OverrideMassCenter = true;
		body.MassCenterOverride = new Vector3( 0, 0, -6 );

		RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), new DamageInfo { Damage = 100 } );

		Assert.AreEqual( 200f, body.Velocity.x, 200f * Variation );
		Assert.IsTrue( body.AngularVelocity.y > 1f, $"Angular velocity {body.AngularVelocity}" );
	}

	[TestMethod]
	public void BodyTheTraceSkipsIsPushedAwayFromTheBlast()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var center = new Vector3( 1000, 1000, 0 );
		var body = CreateBody( scene, center + new Vector3( 50, 0, 0 ), 75 );
		body.GameObject.Tags.Add( "debris" );

		RadiusDamage.ApplyDamage( new Sphere( center, 100 ), new DamageInfo { Damage = 100 } );

		Assert.AreEqual( 200f, body.Velocity.x, 200f * Variation );
		Assert.AreEqual( 0f, body.Velocity.y, 1f );
	}

	[TestMethod]
	public void DamageCarriesThePushABodyWouldGet()
	{
		using var scope = new Scene().Push();
		var victim = CreateVictim( Game.ActiveScene, new Vector3( 50, 0, 0 ) );
		var damage = new DamageInfo { Damage = 100 };

		RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), damage, occlusion: false );

		Assert.AreEqual( 75f * 200f, victim.Impulse.Value.x, 75f * 200f * Variation );
		Assert.IsNull( damage.Impulse );
	}

	[TestMethod]
	public void BroadBodyCatchesMorePush()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var body = CreateBody( scene, new Vector3( 50, 0, 0 ), 75 );
		body.GameObject.Components.Get<BoxCollider>().Scale = new Vector3( 64 );

		RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), new DamageInfo { Damage = 100 } );

		var side = body.GetWorldBounds().Size;
		var expected = 200f * side.y * side.z / (32 * 72);
		Assert.AreEqual( expected, body.Velocity.x, expected * Variation );
	}

	static GameObject CreateBlock( Scene scene, Vector3 center, Vector3 size, GameObject parent = null )
	{
		var go = scene.CreateObject();
		if ( parent is not null ) go.SetParent( parent );
		go.WorldPosition = center;
		var box = go.Components.Create<BoxCollider>();
		box.Static = true;
		box.Scale = size;
		return go;
	}

	static Victim CreateStandingVictim( Scene scene, Vector3 feet, GameObject parent = null )
	{
		var go = scene.CreateObject();
		if ( parent is not null ) go.SetParent( parent );
		go.WorldPosition = feet;
		var box = go.Components.Create<BoxCollider>();
		box.Static = true;
		box.Center = new Vector3( 0, 0, 36 );
		box.Scale = new Vector3( 32, 32, 72 );
		return go.Components.Create<Victim>();
	}

	[TestMethod]
	public void LowObstacleDoesNotShieldStandingVictim()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		CreateBlock( scene, new Vector3( 50, 0, 3 ), new Vector3( 8, 64, 6 ) );
		var victim = CreateStandingVictim( scene, new Vector3( 100, 0, 0 ) );

		RadiusDamage.ApplyDamage( new Sphere( new Vector3( 0, 0, 2 ), 200 ), new DamageInfo { Damage = 100 } );

		Assert.AreEqual( 1, victim.Hits );
	}

	[TestMethod]
	public void WallUnderSameParentStillShields()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var map = scene.CreateObject();
		map.WorldPosition = new Vector3( -1000, 0, 0 );
		CreateBlock( scene, new Vector3( 50, 0, 64 ), new Vector3( 8, 256, 128 ), map );
		var victim = CreateStandingVictim( scene, new Vector3( 100, 0, 0 ), map );

		RadiusDamage.ApplyDamage( new Sphere( new Vector3( 0, 0, 36 ), 200 ), new DamageInfo { Damage = 100 } );

		Assert.AreEqual( 0, victim.Hits );
	}

	[TestMethod]
	public void IgnoredSourceDoesNotBlock()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var rocket = CreateBlock( scene, new Vector3( 0, 0, 36 ), new Vector3( 16, 4, 4 ) );
		var victim = CreateStandingVictim( scene, new Vector3( 100, 0, 0 ) );

		RadiusDamage.ApplyDamage( new Sphere( new Vector3( 0, 0, 36 ), 200 ), new DamageInfo { Damage = 100 }, ignore: rocket );

		Assert.AreEqual( 1, victim.Hits );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void NestedBlastsKeepIndependentTargetsAndVisibility( bool occlusion )
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var first = CreateVictim( scene, new Vector3( 10, 0, 0 ) );
		var second = CreateVictim( scene, new Vector3( 20, 0, 0 ) );
		var third = CreateVictim( scene, new Vector3( 30, 0, 0 ) );
		var inner = CreateVictim( scene, new Vector3( 1010, 0, 0 ) );
		var outerDamage = new DamageInfo { Damage = 100 };
		var innerDamage = new DamageInfo { Damage = 40 };
		first.Callback = () => RadiusDamage.ApplyDamage( new Sphere( new Vector3( 1000, 0, 0 ), 100 ), innerDamage, occlusion: occlusion );

		RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), outerDamage, occlusion: occlusion );

		Assert.AreEqual( 1, first.Hits );
		Assert.AreEqual( 1, second.Hits );
		Assert.AreEqual( 1, third.Hits );
		Assert.AreEqual( 1, inner.Hits );
		Assert.AreEqual( 90f, first.Amount, 0.01f );
		Assert.AreEqual( 80f, second.Amount, 0.01f );
		Assert.AreEqual( 70f, third.Amount, 0.01f );
		Assert.AreEqual( 36f, inner.Amount, 0.01f );
		Assert.AreEqual( 100f, outerDamage.Damage );
		Assert.AreEqual( 40f, innerDamage.Damage );
	}

	[TestMethod]
	public void CallbackExceptionDoesNotLeakTargetsIntoLaterBlasts()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var victim = CreateVictim( scene, new Vector3( 10, 0, 0 ) );
		victim.Callback = () => throw new InvalidOperationException( "damage callback" );
		Assert.ThrowsException<InvalidOperationException>( () => RadiusDamage.ApplyDamage( new Sphere( Vector3.Zero, 100 ), new DamageInfo { Damage = 100 } ) );
		victim.Callback = null;

		// Exercise both an early return and a subsequent populated query after the exception.
		RadiusDamage.ApplyDamage( new Sphere( new Vector3( 2000, 0, 0 ), 100 ), new DamageInfo { Damage = 100 } );
		var other = CreateVictim( scene, new Vector3( 1010, 0, 0 ) );
		for ( var i = 0; i < 8; i++ )
			RadiusDamage.ApplyDamage( new Sphere( new Vector3( 1000, 0, 0 ), 100 ), new DamageInfo { Damage = 100 } );

		Assert.AreEqual( 1, victim.Hits );
		Assert.AreEqual( 8, other.Hits );
	}

	[TestMethod]
	[DataRow( ScenePhysicsMode.Physics3D )]
	[DataRow( ScenePhysicsMode.Physics2D )]
	public void CallerOwnedQueryMatchesPublicQueryAndDeduplicatesShapes( ScenePhysicsMode mode )
	{
		using var scope = new Scene { PhysicsMode = mode }.Push();
		var scene = Game.ActiveScene;
		var victim = CreateVictim( scene, new Vector3( 10, 0, 0 ) );
		victim.GameObject.Components.Create<SphereCollider>().Radius = 3;
		var far = CreateVictim( scene, new Vector3( 1000, 0, 0 ) );
		var sphere = new Sphere( Vector3.Zero, 100 );
		var results = new HashSet<GameObject>();
		scene.FindInPhysics( sphere, results );
		Assert.IsTrue( results.SetEquals( scene.FindInPhysics( sphere ) ) );
		Assert.AreEqual( 1, results.Count );
		Assert.IsTrue( results.Contains( victim.GameObject ) );

		// Caller storage is additive; public queries still own independent snapshots.
		var snapshot = scene.FindInPhysics( sphere );
		scene.FindInPhysics( new Sphere( far.WorldPosition, 100 ), results );
		Assert.AreEqual( 2, results.Count );
		Assert.IsTrue( new HashSet<GameObject>( snapshot ).SetEquals( new[] { victim.GameObject } ) );

		RadiusDamage.ApplyDamage( sphere, new DamageInfo { Damage = 100 }, occlusion: false );
		Assert.AreEqual( 1, victim.Hits );
		Assert.AreEqual( 0, far.Hits );
	}

	[TestMethod]
	public void ReusedWorkspaceRecomputesOcclusionAndIgnore()
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		var victim = CreateVictim( scene, new Vector3( 100, 0, 0 ) );
		var sphere = new Sphere( Vector3.Zero, 200 );
		var damage = new DamageInfo { Damage = 100 };
		RadiusDamage.ApplyDamage( sphere, damage );
		Assert.AreEqual( 1, victim.Hits );

		var wall = scene.CreateObject();
		wall.WorldPosition = new Vector3( 50, 0, 0 );
		var box = wall.Components.Create<BoxCollider>();
		box.Static = true;
		box.Scale = new Vector3( 10, 100, 100 );
		RadiusDamage.ApplyDamage( sphere, damage );
		Assert.AreEqual( 1, victim.Hits, "The new wall must block the previously visible target" );
		RadiusDamage.ApplyDamage( sphere, damage, occlusion: false );
		Assert.AreEqual( 2, victim.Hits );
		RadiusDamage.ApplyDamage( sphere, damage, ignore: victim.GameObject, occlusion: false );
		Assert.AreEqual( 2, victim.Hits );

		wall.Enabled = false;
		RadiusDamage.ApplyDamage( sphere, damage );
		Assert.AreEqual( 3, victim.Hits );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	[DataRow( false )]
	[DataRow( true )]
	public void RepeatedDenseQueriesReuseStorage( bool occlusion )
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		for ( var i = 0; i < 150; i++ )
			CreateVictim( scene, new Vector3( (i % 10) * 8, (i / 10) * 8, 0 ) );

		var damage = new DamageInfo { Damage = 1 };
		var sphere = new Sphere( Vector3.Zero, 512 );
		Allocations.AssertSettles( "Repeated dense radius damage", () => RadiusDamage.ApplyDamage( sphere, damage, occlusion: occlusion ), allowedPerPass: occlusion ? 1024 : 0 );
	}
}
