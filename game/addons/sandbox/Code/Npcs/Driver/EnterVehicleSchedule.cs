using Sandbox.Npcs.Tasks;

namespace Sandbox.Npcs.Schedules;

/// <summary>
/// Walk to a vehicle's driver's seat and get in.
/// </summary>
public sealed class EnterVehicleSchedule : BaseSchedule
{
	private const float Reach = 150f;

	public INpcDrivable Vehicle { get; set; }

	/// <summary>
	/// Optional retry policy when an approach ends without boarding.
	/// </summary>
	public Action<INpcDrivable> OnBoardingFailed { get; set; }

	/// <summary>
	/// Optional boarding policy, rechecked on arrival. Defaults to entering the driver's seat.
	/// </summary>
	public Func<INpcDrivable, bool> TryBoardVehicle { get; set; }

	private static readonly Dictionary<INpcDrivable, BaseNpc> Claims = new();
	private bool _claimed;

	/// <summary>
	/// Whether the driver's seat is free and unclaimed by another NPC.
	/// </summary>
	public static bool CanUseVehicle( BaseNpc npc, INpcDrivable vehicle )
	{
		return vehicle.IsValid() && vehicle.DriverSeat.IsValid() && !vehicle.DriverSeat.IsOccupied
			&& (!Claims.TryGetValue( vehicle, out var claimant ) || claimant == npc || !claimant.IsValid());
	}

	public override int Priority => SchedulePriorities.Ambient;

	protected override void OnStart()
	{
		_claimed = CanUseVehicle( Npc, Vehicle );
		if ( !_claimed )
			return;

		Claims[Vehicle] = Npc;
		// Finish immediately when already beside the vehicle; OnEnd boards after the
		// schedule is detached, avoiding re-entrant EnterSeat/StandDown callbacks.
		if ( !WithinReach() )
			AddTask( new MoveToTask( Vehicle.GameObject, Reach * 0.75f ) );
	}

	private bool WithinReach() => Vehicle.IsValid() && Vehicle.DriverSeat.IsValid()
		&& Vehicle.GameObject.GetBounds().ClosestPoint( Npc.WorldPosition ).DistanceSquared( Npc.WorldPosition ) <= Reach * Reach;

	protected override bool ShouldCancel() => !_claimed || !CanUseVehicle( Npc, Vehicle ) || WithinReach();

	protected override void OnEnd()
	{
		try
		{
			if ( !_claimed || !Npc.IsValid() || !Npc.Enabled || !Npc.Active || Npc.IsSeated || !Vehicle.IsValid() )
				return;

			if ( WithinReach() && CanUseVehicle( Npc, Vehicle )
				&& (TryBoardVehicle?.Invoke( Vehicle ) ?? Npc.EnterSeat( Vehicle.DriverSeat )) )
				return;

			OnBoardingFailed?.Invoke( Vehicle );
		}
		finally
		{
			if ( _claimed && Claims.TryGetValue( Vehicle, out var claimant ) && claimant == Npc )
				Claims.Remove( Vehicle );
			_claimed = false;
		}
	}
}
