/// <summary>
/// A vehicle an NPC can drive. The NPC sits in <see cref="DriverSeat"/> and works the controls through
/// <see cref="SetDriverInput"/>, like a player would. What the controls do is up to the vehicle.
/// </summary>
public interface INpcDrivable : IValid
{
	GameObject GameObject { get; }

	BaseChair DriverSeat { get; }

	/// <summary>
	/// Speed along the vehicle's forward, negative when going backwards.
	/// </summary>
	float ForwardSpeed { get; }

	/// <summary>
	/// The steering input, -1 to 1, that drives the vehicle around a circle of this radius, positive to the right.
	/// Infinity is straight ahead.
	/// </summary>
	float GetSteeringInput( float turnRadius ) => (200f / turnRadius).Clamp( -1f, 1f );

	/// <summary>
	/// Set by the NPC every update. If it stops being set, the vehicle should stop. Host only.
	/// </summary>
	/// <param name="forward">Accelerator, 0 to 1.</param>
	/// <param name="back">Brake and reverse, 0 to 1.</param>
	/// <param name="steering">-1 full left to 1 full right.</param>
	void SetDriverInput( float forward, float back, float steering, bool handbrake = false, bool boost = false );
}
