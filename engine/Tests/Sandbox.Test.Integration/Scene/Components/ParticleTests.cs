using System;
using System.Collections.Generic;
using Sandbox.Rendering;

namespace SceneTests.Components;

[TestClass]
public class ParticleEffectTest
{
	[TestMethod]
	public void VelocityStretch_UploadsRibbonAndConservativeBounds()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var renderer = scene.CreateObject().AddComponent<ParticleSpriteRenderer>();
		renderer.Sprite = Sprite.FromTexture( Texture.White );
		renderer.VelocityStretch = true;
		renderer.StretchTime = 0.5f;
		renderer.StretchLengthLimits = new Vector2( 0, 20 );
		var particle = renderer.ParticleEffect.Emit( new Vector3( 10, 0, 0 ), 0 );
		particle.Velocity = new Vector3( 100, 0, 0 );
		particle.Size = 4;
		particle.Age = 1;
		var upload = new SpriteBatchSceneObject.SpriteData[1];
		IBatchedParticleSpriteRenderer batched = renderer;
		var result = batched.ProcessParticlesDirectly( upload );
		Assert.AreEqual( 1, result.SpriteCount );
		Assert.AreEqual( Vector3.Zero, upload[0].Position );
		Assert.AreEqual( new Vector2( 2, 10 ), upload[0].Scale );
		Assert.IsTrue( ((SpriteBatchSceneObject.SpriteFlags)upload[0].RenderFlags).HasFlag( SpriteBatchSceneObject.SpriteFlags.VelocityStretch ) );
		Assert.IsTrue( result.Bounds.Contains( new Vector3( -10, 0, 0 ) ) );
		Assert.IsTrue( result.Bounds.Contains( new Vector3( 10, 0, 0 ) ) );
		renderer.StretchFadeIn = 10;
		batched.ProcessParticlesDirectly( upload );
		Assert.AreEqual( 2.5f, upload[0].Scale.y, 0.001f );
		renderer.StretchFadeIn = 100;
		batched.ProcessParticlesDirectly( upload );
		Assert.AreEqual( new Vector2( 0.25f, 0.25f ), upload[0].Scale, "A ribbon shorter than its width narrows to stay square, as Source's sprite trails do." );
		particle.Velocity = Vector3.Zero;
		Assert.AreEqual( 0, batched.ProcessParticlesDirectly( upload ).SpriteCount );
		renderer.VelocityStretch = false;
		Assert.AreEqual( 1, batched.ProcessParticlesDirectly( upload ).SpriteCount );
		Assert.AreEqual( new Vector2( 2, 2 ), upload[0].Scale );
		Assert.AreEqual( new Vector3( 10, 0, 0 ), upload[0].Position );
	}

	[TestMethod]
	public void AngularVelocity_IntegratesAndRespectsPause()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var effect = scene.CreateObject().AddComponent<ParticleEffect>();
		effect.Lifetime = 10;
		effect.ApplyRotation = true;
		effect.InitialRoll = 10;
		effect.AngularVelocity = new Vector3( 0, 0, 90 );
		var particle = effect.Emit( Vector3.Zero, 0 );
		effect.Step( 0.5f );
		Assert.AreEqual( 55, particle.Angles.roll, 0.001f );
		effect.Paused = true;
		effect.Step( 0.5f );
		Assert.AreEqual( 55, particle.Angles.roll, 0.001f );
		effect.Paused = false;
		effect.Step( 0.5f );
		Assert.AreEqual( 100, particle.Angles.roll, 0.001f );
	}

	[TestMethod]
	public void DirectionalSphere_RotatesPositionAndVelocity()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var go = scene.CreateObject();
		go.WorldRotation = Rotation.FromYaw( 90 );
		var effect = go.AddComponent<ParticleEffect>();
		effect.Lifetime = 10;
		var emitter = go.AddComponent<ParticleSphereEmitter>();
		emitter.Radius = 10;
		emitter.Velocity = 100;
		emitter.DistanceBias = new Vector3( 1, 0, 0 );
		emitter.LocalDirection = true;
		for ( var i = 0; i < 20; i++ ) emitter.Emit( effect );
		foreach ( var particle in effect.Particles )
		{
			Assert.AreEqual( 0, particle.Position.x, 0.001f );
			Assert.AreEqual( 0, particle.Velocity.x, 0.001f );
			Assert.AreEqual( particle.Position.y * 10, particle.Velocity.y, 0.001f );
		}
	}

	/// <summary>
	/// A box emitter with an initial burst should spawn exactly that many particles on the
	/// first scene tick, because OnBurst emits GetBurstCount() particles in one go, and a
	/// zero Rate emits nothing afterwards. Burst is a ParticleFloat that ResetEmitter
	/// snapshots when the emitter is enabled, so the emitter must be reset after being
	/// configured. An effect with live particles reports itself as an active temporary
	/// effect.
	/// </summary>
	[TestMethod]
	public void BoxEmitter_BurstSpawnsParticles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 25.0f;
		emitter.Rate = 0.0f;
		emitter.ResetEmitter();

		Assert.AreEqual( 0, effect.ParticleCount, "No particles should exist before the first tick" );

		scene.GameTick();

		Assert.AreEqual( 25, effect.Particles.Count, "Burst should emit exactly 25 particles" );
		Assert.IsTrue( ((Component.ITemporaryEffect)effect).IsActive, "Effect with live particles should be active" );
	}

	/// <summary>
	/// With no burst and a constant Rate the emitter emits particles over time. The emitter
	/// targets Rate * elapsedTime emissions, and the particle step delta is clamped to 1/30s
	/// per tick, so 30 ticks simulate roughly one second and produce roughly Rate particles.
	/// Burst is snapshotted by ResetEmitter at enable time, so the emitter is reset after
	/// zeroing it out.
	/// </summary>
	[TestMethod]
	public void RateEmission_GrowsOverTime()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 0.0f;
		emitter.Rate = 100.0f;
		emitter.ResetEmitter();

		for ( int i = 0; i < 3; i++ ) scene.GameTick();

		var earlyCount = effect.Particles.Count;
		Assert.IsTrue( earlyCount >= 5 && earlyCount <= 15, $"After 3 ticks (~0.1s) expected ~10 particles, got {earlyCount}" );

		for ( int i = 0; i < 27; i++ ) scene.GameTick();

		var lateCount = effect.Particles.Count;
		Assert.IsTrue( lateCount > earlyCount, "Particle count should grow while the emitter is running" );
		Assert.IsTrue( lateCount >= 90 && lateCount <= 110, $"After 30 ticks (~1s) expected ~100 particles, got {lateCount}" );
	}

	[TestMethod]
	[DataRow( 30 )]
	[DataRow( 60 )]
	[DataRow( 240 )]
	public void RateEmission_UsesOnlyActiveTime( int stepsPerSecond )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 1;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Loop = false;
		emitter.Delay = 0.012f;
		emitter.Duration = 0.0075f;
		emitter.Burst = 2;
		emitter.Rate = 900;
		emitter.ResetEmitter();

		for ( int i = 0; i < stepsPerSecond / 5; i++ )
			effect.Step( 1f / stepsPerSecond );

		// The first rate particle is immediate, so a 6.75-particle window emits seven plus the burst.
		Assert.AreEqual( 9, effect.ParticleCount );
	}

	[TestMethod]
	public void RateEmission_SlowEmitterStartsOnFirstActiveStep()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var effect = go.AddComponent<ParticleEffect>();
		var emitter = go.AddComponent<ParticleBoxEmitter>();
		emitter.Rate = 2;
		emitter.Burst = 0;
		emitter.Duration = 2;
		emitter.ResetEmitter();

		effect.Step( 0.125f );
		Assert.AreEqual( 1, effect.ParticleCount );
		effect.Step( 0.375f );
		Assert.AreEqual( 1, effect.ParticleCount );
		effect.Step( 0.125f );
		Assert.AreEqual( 2, effect.ParticleCount );
	}

	[TestMethod]
	[DataRow( 2 )]
	[DataRow( 4 )]
	public void RateEmission_SamplesProgressAcrossTheActiveWindow( int capacity )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.MaxParticles = capacity;
		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Loop = false;
		emitter.Delay = 0.01f;
		emitter.Duration = 0.04f;
		emitter.Burst = 0;
		emitter.Rate = 100;
		emitter.ResetEmitter();

		var progress = new List<float>();
		effect.OnParticleCreated += _ => progress.Add( emitter.Delta );
		effect.Step( 0.06f );

		Assert.AreEqual( capacity, progress.Count );
		for ( int i = 0; i < capacity; i++ )
			Assert.AreEqual( (i + 1f) / capacity, progress[i], 0.00001f );
		Assert.AreEqual( 1f, emitter.Delta );
	}

	public sealed class LimitedStepEffect : ParticleEffect
	{
		protected override float GetSimulationDelta( float delta ) => Math.Min( delta, 0.01f );
	}

	[TestMethod]
	public void CustomStep_DrivesEmissionAndAge()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var go = scene.CreateObject();
		var effect = go.AddComponent<LimitedStepEffect>();
		var emitter = go.AddComponent<ParticleBoxEmitter>();
		emitter.Burst = 0;
		emitter.Rate = 200;
		emitter.ResetEmitter();

		effect.Step( 0.05f );
		Assert.AreEqual( 2, effect.ParticleCount );
		Assert.AreEqual( 0.01f, effect.Particles[0].Age, 0.00001f );
		effect.Paused = true;
		effect.Step( 0.05f );
		Assert.AreEqual( 2, effect.ParticleCount );
		Assert.AreEqual( 0.01f, effect.Particles[0].Age, 0.00001f );
	}

	[TestMethod]
	public void KillDuringStep_RemovesOnlyMarkedParticle()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var effect = scene.CreateObject().AddComponent<ParticleEffect>();
		var keep = effect.Emit( Vector3.Zero, 0 );
		var remove = effect.Emit( Vector3.Zero, 0 );
		effect.Step( 0.01f );
		var destroyed = new List<Particle>();
		effect.OnParticleDestroyed += destroyed.Add;
		effect.OnStep += ( p, _ ) =>
		{
			if ( p == remove ) p.Kill();
		};

		effect.Step( 0.01f );
		effect.Step( 0.01f );
		Assert.AreEqual( 1, effect.ParticleCount );
		Assert.AreSame( keep, effect.Particles[0] );
		CollectionAssert.AreEqual( new[] { remove }, destroyed );
	}

	/// <summary>
	/// MaxParticles caps the total particle count. A burst larger than the cap stops emitting
	/// once the effect is full, and a continuous Rate can never push the count above the cap
	/// on subsequent ticks. The emitter is reset after configuration so the snapshotted
	/// burst matches the configured value.
	/// </summary>
	[TestMethod]
	public void MaxParticles_CapsEmission()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.MaxParticles = 10;
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 100.0f;
		emitter.Rate = 50.0f;
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.AreEqual( 10, effect.ParticleCount, "Burst should stop emitting when the effect is full" );
		Assert.IsTrue( effect.IsFull, "Effect should report itself as full" );

		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		Assert.AreEqual( 10, effect.ParticleCount, "Rate emission must not exceed MaxParticles" );
	}

	/// <summary>
	/// A local space effect inside a follower prefab is moved by its parent effect's particle update.
	/// Its particles must follow that movement instead of staying where they were emitted.
	/// </summary>
	[TestMethod]
	public void FollowerPrefab_LocalSpaceParticlesFollowFollower()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var followerSource = scene.CreateObject();
		followerSource.Enabled = false;
		var childEffect = followerSource.Components.Create<ParticleEffect>();
		childEffect.Lifetime = 10.0f;
		childEffect.LocalSpace = 1.0f;
		var childEmitter = followerSource.Components.Create<ParticleBoxEmitter>();
		childEmitter.Size = 0.0f;
		childEmitter.Burst = 1.0f;
		childEmitter.Rate = 0.0f;
		childEmitter.Loop = false;

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;
		effect.InitialVelocity = new Vector3( 300.0f, 0.0f, 0.0f );
		effect.UsePrefabFeature = true;
		effect.FollowerPrefab = [followerSource];
		effect.FollowerPrefabChance = 1.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Size = 0.0f;
		emitter.Burst = 1.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.AreEqual( 1, effect.Particles.Count );
		var follower = effect.Particles[0].Follower;
		Assert.IsTrue( follower.IsValid(), "Particle should have spawned a follower" );
		Assert.IsTrue( follower.WorldPosition.x > 100.0f, $"Follower should have moved with its particle, at {follower.WorldPosition}" );

		var followerEffect = follower.Components.Get<ParticleEffect>();
		Assert.AreEqual( 1, followerEffect.Particles.Count );

		var distance = Vector3.DistanceBetween( followerEffect.Particles[0].Position, follower.WorldPosition );
		Assert.IsTrue( distance < 30.0f, $"Local space particle should follow its follower, but is {distance} units away" );
	}

	/// <summary>
	/// An OnPreStep callback moves the effect before its emitter emits a local space particle at the
	/// new position. That move must only be applied once: the particle was born there, so it must
	/// not be displaced again on the following step.
	/// </summary>
	[TestMethod]
	public void LocalSpace_MoveInPreStepIsNotAppliedTwice()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;
		effect.LocalSpace = 1.0f;

		// Registered before the emitter, so it runs first and the emitter emits at the moved position
		bool moved = false;
		effect.OnPreStep += _ =>
		{
			if ( moved ) return;
			moved = true;
			go.WorldPosition = new Vector3( 100.0f, 0.0f, 0.0f );
		};

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Size = 0.0f;
		emitter.Burst = 1.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.IsTrue( moved, "OnPreStep should have moved the effect" );
		Assert.AreEqual( 1, effect.Particles.Count );
		Assert.AreEqual( 100.0f, effect.Particles[0].Position.x, 0.01f, "Particle should be emitted at the moved position" );

		for ( int i = 0; i < 5; i++ ) scene.GameTick();

		Assert.AreEqual( 1, effect.Particles.Count );
		var position = effect.Particles[0].Position;
		Assert.IsTrue( Vector3.DistanceBetween( position, go.WorldPosition ) < 0.01f, $"Particle should stay at the stationary effect, but is at {position}" );
	}

	/// <summary>
	/// Particles die once their accumulated age reaches their evaluated Lifetime. With a 0.2
	/// second lifetime and a 1/30s step the burst should still be fully alive after 3 ticks
	/// but completely expired well before 21 ticks. An empty, finished effect reports itself
	/// as an inactive temporary effect. The emitter is reset after configuration so the
	/// snapshotted burst matches the configured value.
	/// </summary>
	[TestMethod]
	public void Lifetime_ExpiryRemovesParticles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 0.2f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 20.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		for ( int i = 0; i < 3; i++ ) scene.GameTick();

		Assert.AreEqual( 20, effect.Particles.Count, "Particles should still be alive after 0.1s of simulation" );

		for ( int i = 0; i < 18; i++ ) scene.GameTick();

		Assert.AreEqual( 0, effect.ParticleCount, "All particles should have expired after 0.7s of simulation" );
		Assert.IsFalse( ((Component.ITemporaryEffect)effect).IsActive, "Effect with no particles should be inactive" );
	}

	/// <summary>
	/// A non-looping emitter bursts once and never again after its Duration elapses, so the
	/// particle count stays at the burst size. Once finished a non-looping emitter reports
	/// itself as an inactive temporary effect. Duration and Burst are snapshotted by
	/// ResetEmitter, so the emitter is reset after configuration.
	/// </summary>
	[TestMethod]
	public void NonLoopingEmitter_StopsAfterDuration()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Loop = false;
		emitter.Duration = 0.1f;
		emitter.Burst = 5.0f;
		emitter.Rate = 0.0f;
		emitter.ResetEmitter();

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.AreEqual( 5, effect.Particles.Count, "Non-looping emitter should only ever burst once" );
		Assert.IsFalse( ((Component.ITemporaryEffect)emitter).IsActive, "Finished non-looping emitter should be inactive" );
	}

	/// <summary>
	/// A looping emitter resets after its Duration elapses, which re-arms the initial burst,
	/// so over a second of simulation it bursts multiple times and the count climbs past a
	/// single burst's worth. A looping emitter always reports itself as active. Duration and
	/// Burst are snapshotted by ResetEmitter, so the emitter is reset after configuration.
	/// </summary>
	[TestMethod]
	public void LoopingEmitter_RestartsAfterDuration()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Loop = true;
		emitter.Duration = 0.1f;
		emitter.Burst = 5.0f;
		emitter.Rate = 0.0f;
		emitter.ResetEmitter();

		for ( int i = 0; i < 30; i++ ) scene.GameTick();

		Assert.IsTrue( effect.Particles.Count > 5, $"Looping emitter should have burst multiple times, got {effect.Particles.Count}" );
		Assert.IsTrue( ((Component.ITemporaryEffect)emitter).IsActive, "Looping emitter should always be active" );
	}

	/// <summary>
	/// The emitter Delay holds back all emission (including the initial burst) until the
	/// emitter clock passes the evaluated delay, after which the burst fires as normal.
	/// Delay and Burst are snapshotted by ResetEmitter, so the emitter is reset after
	/// configuration.
	/// </summary>
	[TestMethod]
	public void EmitterDelay_DefersEmission()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Loop = false;
		emitter.Delay = 0.5f;
		emitter.Burst = 8.0f;
		emitter.Rate = 0.0f;
		emitter.ResetEmitter();

		for ( int i = 0; i < 5; i++ ) scene.GameTick();

		Assert.AreEqual( 0, effect.ParticleCount, "Nothing should be emitted before the delay elapses" );

		for ( int i = 0; i < 25; i++ ) scene.GameTick();

		Assert.AreEqual( 8, effect.Particles.Count, "Burst should fire once the delay has elapsed" );
	}

	/// <summary>
	/// The effect's StartDelay puts freshly emitted particles into the DelayedParticles list
	/// instead of the active list. They count towards ParticleCount immediately, and migrate
	/// into the active Particles list once scene time passes their delayed BornTime. The
	/// emitter is reset after configuration so the snapshotted burst matches the configured
	/// value.
	/// </summary>
	[TestMethod]
	public void StartDelay_QueuesDelayedParticles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;
		effect.StartDelay = 0.5f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 12.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.AreEqual( 0, effect.Particles.Count, "Delayed particles should not be active yet" );
		Assert.AreEqual( 12, effect.DelayedParticles.Count, "All burst particles should be queued as delayed" );
		Assert.AreEqual( 12, effect.ParticleCount, "ParticleCount should include delayed particles" );

		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		Assert.AreEqual( 12, effect.Particles.Count, "Delayed particles should activate after the start delay" );
		Assert.AreEqual( 0, effect.DelayedParticles.Count, "Delayed list should be empty after activation" );
	}

	/// <summary>
	/// Box emitter spawn positions are random points inside a box of the configured Size,
	/// centered on the emitter and scaled by the GameObject's world scale. Every particle's
	/// start position must therefore lie within the scaled half-extents of the box.
	/// </summary>
	[TestMethod]
	public void BoxEmitter_SpawnPositionsInsideScaledVolume()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 100, 200, 300 );
		go.WorldScale = 2.0f;

		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 64.0f;
		emitter.Rate = 0.0f;
		emitter.Size = new Vector3( 40, 60, 80 );
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.AreEqual( 64, effect.Particles.Count );

		foreach ( var p in effect.Particles )
		{
			var offset = p.StartPosition - go.WorldPosition;

			Assert.IsTrue( MathF.Abs( offset.x ) <= 40.01f, $"x offset {offset.x} should be within scaled half extent 40" );
			Assert.IsTrue( MathF.Abs( offset.y ) <= 60.01f, $"y offset {offset.y} should be within scaled half extent 60" );
			Assert.IsTrue( MathF.Abs( offset.z ) <= 80.01f, $"z offset {offset.z} should be within scaled half extent 80" );
		}
	}

	/// <summary>
	/// Box emitter spawn offsets are rotated by the GameObject's world rotation. A degenerate
	/// box that only spans the local x axis, rotated 90 degrees of yaw, must produce spawn
	/// positions that deviate from the emitter only along the world y axis.
	/// </summary>
	[TestMethod]
	public void BoxEmitter_SpawnPositionsRespectRotation()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 10, 20, 30 );
		go.WorldRotation = Rotation.FromYaw( 90 );

		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 32.0f;
		emitter.Rate = 0.0f;
		emitter.Size = new Vector3( 100, 0, 0 );
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.AreEqual( 32, effect.Particles.Count );

		foreach ( var p in effect.Particles )
		{
			var offset = p.StartPosition - go.WorldPosition;

			Assert.IsTrue( MathF.Abs( offset.x ) <= 0.01f, $"x offset {offset.x} should be ~0 after yaw rotation" );
			Assert.IsTrue( MathF.Abs( offset.y ) <= 50.01f, $"y offset {offset.y} should be within rotated half extent 50" );
			Assert.IsTrue( MathF.Abs( offset.z ) <= 0.01f, $"z offset {offset.z} should be ~0 after yaw rotation" );
		}
	}

	/// <summary>
	/// Clones a prefab, then sets its world position and rotation one after the other, from either callback.
	/// </summary>
	public sealed class ParticlePrefabSpawner : Component, Sandbox.Internal.IUpdateSubscriber, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public GameObject Prefab;
		public bool InFixedUpdate;
		public GameObject Spawned;

		protected override void OnUpdate()
		{
			if ( !InFixedUpdate ) Spawn();
		}

		protected override void OnFixedUpdate()
		{
			if ( InFixedUpdate ) Spawn();
		}

		void Spawn()
		{
			if ( Spawned.IsValid() ) return;

			Spawned = Prefab.Clone();
			Spawned.WorldPosition = new Vector3( 100, 200, 300 );
			Spawned.WorldRotation = Rotation.LookAt( Vector3.Up );
		}
	}

	/// <summary>
	/// Issue #2352. A text particle prefab is cloned and then turned to emit upwards. Spawned by one component every
	/// emission went up, spawned by another the first went out horizontally and only the later ones went up. The report
	/// doesn't say which callbacks they spawn from, so both are covered. Particles emit at the end of the frame, after
	/// every OnUpdate, so that one is a control and passes without the fix. Only a rotation set in a fixed step can
	/// still be interpolating when the first particle goes out.
	/// </summary>
	[TestMethod]
	public void ClonedPrefab_FirstEmissionUsesRotationSetAfterClone()
	{
		var useFixedUpdate = ProjectSettings.Physics.UseFixedUpdate;
		var frequency = ProjectSettings.Physics.FixedUpdateFrequency;

		// Binary exact steps, four render frames per fixed step
		ProjectSettings.Physics.UseFixedUpdate = true;
		ProjectSettings.Physics.FixedUpdateFrequency = 64f;

		try
		{
			AssertClonedPrefabEmitsUpwards( inFixedUpdate: false );
			AssertClonedPrefabEmitsUpwards( inFixedUpdate: true );
		}
		finally
		{
			ProjectSettings.Physics.UseFixedUpdate = useFixedUpdate;
			ProjectSettings.Physics.FixedUpdateFrequency = frequency;
		}
	}

	static void AssertClonedPrefabEmitsUpwards( bool inFixedUpdate )
	{
		var context = inFixedUpdate ? "OnFixedUpdate" : "OnUpdate";

		var scene = new Scene();
		using var sceneScope = scene.Push();

		// Emits one particle along its forward axis, again each time the emitter loops
		var prefab = new GameObject( false );
		var prefabEffect = prefab.Components.Create<ParticleEffect>();
		prefabEffect.Lifetime = 10.0f;
		prefabEffect.StartVelocity = 100.0f;

		var emitter = prefab.Components.Create<ParticleConeEmitter>();
		emitter.ConeAngle = 0.0f;
		emitter.Burst = 1.0f;
		emitter.Rate = 0.0f;
		emitter.Duration = 0.02f;
		emitter.Loop = true;

		prefab.Components.Create<ParticleTextRenderer>();

		var spawner = scene.CreateObject().Components.Create<ParticlePrefabSpawner>();
		spawner.Prefab = prefab;
		spawner.InFixedUpdate = inFixedUpdate;

		ParticleEffect effect = null;
		for ( int i = 0; i < 64 && (effect is null || effect.Particles.Count < 2); i++ )
		{
			scene.GameTick( 1.0 / 256.0 );
			effect ??= spawner.Spawned?.GetComponent<ParticleEffect>();
		}

		Assert.IsNotNull( effect, $"{context}: the prefab should have been spawned" );
		Assert.AreEqual( 2, effect.Particles.Count, $"{context}: the emitter should have looped" );

		var first = effect.Particles[0].Velocity.Normal;
		var second = effect.Particles[1].Velocity.Normal;

		Assert.AreEqual( 1.0f, second.Dot( Vector3.Up ), 0.01f, $"{context}: the second emission went {second}" );
		Assert.AreEqual( 1.0f, first.Dot( Vector3.Up ), 0.01f, $"{context}: the first emission went {first}, the second {second}" );
	}

	/// <summary>
	/// A sphere emitter with OnEdge enabled spawns every particle exactly on the surface of
	/// the sphere, so all start positions sit at the configured radius from the emitter.
	/// </summary>
	[TestMethod]
	public void SphereEmitter_OnEdgeSpawnsAtRadius()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 50, 50, 50 );

		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleSphereEmitter>();
		emitter.Burst = 32.0f;
		emitter.Rate = 0.0f;
		emitter.Radius = 30.0f;
		emitter.Velocity = 0.0f;
		emitter.OnEdge = true;
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.AreEqual( 32, effect.Particles.Count );

		foreach ( var p in effect.Particles )
		{
			var distance = p.StartPosition.Distance( go.WorldPosition );
			Assert.AreEqual( 30.0f, distance, 0.1f, "OnEdge particles should spawn exactly at the sphere radius" );
		}
	}

	/// <summary>
	/// A sphere emitter without OnEdge spawns particles within the sphere volume, so every
	/// start position lies at most the configured radius away from the emitter.
	/// </summary>
	[TestMethod]
	public void SphereEmitter_SpawnsInsideRadius()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( -100, 0, 200 );

		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleSphereEmitter>();
		emitter.Burst = 32.0f;
		emitter.Rate = 0.0f;
		emitter.Radius = 30.0f;
		emitter.Velocity = 0.0f;
		emitter.OnEdge = false;
		emitter.ResetEmitter();

		scene.GameTick();

		Assert.AreEqual( 32, effect.Particles.Count );

		foreach ( var p in effect.Particles )
		{
			var distance = p.StartPosition.Distance( go.WorldPosition );
			Assert.IsTrue( distance <= 30.1f, $"In-volume particle spawned {distance} away, beyond the 30 radius" );
		}
	}

	/// <summary>
	/// A ParticleAttractor accelerates particles towards its target every step, so after
	/// ticking the scene the average distance from the particles to the target must shrink.
	/// Force and MaxForce are constants and Randomness is zero, making the pull deterministic.
	/// </summary>
	[TestMethod]
	public void Attractor_ReducesAverageDistanceToTarget()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var targetGo = scene.CreateObject();
		targetGo.WorldPosition = Vector3.Zero;

		var attractor = go.Components.Create<ParticleAttractor>();
		attractor.Target = targetGo;

		effect.Emit( new Vector3( 200, 0, 0 ), 0.0f );
		effect.Emit( new Vector3( -200, 0, 0 ), 0.0f );
		effect.Emit( new Vector3( 0, 200, 0 ), 0.0f );
		effect.Emit( new Vector3( 0, 0, 200 ), 0.0f );

		var before = effect.Particles.Average( p => p.Position.Distance( targetGo.WorldPosition ) );

		for ( int i = 0; i < 60; i++ ) scene.GameTick();

		Assert.AreEqual( 4, effect.Particles.Count, "All particles should still be alive" );

		var after = effect.Particles.Average( p => p.Position.Distance( targetGo.WorldPosition ) );

		Assert.IsTrue( after < before - 10.0f, $"Attractor should pull particles closer: before {before}, after {after}" );
	}

	/// <summary>
	/// With ApplyColor and ApplyAlpha enabled the effect evaluates its Gradient and Alpha
	/// against each particle's life delta every step. A white-to-black range gradient and a
	/// 1-to-0 alpha range evaluated over life must match the particle's stored LifeDelta.
	/// </summary>
	[TestMethod]
	public void GradientAndAlpha_EvaluatedOverLife()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 1.0f;
		effect.ApplyColor = true;
		effect.ApplyAlpha = true;
		effect.Gradient = new ParticleGradient
		{
			Type = ParticleGradient.ValueType.Range,
			Evaluation = ParticleGradient.EvaluationType.Life,
			ConstantA = Color.White,
			ConstantB = Color.Black
		};
		effect.Alpha = new ParticleFloat( 1.0f, 0.0f ) { Evaluation = ParticleFloat.EvaluationType.Life };

		effect.Emit( Vector3.Zero, 0.0f );

		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		var p = effect.Particles.Single();
		Assert.IsTrue( p.LifeDelta > 0.0f && p.LifeDelta < 1.0f, $"Particle should be mid-life, got {p.LifeDelta}" );

		var expected = Color.Lerp( Color.White, Color.Black, p.LifeDelta );
		Assert.AreEqual( expected.r, p.Color.r, 0.01f, "Red channel should follow the life gradient" );
		Assert.AreEqual( expected.g, p.Color.g, 0.01f, "Green channel should follow the life gradient" );
		Assert.AreEqual( expected.b, p.Color.b, 0.01f, "Blue channel should follow the life gradient" );
		Assert.AreEqual( 1.0f - p.LifeDelta, p.Alpha, 0.01f, "Alpha should fade out over the particle's life" );
	}

	/// <summary>
	/// With ApplyShape enabled the effect evaluates its Scale against each particle every
	/// step. A linear 0-to-1 curve evaluated over life must produce a particle size equal
	/// to the particle's stored LifeDelta on every axis.
	/// </summary>
	[TestMethod]
	public void ScaleCurve_EvaluatedOverLife()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 1.0f;
		effect.ApplyShape = true;
		effect.Scale = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			CurveA = Curve.Linear,
			Evaluation = ParticleFloat.EvaluationType.Life
		};

		effect.Emit( Vector3.Zero, 0.0f );

		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		var p = effect.Particles.Single();
		Assert.IsTrue( p.LifeDelta > 0.0f && p.LifeDelta < 1.0f, $"Particle should be mid-life, got {p.LifeDelta}" );

		Assert.AreEqual( p.LifeDelta, p.Size.x, 0.02f, "Size.x should follow the linear life curve" );
		Assert.AreEqual( p.LifeDelta, p.Size.y, 0.02f, "Size.y should follow the linear life curve" );
		Assert.AreEqual( p.LifeDelta, p.Size.z, 0.02f, "Size.z should follow the linear life curve" );
	}

	/// <summary>
	/// InitialScale is evaluated once at emit and multiplied with the per-frame Scale, so a
	/// constant initial scale of 2 with a linear life curve gives a size of twice the LifeDelta.
	/// InitialPitch is added to the per-frame Pitch.
	/// </summary>
	[TestMethod]
	public void InitialScaleAndRotation_CombinedWithOverLife()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 1.0f;
		effect.ApplyShape = true;
		effect.InitialScale = 2.0f;
		effect.Scale = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			CurveA = Curve.Linear,
			Evaluation = ParticleFloat.EvaluationType.Life
		};
		effect.ApplyRotation = true;
		effect.InitialPitch = 90.0f;
		effect.Pitch = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			CurveA = Curve.Linear,
			Evaluation = ParticleFloat.EvaluationType.Life
		};

		effect.Emit( Vector3.Zero, 0.0f );

		for ( int i = 0; i < 10; i++ ) scene.GameTick();

		var p = effect.Particles.Single();
		Assert.IsTrue( p.LifeDelta > 0.0f && p.LifeDelta < 1.0f, $"Particle should be mid-life, got {p.LifeDelta}" );

		Assert.AreEqual( p.LifeDelta * 2.0f, p.Size.x, 0.04f, "Size should be the life curve times the initial scale" );
		Assert.AreEqual( 90.0f + p.LifeDelta, p.Angles.pitch, 0.02f, "Pitch should be the life curve plus the initial pitch" );
	}

	/// <summary>
	/// Pins the pure-managed ParticleFloat evaluation modes: constants ignore the inputs,
	/// Life ranges lerp by the delta, Seed ranges lerp by the fixed random, curves sample
	/// the keyframes, and IsNearlyZero only reports true for zero constants.
	/// </summary>
	[TestMethod]
	public void ParticleFloat_EvaluationModes()
	{
		ParticleFloat constant = 5.0f;
		Assert.AreEqual( ParticleFloat.ValueType.Constant, constant.Type );
		Assert.AreEqual( 5.0f, constant.Evaluate( 0.7f, 0.3f ), "Constants should ignore delta and random" );

		var rangeLife = new ParticleFloat( 0.0f, 10.0f ) { Evaluation = ParticleFloat.EvaluationType.Life };
		Assert.AreEqual( 5.0f, rangeLife.Evaluate( 0.5f, 0.9f ), 0.0001f, "Life ranges should lerp by the delta" );

		var rangeSeed = new ParticleFloat( 0.0f, 10.0f );
		Assert.AreEqual( ParticleFloat.EvaluationType.Seed, rangeSeed.Evaluation, "Two-value constructor should default to Seed evaluation" );
		Assert.AreEqual( 2.5f, rangeSeed.Evaluate( 0.9f, 0.25f ), 0.0001f, "Seed ranges should lerp by the fixed random" );

		var curve = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			CurveA = Curve.Linear,
			Evaluation = ParticleFloat.EvaluationType.Life
		};
		Assert.AreEqual( 0.25f, curve.Evaluate( 0.25f, 0.0f ), 0.02f, "Curves should sample at the delta" );

		Assert.IsTrue( ((ParticleFloat)0.0f).IsNearlyZero(), "A zero constant is nearly zero" );
		Assert.IsFalse( ((ParticleFloat)1.0f).IsNearlyZero(), "A non-zero constant is not nearly zero" );
	}

	/// <summary>
	/// Pins the pure-managed ParticleGradient evaluation modes: constants ignore the inputs,
	/// Life ranges lerp the two colors by the delta, and Particle evaluation lerps by the
	/// fixed per-particle random instead of the delta.
	/// </summary>
	[TestMethod]
	public void ParticleGradient_EvaluationModes()
	{
		ParticleGradient constant = Color.Red;
		Assert.AreEqual( ParticleGradient.ValueType.Constant, constant.Type );
		Assert.AreEqual( Color.Red, constant.Evaluate( 0.5f, 0.5f ), "Constants should ignore delta and random" );

		var range = new ParticleGradient
		{
			Type = ParticleGradient.ValueType.Range,
			Evaluation = ParticleGradient.EvaluationType.Life,
			ConstantA = Color.White,
			ConstantB = Color.Black
		};

		var mid = range.Evaluate( 0.5f, 0.0f );
		Assert.AreEqual( 0.5f, mid.r, 0.001f, "Life ranges should lerp the color by the delta" );
		Assert.AreEqual( 0.5f, mid.g, 0.001f );
		Assert.AreEqual( 0.5f, mid.b, 0.001f );
		Assert.AreEqual( 1.0f, mid.a, 0.001f, "Lerping white to black should keep alpha at 1" );

		var perParticle = new ParticleGradient
		{
			Type = ParticleGradient.ValueType.Range,
			Evaluation = ParticleGradient.EvaluationType.Particle,
			ConstantA = Color.White,
			ConstantB = Color.Black
		};

		Assert.AreEqual( Color.White, perParticle.Evaluate( 0.9f, 0.0f ), "Particle evaluation should use the fixed random, not the delta" );
	}

	/// <summary>
	/// Clear terminates and removes every particle immediately. ResetEmitters re-arms the
	/// emitter's pending burst (and re-evaluates the snapshotted Burst), so the next tick
	/// repopulates the effect from scratch.
	/// </summary>
	[TestMethod]
	public void Clear_RemovesParticles_AndResetEmittersRestarts()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 10.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		scene.GameTick();
		Assert.AreEqual( 10, effect.Particles.Count );

		effect.Clear();
		Assert.AreEqual( 0, effect.ParticleCount, "Clear should remove all particles immediately" );

		effect.ResetEmitters();
		scene.GameTick();

		Assert.AreEqual( 10, effect.Particles.Count, "ResetEmitters should re-arm the burst so it fires again" );
	}

	/// <summary>
	/// Particles that expire mid-step are swept out in PostStep. Survivors keep their emission
	/// order and every expired particle is destroyed exactly once.
	/// </summary>
	[TestMethod]
	public void DeadParticles_SweptInOrder_DestroyedOnce()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 10.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		scene.GameTick();
		Assert.AreEqual( 10, effect.Particles.Count );

		var destroyed = new int[10];
		effect.OnParticleDestroyed += p => destroyed[p.Get<int>( "i" )]++;

		for ( int i = 0; i < effect.Particles.Count; i++ )
		{
			var p = effect.Particles[i];
			p.Set( "i", i );

			// Past the end of a 10s life, so the next update marks it dead
			if ( i % 2 == 0 )
				p.Age = 100.0f;
		}

		for ( int i = 0; i < 20; i++ ) scene.GameTick();

		CollectionAssert.AreEqual( new[] { 1, 3, 5, 7, 9 }, effect.Particles.Select( p => p.Get<int>( "i" ) ).ToArray(), "Survivors should keep their order" );
		CollectionAssert.AreEqual( new[] { 1, 0, 1, 0, 1, 0, 1, 0, 1, 0 }, destroyed, "Each expired particle should be destroyed exactly once" );
	}

	/// <summary>
	/// Lifetime changes apply to live particles and DeathTime is recalculated every step.
	/// </summary>
	[TestMethod]
	public void LifetimeChange_AppliesToLiveParticles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 10.0f;
		emitter.Rate = 0.0f;
		emitter.Loop = false;
		emitter.ResetEmitter();

		scene.GameTick();
		Assert.AreEqual( 10, effect.Particles.Count );

		var changed = false;
		effect.OnPreStep += _ =>
		{
			if ( changed ) return;
			effect.Lifetime = 2.0f;
			changed = true;
		};

		scene.GameTick();

		foreach ( var p in effect.Particles )
			Assert.AreEqual( p.BornTime + 2.0f, p.DeathTime, 0.0001f, "Live particles should pick up the new lifetime on the step it changed" );

		var custom = effect.Particles[0];
		custom.DeathTime = custom.BornTime + 5.0f;

		scene.GameTick();

		Assert.AreEqual( custom.BornTime + 2.0f, custom.DeathTime, 0.0001f, "Lifetime should be re-evaluated on every step" );
	}

	[TestMethod]
	public void Clear_DestroyCallbacksSeeRemainingParticles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var effect = scene.CreateObject().Components.Create<ParticleEffect>();
		effect.Emit( Vector3.Zero, 0 );
		effect.Emit( Vector3.Zero, 0 );
		var counts = new List<int>();
		effect.OnParticleDestroyed += p => counts.Add( effect.Particles.Count );

		effect.Clear();

		CollectionAssert.AreEqual( new[] { 2, 1 }, counts );
		Assert.AreEqual( 0, effect.Particles.Count );
	}

	[TestMethod]
	public void Step_UsesChangesMadeByParticleCallback()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var effect = scene.CreateObject().Components.Create<ParticleEffect>();
		effect.Lifetime = 10;
		effect.ForceDirection = new Vector3( 10, 0, 0 );
		effect.ForceSpace = ParticleEffect.SimulationSpace.World;
		var p = effect.Emit( Vector3.Zero, 0 );
		p.Velocity = Vector3.Zero;
		effect.OnStep += ( particle, delta ) =>
		{
			effect.Force = true;
			effect.ConstantMovement = new Vector3( 0, 10, 0 );
		};

		effect.PreStep( 0.1f );
		effect.UpdateParticle( 0 );
		Assert.IsTrue( p.Velocity.x > 0, "Force enabled by OnStep should apply immediately" );
		Assert.IsTrue( p.Position.y > 0, "Movement enabled by OnStep should apply immediately" );
	}

	[TestMethod]
	public void Step_AppliesSmallNonzeroDampingAndForce()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var effect = scene.CreateObject().Components.Create<ParticleEffect>();
		effect.Lifetime = 10;
		effect.Damping = 0.00005f;
		effect.Force = true;
		effect.ForceScale = 0.00005f;
		effect.ForceDirection = new Vector3( 0, 100, 0 );
		effect.ForceSpace = ParticleEffect.SimulationSpace.World;
		var p = effect.Emit( Vector3.Zero, 0 );
		p.Velocity = new Vector3( 10, 0, 0 );

		effect.PreStep( 0.1f );
		effect.UpdateParticle( 0 );
		Assert.IsTrue( p.Velocity.x < 10, "Small damping should still reduce velocity" );
		Assert.IsTrue( p.Velocity.y > 0, "Small force should still affect velocity" );
	}

	/// <summary>
	/// Workers fold every particle into the bounds maxima at the same time, so a smaller value must never overwrite a
	/// larger one another worker wrote in between. Ascending values make nearly every update a new max.
	/// </summary>
	[TestMethod]
	public void InterlockedMax_KeepsLargestValueUnderContention()
	{
		const int count = 2_000_000;

		for ( int trial = 0; trial < 50; trial++ )
		{
			long max = 0;
			System.Threading.Tasks.Parallel.For( 0, count, i => ParticleEffect.InterlockedMax( ref max, i ) );
			Assert.AreEqual( count - 1, max, $"trial {trial}" );
		}
	}

	[TestMethod]
	public void Expiry_CallbackCanTerminateAndReuseAnotherDeadParticle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var effect = scene.CreateObject().Components.Create<ParticleEffect>();
		var first = effect.Emit( Vector3.Zero, 0 );
		var second = effect.Emit( Vector3.Zero, 0 );
		first.IsDead = true;
		second.IsDead = true;
		var counts = new List<int>();
		Particle replacement = null;
		effect.OnParticleDestroyed += p =>
		{
			counts.Add( effect.Particles.Count );
			if ( p != first ) return;
			effect.Terminate( first ); // Re-entering the current release must be harmless.
			effect.Terminate( second );
			replacement = effect.Emit( Vector3.Zero, 0 );
		};

		effect.PostStep();

		CollectionAssert.AreEqual( new[] { 2, 2 }, counts );
		Assert.AreEqual( 1, effect.Particles.Count );
		Assert.AreSame( replacement, effect.Particles[0] );
		Assert.IsFalse( scene.ParticlePool.Contains( replacement ), "A live replacement must not be pooled" );
	}

	/// <summary>
	/// A warm effect that emits and expires particles every step reuses pooled particles and its own
	/// buffers, so the step allocates nothing. The step is driven serially on this thread (as
	/// ParticleGameSystem does, minus the Parallel.ForEach) because a whole scene tick measured across
	/// every thread picks up unrelated engine allocations and never settles under a loaded test run.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void Step_DoesNotAllocateWhenWarm()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 0.5f;
		effect.ApplyColor = true;
		effect.ApplyShape = true;
		effect.Scale = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			CurveA = Curve.Linear,
			Evaluation = ParticleFloat.EvaluationType.Life
		};

		// 13 new particles per 1/30s step living 0.5s: ~200 live, ~13 expiring every step
		void Step()
		{
			for ( int i = 0; i < 13; i++ ) effect.Emit( Vector3.Zero, i / 13.0f );

			effect.PreStep( 1.0f / 30.0f );
			for ( int i = 0; i < effect.Particles.Count; i++ ) effect.UpdateParticle( i );
			effect.SpawnDeferredParticleCollisionPrefabs();
			effect.ApplyDeferredParticleForces();
			effect.PostStep();
		}

		for ( int i = 0; i < 30; i++ ) Step();
		Assert.IsTrue( effect.Particles.Count is > 150 and < 250, $"Effect should be emitting and expiring, has {effect.Particles.Count}" );

		Allocations.AssertSettles( "particle step", Step );
	}

	/// <summary>
	/// Disabling the ParticleEffect component clears all of its particles, because
	/// OnDisabled calls Clear.
	/// </summary>
	[TestMethod]
	public void DisablingEffect_ClearsParticles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.Lifetime = 10.0f;

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Burst = 10.0f;
		emitter.Rate = 0.0f;
		emitter.ResetEmitter();

		scene.GameTick();
		Assert.AreEqual( 10, effect.Particles.Count );

		effect.Enabled = false;

		Assert.AreEqual( 0, effect.ParticleCount, "Disabling the effect should clear all particles" );
	}

	/// <summary>
	/// Serializing a GameObject holding a ParticleEffect and ParticleBoxEmitter with
	/// non-default values and deserializing it into a fresh GameObject must preserve every
	/// property, including the custom ParticleFloat and ParticleGradient JSON formats.
	/// </summary>
	[TestMethod]
	public void SerializeRoundTrip_PreservesEffectAndEmitterProperties()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		effect.MaxParticles = 123;
		effect.TimeScale = 0.25f;
		effect.Timing = ParticleEffect.TimingMode.RealTime;
		effect.Lifetime = new ParticleFloat( 0.5f, 2.0f );
		effect.StartDelay = 0.75f;
		effect.ApplyShape = true;
		effect.Scale = 3.0f;
		effect.ApplyColor = true;
		effect.Tint = Color.Red;
		effect.Gradient = new ParticleGradient
		{
			Type = ParticleGradient.ValueType.Range,
			Evaluation = ParticleGradient.EvaluationType.Life,
			ConstantA = Color.White,
			ConstantB = Color.Black
		};

		var emitter = go.Components.Create<ParticleBoxEmitter>();
		emitter.Loop = false;
		emitter.DestroyOnEnd = true;
		emitter.Duration = 4.5f;
		emitter.Delay = 1.5f;
		emitter.Burst = 42.0f;
		emitter.Rate = 7.0f;
		emitter.Size = new Vector3( 10, 20, 30 );
		emitter.OnEdge = true;

		var json = go.Serialize().ToJsonString();
		var jsonObject = Json.ParseToJsonObject( json );
		Assert.IsNotNull( jsonObject );
		SceneUtility.MakeIdGuidsUnique( jsonObject );

		var copy = new GameObject( false );
		copy.Deserialize( jsonObject );
		copy.Enabled = true;

		var fx = copy.GetComponent<ParticleEffect>();
		Assert.IsNotNull( fx, "Deserialized GameObject should have a ParticleEffect" );
		Assert.AreEqual( 123, fx.MaxParticles );
		Assert.AreEqual( 0.25f, fx.TimeScale );
		Assert.AreEqual( ParticleEffect.TimingMode.RealTime, fx.Timing );
		Assert.AreEqual( ParticleFloat.ValueType.Range, fx.Lifetime.Type );
		Assert.AreEqual( ParticleFloat.EvaluationType.Seed, fx.Lifetime.Evaluation );
		Assert.AreEqual( 0.5f, fx.Lifetime.ConstantA );
		Assert.AreEqual( 2.0f, fx.Lifetime.ConstantB );
		Assert.AreEqual( ParticleFloat.ValueType.Constant, fx.StartDelay.Type );
		Assert.AreEqual( 0.75f, fx.StartDelay.ConstantValue );
		Assert.IsTrue( fx.ApplyShape );
		Assert.AreEqual( 3.0f, fx.Scale.ConstantValue );
		Assert.IsTrue( fx.ApplyColor );
		Assert.AreEqual( Color.Red, fx.Tint );
		Assert.AreEqual( ParticleGradient.ValueType.Range, fx.Gradient.Type );
		Assert.AreEqual( ParticleGradient.EvaluationType.Life, fx.Gradient.Evaluation );
		Assert.AreEqual( Color.White, fx.Gradient.ConstantA );
		Assert.AreEqual( Color.Black, fx.Gradient.ConstantB );

		var em = copy.GetComponent<ParticleBoxEmitter>();
		Assert.IsNotNull( em, "Deserialized GameObject should have a ParticleBoxEmitter" );
		Assert.IsFalse( em.Loop );
		Assert.IsTrue( em.DestroyOnEnd );
		Assert.AreEqual( 4.5f, em.Duration.ConstantValue );
		Assert.AreEqual( 1.5f, em.Delay.ConstantValue );
		Assert.AreEqual( 42.0f, em.Burst.ConstantValue );
		Assert.AreEqual( 7.0f, em.Rate.ConstantValue );
		Assert.AreEqual( new Vector3( 10, 20, 30 ), em.Size );
		Assert.IsTrue( em.OnEdge );
	}

	/// <summary>
	/// ParticleSpriteRenderer requires a ParticleEffect via [RequireComponent], so creating
	/// it on a bare GameObject auto-creates the effect. Its defaults need no assets: no
	/// sprite, a transparent render texture, camera-facing billboards and unsorted particles.
	/// </summary>
	[TestMethod]
	public void SpriteRenderer_DefaultState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var renderer = go.Components.Create<ParticleSpriteRenderer>();

		Assert.IsNotNull( renderer.ParticleEffect, "RequireComponent should auto-create the ParticleEffect" );
		Assert.AreEqual( renderer.ParticleEffect, go.GetComponent<ParticleEffect>() );

		Assert.IsNull( renderer.Sprite );
		Assert.IsFalse( renderer.Refraction );
		Assert.IsNull( renderer.NormalTexture );
		Assert.IsFalse( renderer.IsRefractive );
		Assert.AreEqual( 1.0f, renderer.Scale );
		Assert.AreEqual( 0.0f, renderer.DepthFeather );
		Assert.AreEqual( 1.0f, renderer.FogStrength );
		Assert.AreEqual( ParticleSpriteRenderer.BillboardAlignment.LookAtCamera, renderer.Alignment );
		Assert.AreEqual( ParticleSpriteRenderer.ParticleSortMode.Unsorted, renderer.SortMode );
		Assert.IsFalse( renderer.IsSorted );
		Assert.IsFalse( renderer.IsAnimated );
		Assert.AreEqual( new Vector2( 0.5f, 0.5f ), renderer.Pivot );
		Assert.AreEqual( Texture.Transparent, renderer.RenderTexture );
		Assert.IsTrue( go.Tags.Has( "particles" ), "Sprite renderer should tag its GameObject with 'particles'" );
	}

	/// <summary>
	/// Refraction requires an explicit opt-in, a normal map and alpha blending. Reusing the upload buffer
	/// after disabling it must clear the normal handle while preserving particle opacity and soft fades.
	/// </summary>
	[TestMethod]
	[DataRow( false, false, false, true, false )]
	[DataRow( true, false, false, false, false )]
	[DataRow( true, true, false, true, false )]
	[DataRow( true, false, true, true, false )]
	[DataRow( true, true, true, true, false )]
	[DataRow( true, false, false, true, true )]
	public void SpriteRenderer_RefractionUpload( bool enabled, bool opaque, bool additive, bool hasNormal, bool expected )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var renderer = go.Components.Create<ParticleSpriteRenderer>();
		renderer.Sprite = Sprite.FromTexture( Texture.White );
		renderer.Refraction = enabled;
		renderer.NormalTexture = hasNormal ? Texture.White : null;
		renderer.Opaque = opaque;
		renderer.Additive = additive;
		renderer.RefractionStrength = 13;
		renderer.DepthFeather = 7;
		renderer.CameraFadeNear = 10;
		renderer.CameraFadeFar = 20;
		renderer.ApparentSizeFade = new( 0.4f, 0.7f );

		var particle = renderer.ParticleEffect.Emit( Vector3.Zero, 0 );
		particle.Color = Color.White.WithAlpha( 0.5f );
		particle.Alpha = 0.5f;
		var upload = new SpriteBatchSceneObject.SpriteData[1];
		IBatchedParticleSpriteRenderer batched = renderer;
		Assert.AreEqual( 1, batched.ProcessParticlesDirectly( upload ).SpriteCount );
		Assert.AreEqual( expected, renderer.IsRefractive );
		Assert.AreEqual( expected ? Texture.White.Index : 0, upload[0].NormalTextureHandle );
		Assert.AreEqual( 13, upload[0].RefractionStrength );
		Assert.AreEqual( 63u, upload[0].TintColor >> 24 );
		Assert.AreEqual( opaque && !additive ? 0f : 7f, upload[0].DepthFeather );
		Assert.AreEqual( SpriteBatchSceneObject.SpriteData.PackFadeRange( 10, 20 ), upload[0].CameraFade );
		Assert.AreEqual( opaque ? 0u : SpriteBatchSceneObject.SpriteData.PackFadeRange( 0.4f, 0.7f ), upload[0].SizeFade );

		renderer.Refraction = false;
		renderer.ApparentSizeFade = default;
		batched.ProcessParticlesDirectly( upload );
		Assert.AreEqual( 0, upload[0].NormalTextureHandle );
		Assert.AreEqual( 0u, upload[0].SizeFade );
	}

	/// <summary>
	/// Strength curves evaluate each particle's own age without changing opacity, and negative
	/// curve values cannot reverse the distortion. Reusing the buffer must update every value.
	/// </summary>
	[TestMethod]
	public void SpriteRenderer_RefractionLifetimeCurve()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var renderer = scene.CreateObject().Components.Create<ParticleSpriteRenderer>();
		renderer.Sprite = Sprite.FromTexture( Texture.White );
		renderer.Refraction = true;
		renderer.NormalTexture = Texture.White;

		var curve = new Curve();
		curve.AddPoint( 0, 24 );
		curve.AddPoint( 1, -8 );
		renderer.RefractionStrength = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			Evaluation = ParticleFloat.EvaluationType.Life,
			CurveA = curve
		};

		var young = renderer.ParticleEffect.Emit( Vector3.Zero, 0 );
		var old = renderer.ParticleEffect.Emit( Vector3.Zero, 0 );
		young.LifeDelta = 0;
		old.LifeDelta = 0.5f;
		var upload = new SpriteBatchSceneObject.SpriteData[2];
		IBatchedParticleSpriteRenderer batched = renderer;
		Assert.AreEqual( 2, batched.ProcessParticlesDirectly( upload ).SpriteCount );
		Assert.AreEqual( 24.0f, upload[0].RefractionStrength );
		Assert.AreEqual( 8.0f, upload[1].RefractionStrength );
		Assert.AreEqual( 255u, upload[1].TintColor >> 24 );

		old.LifeDelta = 1;
		batched.ProcessParticlesDirectly( upload );
		Assert.AreEqual( 0.0f, upload[1].RefractionStrength );

		renderer.RefractionStrength = new ParticleFloat( 4, 20 );
		batched.ProcessParticlesDirectly( upload );
		var randomStrength = upload[0].RefractionStrength;
		Assert.IsTrue( randomStrength >= 4 && randomStrength <= 20 );
		young.LifeDelta = 0.75f;
		batched.ProcessParticlesDirectly( upload );
		Assert.AreEqual( randomStrength, upload[0].RefractionStrength, "Seeded ranges stay stable as particles age" );
	}

	/// <summary>
	/// Saved strength curves survive a component round trip; numeric values from older scenes
	/// still load as constants without requiring a scene upgrader.
	/// </summary>
	[TestMethod]
	public void SpriteRenderer_RefractionStrengthSerialization()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var renderer = scene.CreateObject().Components.Create<ParticleSpriteRenderer>();
		var curve = new Curve();
		curve.AddPoint( 0, 16 );
		curve.AddPoint( 1, 0 );
		renderer.RefractionStrength = new ParticleFloat
		{
			Type = ParticleFloat.ValueType.Curve,
			Evaluation = ParticleFloat.EvaluationType.Life,
			CurveA = curve
		};

		var json = renderer.GameObject.Serialize();
		SceneUtility.MakeIdGuidsUnique( json );
		var copy = new GameObject( false );
		copy.Deserialize( json );
		var strength = copy.GetComponent<ParticleSpriteRenderer>().RefractionStrength;
		Assert.AreEqual( ParticleFloat.ValueType.Curve, strength.Type );
		Assert.AreEqual( ParticleFloat.EvaluationType.Life, strength.Evaluation );
		Assert.AreEqual( curve.Evaluate( 0.25f ), strength.Evaluate( 0.25f, 0 ) );

		foreach ( var component in json["Components"].AsArray() )
		{
			if ( component["__type"].GetValue<string>() == "Sandbox.ParticleSpriteRenderer" )
			{
				component["RefractionStrength"] = 13.0f;
			}
		}
		SceneUtility.MakeIdGuidsUnique( json );
		var legacy = new GameObject( false );
		legacy.Deserialize( json );
		strength = legacy.GetComponent<ParticleSpriteRenderer>().RefractionStrength;
		Assert.AreEqual( ParticleFloat.ValueType.Constant, strength.Type );
		Assert.AreEqual( 13.0f, strength.ConstantValue );
	}

	/// <summary>
	/// ParticleModelRenderer is a ParticleController, so enabling it next to an effect wires
	/// the ParticleEffect property. Its default model choice is the built-in cube, casting
	/// shadows, with a constant scale of one.
	/// </summary>
	[TestMethod]
	public void ModelRenderer_DefaultState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		var renderer = go.Components.Create<ParticleModelRenderer>();

		Assert.AreEqual( effect, renderer.ParticleEffect, "Controller should find the effect on its GameObject" );
		Assert.AreEqual( 1, renderer.Choices.Count );
		Assert.AreEqual( Model.Cube, renderer.Choices[0].Model );
		Assert.IsTrue( renderer.CastShadows );
		Assert.IsFalse( renderer.RotateWithGameObject );
		Assert.IsNull( renderer.MaterialOverride );
		Assert.AreEqual( ParticleFloat.ValueType.Constant, renderer.Scale.Type );
		Assert.AreEqual( 1.0f, renderer.Scale.ConstantValue );
	}

	/// <summary>
	/// ParticleLightRenderer defaults: every particle gets a light, capped at 8 lights, no
	/// shadows, white constant light color tinted by the particle color, constant scale 32.
	/// </summary>
	[TestMethod]
	public void LightRenderer_DefaultState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		var renderer = go.Components.Create<ParticleLightRenderer>();

		Assert.AreEqual( effect, renderer.ParticleEffect, "Controller should find the effect on its GameObject" );
		Assert.AreEqual( 1.0f, renderer.Ratio );
		Assert.AreEqual( 8, renderer.MaximumLights );
		Assert.IsFalse( renderer.CastShadows );
		Assert.IsTrue( renderer.UseParticleColor );
		Assert.AreEqual( 32.0f, renderer.Scale.ConstantValue );
		Assert.AreEqual( 1.0f, renderer.Attenuation.ConstantValue );
		Assert.AreEqual( 1.0f, renderer.Brightness.ConstantValue );
		Assert.AreEqual( ParticleGradient.ValueType.Constant, renderer.LightColor.Type );
		Assert.AreEqual( Color.White, renderer.LightColor.ConstantValue );
	}

	/// <summary>
	/// ParticleTrailRenderer defaults: 64 trail points spaced 8 units apart living 2 seconds,
	/// tinted and scaled from the particle, rendered opaque without shadows or wireframe.
	/// </summary>
	[TestMethod]
	public void TrailRenderer_DefaultState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var effect = go.Components.Create<ParticleEffect>();
		var renderer = go.Components.Create<ParticleTrailRenderer>();

		Assert.AreEqual( effect, renderer.ParticleEffect, "Controller should find the effect on its GameObject" );
		Assert.AreEqual( 64, renderer.MaxPoints );
		Assert.AreEqual( 8.0f, renderer.PointDistance );
		Assert.AreEqual( 2.0f, renderer.LifeTime );
		Assert.IsTrue( renderer.TintFromParticle );
		Assert.IsTrue( renderer.ScaleFromParticle );
		Assert.IsTrue( renderer.Opaque );
		Assert.IsFalse( renderer.CastShadows );
		Assert.IsFalse( renderer.Wireframe );
	}

	/// <summary>
	/// ParticleTextRenderer defaults: centered pivot, unit scale, bilinear filtering, no
	/// depth feathering, full fog strength and no additive blending. It also auto-creates
	/// its required ParticleEffect.
	/// </summary>
	[TestMethod]
	public void TextRenderer_DefaultState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var renderer = go.Components.Create<ParticleTextRenderer>();

		Assert.IsNotNull( renderer.ParticleEffect, "RequireComponent should auto-create the ParticleEffect" );
		Assert.AreEqual( new Vector2( 0.5f, 0.5f ), renderer.Pivot );
		Assert.AreEqual( 1.0f, renderer.Scale );
		Assert.AreEqual( 0.0f, renderer.DepthFeather );
		Assert.AreEqual( 1.0f, renderer.FogStrength );
		Assert.AreEqual( FilterMode.Bilinear, renderer.TextureFilter );
		Assert.IsFalse( renderer.Additive );
		Assert.IsFalse( renderer.FaceVelocity );

		IBatchedParticleSpriteRenderer batched = renderer;
		Assert.IsNull( batched.RefractionNormalTexture );
		Assert.AreEqual( 0.0f, batched.RefractionStrength.Evaluate( 0.5f, 0 ) );
	}
}
