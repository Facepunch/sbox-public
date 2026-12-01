using Sandbox.Utility;

[Title( "Ashford R-7" )]
public sealed class RpgWeapon : BaseSandboxWeapon
{
	public RpgWeapon()
	{
		// Not a gun: the rocket it launches does the damage.
		AttackDamageTags = [];
	}

	[Property] public GameObject ProjectilePrefab { get; set; }
	[Property] public float ProjectileSpeed { get; set; } = 1500f;

	/// <summary>
	/// When enabled, fired rockets will continuously track toward the player's crosshair.
	/// Toggle with right-click (player) or SecondaryInput (standalone/seat).
	/// </summary>
	// Host-authoritative: toggled through the [Rpc.Host] ToggleTrackedAim (from the owner when held, or on
	// the host directly for a seated RPG), so it must replicate FROM the host, not owner->everyone.
	[Property, Sync( SyncFlags.FromHost ), ClientEditable, Title( "#weapon.setting.guide_rockets" ), Description( "#weapon.setting.guide_rockets.description" )]
	public bool IsTrackedAim { get; set; } = false;

	public override bool IsTargetedAim => IsTrackedAim;

	[Sync( SyncFlags.FromHost )] RpgProjectile Projectile { get; set; }

	const float LaserRange = 56755.84f;
	Ray? _laserRay;

	public override bool CanPrimaryAttack() => !Projectile.IsValid() && base.CanPrimaryAttack();
	public override bool CanReload() => !Projectile.IsValid() && base.CanReload();

	/// <summary>
	/// Whether a live rocket is currently being guided toward the crosshair.
	/// </summary>
	public bool IsGuiding => IsTrackedAim && Projectile.IsValid();

	public override bool CanSecondaryAttack() => false;

	protected override void OnControl()
	{
		base.OnControl();

		if ( Input.Pressed( "attack2" ) )
			ToggleTrackedAim();

		if ( IsGuiding )
			UpdateLaser( AimRay );
	}

	protected override void OnSecondaryPressed() => ToggleTrackedAim();

	// Held weapons use their owner's camera ray, including third person. The host
	// already controls standalone and seated weapons.

