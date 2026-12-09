using Sandbox.Npcs.Schedules;

namespace Sandbox.Npcs.Driver;

/// <summary>
/// Walks to the nearest free <see cref="INpcDrivable"/>, gets in and drives it around, or wherever
/// <see cref="DriveTo"/> sends it.
/// </summary>
[Title( "Driver NPC" ), Category( "NPCs" ), Icon( "airline_seat_recline_normal" )]
public sealed class DriverNpc : BaseNpc
{
	public override string Faction => Factions.Citizen;

	[Property, Group( "Driving" )] public float VehicleSearchRadius { get; set; } = 3000f;

	/// <summary>
	/// Drive around when there's nowhere to go.
	/// </summary>
	[Property, Group( "Driving" )] public bool Roams { get; set; } = true;

	[Property, Group( "Driving" )] public float RoamSpeed { get; set; } = 600f;

	/// <summary>
	/// Brake for players, NPCs and physics objects in the way.
	/// </summary>
	[Property, Group( "Driving" )] public bool AvoidsObstacles { get; set; } = true;

	public INpcDrivable Vehicle { get; private set; }

	public Vector3? Destination { get; private set; }

	/// <summary>
	/// Stopped at a <see cref="Destination"/> it was told to stop at.
	/// </summary>
	public bool HasArrived { get; private set; }

	private const float BrakingDeceleration = 260f;
	private const float TurnSpeedFraction = 0.35f;
	private const float RoamAhead = 600f;
	private const float RoamStopChance = 0.06f;

	private float _cruiseSpeed;
	private bool _stopThere;
	private float _arriveDistance;
	private bool _roaming;
	private TimeUntil _roamOn;

	private bool _blocked;
	private bool _backingOut;
	private float _backOutSteer;
	private int _backOuts;
	private TimeUntil _backOutDone;
	private TimeUntil _pushOn;
	private TimeSince _sinceMoving;
	private TimeSince _sinceUpright;
	private TimeSince _sinceLooked;
	private TimeSince _sinceBlocked;

	private INpcDrivable _avoidVehicle;
	private TimeUntil _avoidDone;

	public bool GetIn( INpcDrivable vehicle )
	{
		return vehicle.IsValid() && vehicle.DriverSeat.IsValid() && EnterSeat( vehicle.DriverSeat );
	}

	/// <summary>
	/// Drive to a point at a speed. With <paramref name="stopThere"/> it stops within <paramref name="arriveDistance"/>,
	/// otherwise it keeps going and expects the next point before it gets there.
	/// </summary>
	public void DriveTo( Vector3 destination, float speed, bool stopThere = true, float arriveDistance = 120f )
	{
		Destination = destination;
		HasArrived = false;
		_cruiseSpeed = MathF.Max( speed, 0f );
		_stopThere = stopThere;
		_arriveDistance = MathF.Max( arriveDistance, 8f );
		_roaming = false;
		_backOuts = 0;
	}

	/// <summary>
	/// Stop where we are and forget the destination.
	/// </summary>
	public void Halt()
	{
		Destination = null;
		HasArrived = false;
		_roaming = false;
		_backingOut = false;
	}

	protected override BaseSchedule SelectSchedule()
	{
		if ( FindVehicle() is { } vehicle )
		{
			var enter = GetSchedule<EnterVehicleSchedule>();
			enter.Vehicle = vehicle;
			return enter;
		}

		return GetSchedule<WanderSchedule>();
	}

	private INpcDrivable FindVehicle()
	{
		INpcDrivable nearest = null;
		var nearestDistance = VehicleSearchRadius * VehicleSearchRadius;

		foreach ( var vehicle in Scene.GetAll<INpcDrivable>() )
		{
			if ( !vehicle.IsValid() || !vehicle.DriverSeat.IsValid() || vehicle.DriverSeat.IsOccupied || IsUpsideDown( vehicle ) )
				continue;

			if ( vehicle == _avoidVehicle && !_avoidDone )
				continue;

			var distance = vehicle.GameObject.WorldPosition.DistanceSquared( WorldPosition );
			if ( distance >= nearestDistance )
				continue;

			nearest = vehicle;
			nearestDistance = distance;
		}

		return nearest;
	}

