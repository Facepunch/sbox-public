using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Defines and holds particles. This is the core of the particle system.
/// </summary>
[Expose]
[Title( "Particle Effect" )]
[Category( "Effects" )]
[Icon( "shower" )]
[EditorHandle( "materials/gizmo/particles.png" )]
public partial class ParticleEffect : Component, Component.ExecuteInEditor, Component.ITemporaryEffect, Component.ITintable
{
	/// <summary>
	/// The maximum number of particles that can exist in this effect at once.
	/// </summary>
	[Property, Header( "Limits" )]
	public int MaxParticles { get; set; } = 1000;

	/// <summary>
	/// The lifetime of each particle, in seconds.
	/// </summary>
	[Property]
	public ParticleFloat Lifetime { get; set; } = 1.0f;

	/// <summary>
	/// Scales the simulation time for this effect.
	/// </summary>
	[Property, Header( "Time" ), Range( 0, 1 )]
	public float TimeScale { get; set; } = 1.0f;

	/// <summary>
	/// Seconds of input time to simulate on creation. Each step uses the usual time scale and simulation delta.
	/// </summary>
	[Property, Range( 0, 1 )]
	public float PreWarm { get; set; } = 0.0f;

	/// <summary>
	/// The delay before a particle starts after being emitted, in seconds.
	/// </summary>
	[Property]
	public ParticleFloat StartDelay { get; set; } = 0.0f;

	/// <summary>
	/// Per-particle time scale multiplier. Allows each particle to have a unique simulation speed.
	/// </summary>
	[Property]
	public ParticleFloat PerParticleTimeScale { get; set; } = 1.0f;

	public enum TimingMode
	{
		/// <summary>
		/// Use game simulation time (affected by game time scale).
		/// </summary>
		GameTime,

		/// <summary>
		/// Use real-world time (ignores game time scale).
		/// </summary>
		RealTime,
	}

	/// <summary>
	/// How time is updated for this effect.
	/// </summary>
	[Property]
	public TimingMode Timing { get; set; } = TimingMode.GameTime;

	/// <summary>
	/// The initial velocity of the particle when it is created. This is applied before any forces are applied.
	/// </summary>
	[Property, Feature( "Move" )]
	public ParticleVector3 InitialVelocity { get; set; }

	/// <summary>
	/// Apply an element of random velocity to the particle when it is created, in a random direction.
	/// </summary>
	[Title( "Random Velocity" )]
	[Property, Feature( "Move", Icon = "animation", Description = "The spatial properties of each particle" )]
	public ParticleFloat StartVelocity { get; set; } = 0.0f;

	/// <summary>
	/// The damping factor applied to particle velocity over time.
	/// This reduces the velocity of particles, simulating resistance or drag.
	/// </summary>
	[Property, Feature( "Move" )]
	public ParticleFloat Damping { get; set; } = 0.0f;

	/// <summary>
	/// Move this delta constantly. Ignores velocity, collisions and drag.
	/// </summary>
	[Property, Feature( "Move" )]
	public ParticleVector3 ConstantMovement { get; set; }

	[Hide, JsonIgnore]
	[Obsolete( "Use LocalSpace instead" )]
	[Property, Feature( "Move" )]
	public SimulationSpace Space { get; set; }

	/// <summary>
	/// When 1 particles will be moved in local space relative to the emitter GameObject's transform. 
	/// This allows particles to be emitted in a local space, like a fire effect that moves with the player, but the particles can slowly move to world space.
	/// </summary>
	[Property, Feature( "Move" )]
	public ParticleFloat LocalSpace { get; set; } = 0.0f;

	/// <summary>
	/// Enables or disables rotation for particles.
	/// </summary>
	[Property, FeatureEnabled( "Rotation", Icon = "flip_camera_android", Description = "The rotation of the particles (not the emitter)" )]
	public bool ApplyRotation { get; set; } = false;

	/// <summary>
	/// The pitch rotation of the particles.
	/// </summary>
	[Property, Feature( "Rotation" )]
	public ParticleFloat Pitch { get; set; } = 0.0f;

	/// <summary>
	/// The yaw rotation of the particles.
	/// </summary>
	[Property, Feature( "Rotation" )]
	public ParticleFloat Yaw { get; set; } = 0.0f;

	/// <summary>
	/// The roll rotation of the particles.
	/// </summary>
	[Property, Feature( "Rotation" )]
	public ParticleFloat Roll { get; set; } = 0.0f;

	/// <summary>
	/// Pitch given to each particle when it is emitted, added to <see cref="Pitch"/>.
	/// </summary>
	[Property, Feature( "Rotation" ), Title( "Initial Pitch" )]
	public ParticleFloat InitialPitch { get; set; } = 0.0f;

	/// <summary>
	/// Yaw given to each particle when it is emitted, added to <see cref="Yaw"/>.
	/// </summary>
	[Property, Feature( "Rotation" ), Title( "Initial Yaw" )]
	public ParticleFloat InitialYaw { get; set; } = 0.0f;

	/// <summary>
	/// Roll given to each particle when it is emitted, added to <see cref="Roll"/>.
	/// </summary>
	[Property, Feature( "Rotation" ), Title( "Initial Roll" )]
	public ParticleFloat InitialRoll { get; set; } = 0.0f;

	/// <summary>Pitch, yaw and roll angular velocity in degrees per second, integrated over the particle's life.</summary>
	[Property, Feature( "Rotation" )]
	public ParticleVector3 AngularVelocity { get; set; }

	/// <summary>
	/// Enables or disables color application for particles.
	/// </summary>
	[Property, FeatureEnabled( "Color", Icon = "color_lens", Description = "The visual properties of each particle" )]
	public bool ApplyColor { get; set; } = false;

