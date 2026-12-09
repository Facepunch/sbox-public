namespace Sandbox.Npcs;

public partial class BaseNpc
{
	/// <summary>
	/// Sitting in a chair, see <see cref="EnterSeat"/>.
	/// </summary>
	[Sync( SyncFlags.FromHost ), Property, Hide] public bool IsSeated { get; private set; }

	/// <summary>
	/// The chair this NPC sits in, or null.
	/// </summary>
	public BaseChair Seat => IsSeated ? GameObject.Parent?.Components.GetInAncestorsOrSelf<BaseChair>() : null;

	// What sitting switched off, to switch back on when standing up. Saved with the NPC, so a copy can stand up too.
	[Property, Hide] private List<Component> _seatedOff = [];

	/// <summary>
	/// Sit in a chair like a player: the chair carries the NPC and it counts as the occupant.
	/// <see cref="SeatedThink"/> runs in place of <see cref="Think"/> until <see cref="ExitSeat"/>. Host only.
	/// </summary>
	public bool EnterSeat( BaseChair chair )
	{
		if ( !Networking.IsHost || !chair.IsValid() || !CanBeHurt )
			return false;

		if ( IsSeated && Seat == chair )
			return true;

		if ( chair.IsOccupied || KnockdownState != KnockdownStates.None )
			return false;

		if ( IsSeated )
			ExitSeat();

		if ( PhysicsCarrier.IsValid() )
			SetCarrier( null );

		StandDown();

		_seatedOff.Clear();
		SwitchOff( Movement );
		SwitchOff( GetComponent<Rigidbody>() );

		foreach ( var collider in GetComponentsInChildren<Collider>() )
		{
			if ( !collider.IsTrigger )
				SwitchOff( collider );
		}

		GameObject.SetParent( chair.SeatPosition ?? chair.GameObject, false );
		LocalTransform = global::Transform.Zero;
		Transform.ClearInterpolation();

		IsSeated = true;
		OnSeatEnter( chair );
		return true;
	}

	/// <summary>
	/// Get out of the chair, at its best exit point or at <paramref name="exitPoint"/>. Host only.
	/// </summary>
	public void ExitSeat( Vector3? exitPoint = null )
	{
		if ( !Networking.IsHost || !IsSeated )
			return;

		var chair = Seat;
		var position = exitPoint ?? (chair.IsValid() ? chair.FindBestExitPoint() : WorldPosition);
		var rotation = Rotation.FromYaw( WorldRotation.Yaw() );

		IsSeated = false;

		GameObject.SetParent( null, true );
		WorldPosition = position;
		WorldRotation = rotation;
		Transform.ClearInterpolation();

		foreach ( var component in _seatedOff )
		{
			if ( component.IsValid() )
				component.Enabled = true;
		}

		_seatedOff.Clear();

		// Let the mover pick the body up from where we got out
		_wasAirborne = false;
		_activeMover = null;
		UpdateMovement();

		OnSeatExit( chair );
	}

	private void SwitchOff( Component component )
	{
		if ( !component.IsValid() || !component.Enabled )
			return;

		component.Enabled = false;
		_seatedOff.Add( component );
	}

	// Get out rather than go with the chair
	public override void OnParentDestroy()
	{
		if ( IsSeated && Networking.IsHost )
			ExitSeat();
	}

	private void UpdateSeated()
	{
		if ( !Seat.IsValid() )
		{
			ExitSeat();
			return;
		}

		LocalTransform = global::Transform.Zero;

		Animation.SetMove( default );
		Animation.IsGrounded = true;
		Animation.IsCarried = false;

		if ( NpcConVars.Enabled )
			SeatedThink();

		if ( ShowDebugOverlay )
			DrawDebugString();
	}

	/// <summary>
	/// Runs on the host in place of <see cref="Think"/> while seated. Does nothing by default.
	/// </summary>
	protected virtual void SeatedThink() { }

	/// <summary>
	/// Called on the host after sitting down in a chair.
	/// </summary>
	protected virtual void OnSeatEnter( BaseChair chair ) { }

	/// <summary>
	/// Called on the host after getting out of a chair. The chair may be gone.
	/// </summary>
	protected virtual void OnSeatExit( BaseChair chair ) { }
}
