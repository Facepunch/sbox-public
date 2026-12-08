/// <summary>
/// How hard a ragdoll is thrown when a player or NPC dies, based on what killed them.
/// </summary>
public static class RagdollPush
{
	const float MeleeKnockback = 200f;

	internal enum Kind { Velocity, Hit, Bullet }

	internal readonly record struct Motion( Kind Mode, Vector3 Vector, Vector3 Point, int Bone, float PropMass = 0 )
	{
		public void ApplyTo( ModelPhysics physics )
		{
			switch ( Mode )
			{
				case Kind.Bullet: ApplyBullet( physics, Vector, Bone ); break;
				case Kind.Hit: ApplyHit( physics, Vector, Point, Bone ); break;
				case Kind.Velocity: Apply( physics, Vector, Point, PropMass ); break;
			}
		}
	}

	internal static Motion FromDamage( DamageInfo damage, GameObject victim, float explosionMin, float explosionMax )
	{
		if ( damage.ImpulseOnDeath is { } volley )
			return new( Kind.Bullet, volley.Impulse, default, volley.Bone );

		var bone = damage.Hitbox?.Bone?.Index ?? -1;
		var bullet = damage.Tags.Contains( DamageTags.Bullet ) || damage.Tags.Contains( "buckshot" );
		if ( damage.Impulse is { } impulse )
			return new( bullet ? Kind.Bullet : Kind.Hit, impulse, damage.Position, bone );

		var velocity = GetVelocity( damage, victim, explosionMin, explosionMax, out var propMass );
		return new( Kind.Velocity, velocity, damage.Origin, -1, propMass );
	}

	public static Vector3 GetVelocity( in DamageInfo damage, GameObject victim, float explosionMin, float explosionMax, out float propMass )
	{
		propMass = 0;
		var position = victim.WorldPosition;

		if ( damage.Tags.Contains( DamageTags.Explosion ) && damage.Origin != Vector3.Zero )
		{
			var dist = (position - damage.Origin).Length;
			var strength = MathX.Remap( dist, 0, 512, explosionMax, explosionMin, true );
			var dir = ((position - damage.Origin).Normal + Vector3.Up).Normal;

			return dir * strength;
		}

		if ( damage.Tags.Contains( DamageTags.Impact ) && damage.Attacker?.GetComponent<Rigidbody>() is { } prop )
		{
			if ( GetImpactVelocity( damage, position, prop ) is { } impact )
			{
				propMass = prop.Mass;
				return impact;
			}

			return GetAttackerVelocity( damage.Attacker );
		}

		// Only guns use their ballistics - melee weapons carry an unused ballistic config (the crowbar's
		// says 3000) that would throw the body across the map
		var weapon = damage.Weapon?.GetComponent<BaseCombatWeapon>();
		var force = weapon switch
		{
			MeleeWeapon => MeleeKnockback,
			BaseBulletWeapon bullets => bullets.Ballistics.Force,
			_ => 0f,
		};

		if ( force > 0 && damage.Position != damage.Origin )
			return Vector3.Direction( damage.Origin, damage.Position ) * force;

		// the victim's own movement is already in the ragdoll's bones
		if ( damage.Attacker.IsValid() && damage.Attacker.Root == victim.Root )
			return Vector3.Zero;

		return GetAttackerVelocity( damage.Attacker );
	}

	public static Vector3 GetAttackerVelocity( GameObject attacker )
	{
		if ( !attacker.IsValid() ) return Vector3.Zero;
		return attacker.GetComponent<Rigidbody>()?.Velocity ?? Vector3.Zero;
	}

	static void ApplyBullet( ModelPhysics physics, Vector3 impulse, int hitBone )
	{
		if ( !physics.IsValid() || impulse == Vector3.Zero ) return;
		var bodies = physics.Bodies;
		if ( bodies.Count == 0 || physics.Model is null ) return;
		// A hitbox bone may have no rigidbody. Walk up to its nearest physics ancestor.
		var bones = physics.Model.Bones.AllBones;
		Rigidbody struck = null;
		for ( int bone = hitBone; bone >= 0 && bone < bones.Count; bone = bones[bone].Parent?.Index ?? -1 )
		{
			struck = bodies.FirstOrDefault( part => part.Bone == bone ).Component;
			if ( struck.IsValid() ) break;
		}

		// A trace against the NPC hull has no studio hitbox. Source defaults its force bone to zero.
		if ( !struck.IsValid() ) struck = bodies.FirstOrDefault().Component;
		if ( !struck.IsValid() ) return;

		// Source gives the struck body the full impulse, then shares a mass-weighted push with the other bodies.
		struck.ApplyImpulse( impulse );
		var point = struck.WorldPosition;
		if ( point == Vector3.Zero ) return;

		var mass = MathF.Max( 1, physics.Mass );
		foreach ( var part in bodies )
		{
			var body = part.Component;
			if ( body.IsValid() && body != struck )
				body.ApplyImpulseAt( point, impulse * (body.Mass / mass) );
		}
	}

	static void ApplyHit( ModelPhysics physics, Vector3 impulse, Vector3 position, int bone )
	{
		if ( !physics.IsValid() || impulse == Vector3.Zero ) return;
		Rigidbody closest = null;
		float distance = float.MaxValue;
		foreach ( var body in physics.Bodies )
		{
			if ( !body.Component.IsValid() ) continue;
			if ( bone >= 0 && body.Bone == bone )
			{
				closest = body.Component;
				break;
			}

			var d = body.Component.WorldPosition.DistanceSquared( position );
			if ( d >= distance ) continue;
			closest = body.Component;
			distance = d;
		}

		closest?.ApplyImpulseAt( position, impulse );
	}

	public static void Apply( ModelPhysics physics, Vector3 velocity, Vector3 origin, float propMass = 0 )
	{
		if ( !physics.IsValid() ) return;

		var parts = physics.Bodies.Select( x => x.Component ).Where( x => x.IsValid() ).ToList();
		var mass = parts.Sum( x => x.Mass );
		if ( mass <= 0 ) return;

		if ( propMass > 0 )
			velocity *= propMass / (propMass + mass);

		if ( velocity.Length < 1 ) return;

		var center = parts.Aggregate( Vector3.Zero, ( sum, x ) => sum + x.WorldPosition * x.Mass ) / mass;

		// Thrown whole, tumbling as if pushed on the side facing the blast. Physics impacts have no origin.
		var spin = origin == Vector3.Zero ? Vector3.Zero : (origin - center).Normal.Cross( velocity ) / 200f;

		foreach ( var rb in parts )
			rb.ApplyImpulse( (velocity + spin.Cross( rb.WorldPosition - center )) * rb.Mass );
	}

	static Vector3? GetImpactVelocity( in DamageInfo damage, Vector3 position, Rigidbody prop )
	{
		if ( DamageBlame.GetThrownVelocity( prop.GameObject ) is { } thrown )
			return thrown;

		// nobody threw it, so push away from where it hit, with the speed from the engine's impact damage formula
		var away = (position + Vector3.Up * 40f - damage.Position).WithZ( 0 );
		if ( away.IsNearlyZero() ) return null;

		var perHit = prop.ImpactDamage > 0 ? prop.ImpactDamage : prop.Mass / 10f;
		var minSpeed = prop.MinImpactDamageSpeed > 0 ? prop.MinImpactDamageSpeed : 500f;
		var speed = damage.Damage / (perHit * 1.2f) * minSpeed;

		return (away.Normal + Vector3.Up * 0.2f).Normal * speed;
	}
}