	/// <summary>
	/// Enables or disables alpha application for particles.
	/// </summary>
	[Property, Feature( "Color" )]
	public bool ApplyAlpha { get; set; } = false;

	/// <summary>
	/// The tint color applied to particles.
	/// </summary>
	[Property, Feature( "Color" )]
	public Color Tint { get; set; } = Color.White;

	/// <summary>
	/// The gradient used to color particles over their lifetime.
	/// </summary>
	[Property, Feature( "Color" )]
	public ParticleGradient Gradient { get; set; } = Color.White;

	/// <summary>
	/// The brightness multiplier applied to particles.
	/// </summary>
	[Property, Feature( "Color" )]
	public ParticleFloat Brightness { get; set; } = 1.0f;

	/// <summary>
	/// The alpha transparency of particles.
	/// </summary>
	[Property, Feature( "Color" )]
	public ParticleFloat Alpha { get; set; } = 1.0f;

	/// <summary>
	/// Enables or disables shape application for particles.
	/// </summary>
	[Property, FeatureEnabled( "Shape", Icon = "crop", Description = "The scale/size of each particle" )]
	public bool ApplyShape { get; set; } = false;

	/// <summary>
	/// The scale of particles.
	/// </summary>
	[Property, Feature( "Shape" )]
	public ParticleFloat Scale { get; set; } = 1.0f;

	/// <summary>
	/// Scale given to each particle when it is emitted, multiplied with <see cref="Scale"/>.
	/// </summary>
	[Property, Feature( "Shape" ), Title( "Initial Scale" )]
	public ParticleFloat InitialScale { get; set; } = 1.0f;

	/// <summary>
	/// The stretch factor of particles, affecting their aspect ratio.
	/// </summary>
	[Property, Feature( "Shape" )]
	public ParticleFloat Stretch { get; set; } = 0.0f;

	/// <summary>
	/// Enables or disables the application of forces to particles.
	/// </summary>
	[Property, FeatureEnabled( "Force", Icon = "cloud_sync", Description = "A force that is applied to each particle in the effect" )]
	public bool Force { get; set; }

	/// <summary>
	/// The direction of the force applied to particles.
	/// </summary>
	[Property, Feature( "Force" )]
	public Vector3 ForceDirection { get; set; }

	/// <summary>
	/// The scale of the force applied to each particle.
	/// This multiplier determines the intensity of the force applied to particles.
	/// </summary>
	[Property, Feature( "Force" )]
	public ParticleFloat ForceScale { get; set; } = 1.0f;

	/// <summary>
	/// The orbital force applied to particles, causing them to rotate around a point.
	/// </summary>
	[Property, Feature( "Force" )]
	public ParticleVector3 OrbitalForce { get; set; }

	/// <summary>
	/// The pull strength of the orbital force, drawing particles closer to the center.
	/// </summary>
	[Property, Feature( "Force" )]
	public ParticleFloat OrbitalPull { get; set; }

	/// <summary>
	/// The simulation space in which forces are applied.
	/// Forces can be applied in either local space (relative to the emitter) or world space.
	/// </summary>
	[Title( "Space" )]
	[Property, Feature( "Force" )]
	public SimulationSpace ForceSpace { get; set; }

	/// <summary>
	/// Enables or disables collision behavior for particles.
	/// </summary>
	[Property, FeatureEnabled( "Collision", Icon = "file_download", Description = "What should happen when particles collide with the world" )]
	public bool Collision { get; set; }

	/// <summary>
	/// The chance that a particle will die upon collision.
	/// </summary>
	[Property, Feature( "Collision" )]
	public ParticleFloat DieOnCollisionChance { get; set; } = 0.0f;

	/// <summary>
	/// The radius used for collision detection.
	/// </summary>
	[Property, Feature( "Collision" )]
	public float CollisionRadius { get; set; } = 1.0f;

	/// <summary>
	/// The set of tags to ignore during collision detection.
	/// </summary>
	[Property, Feature( "Collision" )]
	public TagSet CollisionIgnore { get; set; }

	/// <summary>
	/// The bounce factor applied to particles upon collision.
	/// </summary>
	[Property, Feature( "Collision" )]
	public ParticleFloat Bounce { get; set; } = 1.0f;

	/// <summary>
	/// The friction factor applied to particles upon collision.
	/// </summary>
	[Property, Feature( "Collision" )]
	public ParticleFloat Friction { get; set; } = 1.0f;

	/// <summary>
	/// The bumpiness factor applied to particles upon collision.
	/// </summary>
	[Property, Feature( "Collision" )]
	public ParticleFloat Bumpiness { get; set; } = 0.0f;

	/// <summary>
	/// The strength of the push force applied to particles upon collision.
	/// </summary>
	[Property, Feature( "Collision" )]
	public ParticleFloat PushStrength { get; set; } = 0.0f;

	/// <summary>
	/// Enables or disables the use of a sheet sequence for particles.
	/// </summary>
	[Title( "Sheet" )]
	[Property, FeatureEnabled( "SheetSequence", Icon = "apps" )]
	public bool SheetSequence { get; set; }

	/// <summary>
	/// Which sequence to use.
	/// </summary>
	[Property, Feature( "SheetSequence" )]
	public ParticleFloat SequenceId { get; set; } = 0.0f;

	/// <summary>
	/// Allows control of the sequence time, which spans from 0 to 1 for one loop.
	/// </summary>
	[Property, Feature( "SheetSequence" ), Range( 0, 1 )]
	public ParticleFloat SequenceTime { get; set; } = 1.0f;

