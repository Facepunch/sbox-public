namespace Sandbox;

public partial class BaseCombatWeapon
{
	/// <summary>
	/// Traces a bullet through the world and, on the host, damages and pushes whatever it hits. This
	/// is a pure utility - it holds no state, so you can call it from anywhere (a weapon, a trap, an
	/// NPC, an explosion). Returns the trace result so the caller can spawn tracers, decals and play
	/// sounds.
	/// </summary>
	/// <remarks>
	/// Damage and the physics impulse are applied on the host only, so it stays authoritative no
	/// matter who calls it - a client still gets the trace result back for effects, but can't deal
	/// damage. Call it from the host (or a host-routed path) when you want the hit to count.
	/// </remarks>
	/// <param name="scene">Scene to trace in.</param>
	/// <param name="ray">Origin and direction of the bullet (apply any aim cone before calling).</param>
	/// <param name="distance">How far the bullet travels.</param>
	/// <param name="radius">Bullet radius - 0 for a thin ray, higher to be forgiving.</param>
	/// <param name="damage">Damage dealt to what we hit.</param>
	/// <param name="force">Impulse applied to the hit physics body, along the bullet direction.</param>
	/// <param name="attacker">Who fired this - credited for the damage and ignored by the trace.</param>
	/// <param name="weapon">The weapon GameObject, recorded on the damage.</param>
	/// <param name="ignore">Hierarchy to ignore. Defaults to <paramref name="attacker"/>.</param>
	/// <param name="tags">Optional damage tags (e.g. "bullet").</param>
	public static SceneTraceResult ShootBullet( Scene scene, Ray ray, float distance, float radius, float damage, float force, GameObject attacker, GameObject weapon, GameObject ignore = null, TagSet tags = null )
	{
		var tr = TraceBullet( scene, ray, distance, radius, ignore ?? attacker );
		return ShootBullet( tr, damage, force, attacker, weapon, tags );
	}

	static SceneTraceResult TraceBullet( Scene scene, Ray ray, float distance, float radius, GameObject ignore )
	{
		return scene.Trace.Ray( ray, distance )
			.IgnoreGameObjectHierarchy( ignore )
			.WithoutTags( "trigger", "playerclip" )
			.Radius( radius )
			.UseHitboxes()
			.Run();
	}

	/// <summary>
	/// Applies the damage and physics impulse for an already-run bullet trace. Use this overload when
	/// you want to run - and inspect or customise - the trace yourself, then resolve the hit; the
	/// <see cref="ShootBullet(Scene, Ray, float, float, float, float, GameObject, GameObject, GameObject, TagSet)"/>
	/// overload is just this with a standard trace run for you. Returns <paramref name="tr"/> unchanged
	/// so callers can chain tracers, decals and sounds.
	/// </summary>
	/// <remarks>
	/// Damage and the impulse are applied on the host only - a client gets the trace straight back and
	/// deals nothing. Call it from the host (or a host-routed path) when you want the hit to count.
	/// </remarks>
	/// <param name="tr">The bullet trace result to resolve. Nothing happens if it didn't hit.</param>
	/// <param name="damage">Damage dealt to what we hit.</param>
	/// <param name="force">Impulse applied to the hit physics body, along the trace direction.</param>
	/// <param name="attacker">Who fired this - credited for the damage.</param>
	/// <param name="weapon">The weapon GameObject, recorded on the damage.</param>
	/// <param name="tags">Optional damage tags (e.g. "bullet").</param>
	/// <param name="hitboxTags">Merge the hit hitbox's tags (e.g. "head") into the damage tags, so
	/// receivers can apply hitgroup rules like headshot multipliers. Turn off for attacks that
	/// shouldn't count hitgroups (e.g. melee).</param>
	public static SceneTraceResult ShootBullet( SceneTraceResult tr, float damage, float force, GameObject attacker, GameObject weapon, TagSet tags = null, bool hitboxTags = true )
	{
		// Damage and physics are host authoritative - clients only get the trace back for effects.
		if ( !Networking.IsHost )
			return tr;

		if ( !tr.Hit || !tr.GameObject.IsValid() )
			return tr;

		var volley = new MultiDamage();
		volley.Dispatch( FromTrace( tr, force, tags, hitboxTags ), damage, attacker, weapon );
		volley.Apply();
		return tr;
	}

