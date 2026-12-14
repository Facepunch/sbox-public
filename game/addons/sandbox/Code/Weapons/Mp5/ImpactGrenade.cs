/// <summary>
/// The MP5 launcher round tumbles in flight and detonates on impact or damage.
/// </summary>
public sealed class ImpactGrenade : Component, Component.IDamageable
{
	[Property] public GameObject SmokePrefab { get; set; }
	[Property] public float ExplosionRadius { get; set; } = 250f;
	[Property] public float ExplosionDamage { get; set; } = 100f;
	[Property] public float ExplosionForce { get; set; } = 1.5f;
	[Property] public SoundEvent ExplosionSound { get; set; }

	[Sync( SyncFlags.FromHost )] Mp5Weapon Launcher { get; set; }
	GameObject Attacker;
	GameObject IgnoreRoot;
	Vector3 Velocity;
	Angles FlightAngles;
	Angles Spin;
	TimeSince Age;
	bool Detonated;
	bool SmokeEnded;
	ModelRenderer Visual;
	Vector3 MuzzleOffset;

	internal void Launch( Mp5Weapon launcher, GameObject attacker, Vector3 velocity )
	{
		Launcher = launcher;
		Attacker = attacker;
		IgnoreRoot = launcher.AimIgnoreRoot;
		Velocity = velocity;
		FlightAngles = WorldRotation.Angles();
		Spin = new Angles( Game.Random.Float( -150, 150 ), Game.Random.Float( -150, 150 ), Game.Random.Float( -150, 150 ) );

		var hitbox = AddComponent<ManualHitbox>( false );
		hitbox.Shape = ManualHitbox.HitboxShape.Box;
		hitbox.CenterB = Vector3.One * 6;
		hitbox.Enabled = true;
	}

	protected override void OnStart()
	{
		Age = 0;
		if ( Application.IsDedicatedServer ) return;
		Visual = GetComponentInChildren<ModelRenderer>();
		if ( !Visual.IsValid() ) return;
		if ( Launcher.IsValid() )
			MuzzleOffset = Launcher.GetMuzzleTransform().Position - WorldPosition;
		UpdateVisual();
		if ( SmokePrefab.IsValid() )
			SmokePrefab.Clone( new CloneConfig( global::Transform.Zero, Visual.GameObject ) );
	}

	protected override void OnUpdate() => UpdateVisual();

	void UpdateVisual()
	{
		if ( !Visual.IsValid() ) return;
		if ( !SmokeEnded && Age >= 10 )
		{
			SmokeEnded = true;
			ITemporaryEffect.DisableLoopingEffects( Visual.GameObject );
		}
		Visual.WorldPosition = WorldPosition + MuzzleOffset * MathF.Max( 0, 1 - Age / 0.15f );
	}

	protected override void OnFixedUpdate()
	{
		if ( !Networking.IsHost || Detonated ) return;
		if ( WorldPosition.z < -16384 && Velocity.z < 0 )
		{
			GameObject.Destroy();
			return;
		}

		var dt = Time.Delta;
		var gravityStep = Vector3.Down * (400 * dt);
		Velocity = Velocity.Clamp( -3500, 3500 );
		var end = WorldPosition + (Velocity + gravityStep * 0.5f) * dt;
		Velocity = (Velocity + gravityStep).Clamp( -3500, 3500 );
		FlightAngles += Spin * dt;
		WorldRotation = FlightAngles.ToRotation();
		var trace = Scene.Trace.Ray( WorldPosition, end ).Size( Vector3.One * 6 )
			.IgnoreGameObjectHierarchy( IgnoreRoot ).IgnoreGameObjectHierarchy( GameObject )
			.WithoutTags( "projectile", "trigger" ).UseHitboxes().Run();
		WorldPosition = trace.EndPosition;
		if ( trace.Hit ) Detonate();
	}

	void Component.IDamageable.OnDamage( in DamageInfo damage )
	{
		if ( Networking.IsHost && damage.Damage > 0 ) Detonate();
	}

	void Detonate()
	{
		if ( Detonated ) return;
		Detonated = true;
		Transform.ClearInterpolation();
		Explosion.Spawn( new ExplosionEvent
		{
			Source = GameObject, Attacker = Attacker, Position = WorldPosition, Rotation = WorldRotation,
			Damage = ExplosionDamage, Radius = ExplosionRadius, ForceScale = ExplosionForce,
			Sound = ExplosionSound
		} );
		GameObject.Destroy();
	}
}