	/// <summary>
	/// Increment the sequence time by this much.
	/// </summary>
	[Property, Feature( "SheetSequence" )]
	public ParticleFloat SequenceSpeed { get; set; } = 1.0f;

	/// <summary>
	/// When enabled, snap to the nearest whole frame instead of blending between frames.
	/// </summary>
	[Property, Feature( "SheetSequence" ), Title( "Snap To Frame" )]
	public bool SnapToFrame { get; set; } = false;

	/// <summary>
	/// Scale the sequence speed by the particle's lifetime, so at a <see cref="SequenceSpeed"/> of 1
	/// a non-looping sequence finishes exactly as the particle dies, however long it lives.
	/// </summary>
	[Property, Feature( "SheetSequence" ), Title( "Fit To Lifetime" )]
	public bool SequenceFitToLifetime { get; set; } = false;

	/// <summary>
	/// Enables or disables the use of prefabs for particles.
	/// </summary>
	[Property, FeatureEnabled( "Prefab", Icon = "widgets", Description = "Attach a prefab to a particle" )]
	public bool UsePrefabFeature { get; set; } = false;

	/// <summary>
	/// Will choose a random prefab to spawn from this list.
	/// </summary>
	[Header( "Follower" )]
	[Property, Feature( "Prefab" )]
	public List<GameObject> FollowerPrefab { get; set; }

	/// <summary>
	/// If 1 then we'll always spawn a prefab. If 0.5 then we'll spawn a prefab 50% of the time.
	/// </summary>
	[Property, Feature( "Prefab" ), Title( "Spawn Chance" )]
	public ParticleFloat FollowerPrefabChance { get; set; } = 1;

	/// <summary>
	/// When true the prefab will be destroyed at the end of the particle's life.
	/// </summary>
	[Property, Feature( "Prefab" ), Title( "Kill on death" )]
	public bool FollowerPrefabKill { get; set; } = true;

	/// <summary>
	/// Will choose a random prefab to spawn from this list.
	/// </summary>
	[Header( "On Collision" )]
	[Property, Feature( "Prefab" )]
	public List<GameObject> CollisionPrefab { get; set; }

	/// <summary>
	/// When true the collision prefab will be aligned with the surface it collides with.
	/// </summary>
	[Property, Feature( "Prefab" ), Title( "Align With Surface" )]
	public bool CollisionPrefabAlign { get; set; }

	/// <summary>
	/// We will by default align to the particle's angle, but we can also randomize that.
	/// </summary>
	[Property, Feature( "Prefab" ), Title( "Rotation" ), ShowIf( "CollisionPrefabAlign", true )]
	public ParticleFloat CollisionPrefabRotation { get; set; }

	/// <summary>
	/// If 1 then we'll always spawn a prefab. If 0.5 then we'll spawn a prefab 50% of the time.
	/// </summary>
	[Property, Feature( "Prefab" ), Title( "Spawn Chance" )]
	public ParticleFloat CollisionPrefabChance { get; set; } = 1;

	/// <summary>
	/// Called any time a particle is destroyed.
	/// </summary>
	[Property, Header( "Actions" )]
	public Action<Particle> OnParticleDestroyed { get; set; }

	/// <summary>
	/// Called any time a particle is created.
	/// </summary>
	[Property]
	public Action<Particle> OnParticleCreated { get; set; }

	// Keep renderer and controller subscriptions separate from the serialized callback properties.
	internal event Action<Particle> ParticleCreated;
	internal event Action<Particle> ParticleDestroyed;

	/// <summary>
	/// Active particles in the effect.
	/// Active particles are those currently being simulated and rendered.
	/// </summary>
	public List<Particle> Particles { get; } = new List<Particle>();

	/// <summary>
	/// Delayed particles in the effect.
	/// Delayed particles are those that have been emitted but are waiting to be activated based on their start delay.
	/// </summary>
	public List<Particle> DelayedParticles { get; } = new List<Particle>();

	/// <summary>
	/// The total number of particles in the effect, including both active and delayed particles.
	/// </summary>
	public int ParticleCount => Particles.Count + DelayedParticles.Count;

	/// <summary>
	/// Whether the particle effect has reached its maximum capacity.
	/// This is determined by comparing the total particle count to the <see cref="MaxParticles"/> property.
	/// </summary>
	public bool IsFull => ParticleCount >= MaxParticles;

	/// <summary>
	/// Whether the particle simulation is currently paused.
	/// When paused, particles will not update their positions, velocities, or other properties.
	/// </summary>
	[JsonIgnore]
	public bool Paused { get; set; }

	Transform lastTransform;

	// The skinned models our live particles are following, ref-counted so PreStep knows exactly which
	// snapshots to prime and when nobody needs them anymore. Empty == nothing follows a bone == zero cost.
	// The bone transforms live on each renderer's shared snapshot; particles hold their own handle + index.
	// Null until the first particle follows a bone.
	Dictionary<SkinnedModelRenderer, int> _boneTargets;

	// Main thread only: particles flagged IsDead during the parallel update, released in PostStep.
	List<(Particle particle, uint generation)> _deadParticles;

	/// <summary>
	/// Called before the particles are stepped.
	/// This allows custom logic to be executed before the simulation advances.
	/// </summary>
	public Action<float> OnPreStep { get; set; }

	/// <summary>
	/// Called after the particles are stepped.
	/// This allows custom logic to be executed after the simulation advances.
	/// </summary>
	public Action<float> OnPostStep { get; set; }

	/// <summary>
	/// Called after each particle is stepped.
	/// This provides an opportunity to modify individual particles during the simulation.
	/// </summary>
	public Action<Particle, float> OnStep { get; set; }

