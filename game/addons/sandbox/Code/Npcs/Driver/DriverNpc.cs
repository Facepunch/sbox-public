using Sandbox.Npcs.Schedules;

namespace Sandbox.Npcs.Driver;

/// <summary>
/// Walks to the nearest free <see cref="INpcDrivable"/>, gets in and drives it around, or wherever
/// <see cref="DriveTo"/> sends it.
/// </summary>
[Title( "Driver NPC" ), Category( "NPCs" ), Icon( "airline_seat_recline_normal" )]
public sealed partial class DriverNpc : BaseNpc
{
	public override string Faction => Factions.Citizen;

	[Property, Group( "Driving" )] public float VehicleSearchRadius { get; set; } = 3000f;

	/// <summary>
	/// Drive around when there's nowhere to go.
	/// </summary>
	[Property, Group( "Driving" )] public bool Roams { get; set; } = true;

	[Property, Group( "Driving" )] public float RoamSpeed { get; set; } = 600f;

	/// <summary>
	/// Steer and brake for obstacles, water and unsupported ground.
	/// </summary>
	[Property, Group( "Driving" )] public bool AvoidsObstacles { get; set; } = true;

	/// <summary>
	/// Prefer road-tagged ground and road/asphalt surfaces when a safe route is available.
	/// </summary>
	[Property, Group( "Driving" )] public bool PrefersRoads { get; set; } = true;

	public INpcDrivable Vehicle { get; private set; }

	public Vector3? Destination { get; private set; }

	/// <summary>
	/// Stopped at a <see cref="Destination"/> it was told to stop at.
	/// </summary>
	public bool HasArrived { get; private set; }

	private const float BrakingDeceleration = 260f;
	private const float TurnSpeedFraction = 0.35f;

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
	private TimeSince _sinceMoving;
	private TimeSince _sinceUpright;
	private TimeUntil _lookAgain;
	private TimeUntil _waterCheckAgain;
	private TimeUntil _rearCheckAgain;
	private TimeUntil _vehicleSearchAgain;
	private float _rearClearance;
	private bool _backOutStarted;
	private TimeSince _sinceBlocked;

	private readonly Dictionary<INpcDrivable, TimeUntil> _avoidedVehicles = new();

	public bool GetIn( INpcDrivable vehicle )
	{
		return vehicle.IsValid() && vehicle.DriverSeat.IsValid() && !IsInWater( vehicle.GameObject ) && EnterSeat( vehicle.DriverSeat );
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
		_backingOut = false;
		_separating = false;
		_separationPeer = null;
		_sinceProgress = 0;
		_sinceMoving = 0;
		_lookAgain = 0f;
		_progressPosition = Vehicle.IsValid() ? Vehicle.GameObject.WorldPosition : WorldPosition;
		_jamPosition = _progressPosition;
		_sinceJamProgress = 0f;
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
		_separating = false;
		_separationPeer = null;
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
		if ( !_vehicleSearchAgain )
			return null;

		_vehicleSearchAgain = Game.Random.Float( 1.5f, 2f );
		INpcDrivable nearest = null;
		var nearestDistance = VehicleSearchRadius * VehicleSearchRadius;

		foreach ( var vehicle in Scene.GetAll<INpcDrivable>() )
		{
			if ( !vehicle.IsValid() || !vehicle.DriverSeat.IsValid() || vehicle.DriverSeat.IsOccupied || IsUpsideDown( vehicle ) )
				continue;

			if ( _avoidedVehicles.TryGetValue( vehicle, out var avoidDone ) && !avoidDone )
				continue;

			var distance = vehicle.GameObject.WorldPosition.DistanceSquared( WorldPosition );
			if ( distance >= nearestDistance )
				continue;

			// Do the physics query only after the cheap occupancy, cooldown and distance checks.
			if ( IsInWater( vehicle.GameObject ) )
				continue;

			nearest = vehicle;
			nearestDistance = distance;
		}

		return nearest;
	}