	/// <summary>
	/// The hit hitbox's tags (e.g. "head") merged with <paramref name="tags"/> into a fresh set, so a
	/// caller-shared TagSet isn't polluted with one hit's tags. Off or no hitbox returns <paramref name="tags"/>.
	/// </summary>
	static TagSet MergeHitboxTags( in SceneTraceResult tr, TagSet tags, bool hitboxTags )
	{
		if ( !hitboxTags || tr.Hitbox?.Tags is null )
			return tags;

		var merged = new TagSet();
		if ( tags is not null ) merged.Add( tags );
		merged.Add( tr.Hitbox.Tags );
		return merged;
	}

	readonly record struct BulletHit( PelletClaim Pellet, Vector3 Impulse, Hitbox Hitbox = null, PhysicsShape Shape = null, bool UntaggedBullet = false )
	{
		public IDamageable Target { get; } = Pellet.HitObject.GetComponentInParent<IDamageable>();
		public bool IsBullet => UntaggedBullet || Pellet.Tags?.Contains( "bullet" ) == true || Pellet.Tags?.Contains( "buckshot" ) == true;
	}

	static BulletHit FromTrace( in SceneTraceResult tr, float force, TagSet tags, bool hitboxTags = true )
	{
		var hitTags = MergeHitboxTags( tr, tags, hitboxTags );
		if ( tags is not null && ReferenceEquals( hitTags, tags ) ) hitTags = new TagSet( tags.TryGetAll() );
		var pellet = new PelletClaim( tr.StartPosition, tr.HitPosition, tr.Direction, tr.GameObject, hitTags ) { Bone = tr.Hitbox?.Bone?.Index };
		return new( pellet, tr.Direction.Normal * force, tr.Hitbox, tr.Shape, tags is null );
	}

	readonly record struct BodyImpulse( Vector3 Point, Vector3 Linear, Vector3 Angular );

	// Local to one trigger pull so firing another weapon from a damage callback is safe.
	struct MultiDamage
	{
		IDamageable target;
		DamageInfo pending;
		List<DamageInfo> earlierHits;
		Vector3 totalImpulse;
		Dictionary<Rigidbody, BodyImpulse> remoteImpulses;

		public void Dispatch( in BulletHit hit, float amount, GameObject attacker, GameObject weapon )
		{
			var (origin, position, _, obj, tags) = hit.Pellet;
			if ( hit.Target is not null && !ReferenceEquals( target, hit.Target ) ) ApplyDamage();
			if ( !obj.IsValid() || obj.IsDestroyed ) return;

			var impulse = hit.Impulse;
			if ( hit.Target is not null )
			{
				var damage = new DamageInfo( amount, attacker, weapon )
				{
					Origin = origin,
					Position = position,
					Hitbox = hit.Hitbox,
					Shape = hit.Shape,
					Tags = tags ?? new(),
					Impulse = hit.Impulse
				};

				// A pane can open a hole here, before the weapon traces its next pellet.
				var handled = hit.Target.OnTraceAttack( damage );
				impulse = damage.Impulse.GetValueOrDefault();
				if ( !handled )
				{
					totalImpulse += impulse;
					// Damage listeners use hitgroup tags. Keep head and body damage distinct.
					if ( pending is not null && !pending.Tags.TokenSet.SetEquals( damage.Tags.TokenSet ) )
						(earlierHits ??= new()).Add( pending );
					else if ( pending is not null )
					{
						damage.Damage += pending.Damage;
						damage.Impulse = damage.Impulse.GetValueOrDefault() + pending.Impulse.GetValueOrDefault();
					}
					if ( hit.IsBullet ) damage.ImpulseOnDeath = new( totalImpulse, hit.Pellet.Bone ?? -1 );
					target = hit.Target;
					pending = damage;
				}
			}

			var body = obj.IsValid() ? obj.GetComponentInParent<Rigidbody>() : null;
			if ( !body.IsValid() || impulse == Vector3.Zero ) return;
			if ( body.IsProxy && body.Network.Owner is not null )
			{
				remoteImpulses ??= new();
				if ( !remoteImpulses.TryGetValue( body, out var sum ) )
					sum = new( position, default, default );

				// Sum the moments about the first contact. The owner can apply the result at that same point.
				remoteImpulses[body] = new( sum.Point, sum.Linear + impulse, sum.Angular + Vector3.Cross( position - sum.Point, impulse ) );
			}
			else body.ApplyImpulseAt( position, impulse );
		}

		public void Apply()
		{
			if ( remoteImpulses is not null )
			{
				foreach ( var (body, sum) in remoteImpulses )
				{
					if ( !body.IsValid() || body.Network.Owner is not { } owner ) continue;
					using ( Rpc.FilterInclude( owner ) )
						ApplyRemoteImpulse( body, sum.Point, sum.Linear, sum.Angular );
				}
			}
			ApplyDamage();
		}