	internal void Avoid( INpcDrivable vehicle, float seconds )
	{
		_avoidVehicle = vehicle;
		_avoidDone = seconds;
	}

	protected override void OnSeatEnter( BaseChair chair )
	{
		Vehicle = chair.Components.GetInAncestorsOrSelf<INpcDrivable>();
		if ( Vehicle.IsValid() && Vehicle.DriverSeat != chair )
			Vehicle = null;

		Halt();
		_blocked = false;
		_backOuts = 0;
		_roamOn = 1f;
		_sinceMoving = 0;
		_sinceUpright = 0;
		_sinceBlocked = 0;
	}

	protected override void OnSeatExit( BaseChair chair )
	{
		// Don't climb straight back in after being pulled out
		if ( Vehicle.IsValid() )
			Avoid( Vehicle, 10f );

		Vehicle = null;
		Halt();
	}

	protected override void SeatedThink()
	{
		var vehicle = Vehicle;
		if ( !vehicle.IsValid() )
			return;

		var body = vehicle.GameObject;
		var speed = vehicle.ForwardSpeed;

		if ( RightVehicle( vehicle ) )
			return;

		if ( Roams && (Destination is null || (_roaming && HasArrived)) && _roamOn )
			Roam( body, 0f );

		if ( Destination is not { } destination )
		{
			Hold( vehicle, speed );
			return;
		}

		// x ahead, y left
		var local = body.WorldRotation.Inverse * (destination - body.WorldPosition);
		var distance = local.WithZ( 0f ).Length;
		var angle = MathF.Atan2( local.y, local.x ).RadianToDegree();

		if ( _roaming && !_stopThere && distance <= RoamAhead )
		{
			Roam( body, 0f );
			return;
		}

		if ( HasArrived || (_stopThere && distance <= _arriveDistance) )
		{
			if ( !HasArrived )
			{
				HasArrived = true;
				_roamOn = Game.Random.Float( 5f, 10f );
			}

			_backingOut = false;
			_sinceMoving = 0;
			Hold( vehicle, speed );
			return;
		}

		if ( _backingOut )
		{
			if ( !_backOutDone )
			{
				vehicle.SetDriverInput( 0f, 1f, _backOutSteer );
				return;
			}

			_backingOut = false;
			_sinceMoving = 0;

			// Keeps getting stuck: go somewhere else
			if ( _roaming && _backOuts >= 2 )
			{
				Roam( body, 180f );
				return;
			}
		}

		// Slow for turns, and in time to stop
		var wanted = _cruiseSpeed * MathX.Lerp( 1f, TurnSpeedFraction, ((MathF.Abs( angle ) - 6f) / 50f).Clamp( 0f, 1f ) );
		if ( _stopThere )
			wanted = MathF.Min( wanted, MathF.Sqrt( 2f * BrakingDeceleration * MathF.Max( distance - _arriveDistance * 0.5f, 0f ) ) + 20f );

		LookAhead( body, speed );
		if ( _blocked )
			wanted = 0f;

		if ( MathF.Abs( speed ) > 25f || wanted < 40f )
		{
			_sinceMoving = 0;
			if ( MathF.Abs( speed ) > 150f ) _backOuts = 0;
		}

		// Stuck: back out steering the other way. Blocked for long: back out and go round.
		if ( _sinceMoving > 2.5f )
		{
			BackOut( angle >= 0f );
			return;
		}

		if ( _blocked && _sinceBlocked > 6f )
		{
			_pushOn = 4f;
			BackOut( angle < 0f );
			return;
		}

		// Steer around the circle through the destination, positive radius to the right
		var radius = MathF.Abs( angle ) >= 90f
			? (angle > 0f ? -1f : 1f)
			: -MathF.Max( distance, 1f ) / (2f * MathF.Sin( angle.DegreeToRadian() ));
		var steering = vehicle.GetSteeringInput( radius );

		if ( speed < -20f )
			steering = -steering;

		if ( wanted <= 1f )
			Hold( vehicle, speed, steering );
		else if ( speed < wanted - 8f )
			vehicle.SetDriverInput( ((wanted - speed) / 120f).Clamp( 0.25f, 1f ), 0f, steering );
		else if ( speed > wanted + 45f && speed > 20f )
			vehicle.SetDriverInput( 0f, ((speed - wanted) / 220f).Clamp( 0.2f, 1f ), steering );
		else
			vehicle.SetDriverInput( 0f, 0f, steering );
	}

