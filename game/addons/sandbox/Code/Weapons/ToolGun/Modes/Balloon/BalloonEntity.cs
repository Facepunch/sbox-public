public sealed class BalloonEntity : Component, Component.IDamageable
{
	[Property] public PrefabFile PopEffect { get; set; }
	[Property] public SoundEvent PopSound { get; set; }
	[RequireComponent] public Prop Prop { get; set; }

	/// <summary>
	/// Original mass in kilograms used to calibrate this balloon's lift.
	/// Leave zero to use the model's normal gravity behavior.
	/// </summary>
	[Property]
	public float LiftReferenceMass { get; set; }

	/// <summary>
	/// Linear and angular damping, so a knocked balloon settles instead of swinging round its rope.
	/// </summary>
	[Property]
	public float AirDrag { get; set; } = 3f;

	protected override void OnFixedUpdate()
	{
		if ( IsProxy ) return;
		if ( !Components.TryGet<Rigidbody>( out var body ) ) return;

		if ( body.LinearDamping != AirDrag ) body.LinearDamping = AirDrag;
		if ( body.AngularDamping != AirDrag ) body.AngularDamping = AirDrag;

		if ( LiftReferenceMass <= 0f ) return;
		if ( !Components.TryGet<PhysicalProperties>( out var properties ) ) return;

		// Keep the tool setting unscaled for copying and duplication. The model
		// supplies the negative gravity multiplier, and F = m * g * scale.
		var mass = body.Mass;
		if ( mass > 0f )
			body.GravityScale = properties.GravityScale * LiftReferenceMass / mass;
	}

	void IDamageable.OnDamage( in DamageInfo damage )
	{
		if ( IsProxy ) return;

		damage.Attacker?.GetComponent<Player>()?.PlayerData?.AddStat( "balloon.popped" );

		Pop();
	}

	[Rpc.Host]
	private void Pop()
	{
		if ( PopEffect.IsValid() )
		{
			var effect = GameObject.Clone( PopEffect, new CloneConfig { Transform = WorldTransform, StartEnabled = false } );

			foreach ( var tintable in effect.GetComponentsInChildren<ITintable>( true ) )
			{
				tintable.Color = Prop.Tint;
			}

			// Beef up the gib burst
			foreach ( var gibs in effect.GetComponentsInChildren<ParticleEffect>( true ).Where( x => x.GameObject.Name == "Gibs" ) )
			{
				gibs.MaxParticles = 40;

				foreach ( var emitter in gibs.GetComponents<ParticleConeEmitter>( true ) )
				{
					emitter.Burst = 35;
				}
			}

			effect.NetworkSpawn( true, null );
		}

		if ( PopSound is null )
		{
			PopSound = ResourceLibrary.Get<SoundEvent>( "entities/balloon/sounds/balloon_pop.sound" );
		}

		if ( PopSound is not null )
		{
			Sound.Play( PopSound, WorldPosition );
		}

		GameObject.Destroy();
	}
}
