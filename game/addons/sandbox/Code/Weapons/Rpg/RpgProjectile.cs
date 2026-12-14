
/// <summary>
/// An RPG projectile. It supports either being fired in a set direction, or continuously updated with an end target.
/// </summary>
public sealed partial class RpgProjectile : ProjectileEntity
{
	// At 300 units/s this gives the round about one model length to clear the barrel.
	const float IgnitionDelay = 0.06f;

	[Property] public GameObject RocketModel { get; set; }
	[Property] public GameObject Exhaust { get; set; }
	[Property] public SoundEvent LoopingSound { get; set; }
	[Property] public SoundEvent ExplosionSound { get; set; }
	[Property] public float ExplosionRadius { get; set; } = 256f;
	[Property] public float ExplosionDamage { get; set; } = 150f;
	[Property] public float ExplosionForce { get; set; } = 1.5f;

	SoundHandle LoopingSoundHandle;
	[Sync( SyncFlags.FromHost )] RpgWeapon Launcher { get; set; }
	Vector3 VisualLaunchOffset;
	Vector3 LaunchDirection;
	float MotorSpeed;
	[Sync( SyncFlags.FromHost )] bool Ignited { get; set; }

	internal void Launch( RpgWeapon launcher, Vector3 barrelDirection, Vector3 aimDirection )
	{
		Launcher = launcher;
		LaunchDirection = aimDirection.Normal;
		MotorSpeed = launcher.ProjectileSpeed;
		UpdateDirection( barrelDirection, 300f );
	}

	protected override void OnStart()
	{
		base.OnStart();
		// Each observer sees a different launcher pose. Blend from that muzzle onto the replicated flight.
		if ( IsProxy && Launcher.IsValid() && RocketModel.IsValid() )
			VisualLaunchOffset = Launcher.GetMuzzleTransform().Position - WorldPosition;
	}

	protected override void OnDisabled()
	{
		LoopingSoundHandle?.Stop();
		LoopingSoundHandle = null;
	}

	protected override void OnDestroy()
	{
		if ( Networking.IsHost && Launcher.IsValid() )
			Launcher.OnRocketDestroyed( this );
	}

	protected override void OnUpdate()
	{
		if ( VisualLaunchOffset != Vector3.Zero && RocketModel.IsValid() )
		{
			var blend = MathF.Max( 0f, 1f - TimeSinceCreated / IgnitionDelay );
			RocketModel.WorldPosition = WorldPosition + VisualLaunchOffset * blend;
			if ( blend == 0f ) VisualLaunchOffset = Vector3.Zero;
		}

		if ( Ignited && Exhaust.IsValid() && !Exhaust.Enabled )
			Exhaust.Enabled = true;

		if ( Ignited && LoopingSoundHandle is null && LoopingSound.IsValid() )
			LoopingSoundHandle = Sound.Play( LoopingSound, WorldPosition );

		LoopingSoundHandle?.Position = WorldPosition;
	}

	protected override void OnHit( Collision collision = default )
	{
		Explode( ExplosionRadius, ExplosionDamage, ExplosionForce, ExplosionSound );
	}

	protected override void OnFixedUpdate()
	{
		if ( !Networking.IsHost ) return;
		if ( TimeSinceCreated > 10f )
		{
			OnHit();
			return;
		}

		if ( !Ignited )
		{
			if ( TimeSinceCreated < IgnitionDelay ) return;

			Ignited = true;
			UpdateDirection( LaunchDirection, MotorSpeed );
			return;
		}

		if ( !Launcher.IsValid() || Launcher.MissileTarget( WorldPosition ) is not { } target ) return;

		var velocity = Rigidbody.Velocity;
		var blend = 1 - MathF.Pow( 0.875f, Time.Delta / 0.015f );
		var direction = Vector3.Lerp( velocity.Normal, (target - WorldPosition).Normal, blend ).Normal;
		UpdateDirection( direction, velocity.Length );
	}
}