	// Brake while rolling, handbrake once stopped
	private static void Hold( INpcDrivable vehicle, float speed, float steering = 0f )
	{
		if ( speed > 20f )
			vehicle.SetDriverInput( 0f, 1f, steering );
		else if ( speed < -20f )
			vehicle.SetDriverInput( 1f, 0f, steering );
		else
			vehicle.SetDriverInput( 0f, 0f, steering, true );
	}

	private void Roam( GameObject body, float turned )
	{
		var heading = body.WorldRotation.Yaw() + turned + Game.Random.Float( -70f, 70f );
		var point = body.WorldPosition + Rotation.FromYaw( heading ).Forward * Game.Random.Float( 1200f, 3500f );

		DriveTo( Scene.NavMesh?.GetClosestPoint( point ) ?? point, RoamSpeed, Game.Random.Float() < RoamStopChance, 250f );
		_roaming = true;
	}

	private void BackOut( bool steerRight )
	{
		_backingOut = true;
		_backOutDone = 1.8f;
		_backOutSteer = steerRight ? 1f : -1f;
		_backOuts++;
		_sinceMoving = 0;
		_sinceBlocked = 0;
		_blocked = false;
	}

	// Anything that moves within stopping distance ahead
	private void LookAhead( GameObject body, float speed )
	{
		if ( !AvoidsObstacles || !_pushOn )
		{
			_blocked = false;
			_sinceBlocked = 0;
			return;
		}

		if ( _sinceLooked < 0.2f )
			return;

		_sinceLooked = 0;

		var bounds = body.GetBounds();
		var rolling = MathF.Max( speed, 0f );
		var reach = bounds.Size.Length * 0.5f + 60f + rolling * 0.4f + rolling * rolling / (2f * BrakingDeceleration);

		var tr = Scene.Trace.Sphere( 36f, bounds.Center, bounds.Center + body.WorldRotation.Forward * reach )
			.IgnoreGameObjectHierarchy( body.Root )
			.Run();

		var hit = tr.GameObject;
		_blocked = tr.Hit && hit.IsValid() && (hit.Root.Tags.Has( "player" ) || hit.Root.Tags.Has( "npc" ) || hit.Components.GetInAncestorsOrSelf<Rigidbody>().IsValid());
		if ( !_blocked )
			_sinceBlocked = 0;
	}

	private static bool IsUpsideDown( INpcDrivable vehicle ) => vehicle.GameObject.WorldRotation.Up.z <= 0.35f;

	// Put it back on its wheels after resting on its side or roof for a moment
	private bool RightVehicle( INpcDrivable vehicle )
	{
		var body = vehicle.GameObject;
		var rigidbody = body.GetComponent<Rigidbody>();

		if ( !IsUpsideDown( vehicle ) || !rigidbody.IsValid() || rigidbody.Velocity.Length > 60f )
		{
			_sinceUpright = 0;
			return false;
		}

		vehicle.SetDriverInput( 0f, 0f, 0f, true );

		if ( _sinceUpright < 3f )
			return true;

		_sinceUpright = 0;
		_sinceMoving = 0;

		rigidbody.WorldPosition += Vector3.Up * 40f;
		rigidbody.WorldRotation = Rotation.FromYaw( body.WorldRotation.Yaw() );
		rigidbody.Velocity = default;
		rigidbody.AngularVelocity = default;
		return true;
	}
}
