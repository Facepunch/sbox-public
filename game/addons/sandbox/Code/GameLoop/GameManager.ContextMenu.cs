public sealed partial class GameManager
{
	/// <summary>
	/// Adds the drive action for objects the local player can control.
	/// </summary>
	[ContextMenu( Order = 50 )]
	static void BuildDriveMenu( ContextMenuBuilder menu )
	{
		var target = menu.Target;
		var player = Player.FindLocalPlayer();
		if ( !player.IsValid() || player.IsSeated || !Player.CanDrive( target, Connection.Local ) ) return;

		menu.AddOption( "#spawnmenu.inspect.drive", () => player.Drive( target ), "gamepad", !Player.IsHeld( target ) );
	}

	/// <summary>
	/// Adds the fire action appropriate to the object's current state.
	/// </summary>
	[ContextMenu( Order = 100 )]
	static void BuildFireMenu( ContextMenuBuilder menu )
	{
		var target = menu.Target;
		if ( IsOnFire( target ) )
		{
			menu.AddOption( "#spawnmenu.inspect.extinguish", () => ExtinguishInspectedObject( target ), "fire_extinguisher" );
		}
		else if ( !target.Tags.Has( "player" ) )
		{
			menu.AddOption( "#spawnmenu.inspect.ignite", () => IgniteInspectedObject( target ), "local_fire_department" );
		}
	}

	/// <summary>
	/// Adds an unbreakable checkbox for props with current or model-defined health.
	/// </summary>
	[ContextMenu( Order = 170 )]
	static void BuildBreakabilityMenu( ContextMenuBuilder menu )
	{
		var prop = menu.Target.GetComponent<Prop>();
		if ( !prop.IsValid() || (prop.Health <= 0 && prop.Model?.Data.Health is not > 0) ) return;

		// Closing lets the next menu reflect the host's updated Break action and health.
		menu.AddToggle( "#spawnmenu.inspect.unbreakable", prop.Health <= 0,
			unbreakable => SetPropBreakable( prop, !unbreakable ), "shield" ).StaysOpen = false;
	}

	/// <summary>
	/// Adds deletion for non-player objects.
	/// </summary>
	[ContextMenu( Order = 200 )]
	static void BuildDeleteMenu( ContextMenuBuilder menu )
	{
		var target = menu.Target;
		if ( target.Tags.Has( "player" ) ) return;

		menu.AddOption( "#spawnmenu.inspect.delete", () => DeleteInspectedObject( target ), "delete" );
	}

	/// <summary>
	/// Adds the break action for damageable props.
	/// </summary>
	[ContextMenu( Order = 300 )]
	static void BuildBreakMenu( ContextMenuBuilder menu )
	{
		var prop = menu.Target.GetComponent<Prop>();
		if ( !prop.IsValid() || prop.Health <= 0 ) return;

		menu.AddOption( "#spawnmenu.inspect.break", () => BreakInspectedProp( prop ), "flare" );
	}

	/// <summary>
	/// Delete an object from the Inspector context menu.
	/// </summary>
	[Rpc.Host]
	internal static void DeleteInspectedObject( GameObject go )
	{
		if ( !go.IsValid() || go.IsProxy ) return;
		if ( !go.HasAccess( Rpc.Caller ) ) return;
		if ( go.Tags.Has( "player" ) ) return;

		go.Destroy();
	}

	/// <summary>
	/// Axis lock menu
	/// </summary>
	[ContextMenu( Order = 150 )]
	private static void BuildAxisLockMenu( ContextMenuBuilder builder )
	{
		var target = builder.Target;
		if ( !target.GetComponent<Prop>().IsValid() && !target.GetComponent<BuilderProp>().IsValid() ) return;

		var menu = builder.AddSubmenu( "#spawnmenu.inspect.axis_lock", "lock" );
		Sandbox.UI.Menu pitch = null, yaw = null, roll = null, unlock = null;

		pitch = AddAxisLockOption( menu, target, "Pitch", Apply );
		yaw = AddAxisLockOption( menu, target, "Yaw", Apply );
		roll = AddAxisLockOption( menu, target, "Roll", Apply );

		menu.AddSeparator();

		AddAxisLockPreset( menu, "spawnmenu.inspect.axis_lock_full", "lock", () => Set( true, true, true ) );
		AddAxisLockPreset( menu, "spawnmenu.inspect.axis_lock_upright", "vertical_align_top", () => Set( true, false, true ) );
		unlock = AddAxisLockPreset( menu, "spawnmenu.inspect.axis_lock_unlock_all", "lock_open", () => Set( false, false, false ) );

		UpdateUnlock();

		void Set( bool p, bool y, bool r )
		{
			pitch.Checked = p;
			yaw.Checked = y;
			roll.Checked = r;
			Apply();
		}

		void Apply()
		{
			SetAxisLocks( target, pitch.Checked, yaw.Checked, roll.Checked );
			UpdateUnlock();
		}

		void UpdateUnlock() => unlock.Enabled = pitch.Checked || yaw.Checked || roll.Checked;
	}

	private static Sandbox.UI.Menu AddAxisLockOption( ContextMenuBuilder menu, GameObject target, string axis, Action changed )
	{
		var text = $"#spawnmenu.inspect.lock_{axis.ToLowerInvariant()}";
		return menu.AddToggle( text, IsAxisLocked( target, axis ), _ => changed() );
	}

	private static Sandbox.UI.Menu AddAxisLockPreset( ContextMenuBuilder menu, string phrase, string icon, Action action )
	{
		var option = menu.AddOption( $"#{phrase}", action, icon );
		option.StaysOpen = true;
		return option;
	}

	/// <summary>
	/// Set the object's rotation locks from the Inspector context menu
	/// </summary>
	[Rpc.Host]
	internal static void SetAxisLocks( GameObject go, bool pitch, bool yaw, bool roll )
	{
		if ( !go.IsValid() || go.IsProxy ) return;
		if ( !go.HasAccess( Rpc.Caller ) ) return;

		PhysicsLock Change( PhysicsLock locking )
		{
			locking.Pitch = pitch;
			locking.Yaw = yaw;
			locking.Roll = roll;
			return locking;
		}

		foreach ( var rb in go.GetComponentsInChildren<Rigidbody>( true ) )
		{
			rb.Locking = Change( rb.Locking );
		}

		foreach ( var mp in go.GetComponentsInChildren<ModelPhysics>( true ) )
		{
			mp.Locking = Change( mp.Locking );
		}

		// Locking isn't synced, so send a snapshot for clients' menu state
		if ( go.Network.Active )
		{
			go.Network.Refresh();
		}
	}

	/// <summary>
	/// Is this rotation axis locked on the object's physics bodies?
	/// </summary>
	internal static bool IsAxisLocked( GameObject go, string axis )
	{
		if ( !go.IsValid() ) return false;

		var rb = go.GetComponentInChildren<Rigidbody>( true );
		if ( !rb.IsValid() ) return false;

		var locking = rb.Locking;
		return axis switch
		{
			"Pitch" => locking.Pitch,
			"Yaw" => locking.Yaw,
			"Roll" => locking.Roll,
			_ => false
		};
	}

	/// <summary>
	/// Tags that turn off a prop's collisions with everything but the world, or with the world.
	/// Their rules live in ProjectSettings/Collision.config.
	/// </summary>
	internal const string NoPropCollisionsTag = "nocollide_props";
	internal const string NoWorldCollisionsTag = "nocollide_world";

	/// <summary>
	/// Collisions menu
	/// </summary>
	[ContextMenu( Order = 160 )]
	private static void BuildCollisionsMenu( ContextMenuBuilder builder )
	{
		var target = builder.Target;
		if ( !target.GetComponent<Prop>().IsValid() && !target.GetComponent<BuilderProp>().IsValid() ) return;

		var menu = builder.AddSubmenu( "#spawnmenu.inspect.collisions", "layers" );
		Sandbox.UI.Menu props = null, world = null;

		props = AddCollisionOption( menu, target, "spawnmenu.inspect.prop_collisions", NoPropCollisionsTag, Apply );
		world = AddCollisionOption( menu, target, "spawnmenu.inspect.world_collisions", NoWorldCollisionsTag, Apply );

		void Apply() => SetCollisions( target, props.Checked, world.Checked );
	}

	private static Sandbox.UI.Menu AddCollisionOption( ContextMenuBuilder menu, GameObject target, string phrase, string tag, Action changed )
	{
		return menu.AddToggle( $"#{phrase}", !target.Tags.Has( tag ), _ => changed() );
	}

	/// <summary>
	/// Turn the object's prop and world collisions on or off from the Inspector context menu
	/// </summary>
	[Rpc.Host]
	internal static void SetCollisions( GameObject go, bool props, bool world )
	{
		if ( !go.IsValid() || go.IsProxy ) return;
		if ( !go.HasAccess( Rpc.Caller ) ) return;

		go.Tags.Set( NoPropCollisionsTag, !props );
		go.Tags.Set( NoWorldCollisionsTag, !world );

		if ( go.Network.Active )
		{
			go.Network.Refresh();
		}
	}

	/// <summary>
	/// Set whether a prop can take damage. Re-enabling damage restores the model's default health.
	/// </summary>
	[Rpc.Host]
	internal static void SetPropBreakable( Prop prop, bool breakable )
	{
		if ( !prop.IsValid() || prop.IsProxy ) return;
		if ( !prop.GameObject.HasAccess( Rpc.Caller ) ) return;

		if ( breakable )
		{
			if ( prop.Health > 0 || prop.Model?.Data.Health is not > 0 ) return;

			prop.Health = prop.Model.Data.Health;
		}
		else
		{
			prop.Health = 0;
		}
	}

	/// <summary>
	/// Break (gib) a prop from the Inspector context menu.
	/// </summary>
	[Rpc.Host]
	internal static void BreakInspectedProp( Prop prop )
	{
		if ( !prop.IsValid() || prop.IsProxy ) return;
		if ( !prop.GameObject.HasAccess( Rpc.Caller ) ) return;

		var damageable = prop.GetComponent<Component.IDamageable>();
		if ( damageable is null ) return;

		var dmg = new DamageInfo( 999999, null, null );
		dmg.Tags.Add( DamageTags.GibAlways );
		damageable.OnDamage( in dmg );
	}

	/// <summary>
	/// Set an object on fire from the Inspector context menu. The engine's FireDamage component
	/// damages every IDamageable under the root until it breaks. Objects that can't break (unbreakable
	/// props, non-damageable entities) just keep burning.
	/// </summary>
	[Rpc.Host]
	internal static void IgniteInspectedObject( GameObject go )
	{
		if ( !go.IsValid() || go.IsProxy ) return;
		if ( !go.HasAccess( Rpc.Caller ) ) return;
		if ( go.Tags.Has( "player" ) ) return;
		if ( IsOnFire( go ) ) return;

		// Props already know how to burn. Prop.IsOnFire is never reset (protected setter), so a prop
		// that was extinguished and re-ignited falls through to the generic path below.
		if ( go.GetComponent<Prop>() is { IsOnFire: false } prop )
		{
			prop.Ignite();
			return;
		}

		// Everything else gets the same fire prefab Prop.Ignite uses, parented to the root
		var firePrefab = ResourceLibrary.Get<PrefabFile>( "/prefabs/engine/ignite.prefab" );
		if ( firePrefab is null )
		{
			Log.Warning( "Can't find /prefabs/engine/ignite.prefab" );
			return;
		}

		var fire = GameObject.Clone( firePrefab, new CloneConfig { Parent = go, Transform = global::Transform.Zero, StartEnabled = true } );
		if ( !fire.IsValid() ) return;

		fire.RunEvent<ParticleModelEmitter>( x => x.Target = go );

		if ( fire.Network.Active )
		{
			fire.Network.Refresh( fire );
		}
	}

	/// <summary>
	/// Put out a burning object from the Inspector context menu. Removes every fire effect
	/// (anything carrying a FireDamage) under the root; descendant destruction is networked.
	/// </summary>
	[Rpc.Host]
	internal static void ExtinguishInspectedObject( GameObject go )
	{
		if ( !go.IsValid() || go.IsProxy ) return;
		if ( !go.HasAccess( Rpc.Caller ) ) return;

		foreach ( var fire in go.GetComponentsInChildren<FireDamage>( true ).ToArray() )
		{
			if ( !fire.IsValid() ) continue;

			var fireObject = fire.GameObject;
			fireObject.Destroy();

			// Destroying a descendant is only broadcast when we refresh it
			if ( go.Network.Active )
			{
				go.Network.Refresh( fireObject );
			}
		}
	}

	/// <summary>
	/// Is this object currently burning? Works on clients too, since the fire prefab is replicated
	/// as a child of the root. Deliberately not Prop.IsOnFire: that flag is never cleared.
	/// </summary>
	internal static bool IsOnFire( GameObject go )
	{
		if ( !go.IsValid() ) return false;
		return go.GetComponentInChildren<FireDamage>( true ).IsValid();
	}
}