	internal void Avoid( INpcDrivable vehicle, float seconds )
	{
		foreach ( var entry in _avoidedVehicles.ToArray() )
		{
			if ( !entry.Key.IsValid() || entry.Value )
				_avoidedVehicles.Remove( entry.Key );
		}

		_avoidedVehicles[vehicle] = seconds;
	}

	protected override void OnSeatEnter( BaseChair chair )
	{
		Vehicle = chair.Components.GetInAncestorsOrSelf<INpcDrivable>();
		if ( Vehicle.IsValid() && Vehicle.DriverSeat != chair )
			Vehicle = null;

		Halt();
		_blocked = false;
		_backOuts = 0;
		_roamOn = Game.Random.Float( 0.5f, 1.5f );
		_sinceMoving = 0;
		_sinceUpright = 0;
		_sinceBlocked = 0;
		_lookAgain = 0f;
		_waterCheckAgain = Game.Random.Float( 0f, 0.4f );
		_exploreAgain = Game.Random.Float( 0f, 0.8f );
		_exploreIndex = 0;
		_safeAngle = 0f;
		_waitingForTraffic = false;
		_progressPosition = Vehicle.IsValid() ? Vehicle.GameObject.WorldPosition : WorldPosition;
		_sinceProgress = 0;
		_jamPosition = _progressPosition;
		_sinceJamProgress = 0f;
		_separationAgain = Game.Random.Float( 5f, 7f );
	}

	protected override void OnSeatExit( BaseChair chair )
	{
		// Don't climb straight back in after being pulled out
		if ( Vehicle.IsValid() )
			Avoid( Vehicle, 10f );

		Vehicle = null;
		Halt();
		_vehicleSearchAgain = 0f;
	}

