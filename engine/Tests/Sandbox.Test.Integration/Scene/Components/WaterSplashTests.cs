using System;
using System.Collections.Generic;

namespace SceneTests.Components;

/// <summary>
/// Splashes from bodies entering water, sampled only near water.
/// </summary>
[TestClass]
public class WaterSplashTests
{
	const double Dt = 1.0 / 50;

	/// <summary>
	/// A falling body splashes once, including when a single step takes it from above the volume to inside it.
	/// </summary>
	[TestMethod]
	[DataRow( 0f )]
	[DataRow( 2500f )]
	public void DroppedBodySplashesOnce( float speed )
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.CreateObject().Components.Create<WaterBody>();
			var body = CreateBox( scene, Vector3.Up * 64 );
			scene.GameTick( Dt );
			body.Velocity = Vector3.Down * speed;
			for ( int i = 0; i < 50; i++ )
				scene.GameTick( Dt );

			Assert.IsTrue( body.WorldPosition.z < 0, "The body did not fall into the water." );
			Assert.AreEqual( 1, WaterEffectsSystem.Get( scene ).SplashCount );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Network proxies are keyframed on clients, so a keyframed body moving into the water must splash too.
	/// </summary>
	[TestMethod]
	public void KeyframedBodySplashes()
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.CreateObject().Components.Create<WaterBody>();
			var body = CreateBox( scene, Vector3.Up * 64, keyframed: true );
			body.Velocity = Vector3.Down * 400;
			for ( int i = 0; i < 30; i++ )
				scene.GameTick( Dt );

			Assert.AreEqual( PhysicsBodyType.Keyframed, body.PhysicsBody.BodyType );
			Assert.IsTrue( body.WorldPosition.z < 0, "The body did not move into the water." );
			Assert.AreEqual( 1, WaterEffectsSystem.Get( scene ).SplashCount );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Sleeping bodies in the water and bodies away from it are never sampled.
	/// </summary>
	[TestMethod]
	public void OnlyAwakeBodiesInWaterAreSampled()
	{
		if ( !Graphics.IsAvailable )
			Missing.Gpu( "Requires SBOX_TEST_GRAPHICS=1." );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.CreateObject().Components.Create<WaterBody>();
			var sleepers = new List<Rigidbody>();
			for ( int i = 0; i < 64; i++ )
			{
				sleepers.Add( CreateBox( scene, new Vector3( -900 + i % 8 * 64, -900 + i / 8 * 64, -100 ), asleep: true ) );
				CreateBox( scene, new Vector3( 4000 + i % 8 * 64, i / 8 * 64, 0 ) );
			}
			var body = CreateBox( scene, Vector3.Up * 64 );

			var system = WaterEffectsSystem.Get( scene );
			int most = 0;
			for ( int i = 0; i < 50; i++ )
			{
				scene.GameTick( Dt );
				most = Math.Max( most, system.SampleCount );
			}

			Assert.IsTrue( sleepers.All( x => x.Sleeping ), "The bodies in the water woke up." );
			Assert.IsTrue( body.WorldPosition.z < 0, "The body did not fall into the water." );
			Assert.AreEqual( 1, most );
			Assert.AreEqual( 1, system.SampleCount );
			Assert.AreEqual( 1, system.SplashCount );
		}
		finally
		{
			scene.Destroy();
		}
	}

	static Rigidbody CreateBox( Scene scene, Vector3 position, bool asleep = false, bool keyframed = false )
	{
		var obj = scene.CreateObject( false );
		obj.WorldPosition = position;
		obj.Components.Create<BoxCollider>().Scale = new Vector3( 16 );
		var body = obj.Components.Create<Rigidbody>();
		body.MassOverride = 100;
		body.StartAsleep = asleep;
		body.SuppressBuoyancy = asleep;
		body.MotionEnabled = !keyframed;
		obj.Enabled = true;
		return body;
	}
}