		void ApplyDamage()
		{
			if ( pending is null ) return;
			if ( earlierHits is not null )
			{
				foreach ( var hit in earlierHits )
				{
					hit.ImpulseOnDeath = pending.ImpulseOnDeath;
					Deliver( hit );
				}
				earlierHits.Clear();
			}
			Deliver( pending );
			target = null;
			pending = null;
			totalImpulse = default;
		}

		readonly void Deliver( DamageInfo hit )
		{
			if ( target is not Component c || !c.IsValid() || c.GameObject.IsDestroyed ) return;
			if ( target is Prop { IsProxy: true } prop && prop.Network.Owner is { } owner )
			{
				using ( Rpc.FilterInclude( owner ) )
					ApplyRemoteBulletHit( prop, hit.Origin, hit.Position, hit.Impulse.GetValueOrDefault(), hit.Damage, hit.Attacker, hit.Weapon, hit.Tags );
			}
			else target.OnDamage( hit );
		}
	}

	[Rpc.Broadcast( NetFlags.HostOnly | NetFlags.Reliable )]
	static void ApplyRemoteBulletHit( Prop prop, Vector3 origin, Vector3 position, Vector3 impulse, float damage, GameObject attacker, GameObject weapon, TagSet tags )
	{
		if ( prop.IsValid() && !prop.IsProxy )
			prop.OnDamage( new DamageInfo( damage, attacker, weapon ) { Origin = origin, Position = position, Impulse = impulse, Tags = tags ?? new() } );
	}

	[Rpc.Broadcast( NetFlags.HostOnly | NetFlags.Reliable )]
	static void ApplyRemoteImpulse( Rigidbody body, Vector3 point, Vector3 linear, Vector3 angular )
	{
		if ( !body.IsValid() || body.IsProxy ) return;
		body.ApplyImpulseAt( point, linear );
		if ( angular != Vector3.Zero ) body.PhysicsBody?.ApplyAngularImpulse( angular );
	}

	/// <summary>
	/// Fires a volley of bullets - one trace per pellet, each randomly deflected within
	/// <paramref name="spread"/>, resolved through <see cref="ShootBullet(SceneTraceResult, float, float, GameObject, GameObject, TagSet, bool)"/>
	/// (GMod's <c>FireBullets</c>). A pure utility like ShootBullet - damage and impulse apply on the
	/// host only. Returns every pellet's trace so the caller can drive tracers and impacts.
	/// </summary>
	/// <param name="scene">Scene to trace in.</param>
	/// <param name="ray">Origin and direction the volley is centred on.</param>
	/// <param name="count">How many pellets to fire.</param>
	/// <param name="spread">Spread cone in degrees - x wide, y tall.</param>
	/// <param name="distance">How far each pellet travels.</param>
	/// <param name="radius">Pellet radius - 0 for a thin ray, higher to be forgiving.</param>
	/// <param name="damage">Damage dealt by each pellet.</param>
	/// <param name="force">Impulse applied by each pellet to the hit physics body.</param>
	/// <param name="attacker">Who fired this - credited for the damage and ignored by the traces.</param>
	/// <param name="weapon">The weapon GameObject, recorded on the damage.</param>
	/// <param name="ignore">Hierarchy to ignore. Defaults to <paramref name="attacker"/>.</param>
	/// <param name="tags">Optional damage tags (e.g. "bullet").</param>
	public static SceneTraceResult[] ShootBullets( Scene scene, Ray ray, int count, Vector2 spread, float distance, float radius, float damage, float force, GameObject attacker, GameObject weapon, GameObject ignore = null, TagSet tags = null )
		=> TraceVolley( scene, ray, count, spread, distance, radius, damage, force, attacker, weapon, ignore ?? attacker, tags, null );

	static SceneTraceResult[] TraceVolley( Scene scene, Ray ray, int count, Vector2 spread, float distance, float radius, float damage, float force,
		GameObject attacker, GameObject weapon, GameObject ignore, TagSet tags, BaseCombatWeapon firingWeapon )
	{
		var results = new SceneTraceResult[Math.Max( 0, count )];
		var volley = new MultiDamage();
		List<PelletClaim> claims = null;
		for ( var i = 0; i < results.Length; i++ )
		{
			var pellet = ray with { Forward = ray.Forward.WithAimCone( spread.x, spread.y ) };
			var trace = firingWeapon is null ? TraceBullet( scene, pellet, distance, radius, ignore ) : firingWeapon.BulletTrace( pellet, distance, radius ).Run();
			results[i] = trace;
			if ( !trace.Hit || !trace.GameObject.IsValid() ) continue;

			if ( Networking.IsHost )
				volley.Dispatch( FromTrace( trace, firingWeapon?.HitForce( trace.GameObject, force ) ?? force, tags ), damage, attacker, weapon );
			else if ( firingWeapon is { IsProxy: false } && firingWeapon.TryBuildPelletClaim( trace, tags, hitboxTags: true, out var claim ) )
				(claims ??= new()).Add( claim );
		}
		volley.Apply();
		if ( claims is not null ) firingWeapon.SendShotClaim( damage, force, claims.ToArray() );
		return results;
	}

