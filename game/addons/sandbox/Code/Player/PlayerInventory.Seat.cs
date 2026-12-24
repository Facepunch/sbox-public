using Sandbox.Movement;

public sealed partial class PlayerInventory
{
	/// <summary>
	/// True while the player sits in a seat that put their weapons away. While holstered, the player cannot switch weapons.
	/// Seats keep weapons out when <see cref="ISitTarget.AllowWeapons"/> is set and they drive no controls.
	/// <see cref="PlayerSeatHolsterEvent"/> can override this either way.
	/// </summary>
	[Sync( SyncFlags.FromHost )]
	public bool IsSeatHolstered { get; private set; }

	private ISitTarget _seat;
	private BaseCombatWeapon _weaponBeforeSeat;

	protected override bool OnSwitching( BaseInventoryItem item ) => item is null || !IsSeatHolstered;

	protected override void OnFixedUpdate()
	{
		base.OnFixedUpdate();

		if ( !Networking.IsHost ) return;

		var seat = GetComponentInParent<ISitTarget>( false );
		if ( seat == _seat ) return;

		var previous = _seat;
		_seat = seat;

		if ( previous is Component left && left.IsValid() )
			PostControlStopped( left );

		if ( seat is Component sat )
			PostControlStarted( sat );

		if ( IsSeatHolstered )
		{
			var weapon = _weaponBeforeSeat;
			_weaponBeforeSeat = null;
			IsSeatHolstered = false;

			if ( weapon.IsValid() && weapon.Inventory == this )
				Switch( weapon );
		}

		if ( seat is not null )
			HolsterForSeat( seat );
	}

	// Separate methods so the closures are only allocated when the seat changes
	private void PostControlStopped( Component left ) => Scene.RunEvent<Global.IControlEvents>( x => x.OnControlStopped( new ControlEvent { Player = Player, Target = left.GameObject } ) );

	private void PostControlStarted( Component sat ) => Scene.RunEvent<Global.IControlEvents>( x => x.OnControlStarted( new ControlEvent { Player = Player, Target = sat.GameObject } ) );

	private void HolsterForSeat( ISitTarget seat )
	{
		var holsterEvent = new PlayerSeatHolsterEvent { Player = Player, Seat = (seat as Component)?.GameObject, Weapon = ActiveWeapon, Cancelled = seat.AllowWeapons && !DrivesControls( seat ) };
		Local.IPlayerEvents.PostToGameObject( Player.GameObject, e => e.OnSeatHolster( holsterEvent ) );
		Global.IPlayerEvents.Post( e => e.OnPlayerSeatHolster( holsterEvent ) );

		if ( holsterEvent.Cancelled )
			return;

		_weaponBeforeSeat = ActiveWeapon;
		IsSeatHolstered = true;
		ForceHolster();
	}

	/// <summary>
	/// A driver's seat, linked to something it controls. Driving needs the weapon inputs, so these always holster.
	/// Players' own weapons don't count.
	/// </summary>
	private static bool DrivesControls( ISitTarget seat )
	{
		if ( seat is not Component sat ) return false;

		var linked = new LinkedGameObjectBuilder { ComponentSnapshot = new() };
		linked.AddConnected( sat.GameObject );

		return linked.ComponentSnapshot.Any( c => c is IPlayerControllable && c.GetComponentInParent<Player>() is null );
	}
}
