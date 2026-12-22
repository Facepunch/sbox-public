public class MeleeWeapon : BaseSandboxWeapon
{
	/// <summary>
	/// Cooldown after a hit connects.
	/// </summary>
	[Property] public float SwingDelay { get; set; } = 0.5f;

	/// <summary>
	/// Cooldown after a swing misses.
	/// </summary>
	[Property] public float MissSwingDelay { get; set; } = 0.75f;

	/// <summary>
	/// Damage dealt per hit.
	/// </summary>
	[Property] public float Damage { get; set; } = 12f;

	/// <summary>
	/// Reach of the swing trace.
	/// </summary>
	[Property] public float Range { get; set; } = 128f;

	/// <summary>
	/// Radius of the swing trace sphere.
	/// </summary>
	[Property] public float SwingRadius { get; set; } = 10f;

	/// <summary>
	/// Physics impulse magnitude applied to hit objects.
	/// </summary>
	[Property] public float SwingForce { get; set; } = 1000f;

	[Property] public SoundEvent HitSound { get; set; }

	public MeleeWeapon()
	{
		// Melee doesn't use ammo (the engine default is on, which would leave us dry-firing an empty clip).
		UsesAmmo = false;

		// A swing is not a bullet.
		AttackDamageTags = [DamageTags.Melee];
	}

	public bool CanAttack() => NextPrimaryFire <= 0;

	public override bool CanSecondaryAttack() => false;

	/// <summary>
	/// The swing. Runs once on the owning client - our trace decides what we hit, the engine claims it
	/// to the host, and the host applies the damage.
	/// </summary>
	public override void PrimaryAttack()
	{
		var swingRay = GetSwingRay();

		var trace = Scene.Trace.Ray( swingRay, Range )
							.IgnoreGameObjectHierarchy( AimIgnoreRoot )
							.WithoutTags( "playercontroller" )
							.UseHitboxes();

		var tr = trace.Run();
		if ( !tr.Hit )
		{
			tr = trace.Radius( SwingRadius ).Run();
		}

		// Hit and miss recover at different speeds - replace the flat cooldown FirePrimary set.
		SetNextPrimaryFire( tr.GameObject.IsValid() ? SwingDelay : MissSwingDelay );

		// Swing presentation - predicted on the owner, relayed to everyone else by the host.
		SwingEffects( new ShotEffect( tr.HitPosition, tr.Hit, tr.Normal, tr.GameObject, tr.Surface ) );

		// Our trace decides the hit - the engine claims it to the host, which applies the damage.
		// Count hitgroups - headshots get the head tag and its multiplier.
		ShootBullet( tr, Damage, SwingForce, hitboxTags: true );

		KickView();
	}

	private Ray GetSwingRay()
	{
		var aim = AimRay;

		if ( Holder is not PlayerController { ThirdPerson: true } player || !Scene.Camera.IsValid() )
			return aim;

		var eye = player.EyeTransform;

		// Pick the aim point from the camera, but measure reach from the eyes.
		var target = Scene.Trace.Ray( aim, 4096f )
			.IgnoreGameObjectHierarchy( AimIgnoreRoot )
			.WithoutTags( "playercontroller" )
			.UseHitboxes()
			.Run();

		var direction = aim.Forward;
		if ( target.Hit && !target.StartedSolid )
			direction = target.HitPosition - eye.Position;

		// Camera-side obstructions must not turn the swing backwards.
		if ( Vector3.Dot( direction, eye.Forward ) <= 0f )
			direction = eye.Forward;

		return new Ray( eye.Position, direction.Normal );
	}

	/// <summary>Allows melee weapons to relay extra presentation data alongside the hit.</summary>
	protected virtual void SwingEffects( ShotEffect shot ) => ShootEffects( shot );

	protected override void OnShootEffects( ShotEffect shot )
	{
		if ( Application.IsDedicatedServer ) return;

		base.OnShootEffects( shot );
		if ( shot.NoEvents ) return;

		var hit = shot.Hit && shot.HitObject.IsValid();
		ViewModel?.RunEvent<ViewModel>( model =>
		{
			if ( !model.Renderer.IsValid() ) return;

			// The graph picks a hit or miss clip when the swing starts.
			var parameters = model.Renderer.Animation.Parameters;
			parameters.TrySet( "b_attack_has_hit", hit );
			parameters.TryTrigger( "b_attack" );
		} );
	}

	protected override void OnShootImpact( in ShotEffect shot )
	{
		if ( !shot.Hit || !shot.HitObject.IsValid() )
			return;

		// A melee thunk instead of the surface's bullet ricochet, so the impact prefab is spawned soundless.
		var sound = shot.Surface?.SoundCollection.ImpactHard
			?? shot.Surface?.GetBaseSurface()?.SoundCollection.ImpactHard
			?? HitSound;

		shot.HitObject.PlaySound( sound, shot.HitObject.WorldTransform.PointToLocal( shot.HitPosition ) );

		ImpactPrefab( shot.HitObject, shot.Surface, shot.HitPosition, shot.Normal, GetShotDirection( shot ) );
	}

	/// <summary>
	/// Draws the aiming dot with the current attack availability.
	/// </summary>
	public override void DrawCrosshair( Painter painter, Vector2 center )
	{
		using var scope = painter.Scope();
		Color color = CanAttack() ? Color.White : Color.Red;

		painter.BlendMode = BlendMode.Lighten;
		painter.Fill = color;
		painter.Stroke = Stroke.None;
		painter.Circle( center, 3f );
	}
}