	/// <summary>
	/// The GameObject credited for this weapon's damage: an explicit trigger attacker, its <see cref="Holder"/>,
	/// or the weapon itself when unheld. Override to change attribution; use the base value to honor explicit attackers.
	/// </summary>
	protected virtual GameObject Attacker => _attackAttacker ?? Holder?.GameObject ?? GameObject;

	/// <summary>
	/// The impulse one of this weapon's hits applies to <paramref name="target"/>, decided on the host.
	/// </summary>
	protected virtual float GetHitForce( GameObject target, float force ) => force;

	float HitForce( GameObject target, float force )
	{
		if ( !target.IsValid() )
			return force;

		var result = GetHitForce( target, force );
		return float.IsFinite( result ) ? Math.Max( result, 0f ) : 0f;
	}

	/// <summary>
	/// The trace used for this weapon's bullets. Base traces against hitboxes and ignores the
	/// holder's hierarchy (or the weapon itself when unheld). Override to add collision rules or filters.
	/// </summary>
	protected virtual SceneTrace BulletTrace( Ray ray, float distance, float radius )
	{
		return Scene.Trace.Ray( ray, distance )
			.IgnoreGameObjectHierarchy( Holder?.GameObject ?? GameObject )
			.WithoutTags( "trigger", "playerclip" )
			.Radius( radius )
			.UseHitboxes();
	}

	/// <summary>
	/// Resolve a bullet trace you ran yourself - damage, impulse and hitbox tags, credited to
	/// <see cref="Attacker"/>. When the host controls the weapon (seats, NPCs, a host-owned weapon)
	/// the damage applies immediately. On the owning client the hit is sent to the host as a claim -
	/// the client's trace decides where the shot landed, the host applies (or rejects) the damage.
	/// See BaseCombatWeapon.HitClaims. Without <paramref name="tags"/> the damage carries the weapon's
	/// <see cref="AttackDamageTags"/>; pass an empty set for none.
	/// </summary>
	protected SceneTraceResult ShootBullet( SceneTraceResult tr, float damage, float force, TagSet tags = null, bool hitboxTags = true )
	{
		tags = ResolveDamageTags( tags );

		if ( Networking.IsHost )
			return ShootBullet( tr, damage, HitForce( tr.GameObject, force ), Attacker, GameObject, tags, hitboxTags );

		// Only the owner can claim hits with this weapon.
		if ( IsProxy )
			return tr;

		if ( TryBuildPelletClaim( tr, tags, hitboxTags, out var pellet ) )
			SendShotClaim( damage, force, new[] { pellet } );

		return tr;
	}

	/// <summary>
	/// Fires a bullet from this weapon's <see cref="BaseCombatWeapon.AimRay"/> - traced with
	/// <see cref="BulletTrace"/>, resolved through <see cref="ShootBullet(SceneTraceResult,float,float,TagSet,bool)"/>,
	/// which says what tags the damage carries.
	/// </summary>
	protected SceneTraceResult ShootBullet( float distance, float radius, float damage, float force, TagSet tags = null )
	{
		var tr = BulletTrace( AimRay, distance, radius ).Run();
		return ShootBullet( tr, damage, force, tags );
	}

	/// <summary>
	/// Fires a volley of bullets from this weapon's <see cref="BaseCombatWeapon.AimRay"/> - one
	/// <see cref="BulletTrace"/> per pellet, each randomly deflected within <paramref name="spread"/>
	/// degrees. On the host the damage applies immediately; on the owning client the whole volley is
	/// claimed to the host in a single message (see BaseCombatWeapon.HitClaims). Returns every pellet's
	/// trace so the caller can drive tracers and impacts. Without <paramref name="tags"/> the damage carries
	/// the weapon's <see cref="AttackDamageTags"/>; pass an empty set for none.
	/// </summary>
	protected SceneTraceResult[] ShootBullets( int count, Vector2 spread, float distance, float radius, float damage, float force, TagSet tags = null )
		=> TraceVolley( Scene, AimRay, count, spread, distance, radius, damage, force, Attacker, GameObject, null, ResolveDamageTags( tags ), this );
}
