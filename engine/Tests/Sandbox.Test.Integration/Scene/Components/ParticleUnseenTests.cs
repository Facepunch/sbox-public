using System;

namespace SceneTests.Components;

/// <summary>
/// What a dedicated server does with particles nobody sees there: <see cref="ParticleEffect.StepUnseen"/>.
/// </summary>
[TestClass]
public class ParticleUnseenTests
{
	const float Delta = 1.0f / 60.0f;

	sealed class GameController : ParticleController
	{
	}

	sealed class GameListener : Particle.BaseListener
	{
		public override void OnEnabled( Particle p ) { }
		public override void OnUpdate( Particle p, float dt ) { }
		public override void OnDisabled( Particle p ) { }
	}

	static ParticleEffect CreateEffect( Scene scene, float lifetime = 1 )
	{
		var effect = scene.CreateObject().AddComponent<ParticleEffect>();
		effect.Lifetime = lifetime;
		effect.InitialVelocity = new Vector3( 100, 0, 0 );
		return effect;
	}

	/// <summary>Seconds of stepping until the effect has no particles left.</summary>
	static float TimeUntilEmpty( ParticleEffect effect, Action<float> step )
	{
		for ( var i = 1; i <= 600; i++ )
		{
			step( Delta );
			if ( effect.ParticleCount == 0 )
				return i * Delta;
		}

		return float.PositiveInfinity;
	}

	[TestMethod]
	public void ParticlesDieWhenTheyWould()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var seen = CreateEffect( scene );
		var unseen = CreateEffect( scene );
		seen.Emit( Vector3.Zero, 0 );
		var particle = unseen.Emit( Vector3.Zero, 0 );

		var expected = TimeUntilEmpty( seen, seen.Step );
		var actual = TimeUntilEmpty( unseen, unseen.StepUnseen );

		Assert.AreEqual( 1.0f, expected, 0.05f );
		Assert.AreEqual( expected, actual, 0.25f );
		Assert.AreEqual( Vector3.Zero, particle.Position, "Nobody sees it, so it doesn't move" );
	}

	[TestMethod]
	public void EmittersRunAndFinish()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var effect = CreateEffect( scene, 0.5f );
		var emitter = effect.GameObject.AddComponent<ParticleSphereEmitter>( false );
		emitter.Loop = false;
		emitter.Duration = 1;
		emitter.Burst = 0;
		emitter.Rate = 20;
		emitter.DestroyOnEnd = true;
		emitter.Enabled = true;

		var most = 0;
		for ( var i = 0; i < 60; i++ )
		{
			effect.StepUnseen( Delta );
			most = Math.Max( most, effect.ParticleCount );
		}

		Assert.IsTrue( most is >= 6 and <= 14, $"About 10 alive at a rate of 20 for half a second each, got {most}" );

		for ( var i = 0; i < 90; i++ )
			effect.StepUnseen( Delta );

		scene.ProcessDeletes();
		Assert.IsFalse( effect.GameObject.IsValid(), "An effect that removes itself when it ends still does" );
	}

	[TestMethod]
	public void PausedAndSlowedEffectsKeepTheirTime()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var paused = CreateEffect( scene );
		paused.Paused = true;
		paused.Emit( Vector3.Zero, 0 );
		Assert.AreEqual( float.PositiveInfinity, TimeUntilEmpty( paused, paused.StepUnseen ) );

		var slow = CreateEffect( scene );
		slow.TimeScale = 0.5f;
		slow.Emit( Vector3.Zero, 0 );
		Assert.AreEqual( 2.0f, TimeUntilEmpty( slow, slow.StepUnseen ), 0.25f );
	}

	[TestMethod]
	public void OnlyEffectsWithoutGameplayAreSkipped()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var effect = CreateEffect( scene );
		effect.GameObject.AddComponent<ParticleSphereEmitter>();
		effect.GameObject.AddComponent<ParticleSpriteRenderer>();
		Assert.IsFalse( effect.HasGameplayEffects, "The engine's own emitters and renderers" );

		effect.Collision = true;
		Assert.IsFalse( effect.HasGameplayEffects, "Bouncing off things is only looks" );
		effect.PushStrength = 1;
		Assert.IsTrue( effect.HasGameplayEffects, "Pushing them isn't" );
		effect.PushStrength = 0;
		effect.DieOnCollisionChance = 0.5f;
		Assert.IsTrue( effect.HasGameplayEffects, "Its particles end when they hit something, so the effect may too" );
		effect.DieOnCollisionChance = 0;

		effect.UsePrefabFeature = true;
		Assert.IsTrue( effect.HasGameplayEffects, "Prefabs can be anything" );
		effect.UsePrefabFeature = false;

		effect.OnParticleDestroyed = _ => { };
		Assert.IsTrue( effect.HasGameplayEffects, "A game's callback" );
		effect.OnParticleDestroyed = null;

		var controller = effect.GameObject.AddComponent<GameController>();
		Assert.IsTrue( effect.HasGameplayEffects, "A game's controller" );
		controller.Enabled = false;
		Assert.IsFalse( effect.HasGameplayEffects );

		effect.Emit( Vector3.Zero, 0 ).AddListener( new GameListener(), null );
		Assert.IsTrue( effect.HasGameplayEffects, "A game's listener on one of its particles" );
	}
}