	/// <summary>
	/// The bounding box that encompasses all active particles.
	/// This is useful for determining the spatial extent of the particle effect.
	/// </summary>
	public BBox ParticleBounds { get; internal set; }

	/// <summary>
	/// The size of the largest particle in the effect.
	/// This is determined by the maximum scale of any particle along its x, y, or z axis.
	/// </summary>
	public float MaxParticleSize { get; internal set; }

	Color ITintable.Color { get => Tint; set => Tint = value; }

	// Editor-only follower/collision prefabs to clean up in Clear(). Null until the first one spawns.
	List<GameObject> _spawnedGameObjects;

	public enum SimulationSpace
	{
		/// <summary>
		/// Forces are applied in world space, independent of the emitter's position or rotation.
		/// </summary>
		World,

		/// <summary>
		/// Forces are applied in local space, relative to the emitter's position and rotation.
		/// </summary>
		Local
	}

	bool isWarmed;

	protected override void OnEnabled()
	{
		base.OnEnabled();

		isWarmed = false;
		lastTransform = WorldTransform;
	}

	protected override void OnDisabled()
	{
		Clear();
	}

	public void Clear()
	{
		// Callbacks can terminate other particles from the snapshot.
		foreach ( var p in Particles.ToArray() )
		{
			if ( Particles.Contains( p ) )
				Terminate( p );
		}

		Particles.Clear();
		DelayedParticles.Clear();
		_delayedSpaces?.Clear();
		_boneTargets?.Clear();

		if ( _spawnedGameObjects is not null )
		{
			foreach ( var go in _spawnedGameObjects )
			{
				if ( !go.IsValid() ) continue;
				go.Destroy();
			}
			_spawnedGameObjects.Clear();
		}
	}

	public void ResetEmitters()
	{
		Components.ExecuteEnabledInSelfAndDescendants<ParticleEmitter>( e => e.ResetEmitter() );
	}

	long _maxDistance;
	long _maxSize;
	float _timeDelta;
	SceneTrace _trace;
	bool _parentMoved;
	Transform _worldTx;
	Vector3 _worldForce;
	bool _spin;