	protected override void SeatedThink()
	{
		var vehicle = Vehicle;
		if ( !vehicle.IsValid() )
			return;

		var body = vehicle.GameObject;
		var speed = vehicle.ForwardSpeed;

		if ( _waterCheckAgain )
		{
			_waterCheckAgain = Game.Random.Float( 0.35f, 0.45f );
			if ( IsInWater( body ) )
			{
				AbandonVehicle( vehicle );
				return;
			}
		}

		if ( RightVehicle( vehicle ) )
			return;

		if ( Roams && (Destination is null || (_roaming && HasArrived)) && _roamOn )
			Roam( body );

		if ( Destination is not { } destination || _cruiseSpeed <= 1f )
		{
			_separating = false;
			_separationPeer = null;
			Hold( vehicle, speed );
			return;
		}

		// x ahead, y left
		var local = body.WorldRotation.Inverse * (destination - body.WorldPosition);
		var distance = local.WithZ( 0f ).Length;
		var angle = MathF.Atan2( local.y, local.x ).RadianToDegree();

		if ( HasArrived || (_stopThere && distance <= _arriveDistance) )
		{
			if ( !HasArrived )
			{
				HasArrived = true;
				_roamOn = Game.Random.Float( 5f, 10f );
			}

			_backingOut = false;
			_separating = false;
			_separationPeer = null;
			_sinceMoving = 0;
			Hold( vehicle, speed );
			return;
		}

		if ( body.WorldPosition.DistanceSquared( _jamPosition ) > 100f * 100f )
		{
			_jamPosition = body.WorldPosition;
			_sinceJamProgress = 0f;
			_separationAgain = Game.Random.Float( 5f, 7f );
		}

		if ( _separating )
		{
			ContinueSeparation( vehicle, speed );
			return;
		}

		if ( _backingOut )
		{
			if ( _rearCheckAgain )
			{
				_rearCheckAgain = Game.Random.Float( 0.18f, 0.22f );
				_rearClearance = ProbeDirection( body, -body.WorldRotation.Forward, 250f ).Clearance;
			}

			if ( !_backOutDone && _rearClearance >= 150f )
			{
				if ( !_backOutStarted )
				{
					_backOutStarted = true;
					_backOuts++;
				}
				vehicle.SetDriverInput( 0f, speed > -100f ? 0.5f : 0f, _backOutSteer );
				return;
			}

			_backingOut = false;
			_sinceMoving = 0;

			_lookAgain = 0f;
		}

		LookAhead( body, speed );
		if ( TryTrafficSeparation( vehicle, speed ) )
			return;
		if ( _waitingForTraffic )
		{
			// A queue of healthy cars isn't a string of failed vehicles.
			_sinceProgress = 0;
			_backOuts = 0;
		}
		var steeringDistance = distance;
		if ( AvoidsObstacles || _roaming )
		{
			angle = _safeAngle;
			steeringDistance = MathF.Min( MathF.Max( _clearance, 150f ), 600f );
		}

		// Slow for turns, and in time to stop
		var wanted = _cruiseSpeed * MathX.Lerp( 1f, TurnSpeedFraction, ((MathF.Abs( angle ) - 6f) / 50f).Clamp( 0f, 1f ) );
		if ( _stopThere )
			wanted = MathF.Min( wanted, MathF.Sqrt( 2f * BrakingDeceleration * MathF.Max( distance - _arriveDistance * 0.5f, 0f ) ) + 20f );

		if ( AvoidsObstacles || _roaming )
		{
			// Allow for the probe interval and the vehicle's brake ramp-up.
			var reaction = BrakingDeceleration * 0.6f;
			var safeSpeed = MathF.Sqrt( reaction * reaction + 2f * BrakingDeceleration * MathF.Max( _clearance - 100f, 0f ) ) - reaction;
			wanted = MathF.Min( wanted, safeSpeed );
		}
		if ( _blocked )
			wanted = 0f;

		// Wheel speed alone is not progress: a car can slide or rock against a wall.
		if ( body.WorldPosition.Distance( _progressPosition ) > 350f )
		{
			_progressPosition = body.WorldPosition;
			_sinceProgress = 0;
			_backOuts = 0;
		}
		if ( _sinceProgress > 25f || _backOuts >= 5 )
		{
			AbandonVehicle( vehicle );
			return;
		}

		if ( MathF.Abs( speed ) > 25f || wanted < 40f )
		{
			_sinceMoving = 0;
		}

		// Stuck: back out steering the other way. Blocked for long: back out and go round.
		if ( _sinceMoving > 2.5f )
		{
			BackOut( angle >= 0f );
			return;
		}

		if ( _blocked && _sinceBlocked > (_waitingForTraffic ? 5f : 2f) )
		{
			BackOut( angle < 0f );
			return;
		}

		// Steer around the circle through the destination, positive radius to the right
		var radius = MathF.Abs( angle ) >= 90f
			? (angle > 0f ? -1f : 1f)
			: -MathF.Max( steeringDistance, 1f ) / (2f * MathF.Sin( angle.DegreeToRadian() ));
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

	private void Roam( GameObject body )
	{
		DriveTo( body.WorldPosition + body.WorldRotation.Forward * 1500f, RoamSpeed, false );
		_roaming = true;
		_lookAgain = 0f;
	}

	private void BackOut( bool steerRight )
	{
		_backingOut = true;
		_backOutDone = 1.8f;
		_backOutSteer = steerRight ? 1f : -1f;
		_backOutStarted = false;
		_rearCheckAgain = 0f;
		_rearClearance = 0f;
		_sinceMoving = 0;
		_sinceBlocked = 0;
		_blocked = false;
	}

	// Evaluate clear, supported corridors rather than a pedestrian navmesh destination.
	private void LookAhead( GameObject body, float speed )
	{
		if ( !AvoidsObstacles && !_roaming )
		{
			_blocked = false;
			_sinceBlocked = 0;
			return;
		}

		if ( !_lookAgain )
			return;

		// Desynchronize sensing even when a group of drivers is spawned together.
		_lookAgain = Game.Random.Float( 0.18f, 0.22f );

		var rolling = MathF.Max( speed, 0f );
		var stoppingReach = 150f + rolling * 0.8f + rolling * rolling / (2f * BrakingDeceleration);
		var reach = MathF.Max( stoppingReach, rolling * 2.5f + 300f ).Clamp( 1200f, MaxProbeDistance );
		ChooseDirection( body, reach );
		_blocked = _clearance < 140f;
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