	[Rpc.Host]
	void UpdateLaser( Ray ray )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;
		_laserRay = ray;
	}

	[Rpc.Host]
	private void ToggleTrackedAim()
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		IsTrackedAim = !IsTrackedAim;
	}

	internal Vector3? MissileTarget( Vector3 missile )
	{
		if ( !IsGuiding || IsReloading || (Inventory.IsValid() && !IsActive) ) return null;

		var ray = HasOwner ? _laserRay ?? AimRay : AimRay;
		var trace = Scene.Trace.Ray( ray, LaserRange )
			.IgnoreGameObjectHierarchy( AimIgnoreRoot )
			.WithoutTags( "trigger", "projectile", "source1_window" )
			.Run();

		if ( missile.DistanceSquared( trace.EndPosition ) >= LaserRange * LaserRange ) return null;
		var target = trace.Hit ? trace.EndPosition - trace.Normal * 10 : trace.EndPosition;
		if ( trace.GameObject.IsValid() && trace.GameObject.GetComponentInParent<IDamageable>() is not null ) return target;

		var root = AimIgnoreRoot;
		var controller = root.GetComponent<PlayerController>();
		var start = controller.IsValid() ? controller.WorldPosition + Vector3.Up * controller.CurrentHeight * 0.5f : root.GetBounds().Center;
		var beam = target - start;
		var offset = missile - start;
		if ( offset.LengthSquared >= beam.LengthSquared && missile.DistanceSquared( target ) > 512 * 512 ) return target;

		var direction = beam.Normal;
		return start + direction * (offset.Dot( direction ) + 256);
	}

	public override Transform GetMuzzleTransform()
	{
		var model = WeaponModel;
		if ( model.IsValid() )
		{
			// Read the animated barrel from the renderer in its final viewmodel transform.
			if ( model is ViewModel && model.Renderer?.GetAttachment( "muzzle", false ) is { } localMuzzle )
				return model.Renderer.WorldTransform.ToWorld( localMuzzle );

			if ( model.MuzzleGameObject.IsValid() ) return model.GetMuzzleTransform();
			// Standalone launchers create their barrel attachment from the model at runtime.
			if ( model.Renderer?.GetAttachmentObject( "muzzle" ) is { } muzzle )
				return (muzzle.Children.FirstOrDefault( x => x.Name == "muzzle_end" ) ?? muzzle).WorldTransform;
		}

		return WorldTransform;
	}

	public override void PrimaryAttack()
	{
		if ( HasOwner && !TakePrimaryAmmo( 1 ) )
		{
			DryFire();
			return;
		}

		TimeSinceShoot = 0;
		SetNextFire( PrimaryDelay );

		// Fire presentation - predicted on the owner for instant feedback, relayed by the host to everyone
		// else. See OnShootEffects.
		ShootEffects();

		var ray = AimRay;
		var muzzle = GetMuzzleTransform();
		var spawnPos = muzzle.Position;
		if ( HasOwner )
		{
			spawnPos = CheckMuzzlePosition( Owner, spawnPos );
			KickView();
		}

		// The attack runs once on the owner - CreateProjectile is a host RPC, so the rocket spawns
		// exactly once, on the host.
		CreateProjectile( spawnPos, muzzle.Rotation.Forward, ray.Forward );
	}

	// A first-person barrel can extend through nearby cover.
	private Vector3 CheckMuzzlePosition( Player player, Vector3 muzzle )
	{
		var trace = Scene.Trace.Box( BBox.FromPositionAndSize( Vector3.Zero, 8f ), player.EyeTransform.Position, muzzle )
			.WithoutTags( "trigger", "ragdoll", "player", "effect" )
			.IgnoreGameObjectHierarchy( player.GameObject )
			.Run();

		return trace.Hit ? trace.EndPosition : muzzle;
	}

	/// <summary>
	/// Creates the projectile with the host's permission
	/// </summary>
	[Rpc.Host]
	void CreateProjectile( Vector3 start, Vector3 barrelDirection, Vector3 aimDirection )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( Projectile.IsValid() || !ProjectilePrefab.IsValid() ) return;
		_laserRay = null;
		var go = ProjectilePrefab.Clone( start );

		var projectile = go.GetComponent<RpgProjectile>();
		Assert.True( projectile.IsValid(), "RpgProjectile not on projectile prefab" );

		if ( Owner.IsValid() )
			projectile.Instigator = Owner;
		else if ( ControlContext.Player.IsValid() )
			projectile.Instigator = ControlContext.Player;

		go.AddComponent<PhysicsFilter>().Body = AimIgnoreRoot;
		Projectile = projectile;
		projectile.Launch( this, barrelDirection, aimDirection );
		go.NetworkSpawn();
	}

	internal void OnRocketDestroyed( RpgProjectile rocket )
	{
		if ( Projectile != rocket ) return;
		Projectile = null;
		if ( IsActive && AutoReload && CanReload() ) Reload();
	}

	/// <summary>
	/// Draws a diamond for guided aim or a square for an unguided rocket.
	/// </summary>
	public override void DrawCrosshair( Painter painter, Vector2 center )
	{
		using var scope = painter.Scope();
		var w = 2;

		painter.BlendMode = BlendMode.Lighten;
		painter.Fill = Fill.None;

		if ( IsTrackedAim )
		{
			// Diamond crosshair when in tracked aim mode
			Color guideColor = IsGuiding ? new Color( 1f, 0.5f, 0.1f ) : CrosshairCanShoot;
			var size = 32f;

			painter.Stroke = Stroke.Solid( guideColor, w );
			painter.Quad(
				center + new Vector2( 0, -size ),
				center + new Vector2( size, 0 ),
				center + new Vector2( 0, size ),
				center + new Vector2( -size, 0 ) );

			return;
		}

		Color color = !CanPrimaryAttack() ? CrosshairNoShoot : CrosshairCanShoot;

		var squareSize = 64f;

		painter.Stroke = Stroke.Solid( color, w );
		painter.Rect( new Rect( center - new Vector2( squareSize / 2 ), new Vector2( squareSize ) ) );
	}
}