	internal void UpdateParticle( int index )
	{
		var p = Particles[index];

		// Re-evaluate each step to support live edits and frame-based randomness.
		p.DeathTime = p.BornTime + Lifetime.Evaluate( p.Rand( 155, 100 ), p.Rand( 145, 100 ) );

		float delta = MathX.Remap( p.BornTime + p.Age, p.BornTime, p.DeathTime );
		p.LifeDelta = delta;

		var timeScale = PerParticleTimeScale.Evaluate( p, 3355 ) * _timeDelta * p.TimeScale;
		var frame = p.Frame;

		p.Age += timeScale;
		p.Frame++;

		// delay - not spawned yet (BornTime is in the future)
		if ( p.LifeDelta < 0 )
			return;

		var damping = Damping.Evaluate( p, 8234 );
		var forceScale = ForceScale.Evaluate( p, 7723 );
		var localSpace = LocalSpace.Evaluate( p, 254, LocalSpaceRandomLine ).Clamp( 0, 1 );

		var appliedBoneSpace = false;

		// Ask the particle's target renderer how this bone moved (lock-free; its snapshot was primed in
		// PreStep). A false return - dead target, no snapshot, or an out-of-range index - falls through to
		// emitter-space local movement.
		if ( p.AttachTarget.IsValid() && p.AttachBoneIndex >= 0 && frame > 0 && !localSpace.AlmostEqual( 0.0f )
			&& p.AttachTarget.TryGetSnapshotBone( p.AttachBoneIndex, out var lastBoneTx, out var boneTx ) )
		{
			ApplyLocalSpaceMovement( ref p, localSpace, lastBoneTx, boneTx );
			appliedBoneSpace = true;
		}

		// Fall back to emitter-space local movement when there's no bone to follow (or the bone index
		// is out of range for the resolved skeleton) - otherwise these particles would get no local-space
		// correction at all.
		if ( !appliedBoneSpace && _parentMoved && frame > 0 && !localSpace.AlmostEqual( 0.0f ) )
		{
			ApplyLocalSpaceMovement( ref p, localSpace, lastTransform, _worldTx );
		}

		p.ApplyDamping( damping * timeScale );

		OnStep?.Invoke( p, p.LifeDelta );

		if ( Force && forceScale != 0.0f )
		{
			if ( !ForceDirection.IsNearlyZero() )
			{
				p.Velocity += forceScale * (ForceSpace == SimulationSpace.Local ? _worldForce : ForceDirection) * timeScale;
			}

			if ( !OrbitalForce.IsNearlyZero() )
			{
				var force = OrbitalForce.Evaluate( delta, p.Rand( 8363 ), p.Rand( 5216 ), p.Rand( 2323 ) );
				var localOffset = (_worldTx.Position - p.Position).Normal;
				var rotatedOffset = localOffset.RotateAround( 0, new Angles( force ) );
				var rotDelta = localOffset - rotatedOffset;

				p.Velocity += forceScale * rotDelta * timeScale;
			}

			if ( !OrbitalPull.IsNearlyZero() )
			{
				var localOffset = (_worldTx.Position - p.Position) / 100.0f;
				p.Velocity += forceScale * localOffset * timeScale * OrbitalPull.Evaluate( delta, p.Rand( 4333 ) );
			}
		}

		// Apply constant movement
		if ( !ConstantMovement.IsNearlyZero() )
		{
			var constantMovement = ConstantMovement.Evaluate( p, 4395 ) * _timeDelta;
			p.Position += constantMovement.LerpTo( _worldTx.NormalToWorld( constantMovement ) * constantMovement.Length, localSpace );
		}

		if ( Collision )
		{
			var bounce = Bounce.Evaluate( p, 3478 );
			var friction = Friction.Evaluate( p, 7579 );
			var bumpiness = Bumpiness.Evaluate( p, 2380 );
			var push = PushStrength.Evaluate( p, 5281 );
			var die = DieOnCollisionChance.Evaluate( p, 4582 ) > ParticleRandom.Shared.Float( 0, 1 );
			var radius = MathF.Max( 0.01f, CollisionRadius );

			if ( Scene.IsEditor ) push = 0;

			var hitTime = Time.Now - p.HitTime;

			var collided = p.MoveWithCollision( bounce, friction, bumpiness, push, die, timeScale, radius, _trace, push != 0 ? LazyInitializer.EnsureInitialized( ref _deferredForces ) : null );

			if ( collided && hitTime > 0.3f && UsePrefabFeature && CollisionPrefabChance.Evaluate( delta, ParticleRandom.Shared.Float( 0, 1 ) ) > ParticleRandom.Shared.Float( 0, 1 ) )
			{
				var prefabSource = ParticleRandom.Shared.FromList( CollisionPrefab );
				if ( prefabSource is not null )
				{
					Rotation angle = p.Angles;
					Vector3 position = p.Position;

					if ( CollisionPrefabAlign )
					{
						angle = Rotation.LookAt( p.HitNormal, p.Angles.Forward );

						var rot = CollisionPrefabRotation.Evaluate( delta, ParticleRandom.Shared.Float( 0, 1 ) );
						angle = Rotation.FromYaw( rot ) * angle;

						position = p.HitPos;
					}

					// Queue the collision prefabs to spawn on the main thread
					LazyInitializer.EnsureInitialized( ref _collisionPrefabs ).Add( new( prefabSource, position, angle ) );
				}
			}
		}
		else
		{
			p.Position += p.Velocity * timeScale;
		}

		if ( ApplyColor )
		{
			var brightness = Brightness.Evaluate( p, 4626 );

			p.Color = Tint * Gradient.Evaluate( p, 8752 ); // TODO, gradient, between two gradients etc
			p.Color *= new Color( brightness, 1.0f );
		}

		if ( ApplyAlpha )
		{
			p.Alpha = Alpha.Evaluate( p, 8525 );
		}

		if ( ApplyShape )
		{
			p.Size = p.StartScale * Scale.Evaluate( p, 6211 );

			var aspect = Stretch.Evaluate( p, 62415 );
			if ( aspect < 0 )
			{
				p.Size.x *= aspect.Remap( 0, -1, 1, 2, false );
			}
			else if ( aspect > 0 )
			{
				p.Size.y *= aspect.Remap( 0, 1, 1, 2, false );
			}
		}

		if ( ApplyRotation )
		{
			if ( _spin )
			{
				var spin = AngularVelocity.Evaluate( p, 6283 ) * timeScale;
				p.StartAngles += new Angles( spin.x, spin.y, spin.z );
			}

			p.Angles.pitch = p.StartAngles.pitch + Pitch.Evaluate( p, 2363 );
			p.Angles.yaw = p.StartAngles.yaw + Yaw.Evaluate( p, 8762 );
			p.Angles.roll = p.StartAngles.roll + Roll.Evaluate( p, 3675 );
		}

		if ( SheetSequence )
		{
			p.SequenceTime.x = SequenceTime.Evaluate( p, 7234 );

			var sequenceSpeed = SequenceSpeed.Evaluate( p, 1351 ) * timeScale;

			// LifeTimeRemaining is DeathTime - BornTime, the particle's total lifetime
			if ( SequenceFitToLifetime && p.LifeTimeRemaining > 0.0f )
				sequenceSpeed /= p.LifeTimeRemaining;

			p.SequenceTime.y += sequenceSpeed;
			p.Sequence = (int)SequenceId.Evaluate( p, 1051 );
		}

		if ( p.IsDead || delta >= 1.0f )
		{
			p.IsDead = true;

			if ( p.hasUpdated )
			{
				p.hasUpdated = false;
				p.OnDisabled();
			}

			return;
		}

		if ( !p.hasUpdated )
		{
			p.hasUpdated = true;
			p.OnEnabled();
		}

		p.OnUpdate( delta );

		if ( p.Follower.IsValid() )
		{
			p.Follower.WorldTransform = new Transform( p.Position, p.Angles, p.Follower.WorldScale );
		}

		InterlockedMax( ref _maxDistance, (long)Vector3.DistanceBetween( _worldTx.Position, p.Position ) );
		InterlockedMax( ref _maxSize, (long)float.Max( p.Size.x, p.Size.y ) );
	}

	/// <summary>
	/// Raises <paramref name="target"/> to <paramref name="value"/> if it's larger, safe across worker threads.
	/// </summary>
	internal static void InterlockedMax( ref long target, long value )
	{
		var current = Volatile.Read( ref target );
		while ( current < value )
		{
			var previous = Interlocked.CompareExchange( ref target, value, current );
			if ( previous == current )
				return;

			current = previous;
		}
	}

	public void Step( float timeDelta )
	{
		PreStep( timeDelta );

		JobDispatcher.For( Particles.Count, this, static ( effect, i ) => effect.UpdateParticle( i ) );
		PostStep();
	}

	internal readonly record struct ParticleWork( ParticleEffect effect, int startIndex, int endIndex );

	internal void CollectWork( List<ParticleWork> work )
	{
		int count = Particles.Count;
		int chunkSize = 16;

		for ( int i = 0; i < count; i += chunkSize )
		{
			work.Add( new ParticleWork( this, i, Math.Min( i + chunkSize, count ) ) );
		}
	}

