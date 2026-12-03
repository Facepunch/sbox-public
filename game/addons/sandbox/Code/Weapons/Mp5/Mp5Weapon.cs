[Title( "SG-5" )]
public sealed class Mp5Weapon : BaseBulletWeapon
{
	/// <summary>
	/// The round the launcher fires - needs an <see cref="ImpactGrenade"/>.
	/// </summary>
	[Property, Feature( "Grenade Launcher" )] public GameObject GrenadePrefab { get; set; }

	[Property, Feature( "Grenade Launcher" )] public SoundEvent GrenadeLaunchSound { get; set; }

	/// <summary>
	/// Launch speed of the grenade.
	/// </summary>
	[Property, Feature( "Grenade Launcher" )] public float GrenadeSpeed { get; set; } = 1000f;

	/// <summary>
	/// Reserve grenades granted on first pickup - reloads top the launcher's magazine up from these.
	/// </summary>
	[Property, Feature( "Grenade Launcher" )] public int StartingGrenades { get; set; } = 6;

	protected override void OnAdded( Sandbox.BaseInventoryComponent inventory )
	{
		// Seed the grenade reserve once, like the bullet reserve.
		if ( StartingGrenades > 0 && SecondaryAmmoType is not null && !inventory.HasAmmo( SecondaryAmmoType ) )
			inventory.GiveAmmo( SecondaryAmmoType, StartingGrenades );

		base.OnAdded( inventory );
	}

	public override void SecondaryAttack()
	{
		if ( !TakeSecondaryAmmo() )
			return;

		SetNextPrimaryFire( 0.5f );
		TimeSinceShoot = 0;
		AlternateEffects();

		// The attack runs once on the owner - LaunchGrenade is a host RPC, so the grenade spawns
		// exactly once, on the host.
		var aim = AimRay;
		LaunchGrenade( aim.Position, aim.Forward );
	}

	/// <summary>
	/// Spawns and launches the grenade with the host's permission.
	/// </summary>
	[Rpc.Host]
	void LaunchGrenade( Vector3 start, Vector3 direction )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( !GrenadePrefab.IsValid() )
			return;

		if ( !GrenadePrefab.GetComponent<ImpactGrenade>().IsValid() ) return;

		var go = GrenadePrefab.Clone( new Transform( start, Rotation.LookAt( direction ) ) );
		var grenade = go.GetComponent<ImpactGrenade>();
		grenade.Launch( this, Attacker, direction * GrenadeSpeed );
		go.NetworkSpawn();
	}

	[Rpc.Broadcast( NetFlags.OwnerOnly )]
	void AlternateEffects()
	{
		PostWeaponEvent( WeaponEvents.Attack );
		if ( Application.IsDedicatedServer ) return;
		WeaponModel?.OnAttack();
		if ( GrenadeLaunchSound is not null ) GameObject.PlaySound( GrenadeLaunchSound );
	}

	/// <summary>
	/// Draws the crosshair arms at the current spread and firing status.
	/// </summary>
	public override void DrawCrosshair( Painter painter, Vector2 center )
	{
		using var scope = painter.Scope();
		var gap = 16 + SpreadBloom * 32;
		var len = 12;
		var w = 2f;

		var color = !HasPrimaryAmmo() || IsReloading || NextPrimaryFire > 0 ? CrosshairNoShoot : CrosshairCanShoot;

		painter.BlendMode = BlendMode.Lighten;
		painter.Stroke = Stroke.Solid( color, w );
		painter.Line( center + Vector2.Left * (len + gap), center + Vector2.Left * gap );
		painter.Line( center - Vector2.Left * (len + gap), center - Vector2.Left * gap );
		painter.Line( center + Vector2.Up * (len + gap), center + Vector2.Up * gap );
		painter.Line( center - Vector2.Up * (len + gap), center - Vector2.Up * gap );
	}
}
