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
	private int _recoverAttempts;
	private TimeUntil _recoverAgain;
	private float _maneuverDirection;
	private INpcDrivable _maneuverObstacle;
	private Vector3 _maneuverStart;
	private TimeUntil _maneuverDone;
	private TimeUntil _maneuverCheck;
	private TimeSince _sinceUpright;
	private TimeUntil _lookAgain;
	private TimeUntil _waterCheckAgain;
	private TimeUntil _vehicleSearchAgain;
	private TimeSince _sinceForwardInterrupted;

	private readonly Dictionary<INpcDrivable, TimeUntil> _avoidedVehicles = new();
	private bool CanUseVehicle( INpcDrivable vehicle ) => EnterVehicleSchedule.CanUseVehicle( this, vehicle );

	private void OnBoardingFailed( INpcDrivable vehicle ) => Avoid( vehicle, 10f );

	public bool GetIn( INpcDrivable vehicle )
	{
		return Enabled && Active && CanUseVehicle( vehicle ) && !IsInWater( vehicle.GameObject ) && EnterSeat( vehicle.DriverSeat );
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
		_recoverAttempts = 0;
		_maneuverDirection = 0f;
		_maneuverObstacle = null;
		_sinceProgress = 0;
		_lookAgain = 0f;
		_progressPosition = Vehicle.IsValid() ? Vehicle.GameObject.WorldPosition : WorldPosition;
	}

	/// <summary>
	/// Stop where we are and forget the destination.
	/// </summary>
	public void Halt()
	{
		Destination = null;
		HasArrived = false;
		_roaming = false;
		_maneuverDirection = 0f;
		_maneuverObstacle = null;
	}

	protected override BaseSchedule SelectSchedule()
	{
		if ( FindVehicle() is { } vehicle )
		{
			var enter = GetSchedule<EnterVehicleSchedule>();
			enter.Vehicle = vehicle;
			enter.OnBoardingFailed ??= OnBoardingFailed;
			enter.TryBoardVehicle ??= GetIn;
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
			if ( !CanUseVehicle( vehicle ) || IsUpsideDown( vehicle ) )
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
		foreach ( var entry in _avoidedVehicles )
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
		_recoverAttempts = 0;
		_roamOn = Game.Random.Float( 0.5f, 1.5f );
		_sinceUpright = 0;
		_lookAgain = 0f;
		_waterCheckAgain = Game.Random.Float( 0f, 0.4f );
		_exploreAgain = Game.Random.Float( 0f, 0.8f );
		_exploreIndex = 0;
		_safeAngle = 0f;
		_clearance = 0f;
		_steeringRadius = float.PositiveInfinity;
		_passing = false;
		_waitingForTraffic = false;
		_trafficVehicle = null;
		_progressPosition = Vehicle.IsValid() ? Vehicle.GameObject.WorldPosition : WorldPosition;
		_sinceProgress = 0;
		_recoverAgain = Game.Random.Float( 5f, 7f );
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
			_maneuverDirection = 0f;
			_maneuverObstacle = null;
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

			_maneuverDirection = 0f;
			_maneuverObstacle = null;
			Hold( vehicle, speed );
			return;
		}

		// Allow progress at turn-limited cruise speeds, including slow scripted drives.
		// After recovery require sustained forward movement, not a particular street length.
		var progressSpeed = MathF.Min( 100f, _cruiseSpeed * TurnSpeedFraction * 0.5f );
		var progressDistance = MathF.Min( 600f, _cruiseSpeed * TurnSpeedFraction * 5f );
		if ( _maneuverDirection != 0f || speed <= progressSpeed )
			_sinceForwardInterrupted = 0f;
		if ( _maneuverDirection == 0f && speed > progressSpeed && (_recoverAttempts == 0 || _sinceForwardInterrupted > 5f)
			&& body.WorldPosition.DistanceSquared( _progressPosition ) > progressDistance * progressDistance )
		{
			_progressPosition = body.WorldPosition;
			_sinceProgress = 0f;
			_recoverAttempts = 0;
			_recoverAgain = Game.Random.Float( 5f, 7f );
		}

		if ( (AvoidsObstacles || _roaming) && _maneuverDirection != 0f )
		{
			ContinueManeuver( vehicle, speed );
			return;
		}

		LookAhead( body, speed );
		if ( (AvoidsObstacles || _roaming) && TryRecovery( vehicle, speed ) )
			return;
		if ( AvoidsObstacles || _roaming )
			angle = _safeAngle;

		// Slow for turns, and in time to stop
		var wanted = _cruiseSpeed * MathX.Lerp( 1f, TurnSpeedFraction, ((MathF.Abs( angle ) - 6f) / 50f).Clamp( 0f, 1f ) );
		if ( (AvoidsObstacles || _roaming) && _passing )
			wanted = MathF.Min( wanted, 100f );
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

		// Steer around the circle through the destination, positive radius to the right
		var radius = AvoidsObstacles || _roaming ? _steeringRadius : MathF.Abs( angle ) >= 90f
			? (angle > 0f ? -1f : 1f)
			: -MathF.Max( distance, 1f ) / (2f * MathF.Sin( angle.DegreeToRadian() ));
		var steering = vehicle.GetSteeringInput( radius );

		if ( speed < -20f )
			steering = -steering;

		if ( wanted <= 1f )
			Hold( vehicle, speed, steering );
		else if ( speed < wanted - MathF.Min( 8f, wanted * 0.1f ) )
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

	// One bounded manoeuvre handles both backing away and separating touching cars.
	private bool TryRecovery( INpcDrivable vehicle, float speed )
	{
		if ( _sinceProgress > (_waitingForTraffic ? 60f : 25f) || (!_waitingForTraffic && _recoverAttempts >= 5) )
		{
			AbandonVehicle( vehicle );
			return true;
		}

		if ( !_recoverAgain || _sinceProgress < 3f || MathF.Abs( speed ) > MathF.Min( 25f, _cruiseSpeed * TurnSpeedFraction * 0.5f ) )
			return false;

		_recoverAgain = Game.Random.Float( 1f, 2f );
		var body = vehicle.GameObject;
		var direction = -1f;
		INpcDrivable obstacle = null;
		if ( ProbeDirection( body, -body.WorldRotation.Forward, 300f ).Clearance < 200f )
		{
			obstacle = _trafficVehicle;
			if ( !obstacle.IsValid() || MathF.Abs( obstacle.ForwardSpeed ) > 20f )
				return false;

			direction = Vector3.Dot( body.WorldPosition - obstacle.GameObject.WorldPosition, body.WorldRotation.Forward ) >= 0f ? 1f : -1f;
			if ( !CanSeparate( body, obstacle, direction ) )
			{
				direction = -direction;
				if ( !CanSeparate( body, obstacle, direction ) )
					return false;
			}
		}

		_maneuverDirection = direction;
		_maneuverObstacle = obstacle;
		_maneuverStart = body.WorldPosition;
		_maneuverDone = MathF.Min( 4f + _recoverAttempts * 3f, 10f );
		_maneuverCheck = 0f;
		_recoverAttempts++;
		ContinueManeuver( vehicle, speed );
		return true;
	}

	private void ContinueManeuver( INpcDrivable vehicle, float speed )
	{
		var body = vehicle.GameObject;
		// If the previous retreat led back into the blockage, leave more turning room.
		var retreat = _maneuverObstacle is not null ? 220f : MathF.Min( 220f * _recoverAttempts, 600f );
		var done = _maneuverDone || body.WorldPosition.DistanceSquared( _maneuverStart ) >= retreat * retreat;
		if ( !done && _maneuverCheck )
		{
			_maneuverCheck = 0.2f;
			done = _maneuverObstacle is not null
				? !_maneuverObstacle.IsValid() || MathF.Abs( _maneuverObstacle.ForwardSpeed ) > 40f
					|| !CanSeparate( body, _maneuverObstacle, _maneuverDirection )
				: ProbeDirection( body, body.WorldRotation.Forward * _maneuverDirection, 300f ).Clearance < 200f;
		}

		if ( done )
		{
			_maneuverDirection = 0f;
			_maneuverObstacle = null;
			_recoverAgain = Game.Random.Float( 3f, 4f );
			_lookAgain = 0f;
			Hold( vehicle, speed );
			return;
		}

		var moving = speed * _maneuverDirection;
		if ( moving > 90f )
			Hold( vehicle, speed );
		else
			vehicle.SetDriverInput( _maneuverDirection > 0f && moving < 70f ? 0.25f : 0f,
				_maneuverDirection < 0f && moving < 70f ? 0.25f : 0f, 0f );
	}

	// Evaluate clear, supported corridors rather than a pedestrian navmesh destination.
	private void LookAhead( GameObject body, float speed )
	{
		if ( !AvoidsObstacles && !_roaming )
		{
			_blocked = false;
			_clearance = 0f;
			_waitingForTraffic = false;
			_trafficVehicle = null;
			_maneuverDirection = 0f;
			_maneuverObstacle = null;
			_recoverAttempts = 0;
			_sinceProgress = 0f;
			_progressPosition = body.WorldPosition;
			_lookAgain = 0f;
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

		rigidbody.WorldPosition += Vector3.Up * 40f;
		rigidbody.WorldRotation = Rotation.FromYaw( body.WorldRotation.Yaw() );
		rigidbody.Velocity = default;
		rigidbody.AngularVelocity = default;
		return true;
	}
}