	internal void TryPreWarm()
	{
		if ( isWarmed ) return;

		isWarmed = true;

		float timeStep = 0.2f;
		if ( PreWarm < timeStep ) timeStep = PreWarm;

		for ( float i = 0; i < PreWarm; i += timeStep )
		{
			Step( timeStep );
		}
	}

	/// <summary>Adjusts a simulation step after time scaling, before emission and particle updates.</summary>
	protected virtual float GetSimulationDelta( float delta ) => delta;

	internal void PreStep( float timeDelta )
	{
		_maxDistance = 15;
		_maxSize = 1;
		_timeDelta = Paused ? 0.0f : GetSimulationDelta( timeDelta * TimeScale );
		_spin = !AngularVelocity.IsNearlyZero();

		PrimeBoneTargets();

		OnPreStep?.Invoke( _timeDelta );

		// Snapshot the transform after OnPreStep, which can move the effect before emitting at the new position.
		// Particle updates and the next step's movement delta must both use this same transform.
		_worldTx = WorldTransform;

		if ( ForceSpace == SimulationSpace.Local )
			_worldForce = _worldTx.Rotation * ForceDirection;

		Transform deltaTransform = _worldTx.ToLocal( lastTransform );
		_parentMoved = deltaTransform != global::Transform.Zero;

		_trace = Scene.Trace.WithoutTags( CollisionIgnore );

		RunDelayedParticles();
	}

	internal void PostStep()
	{
		// Callbacks and follower destruction can inspect or mutate Particles while a particle is released.
		// Keep the old per-particle removal order in that case; otherwise compact in one pass.
		bool needsIndividualRemoval = OnParticleDestroyed is not null || ParticleDestroyed is not null;
		foreach ( var p in Particles )
		{
			if ( !p.IsDead ) continue;
			(_deadParticles ??= new()).Add( (p, p.Generation) );
			needsIndividualRemoval |= p.hasUpdated || p.Follower.IsValid();
		}

		if ( _deadParticles is { Count: > 0 } deadParticles )
		{
			// A callback can recursively step this effect; give that step its own buffer.
			_deadParticles = null;
			try
			{
				if ( needsIndividualRemoval )
				{
					foreach ( var (p, generation) in deadParticles )
					{
						// A callback may have already terminated and even reused this particle.
						if ( p.Generation == generation && p.IsDead && !p.IsReleased )
							Terminate( p );
					}
				}
				else
				{
					int write = 0;
					for ( int read = 0; read < Particles.Count; read++ )
					{
						var p = Particles[read];
						if ( !p.IsDead ) Particles[write++] = p;
					}
					Particles.RemoveRange( write, Particles.Count - write );
					foreach ( var (p, _) in deadParticles )
						ReleaseParticle( p );
				}
			}
			finally
			{
				deadParticles.Clear();
				_deadParticles ??= deadParticles;
			}
		}

		ParticleBounds = BBox.FromPositionAndSize( _worldTx.Position, _maxDistance * 2.0f );
		MaxParticleSize = _maxSize;

		OnPostStep?.Invoke( _timeDelta );

		// Remember the transform this step simulated in, not the current one. Another effect's parallel
		// update can move us mid-frame (follower prefabs), and that movement must still be seen next step.
		lastTransform = _worldTx;
	}

	[Obsolete( "Pass in a delta" )]
	public Particle Emit( Vector3 position )
	{
		return Emit( position, ParticleRandom.Shared.Float( 0, 1 ) );
	}

	void RunDelayedParticles()
	{
		if ( DelayedParticles.Count == 0 )
		{
			_delayedSpaces?.Clear();
			return;
		}

		var effectTx = WorldTransform;

		for ( int i = DelayedParticles.Count - 1; i >= 0; i-- )
		{
			var p = DelayedParticles[i];

			FollowWhileDelayed( p, effectTx );

			if ( p.BornTime > Time.Now ) continue;

			Particles.Add( p );
			DelayedParticles.RemoveAt( i );
			_delayedSpaces?.Remove( p );

			SceneMetrics.ParticlesCreated++;
			NotifyParticleCreated( p );
		}

		PruneDelayedSpaces();
	}

	void PruneDelayedSpaces()
	{
		if ( _delayedSpaces is not { } spaces || spaces.Count <= DelayedParticles.Count ) return;

		var pending = _pendingScratch ??= new( ReferenceEqualityComparer.Instance );
		foreach ( var p in DelayedParticles )
			pending.Add( p );

		foreach ( var p in spaces.Keys )
		{
			if ( !pending.Contains( p ) )
				spaces.Remove( p );
		}

		pending.Clear();
	}

	readonly record struct ParticleCollisionPrefab( GameObject prefabSource, Vector3 position, Rotation rotation );
	// Filled from the parallel update; created on first use so idle effects carry no bags.
	ConcurrentBag<ParticleCollisionPrefab> _collisionPrefabs;

	internal readonly record struct DeferredParticleForce( PhysicsBody body, Vector3 position, Vector3 force );
	ConcurrentBag<DeferredParticleForce> _deferredForces;

	internal void SpawnDeferredParticleCollisionPrefabs()
	{
		if ( _collisionPrefabs is null || _collisionPrefabs.IsEmpty )
			return;

		foreach ( var collision in _collisionPrefabs )
		{
			if ( !collision.prefabSource.IsValid() )
				continue;

			var go = collision.prefabSource.Clone( collision.position, collision.rotation );
			go.Flags |= GameObjectFlags.Absolute | GameObjectFlags.Hidden | GameObjectFlags.NotSaved;

			if ( Scene.IsEditor )
			{
				(_spawnedGameObjects ??= new()).Add( go );
			}
		}

		_collisionPrefabs.Clear();
	}

