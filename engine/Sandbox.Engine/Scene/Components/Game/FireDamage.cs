
namespace Sandbox;

/// <summary>
/// Applies fire damage to the nearest object with an IDamageable (itself or an ancestor).
/// Damage is tagged "fire" and "burn"
/// </summary>
[Expose]
[Title( "Fire Damage" )]
[Category( "Game" )]
[Icon( "local_fire_department" )]
public sealed class FireDamage : Component
{
	const float _damageInterval = 0.2f;

	/// <summary>
	/// How much damage to apply per second
	/// </summary>
	[Property] public float DamagePerSecond = 20;

	TimeSince _timeSinceDamage = 0.1f;

	protected override void OnFixedUpdate()
	{
		if ( IsProxy )
			return;

		if ( _timeSinceDamage > _damageInterval )
		{
			_timeSinceDamage = 0;
			InflictDamage();
		}
	}

	void InflictDamage()
	{
		// Burn the nearest damageable object we're attached to, not everything under the root,
		// otherwise siblings grouped under a shared parent all catch fire together.
		if ( GetComponentInParent<IDamageable>() is not Component owner )
			return;

		DamageInfo damageInfo = null;
		owner.GameObject.RunEvent<IDamageable>( target =>
		{
			if ( damageInfo is null )
			{
				var position = WorldPosition;
				damageInfo = new DamageInfo
				{
					Position = position,
					Origin = position,
					Damage = DamagePerSecond * _damageInterval
				};
				damageInfo.Tags.Add( "fire" );
				damageInfo.Tags.Add( "burn" );
			}

			target.OnDamage( damageInfo );
		}, FindMode.EnabledInSelf );
	}
}
