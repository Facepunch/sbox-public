public enum ThrowType
{
	Far = 0,
	Near = 1
}

/// <summary>
/// A throwable grenade weapon
/// Cooks while held — explodes in hand if held too long
/// </summary>
public sealed class HandGrenadeWeapon : BaseSandboxWeapon
{
	public HandGrenadeWeapon()
	{
		// Not a gun: the grenade it throws does the damage.
		AttackDamageTags = [];
	}

	[Property] public GameObject Prefab { get; set; }
	[Property] public float ThrowPower { get; set; } = 1200f;

	/// <summary>
	/// Sound played when the pin is pulled and cooking starts.
	/// </summary>
	[Property] public SoundEvent PinPullSound { get; set; }

	/// <summary>
	/// Sound played when deploying the next grenade after a throw.
	/// </summary>
	[Property] public SoundEvent DeploySound { get; set; }

	/// <summary>
	/// Fuse time in seconds — grenade explodes after this, whether thrown or not.
	/// </summary>
	[Property] public float Lifetime { get; set; } = 3f;

	/// <summary>
	/// Explosion damage radius.
	/// </summary>
	[Property] public float Radius { get; set; } = 256f;

	/// <summary>
	/// Maximum damage at the center.
	/// </summary>
	[Property] public float MaxDamage { get; set; } = 125f;

	/// <summary>
	/// Physics force scale for the explosion.
	/// </summary>
	[Property] public float Force { get; set; } = 1f;

	/// <summary>
	/// Replaces the explosion prefab's own sound when set.
	/// </summary>
	[Property] public SoundEvent ExplosionSound { get; set; }

	[Sync] TimeSince TimeSinceCooked { get; set; }
	[Sync] bool IsCooking { get; set; }
	[Sync] bool IsThrowing { get; set; }
	[Sync] TimeUntil TimeUntilThrown { get; set; }

	ThrowType CurrentThrowType { get; set; } = ThrowType.Far;
	float ThrowBlend { get; set; }

	Sandbox.Animation.GraphParameters ViewModelParameters => ViewModel?.GetComponent<ViewModel>()?.Renderer?.Animation.Parameters;

	public override bool IsInUse() => IsCooking;

	bool _throwAnimationPending;
	SkinnedModelRenderer _animatedBody;
	bool _wasCooking;
	TimeSince _sinceCookEnded = 10f;

	/// <summary>
	/// The throw doesn't go through the base shot effects, so the holder's "b_attack" gesture is
	/// raised here, on every peer, and applied by <see cref="UpdateBodyAnimations"/> for one frame.
	/// </summary>
	[Rpc.Broadcast]
	void BroadcastThrowAnimation()
	{
		_throwAnimationPending = true;
		_sinceThrown = 0;
	}

	/// <summary>
	/// How long the held grenade stays hidden after a throw - it has become the projectile, and the next one appears as the
	/// arm comes back to the hold at the end of the throw animation (like Rust).
	/// </summary>
	[Property, Group( "Throwing" )] public float HiddenAfterThrow { get; set; } = 0.6f;

	/// <summary>
	/// Cosmetic only: the held grenade stays in the hand until the throw animation lets go of it (frame 6 of the Rust throw).
	/// </summary>
	[Property, Group( "Throwing" )] public float HideAtThrowRelease { get; set; } = 0.17f;

	TimeSince _sinceThrown = 10f;
	bool _worldModelHidden;
	bool _redeployPending;

	void UpdateHeldGrenadeVisibility()
	{
		var hide = _sinceThrown >= HideAtThrowRelease && _sinceThrown < HiddenAfterThrow;
		if ( hide == _worldModelHidden || !WorldModel.IsValid() ) return;
		_worldModelHidden = hide;
		foreach ( var r in WorldModel.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) )
			r.Enabled = !hide;

