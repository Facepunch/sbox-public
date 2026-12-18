using System;
using Sandbox.Engine;
using Sandbox.Internal;

namespace Sandbox.Tests;

/// <summary>
/// Script components implement the engine's callback interfaces, and the engine's calls reach their bodies.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ScriptEngineInterfaceTests
{
	private GlobalContext previous;
	private GlobalContext context;

	[TestInitialize]
	public void Initialize()
	{
		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		library.AddAssembly( typeof( Vector3 ).Assembly, false );
		library.AddAssembly( typeof( Script ).Assembly, false );

		previous = GlobalContext.Current;
		GlobalContext.Current = context = new GlobalContext { TypeLibrary = library, ReplaceScriptAssembly = ( _, _ ) => null };
	}

	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current = previous;
	}

	object Load( string name, string source )
	{
		var result = context.Scripting.LoadFile( $"{name}.csx", source );
		Assert.IsTrue( result.Success, string.Join( "; ", result.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) ) );
		return Activator.CreateInstance( context.TypeLibrary.GetType( name ).TargetType );
	}

	/// <summary>
	/// Damage arrives through an in parameter, and auto-properties hold the health the interface reads and writes.
	/// </summary>
	[TestMethod]
	public void Damageable()
	{
		var damageable = (Component.IDamageable)Load( "ScriptDamageable", """
			public class ScriptDamageable : Component, Component.IDamageable
			{
				[Property] public float Health { get; set; } = 100f;
				public float MaxHealth { get; private set; } = 100f;
				public void OnDamage( in DamageInfo damage ) { Health -= damage.Damage; }
				bool Component.IDamageable.OnTraceAttack( in DamageInfo hit ) { return hit.Damage > 50f; }
			}
			""" );

		damageable.OnDamage( new DamageInfo { Damage = 30f } );
		Assert.AreEqual( 70f, damageable.Health );
		Assert.AreEqual( 100f, damageable.MaxHealth );
		Assert.IsFalse( damageable.OnTraceAttack( new DamageInfo { Damage = 30f } ) );
		Assert.IsTrue( damageable.OnTraceAttack( new DamageInfo { Damage = 80f } ) );

		damageable.Health = 100f;
		Assert.AreEqual( 100f, damageable.Health );
	}

	/// <summary>
	/// Collision callbacks receive the contact, and scripts read both sides of it.
	/// </summary>
	[TestMethod]
	public void CollisionListener()
	{
		var listener = (Component.ICollisionListener)Load( "ScriptCollisions", """
			public class ScriptCollisions : Component, Component.ICollisionListener, Component.IDamageable
			{
				float touches;
				public float Health { get { return touches; } set { } }
				public void OnDamage( in DamageInfo damage ) { }
				public void OnCollisionStart( Collision collision ) { if ( collision.Other.GameObject == null && !collision.Self.IsTrigger ) touches += 1f; }
				public void OnCollisionStop( CollisionStop collision ) { if ( collision.Other.Collider == null ) touches += 10f; }
			}
			""" );

		listener.OnCollisionStart( default );
		listener.OnCollisionUpdate( default );
		listener.OnCollisionStop( default );
		Assert.AreEqual( 11f, ((Component.IDamageable)listener).Health );
	}

	/// <summary>
	/// Physics step events and camera hooks reach a script, and the camera sees what it wrote to the view.
	/// </summary>
	[TestMethod]
	public void PhysicsEventsAndCameraModifier()
	{
		var probe = Load( "ScriptCamera", """
			public class ScriptCamera : Component, IScenePhysicsEvents, ICameraModifier
			{
				int steps;
				float near;
				public int CameraOrder { get { return 200; } }
				public void PrePhysicsStep() { steps++; }
				public void PostPhysicsStep() { steps += 10; }
				public void ModifyCamera( CameraComponent camera, ref CameraView view ) { view.FieldOfView = steps + near; }
				public void PostCameraSetup( CameraComponent camera, in CameraView view ) { near = view.ZNear; }
			}
			""" );

		var physics = (IScenePhysicsEvents)probe;
		physics.PrePhysicsStep();
		physics.PostPhysicsStep();
		physics.OnFellAsleep( null );

		var modifier = (ICameraModifier)probe;
		var view = new CameraView { FieldOfView = 90f, ZNear = 4f };
		modifier.PostCameraSetup( null, in view );
		modifier.ModifyCamera( null, ref view );
		Assert.AreEqual( 15f, view.FieldOfView );
		Assert.AreEqual( 200, modifier.CameraOrder );
	}
}
