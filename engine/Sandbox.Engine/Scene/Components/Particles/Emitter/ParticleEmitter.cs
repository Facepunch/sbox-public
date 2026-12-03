namespace Sandbox;

/// <summary>
/// Creates particles. Should be attached to a <see cref="ParticleEffect"/>.
/// </summary>
public abstract class ParticleEmitter : Component, Component.ExecuteInEditor, Component.ITemporaryEffect
{
	/// <summary>
	/// Whether the emitter should restart after finishing
	/// </summary>
	[Property, Group( "Emitter" )] public bool Loop { get; set; } = true;

	/// <summary>
	/// Whether to destroy the GameObject when the emitter finishes (only applies when Loop is false)
	/// </summary>
	[Property, Group( "Emitter" )] public bool DestroyOnEnd { get; set; } = false;

	/// <summary>
	/// How long the emitter should run for, after the Delay
	/// </summary>
	[Property, Group( "Emitter" )] public ParticleFloat Duration { get; set; } = 10.0f;

	/// <summary>
	/// How many seconds to wait before the emitter starts
	/// </summary>
	[Property, Group( "Emitter" )] public ParticleFloat Delay { get; set; } = 0.0f;

	/// <summary>
	/// How many particles to emit, in a burst
	/// </summary>
	[Property, Range( 0, 1000 ), Group( "Emitter" ), Title( "Initial Burst" )] public ParticleFloat Burst { get; set; } = 100.0f;

	/// <summary>
	/// How many particles to emit over time
	/// </summary>
	[Property, Range( 0, 1000 ), Group( "Emitter" )] public ParticleFloat Rate { get; set; } = 0.0f;

	/// <summary>
	/// How many particles to emit per 100 units moved
	/// </summary>
	[Property, Range( 0, 1000 ), Group( "Emitter" )] public ParticleFloat RateOverDistance { get; set; } = 0.0f;

	/// <summary>
	/// Normalized progress through the emission window. During rate emission, each particle samples its own progress.
	/// </summary>
	public float Delta { get; private set; }


	/// <summary>
	/// True if we're doing a burst
	/// </summary>
	public bool IsBursting { get; private set; }

	/// <summary>
	/// 0-1, a random number to be used for this loop of the emitter
	/// </summary>
	public float EmitRandom { get; private set; }

	/// <summary>
	/// The evaluated duration value for this emitter instance, computed from the Duration property
	/// </summary>
	public float EvaluatedDuration { get; private set; }

	/// <summary>
	/// The evaluated delay value for this emitter instance, computed from the Delay property
	/// </summary>
	public float EvaluatedDelay { get; private set; }

	public float time;
	float emitted;
	bool burstPending;
	bool suspended;
	float evaluatedBurst;
	protected float evaluatedRateOverDistance;

	ParticleEffect target;

	protected override void OnEnabled()
	{
		suspended = false;

		ResetEmitter();

		target = Components.GetInAncestorsOrSelf<ParticleEffect>();
		if ( target is not null )
		{
			target.OnPreStep += OnParticleStep;
		}
		else
		{
			Log.Warning( $"No particle effect found for {this}" );
		}

		lastPos = null;
	}

	protected override void OnDisabled()
	{
		base.OnDisabled();

		if ( target is not null )
		{
			target.OnPreStep -= OnParticleStep;
		}

		target = null;
	}

	public void ResetEmitter()
	{
		emitted = 0;
		time = 0;
		EmitRandom = ParticleRandom.Shared.Float( 0, 1 );
		burstPending = true;

		EvaluatedDuration = Duration.Evaluate( 0, ParticleRandom.Shared.Float( 0, 1 ) );
		EvaluatedDelay = Delay.Evaluate( 0, ParticleRandom.Shared.Float( 0, 1 ) );
		evaluatedBurst = Burst.Evaluate( 0, ParticleRandom.Shared.Float( 0, 1 ) );
	}

	bool IsStarted => time - EvaluatedDelay >= 0;
	bool IsFinished => !burstPending && time > (EvaluatedDuration + EvaluatedDelay);