		// The next grenade comes up with the deploy animation, like Rust
		if ( !hide ) _redeployPending = true;
	}

	protected override void UpdateBodyAnimations( SkinnedModelRenderer body )
	{
		base.UpdateBodyAnimations( body );
		UpdateHeldGrenadeVisibility();

		if ( _redeployPending )
		{
			_redeployPending = false;
			if ( body.Animation.Graph is not null )
				body.Animation.Parameters.TrySet( "b_deploy", true );
			else
				body.Set( "b_deploy", true );
		}

		// Arm cocked back while cooking (IsCooking is synced, so everyone sees it). Held a moment past the release so the
		// graph's cook pose can't drop back to idle before the throw's b_attack takes it straight into the throw.
		if ( _wasCooking && !IsCooking ) _sinceCookEnded = 0;
		_wasCooking = IsCooking;
		var cooking = IsCooking || _sinceCookEnded < 0.2f;
		SetBodyCharge( body, cooking );
		_animatedBody = body;

		if ( !_throwAnimationPending ) return;
		_throwAnimationPending = false;

		if ( body.Animation.Graph is not null )
			body.Animation.Parameters.TrySet( "b_attack", true );
		else
			body.Set( "b_attack", true );
	}

	static void SetBodyCharge( SkinnedModelRenderer body, bool charge )
	{
		if ( body.Animation.Graph is not null )
			body.Animation.Parameters.TrySet( "b_charge", charge );
		else
			body.Set( "b_charge", charge );
	}

	/// <summary>
	/// The grenade has left the hand (switched away, dropped or blown up): clear the cook pose from the holder's body, which
	/// is shared with whatever they hold next, and forget any throw in progress so a re-equip starts clean.
	/// </summary>
	void ResetHeldState( bool clearHoldType = false )
	{
		// The body we last animated - by OnDestroy we're already out of the holder's hierarchy, so HolderRenderer is null.
		// Null once holstered, so a grenade destroyed after switching away leaves the new weapon's hold type alone.
		var stillHeld = _animatedBody.IsValid();
		var body = stillHeld ? _animatedBody : HolderRenderer;
		if ( body.IsValid() )
		{
			SetBodyCharge( body, false );

			// Destroyed while still held (the base holster clears the hold type, but destroying skips it), e.g. the last
			// grenade cooking off with nothing to switch to
			if ( clearHoldType && stillHeld )
			{
				if ( body.Animation.Graph is not null )
					body.Animation.Parameters.TrySet( "holdtype", "none" );
				else
					body.Set( "holdtype", "none" );
			}
		}
		_animatedBody = null;

		_wasCooking = false;
		_sinceCookEnded = 10f;
		_throwAnimationPending = false;
		_sinceThrown = 10f;
		_worldModelHidden = false;
		_redeployPending = false;
	}

	protected override void OnEnabled()
	{
		base.OnEnabled();
		SetNextFire( 0.5f );
	}

	protected override void OnHolstered()
	{
		ResetHeldState();
		base.OnHolstered();
	}

	protected override void OnDestroy()
	{
		// Destroying the weapon (last grenade cooked off in hand) doesn't holster it first
		ResetHeldState( clearHoldType: true );
		base.OnDestroy();
	}

	public override void OnPlayerDeath( PlayerDiedParams args )
	{
		if ( !IsCooking ) return;

		// Drop the grenade at your feet
		if ( HasOwner )
			Throw( Owner, Vector3.Down, 0.2f );
	}

	protected override void OnPrimaryPressed() => DropGrenade();
	protected override void OnPrimaryDown() { }

	protected override void OnControl()
	{
		var player = Owner;

		// Wait for throw animation to finish
		if ( IsThrowing )
		{
			if ( TimeUntilThrown )
			{
				IsThrowing = false;

				if ( !HasPrimaryAmmo() )
				{
					Inventory?.SwitchToBest();
					DestroyGameObject();
					return;
				}

				// Deploy next grenade
				if ( DeploySound is not null )
					GameObject.PlaySound( DeploySound );

				ViewModelParameters?.TryTrigger( "b_reload" );
			}

			return;
		}

		// Start cooking on press
		if ( !IsCooking && CanPrimaryAttack() && (Input.Pressed( "Attack1" ) || Input.Pressed( "Attack2" )) )
		{
			IsCooking = true;
			TimeSinceCooked = 0;

			if ( PinPullSound is not null )
				GameObject.PlaySound( PinPullSound );

			ViewModelParameters?.TryTrigger( "b_charge" );
		}

		if ( !IsCooking )
			return;

		// Update throw direction blend
		UpdateThrowType();

		// Cooked too long — explode in hand. Ammo spend + switch/destroy happen host-side in ExplodeInHand.
		if ( TimeSinceCooked > Lifetime )
		{
			IsCooking = false;
			ViewModelParameters?.TryTrigger( "b_reload" );
			ExplodeInHand();
			return;
		}

		// Release both buttons to throw
		if ( !Input.Down( "Attack1" ) && !Input.Down( "Attack2" ) )
		{
			Throw( player );
		}
	}

	void UpdateThrowType()
	{
		bool attack1 = Input.Down( "Attack1" );
		bool attack2 = Input.Down( "Attack2" );

		float target = (attack1 && attack2) ? 0.5f : attack2 ? 1.0f : 0.0f;
		ThrowBlend = ThrowBlend.LerpTo( target, Time.Delta * 3.0f );
		CurrentThrowType = ThrowBlend < 0.4f ? ThrowType.Far : ThrowType.Near;

		ViewModelParameters?.TrySet( "throw_blend", ThrowBlend );
	}

	void Throw( Player player, Vector3? overrideDirection = null, float powerScale = 1f )
	{
		IsCooking = false;

		// Ammo is host-authoritative (spent in SpawnProjectile); here we only check we still have one so
		// the owner-side reserve write can't be reverted by the host into an infinite-grenade dupe.
		if ( !HasPrimaryAmmo() )
		{
			Inventory?.SwitchToBest();
			DestroyGameObject();
			return;
		}

		var direction = overrideDirection ?? player.EyeTransform.Rotation.Forward;

		if ( !overrideDirection.HasValue && CurrentThrowType == ThrowType.Near )
		{
			direction = (direction + Vector3.Up * 0.3f).Normal;
			powerScale *= 0.5f;
		}

		var startPos = GetThrowPosition( player, direction );

		SpawnProjectile( player, startPos, direction, powerScale );

		PlayAttackSound();

		var parameters = ViewModelParameters;
		parameters?.TrySet( "throw_type", (float)CurrentThrowType );
		parameters?.TryTrigger( "b_attack" );
		BroadcastThrowAnimation();

		SetNextFire( 1f );
		IsThrowing = true;
		TimeUntilThrown = 0.5f;
	}

	Vector3 GetThrowPosition( Player player, Vector3 direction )
	{
		var eye = player.EyeTransform;
		var right = eye.Rotation.Right;
		var forward = direction;

		var origin = eye.Position;

		// Underthrow starts lower (waist height)
		if ( CurrentThrowType == ThrowType.Near )
			origin -= Vector3.Up * 20f;

		var target = origin + forward * 18f + right * 8f;

		var tr = Scene.Trace.Box( BBox.FromPositionAndSize( Vector3.Zero, 8f ), origin, target )
			.WithoutTags( "trigger", "ragdoll" )
			.IgnoreGameObjectHierarchy( player.GameObject )
			.Run();

		return tr.Hit ? tr.EndPosition : target;
	}

	[Rpc.Host]
	void DropGrenade()
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( !Prefab.IsValid() ) return;

		var go = Prefab.Clone( WorldPosition );

		var explosive = go.GetOrAddComponent<TimedExplosive>();
		if ( explosive.IsValid() )
		{
			explosive.Lifetime = Lifetime;
			explosive.Radius = Radius;
			explosive.Damage = MaxDamage;
			explosive.Force = Force;
			explosive.ExplosionSound = ExplosionSound;
			explosive.Attacker = Attacker;
		}

		// Don't collide with the weapon we dropped from
		var filter = go.AddComponent<PhysicsFilter>();
		filter.Body = GameObject;

		// No velocity — just drops in place
		go.NetworkSpawn();
	}

	[Rpc.Host]
	void SpawnProjectile( Player player, Vector3 startPos, Vector3 direction, float powerScale )
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		if ( !player.IsValid() ) return;
		if ( !Prefab.IsValid() ) return;

		// Host-authoritative ammo spend - the owner only predicted the throw, the host owns the count.
		TakePrimaryAmmo( 1 );

		var go = Prefab.Clone( startPos );

		// Configure the timed explosive with remaining fuse
		var explosive = go.GetOrAddComponent<TimedExplosive>();
		if ( explosive.IsValid() )
		{
			explosive.Lifetime = MathF.Max( 0.1f, Lifetime - TimeSinceCooked );
			explosive.Radius = Radius;
			explosive.Damage = MaxDamage;
			explosive.Force = Force;
			explosive.ExplosionSound = ExplosionSound;
			explosive.Attacker = player.GameObject;
		}

		var rb = go.GetComponent<Rigidbody>();
		if ( rb.IsValid() )
		{
			var baseVelocity = player.GetComponent<PlayerController>().Velocity;
			rb.Velocity = baseVelocity + direction * (ThrowPower * powerScale) + Vector3.Up * 100f;
			rb.AngularVelocity = go.WorldRotation.Right * 10f;
		}

		// Don't collide with the weapon we threw from
		var filter = go.AddComponent<PhysicsFilter>();
		filter.Body = GameObject;

		go.NetworkSpawn();
	}

	[Rpc.Host]
	void ExplodeInHand()
	{
		if ( !Rpc.Caller.IsHost && Rpc.Caller != Network.Owner ) return;

		// Spawn the explosion directly
		Explosion.Spawn( new ExplosionEvent
		{
			Source = GameObject,
			Attacker = Attacker,
			Position = Owner.IsValid() ? Owner.EyeTransform.Position : WorldPosition,
			Rotation = Rotation.Identity,
			Radius = Radius,
			Damage = MaxDamage,
			ForceScale = Force,
			Sound = ExplosionSound
		} );

		// Spend one grenade host-side; only give up the weapon when the last one is gone (don't discard a
		// remaining stack just because one cooked off in your hand).
		TakePrimaryAmmo( 1 );
		if ( !HasPrimaryAmmo() )
		{
			Inventory?.SwitchToBest();
			DestroyGameObject();
		}
	}

	/// <summary>
	/// Draws the aiming dot with the current grenade availability.
	/// </summary>
	public override void DrawCrosshair( Painter painter, Vector2 center )
	{
		using var scope = painter.Scope();
		var color = !HasPrimaryAmmo() ? CrosshairNoShoot : CrosshairCanShoot;

		painter.BlendMode = BlendMode.Lighten;
		painter.Fill = color;
		painter.Stroke = Stroke.None;
		painter.Circle( center, 3f );
	}
}
