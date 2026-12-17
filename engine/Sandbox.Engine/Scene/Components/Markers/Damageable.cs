namespace Sandbox;

/// <summary>
/// Script-friendly <see cref="Component.IDamageable"/> bridge that exposes damage callbacks without <c>in</c>
/// by-reference interface signatures. Derive from this component in scripts or attach it and assign
/// <see cref="Damaged"/> and <see cref="TraceAttacked"/>.
/// </summary>
[Expose]
public class Damageable : Component, Component.IDamageable
{
	/// <summary>
	/// Current health reported through <see cref="Component.IDamageable.Health"/>.
	/// </summary>
	[Property]
	public virtual float Health { get; set; }

	/// <summary>
	/// Maximum health reported through <see cref="Component.IDamageable.MaxHealth"/>.
	/// </summary>
	[Property]
	public virtual float MaxHealth { get; set; }

	/// <summary>
	/// Current armour reported through <see cref="Component.IDamageable.Armour"/>.
	/// </summary>
	[Property]
	public virtual float Armour { get; set; }

	/// <summary>
	/// Maximum armour reported through <see cref="Component.IDamageable.MaxArmour"/>.
	/// </summary>
	[Property]
	public virtual float MaxArmour { get; set; }

	/// <summary>
	/// Optional callback invoked when <see cref="Component.IDamageable.OnDamage"/> is called.
	/// </summary>
	public Action<DamageInfo> Damaged { get; set; }

	/// <summary>
	/// Optional callback invoked when <see cref="Component.IDamageable.OnTraceAttack"/> is called.
	/// </summary>
	public Func<DamageInfo, bool> TraceAttacked { get; set; }

	float Component.IDamageable.Health
	{
		get => Health;
		set => Health = value;
	}

	float Component.IDamageable.MaxHealth => MaxHealth;

	float Component.IDamageable.Armour
	{
		get => Armour;
		set => Armour = value;
	}

	float Component.IDamageable.MaxArmour => MaxArmour;

	void Component.IDamageable.OnDamage( in DamageInfo damage )
	{
		OnDamage( damage );
		Damaged?.Invoke( damage );
	}

	bool Component.IDamageable.OnTraceAttack( in DamageInfo hit )
	{
		if ( OnTraceAttack( hit ) )
			return true;

		return TraceAttacked?.Invoke( hit ) ?? false;
	}

	/// <summary>
	/// Override to handle incoming damage delivered through <see cref="Component.IDamageable.OnDamage"/>.
	/// </summary>
	protected virtual void OnDamage( DamageInfo damage ) { }

	/// <summary>
	/// Override to handle trace attacks delivered through <see cref="Component.IDamageable.OnTraceAttack"/>.
	/// </summary>
	protected virtual bool OnTraceAttack( DamageInfo hit ) => false;
}
