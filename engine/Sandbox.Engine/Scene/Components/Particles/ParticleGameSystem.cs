namespace Sandbox;

/// <summary>
/// Ticks the physics in FrameStage.PhysicsStep
/// </summary>
[Expose]
sealed class ParticleGameSystem : GameObjectSystem
{
	static readonly ProfileScope CpuPrepare = new( "Particles.PrepareWork" );
	static readonly ProfileScope CpuSimulate = new( "Particles.SimulateAndWait" );
	static readonly ProfileScope CpuFinalize = new( "Particles.Finalize" );

	private List<ParticleEffect.ParticleWork> workList = new( 64 );

	// Reused so we don't re-enumerate Scene.GetAll (iterator allocs) three times per frame
	private readonly List<ParticleEffect> _effects = new();

	// The ones simulated in full this frame, all of them unless this is a dedicated server
	private readonly List<ParticleEffect> _simulated = new();

	public ParticleGameSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 0, UpdateParticles, "UpdateParticles" );
	}

	void UpdateParticles()
	{
		using var __ = PerformanceStats.Timings.Particles.Scope();

		_effects.Clear();
		Scene.GetAll( _effects );
		if ( _effects.Count == 0 ) return;

		var timeDelta = MathX.Clamp( Time.Delta, 0.0f, 1.0f / 30.0f );
		var realTimeDelta = MathX.Clamp( RealTime.Delta, 0.0f, 1.0f / 30.0f );

		workList.Clear();
		_simulated.Clear();

		using ( CpuPrepare.Start() )
		{
			foreach ( var p in _effects )
			{
				var delta = p.Timing switch
				{
					ParticleEffect.TimingMode.GameTime => timeDelta,
					ParticleEffect.TimingMode.RealTime => realTimeDelta,
					_ => timeDelta // default to GameTime
				};

				p.TryPreWarm();

				if ( Application.IsDedicatedServer && !p.HasGameplayEffects )
				{
					p.StepUnseen( delta );
					continue;
				}

				_simulated.Add( p );
				p.PreStep( delta );
				p.CollectWork( workList );
			}
		}

		// Work items are only 16 particles each, so threads claim many at a time: claiming one at a
		// time spends more on the shared counter than on the particles
		using ( CpuSimulate.Start() )
			JobDispatcher.For( workList.Count, this, static ( system, i ) => system.ProcessWork( system.workList[i] ) );

		using ( CpuFinalize.Start() )
		{
			foreach ( var p in _simulated )
			{
				p.SpawnDeferredParticleCollisionPrefabs();
				p.ApplyDeferredParticleForces();
				p.PostStep();
			}
		}

		workList.Clear();
		_effects.Clear();
		_simulated.Clear();
	}

	/// <summary>
	/// We process the particles in chunks, in parallel. We don't do one particle at a time because 
	/// it'd spend more time doing all the admin of giving them to threads than it would actually take.
	/// </summary>
	/// <param name="work"></param>
	private void ProcessWork( ParticleEffect.ParticleWork work )
	{
		for ( int i = work.startIndex; i < work.endIndex; i++ )
		{
			work.effect.UpdateParticle( i );
		}
	}
}