	void OnParticleStep( float delta )
	{
		if ( !target.IsValid() ) return;
		if ( !target.Active ) return;
		if ( suspended ) return;

		var previousTime = time;
		time += delta;

		Delta = 0;

		// not started yet
		if ( !IsStarted )
			return;

		if ( IsFinished )
		{
			// The last step can cross the end of the emission window.
			if ( previousTime < EvaluatedDelay + EvaluatedDuration )
			{
				Delta = 1;
				EmitOverTime( previousTime, EvaluatedDuration );
			}

			if ( !Loop )
			{
				if ( DestroyOnEnd && !Scene.IsEditor && target.Particles.Count == 0 )
				{
					GameObject.Destroy();
				}

				return;
			}

			ResetEmitter();
			return;
		}

		if ( burstPending )
		{
			burstPending = false;
			var burstCount = GetBurstCount();
			if ( burstCount > 0 )
			{
				IsBursting = true;
				OnBurst();
				IsBursting = false;
			}
		}

		Delta = time.Remap( EvaluatedDelay, EvaluatedDuration + EvaluatedDelay, 0, 1 );

		evaluatedRateOverDistance = RateOverDistance.Evaluate( Delta, EmitRandom );
		if ( evaluatedRateOverDistance > 0 )
		{
			EmitOverDistance();
		}

		var runTime = time >= EvaluatedDelay + EvaluatedDuration ? EvaluatedDuration : time - EvaluatedDelay;
		EmitOverTime( previousTime, runTime );
	}

	void EmitOverTime( float previousTime, float runTime )
	{
		float targetEmission = MathF.Ceiling( GetRateCount() * runTime );
		if ( emitted >= targetEmission || target.IsFull ) return;

		// Sample spawn curves across the active part of this step, even when the
		// entire effect fits in one frame.
		var end = Delta;
		var start = previousTime.Remap( EvaluatedDelay, EvaluatedDelay + EvaluatedDuration, 0, 1 );
		var first = emitted;
		var count = MathF.Min( targetEmission - first, target.MaxParticles - target.ParticleCount );
		var spacing = (end - start) / count;
		while ( !target.IsFull && emitted < targetEmission )
		{
			emitted++;
			Delta = MathF.Min( start + (emitted - first) * spacing, end );
			Emit( target );
		}
		Delta = end;
	}

	public abstract bool Emit( ParticleEffect target );

	/// <summary>
	/// Allows child emitters to override how many particles are in a burst
	/// </summary>
	/// <returns></returns>
	protected virtual int GetBurstCount()
	{
		return (int)evaluatedBurst;
	}

	/// <summary>
	/// Allows child emitters to override how many particles are in a rate
	/// </summary>
	/// <returns></returns>
	protected virtual int GetRateCount()
	{
		return (int)Rate.Evaluate( Delta, EmitRandom );
	}

	protected virtual void OnBurst()
	{
		var burstCount = GetBurstCount();

		for ( int i = 0; i < burstCount; i++ )
		{
			if ( target.IsFull ) return;
			Delta = (float)i / (float)burstCount;
			Emit( target );
		}
	}

	Vector3? lastPos;
	float distanceTravelled;

	protected virtual void EmitOverDistance()
	{
		var pos = WorldPosition;

		if ( !lastPos.HasValue )
		{
			lastPos = pos;
			return;
		}

		var delta = (lastPos.Value - pos).Length;
		var particlePerUnit = 100.0f / evaluatedRateOverDistance;
		lastPos = pos;

		distanceTravelled += delta;

		while ( distanceTravelled > particlePerUnit )
		{
			distanceTravelled -= particlePerUnit;

			if ( !target.IsFull )
			{
				Emit( target );
			}
		}
	}

	/// <summary>
	/// Return true if we haven't finished emitting
	/// </summary>
	bool Component.ITemporaryEffect.IsActive
	{
		get
		{
			if ( suspended ) return false;
			if ( Loop ) return true;
			if ( burstPending ) return true;
			if ( !IsStarted ) return true;
			if ( IsFinished ) return false;
			if ( !target.IsValid() ) return false;

			return false;
		}
	}

	void ITemporaryEffect.DisableLooping()
	{
		// Only a looping emitter would live forever - a one-shot still gets to fire its burst and
		// die on its own. It may not even have started yet: an impact orphaned by its parent's
		// death (BecomeOrphan) is disabled before its first step, and suspending it there would
		// swallow the whole effect.
		if ( !Loop ) return;

		suspended = true;
	}
}
