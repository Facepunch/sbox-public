namespace Sandbox;

public partial class ParticleEffect
{
	/// <summary>
	/// Seconds between the steps of an effect nobody sees, see <see cref="StepUnseen"/>.
	/// </summary>
	const float UnseenStepTime = 0.1f;

	float _unseenTime;

	// The callbacks _callbacksAreEngines was worked out for. Delegates are immutable, so subscribing makes a new one.
	Action<float> _checkedPreStep, _checkedPostStep;
	Action<Particle, float> _checkedStep;
	bool _callbacksAreEngines = true;

	bool _hasGameListeners;

	/// <summary>
	/// A listener was added to one of our particles. The engine's own only draw.
	/// </summary>
	internal void OnListenerAdded( Particle.BaseListener listener )
	{
		if ( listener.GetType().Assembly != typeof( ParticleEffect ).Assembly )
			_hasGameListeners = true;
	}

	/// <summary>
	/// Whether anything but a picture comes out of simulating this effect: it pushes bodies, spawns prefabs, runs a game's code,
	/// or ends earlier when its particles hit something. A dedicated server only simulates those in full.
	/// </summary>
	internal bool HasGameplayEffects => GetType() != typeof( ParticleEffect )
		|| UsePrefabFeature
		|| (Collision && (!PushStrength.IsNearlyZero() || !DieOnCollisionChance.IsNearlyZero()))
		|| _hasGameListeners
		|| OnParticleCreated is not null || OnParticleDestroyed is not null
		|| !CallbacksAreEngines();

	/// <summary>
	/// Emitters, controllers and renderers listen to the steps too. The engine's own only emit, move and draw.
	/// </summary>
	bool CallbacksAreEngines()
	{
		if ( ReferenceEquals( _checkedPreStep, OnPreStep ) && ReferenceEquals( _checkedStep, OnStep ) && ReferenceEquals( _checkedPostStep, OnPostStep ) )
			return _callbacksAreEngines;

		(_checkedPreStep, _checkedStep, _checkedPostStep) = (OnPreStep, OnStep, OnPostStep);
		return _callbacksAreEngines = AreEngines( OnPreStep ) && AreEngines( OnStep ) && AreEngines( OnPostStep );
	}

	static bool AreEngines( Delegate callbacks )
	{
		foreach ( var callback in callbacks?.GetInvocationList() ?? [] )
		{
			if ( callback.Target is not Component component || component.GetType().Assembly != typeof( ParticleEffect ).Assembly )
				return false;
		}

		return true;
	}

	/// <summary>
	/// Step an effect nobody sees: particles are emitted, age and die when they would, so the effect lives as long as it does for
	/// the players and what waits for it to finish still works. They don't move, collide or change how they look.
	/// </summary>
	internal void StepUnseen( float timeDelta )
	{
		_unseenTime += timeDelta;
		if ( _unseenTime < UnseenStepTime )
			return;

		PreStep( _unseenTime );
		_unseenTime = 0;

		foreach ( var p in Particles )
		{
			p.DeathTime = p.BornTime + Lifetime.Evaluate( p.Rand( 155, 100 ), p.Rand( 145, 100 ) );
			p.LifeDelta = MathX.Remap( p.BornTime + p.Age, p.BornTime, p.DeathTime );
			p.Age += PerParticleTimeScale.Evaluate( p, 3355 ) * _timeDelta * p.TimeScale;
			p.Frame++;

			if ( p.LifeDelta >= 1.0f )
				p.IsDead = true;
		}

		PostStep();
	}
}
