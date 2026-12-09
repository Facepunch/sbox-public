using Sandbox.Npcs.Driver;
using Sandbox.Npcs.Tasks;

namespace Sandbox.Npcs.Schedules;

/// <summary>
/// Walk to a vehicle's driver's seat and get in.
/// </summary>
public sealed class EnterVehicleSchedule : BaseSchedule
{
	private const float Reach = 220f;

	public INpcDrivable Vehicle { get; set; }

	public override int Priority => SchedulePriorities.Ambient;

	protected override void OnStart()
	{
		AddTask( new MoveToTask( Vehicle.DriverSeat.GameObject, 50f ) );
	}

	protected override bool ShouldCancel() => !Vehicle.IsValid() || !Vehicle.DriverSeat.IsValid() || Vehicle.DriverSeat.IsOccupied;

	protected override void OnEnd()
	{
		if ( Npc is not DriverNpc { IsSeated: false } driver || !Vehicle.IsValid() || !Vehicle.DriverSeat.IsValid() )
			return;

		// The walk can end short, against the vehicle's side
		if ( Vehicle.DriverSeat.WorldPosition.Distance( driver.WorldPosition ) <= Reach && driver.GetIn( Vehicle ) )
			return;

		driver.Avoid( Vehicle, 10f );
	}
}