	internal void ApplyDeferredParticleForces()
	{
		if ( _deferredForces is null || _deferredForces.IsEmpty )
			return;

		foreach ( var force in _deferredForces )
		{
			if ( force.body is not null && force.body.IsValid() )
			{
				force.body.ApplyForceAt( force.position, force.force );
			}
		}

		_deferredForces.Clear();
	}

	void AddBoneTarget( SkinnedModelRenderer target )
	{
		_boneTargets ??= new();
		_boneTargets.TryGetValue( target, out var count );
		_boneTargets[target] = count + 1;
	}

	void ReleaseBoneTarget( SkinnedModelRenderer target )
	{
		if ( _boneTargets is null || !_boneTargets.TryGetValue( target, out var count ) )
			return;

		if ( count <= 1 )
			_boneTargets.Remove( target );
		else
			_boneTargets[target] = count - 1;
	}

	/// <summary>
	/// Prime the bone snapshot of every skinned model our particles are following, on the main thread, so the
	/// parallel particle update can read them lock-free. Runs serially in <see cref="PreStep"/>; does nothing
	/// when nothing is following a bone.
	/// </summary>
	void PrimeBoneTargets()
	{
		if ( _boneTargets is null )
			return;

		foreach ( var target in _boneTargets.Keys )
		{
			target.EnsureBoneSnapshot();
		}
	}

	/// <summary>
	/// Random token for <see cref="LocalSpace"/>, shared by active and delayed particles.
	/// </summary>
	const int LocalSpaceRandomLine = 572;

	Dictionary<Particle, DelayedSpace> _delayedSpaces;
	HashSet<Particle> _pendingScratch;

	struct DelayedSpace
	{
		public Transform Effect;
		public Transform Bone;
		public bool InBone;
	}

	/// <summary>
	/// Move a delayed particle with its bone, or its effect if the bone can't be read.
	/// </summary>
	void FollowWhileDelayed( Particle p, in Transform effectTx )
	{
		var spaces = _delayedSpaces ??= new( ReferenceEqualityComparer.Instance );
		ref var space = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( spaces, p, out bool tracked );
		if ( !tracked ) space.Effect = effectTx;

		Transform boneTx = default;
		var boneReadable = p.AttachTarget.IsValid() && p.AttachBoneIndex >= 0
			&& p.AttachTarget.TryGetSnapshotBone( p.AttachBoneIndex, out _, out boneTx );

		if ( boneReadable && space.InBone )
		{
			FollowDelayedSpace( p, ref space.Bone, boneTx );
			space.Effect = effectTx;
		}
		else
		{
			FollowDelayedSpace( p, ref space.Effect, effectTx );
			if ( boneReadable ) space.Bone = boneTx;
		}

		space.InBone = boneReadable;
	}

	void FollowDelayedSpace( Particle p, ref Transform lastTx, in Transform worldTx )
	{
		if ( lastTx == worldTx ) return;

		var localSpace = LocalSpace.Evaluate( p, 254, LocalSpaceRandomLine ).Clamp( 0, 1 );
		if ( !localSpace.AlmostEqual( 0.0f ) )
			ApplyLocalSpaceMovement( ref p, localSpace, lastTx, worldTx );

		lastTx = worldTx;
	}

	/// <summary>
	/// Transport a particle from <paramref name="lastTx"/> into <paramref name="worldTx"/> (a frame's old to
	/// new transform) and lerp toward it by <paramref name="localSpace"/>, so it follows that frame's movement.
	/// </summary>
	static void ApplyLocalSpaceMovement( ref Particle p, float localSpace, in Transform lastTx, in Transform worldTx )
	{
		var localPos = lastTx.PointToLocal( p.Position );
		var worldPos = worldTx.PointToWorld( localPos );

		var localVelocity = lastTx.NormalToLocal( p.Velocity.Normal );
		var worldVelocity = worldTx.NormalToWorld( localVelocity ) * p.Velocity.Length;

		p.Position = p.Position.LerpTo( worldPos, localSpace );
		p.Velocity = p.Velocity.LerpTo( worldVelocity, localSpace );
	}

	/// <summary>
	/// Emit a particle at the given position.
	/// </summary>
	/// <param name="position">The position in which to spawn the particle</param>
	/// <param name="delta">The time delta of the spawn. The first spawned particle is 0, the last spawned particle is 1. This is used to evaluate the spawn particles like lifetime and delay.</param>
	/// <returns>A particle, will never be null. It's up to you to obey max particles.</returns>
	public Particle Emit( Vector3 position, float delta )
	{
		return Emit( position, delta, null, -1 );
	}

	/// <summary>
	/// Emit a particle at the given position.
	/// </summary>
	/// <param name="position">The position in which to spawn the particle</param>
	/// <param name="delta">The time delta of the spawn. The first spawned particle is 0, the last spawned particle is 1. This is used to evaluate the spawn particles like lifetime and delay.</param>
	/// <param name="boneIndex">When >= 0, local space simulation will follow this bone on <paramref name="attachTarget"/>.</param>
	/// <param name="attachTarget">The skinned model whose bone (<paramref name="boneIndex"/>) the particle should follow.</param>
	/// <returns>A particle, will never be null. It's up to you to obey max particles.</returns>
	public Particle Emit( Vector3 position, float delta, SkinnedModelRenderer attachTarget, int boneIndex )
	{
		var localSpace = LocalSpace.Evaluate( 0, 254 ).Clamp( 0, 1 );
		var delay = StartDelay.Evaluate( delta, ParticleRandom.Shared.Float() );

		var p = Particle.Create( Scene?.ParticlePool );
		p.Effect = this;

		p.Position = position;
		p.StartPosition = position;
		p.Radius = 1.0f;
		p.AttachBoneIndex = boneIndex;
		p.Velocity = ParticleRandom.Shared.VectorInSphere().Normal * StartVelocity.Evaluate( delta, ParticleRandom.Shared.Float() );

		// Read the bone's transform straight off the renderer's snapshot - no per-frame target resolution.
		// Falls back to the emitter transform when there's no bone target.
		var spaceTx = WorldTransform;
		var inBone = false;
		if ( boneIndex >= 0 && attachTarget.IsValid() )
		{
			p.AttachTarget = attachTarget;
			AddBoneTarget( attachTarget );

			// Prime now (main thread) so the read below and this frame's update see a valid snapshot.
			attachTarget.EnsureBoneSnapshot();
			if ( attachTarget.TryGetSnapshotBone( boneIndex, out _, out var boneTx ) )
			{
				spaceTx = boneTx;
				inBone = true;
			}
		}

		var initialVelocity = InitialVelocity.Evaluate( delta, ParticleRandom.Shared.Float(), ParticleRandom.Shared.Float(), ParticleRandom.Shared.Float() );
		p.Velocity += initialVelocity.LerpTo( spaceTx.NormalToWorld( initialVelocity ) * initialVelocity.Length, localSpace );

		if ( ApplyRotation )
		{
			p.StartAngles.pitch = InitialPitch.Evaluate( delta, ParticleRandom.Shared.Float() );
			p.StartAngles.yaw = InitialYaw.Evaluate( delta, ParticleRandom.Shared.Float() );
			p.StartAngles.roll = InitialRoll.Evaluate( delta, ParticleRandom.Shared.Float() );
			p.Angles = p.StartAngles;
		}

		if ( ApplyShape )
		{
			p.StartScale = InitialScale.Evaluate( delta, ParticleRandom.Shared.Float() );
			p.Size = p.StartScale;
		}

		p.BornTime += delay;
		p.DeathTime = p.BornTime + Lifetime.Evaluate( delta, p.Rand( 145, 100 ) );

		if ( UsePrefabFeature && FollowerPrefabChance.Evaluate( delta, ParticleRandom.Shared.Float( 0, 1 ) ) > ParticleRandom.Shared.Float() )
		{
			var prefabSource = ParticleRandom.Shared.FromList( FollowerPrefab );
			if ( prefabSource.IsValid() )
			{
				p.Follower = prefabSource.Clone( position, p.Angles );
				p.Follower.Flags |= GameObjectFlags.Absolute | GameObjectFlags.Hidden | GameObjectFlags.NotSaved;

				if ( Scene.IsEditor )
				{
					(_spawnedGameObjects ??= new()).Add( p.Follower );
				}
			}
		}

		if ( delay > 0 )
		{
			p.LifeDelta = 0;
			(_delayedSpaces ??= new( ReferenceEqualityComparer.Instance ))[p] = new DelayedSpace
			{
				Effect = WorldTransform,
				Bone = spaceTx,
				InBone = inBone
			};
			DelayedParticles.Add( p );
		}
		else
		{
			Particles.Add( p );
			SceneMetrics.ParticlesCreated++;
			NotifyParticleCreated( p );
		}

		return p;
	}

	void NotifyParticleCreated( Particle particle ) => NotifyParticleCallbacks( particle, OnParticleCreated, ParticleCreated );

	static void NotifyParticleCallbacks( Particle particle, Action<Particle> callback, Action<Particle> listeners )
	{
		if ( callback is not null ) InvokeParticleCallback( callback, particle );
		if ( listeners is not null ) InvokeParticleCallback( listeners, particle );
	}

	static void InvokeParticleCallback( Action<Particle> callback, Particle particle )
	{
		try
		{
			callback( particle );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e );
		}
	}

	public void Terminate( Particle p )
	{
		if ( ReleaseParticle( p ) )
			Particles.Remove( p );
	}

	/// <summary>
	/// Tear down a particle that is leaving the effect and return it to the pool. Does not touch <see cref="Particles"/>.
	/// </summary>
	bool ReleaseParticle( Particle p )
	{
		if ( p.IsReleased ) return false;
		p.IsReleased = true;

		// Release by reference, not IsValid() - a destroyed renderer is still a valid dictionary key, so the
		// ref-count stays balanced.
		if ( p.AttachTarget is not null )
			ReleaseBoneTarget( p.AttachTarget );

		if ( p.hasUpdated )
		{
			p.hasUpdated = false;
			p.OnDisabled();
		}

		if ( p.Follower.IsValid() )
		{
			// If they have a TemporaryEffect then we will trust that to destroy
			if ( p.Follower.GetComponent<TemporaryEffect>() is { } te )
			{
				// but disable the looping effects so it doesn't live forever!
				ITemporaryEffect.DisableLoopingEffects( p.Follower );
			}
			else
			{
				p.Follower.Destroy();
			}

			p.Follower = null;
		}

		NotifyParticleCallbacks( p, OnParticleDestroyed, ParticleDestroyed );

		if ( Scene?.ParticlePool is { Count: < 4096 } pool )
			pool.Enqueue( p );

		SceneMetrics.ParticlesDestroyed++;
		return true;
	}

	internal void OnControllerDisabled( Component c )
	{
		foreach ( var p in Particles )
		{
			p.DisableListenersForComponent( c );
		}
	}

	/// <summary>
	/// Should return true if we have active particles
	/// </summary>
	bool Component.ITemporaryEffect.IsActive => ParticleCount > 0;

}
