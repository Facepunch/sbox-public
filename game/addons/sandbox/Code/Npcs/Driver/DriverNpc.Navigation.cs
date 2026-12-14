namespace Sandbox.Npcs.Driver;

public sealed partial class DriverNpc
{
	private const float MaxProbeDistance = 1600f;
	private static readonly string[] WaterTags = ["water"];
	private static readonly float[] ExploreAngles = [-15f, 15f, -30f, 30f, -45f, 45f, -60f, 60f];

	private float _safeAngle;
	private float _steeringRadius = float.PositiveInfinity;
	private bool _passing;
	private float _clearance;
	private Vector3 _progressPosition;
	private TimeSince _sinceProgress;
	private TimeUntil _exploreAgain;
	private int _exploreIndex;
	private bool _waitingForTraffic;
	private INpcDrivable _trafficVehicle;

	private readonly record struct DriveProbe( float Clearance, float Road, GameObject Obstacle = null );

	// Animated wheels and suspension can extend the render bounds below the road.
	// Anchor the probes to actual ground, not the lowest animated vertex.
	private BBox GetDrivingBounds( GameObject body )
	{
		var bounds = body.GetBounds();
		var ground = Scene.Trace.Ray( bounds.Center, bounds.Center.WithZ( bounds.Mins.z - 120f ) )
			.IgnoreGameObjectHierarchy( body ).WithoutTags( WaterTags ).Run();
		if ( ground.Hit && !ground.StartedSolid && ground.Normal.z >= 0.8f )
			bounds.Mins = bounds.Mins.WithZ( ground.EndPosition.z );

		return bounds;
	}

	private bool IsWaterAt( GameObject body, Vector3 point )
	{
		var water = Scene.Trace.Ray( point, point + Vector3.Up )
			.WithAnyTags( WaterTags ).HitTriggers()
			.IgnoreGameObjectHierarchy( body ).Run();
		return water.Hit || water.StartedSolid;
	}

	private bool IsInWater( GameObject body ) => IsWaterAt( body, body.GetBounds().Center );

	private void AbandonVehicle( INpcDrivable vehicle )
	{
		vehicle.SetDriverInput( 0f, 0f, 0f, true );
		ExitSeat();
		// Set this after ExitSeat, which normally only avoids the last vehicle for ten seconds.
		Avoid( vehicle, 120f );
	}

	private bool CanSeparate( GameObject body, INpcDrivable obstacle, float sign )
	{
		if ( !obstacle.IsValid() )
			return false;

		var direction = Rotation.FromYaw( body.WorldRotation.Yaw() ).Forward * sign;
		var away = (body.WorldPosition - obstacle.GameObject.WorldPosition).WithZ( 0f );
		if ( Vector3.Dot( direction, away.Normal ) < -0.01f )
			return false;

		var bounds = GetDrivingBounds( body );
		var travel = MathF.Max( 260f, MathF.Max( bounds.Size.x, bounds.Size.y ) + 60f );
		if ( travel > 500f || ProbeCorridor( body, bounds, direction, travel, obstacle.GameObject ).Clearance < travel - 100f )
			return false;

		// Only the touching car is omitted from the route; the whole exit must fit.
		// Physics collisions remain enabled, and water/ground/other obstacles still block it.
		var size = bounds.Size.WithZ( MathF.Max( bounds.Size.z - 12f, 20f ) );
		var end = bounds.Center + direction * travel + Vector3.Up * 6f;
		var fit = Scene.Trace.Box( size, end, end ).IgnoreGameObjectHierarchy( body ).Run();
		return !fit.Hit && !fit.StartedSolid;
	}

	private void ChooseDirection( GameObject body, float reach )
	{
		var desired = 0f;
		var destinationDistance = float.PositiveInfinity;
		if ( !_roaming && Destination is { } destination )
		{
			var local = body.WorldRotation.Inverse * (destination - body.WorldPosition);
			desired = MathF.Atan2( local.y, local.x ).RadianToDegree();
			destinationDistance = local.WithZ( 0f ).Length;
		}

		// One hierarchy walk per sensing pass, shared by every corridor.
		var bounds = GetDrivingBounds( body );
		var forward = Rotation.FromYaw( body.WorldRotation.Yaw() ).Forward;
		var previousAngle = _safeAngle;
		var ahead = ProbeCorridor( body, bounds, forward, reach );
		var obstacle = ahead.Obstacle;
		_trafficVehicle = obstacle.IsValid() ? obstacle.Components.GetInAncestorsOrSelf<INpcDrivable>() : null;
		_waitingForTraffic = _trafficVehicle.IsValid()
			|| (obstacle.IsValid() && (obstacle.Root.Tags.Has( "npc" ) || obstacle.Root.Tags.Has( "player" )));
		var constrained = ahead.Clearance < reach - 150f;
		var bestScore = DirectionScore( 0f, desired, previousAngle, ahead, constrained );
		_safeAngle = 0f;
		_steeringRadius = float.PositiveInfinity;
		_clearance = ahead.Clearance;

		if ( _stopThere && destinationDistance < 450f )
		{
			// Aim through the destination; the arc turns twice its bearing.
			ConsiderDirection( body, bounds, reach, desired, desired, previousAngle, constrained, ref bestScore,
				destinationDistance, (desired * 2f).Clamp( -180f, 180f ) );
			if ( constrained && _clearance < reach - 100f )
			{
				var escape = desired >= 0f ? -70f : 70f;
				ConsiderDirection( body, bounds, reach, escape, desired, previousAngle, true, ref bestScore );
			}
		}
		else if ( constrained )
		{
			// Look for exits on both sides as soon as a dead end comes into view.
			// Cycling through shallow angles first wastes most of the turning room.
			var exitAngle = _recoverAttempts > 0 ? 130f : 70f;
			var left = previousAngle >= exitAngle ? previousAngle : exitAngle;
			var right = previousAngle <= -exitAngle ? previousAngle : -exitAngle;
			var turnDistance = _recoverAttempts > 0 ? 250f : (ahead.Clearance * 2f).Clamp( 250f, 450f );
			var first = previousAngle < 0f ? right : left;
			ConsiderDirection( body, bounds, reach, first, desired, previousAngle, true, ref bestScore, turnDistance );
			// A fully clear exit is enough; don't trace another just to compare open space.
			if ( _clearance < reach - 100f )
				ConsiderDirection( body, bounds, reach, previousAngle < 0f ? left : right, desired, previousAngle, true, ref bestScore, turnDistance );
		}
		else
		{
			if ( MathF.Abs( previousAngle ) > 1f )
				ConsiderDirection( body, bounds, reach, previousAngle, desired, previousAngle, false, ref bestScore );

			// Open ground needs only occasional exploration. Both cases use at most three corridors.
			if ( _exploreAgain || MathF.Abs( desired ) > 15f )
			{
				_exploreAgain = Game.Random.Float( 0.7f, 0.9f );
				var angle = ExploreAngles[_exploreIndex];
				_exploreIndex = (_exploreIndex + 1) % ExploreAngles.Length;
				if ( !_roaming && (_exploreIndex & 1) == 0 && MathF.Abs( desired ) > 1f )
					angle = desired.Clamp( -70f, 70f );

				if ( MathF.Abs( angle - previousAngle ) > 1f )
					ConsiderDirection( body, bounds, reach, angle, desired, previousAngle, false, ref bestScore );
			}
		}

		// At speed, leave room for the wheels to respond. At low speed the checked
		// turning path, not the blocked straight line, determines whether we can proceed.
		var rolling = Vehicle.IsValid() ? MathF.Max( Vehicle.ForwardSpeed, 0f ) : 0f;
		_passing = _safeAngle != 0f && ahead.Clearance < 300f;
		if ( rolling > 150f && ahead.Clearance < 40f + rolling * 0.2f )
			_clearance = MathF.Min( _clearance, ahead.Clearance );
	}

	private float DirectionScore( float angle, float desired, float previousAngle, DriveProbe probe, bool constrained )
	{
		// Near an obstacle, preserving the current heading matters less than finding an exit early.
		return probe.Clearance - MathF.Abs( angle - desired ) * (constrained ? 0.8f : 3f)
			- MathF.Abs( angle - previousAngle ) * (constrained ? 0.5f : 2f)
			+ (PrefersRoads ? probe.Road.Clamp( 0f, 1f ) * 100f : 0f);
	}

	private void ConsiderDirection( GameObject body, BBox bounds, float reach, float angle, float desired, float previousAngle, bool constrained, ref float bestScore,
		float turnDistance = 450f, float? turnAngle = null )
	{
		var direction = Rotation.FromYaw( body.WorldRotation.Yaw() + angle ).Forward;
		// Turn around for close targets behind us.
		var bearing = turnAngle.HasValue ? angle.Clamp( -90f, 90f ) : angle;
		var radius = -turnDistance / (2f * MathF.Sin( bearing.DegreeToRadian() ));
		// Don't plan a tighter turn than the current vehicle can actually steer.
		var steering = Vehicle.IsValid() ? MathF.Abs( Vehicle.GetSteeringInput( radius ) ) : 0f;
		for ( var i = 0; i < 8 && steering >= 0.99f; i++ )
		{
			radius *= 1.25f;
			steering = MathF.Abs( Vehicle.GetSteeringInput( radius ) );
		}
		if ( !float.IsFinite( radius ) || steering >= 0.99f )
			return;
		var probe = ProbeCorridor( body, bounds, direction, reach, turnRadius: radius, turnAngle: turnAngle ?? angle );
		var score = DirectionScore( angle, desired, previousAngle, probe, constrained );
		if ( score <= bestScore )
			return;

		bestScore = score;
		_safeAngle = angle;
		_steeringRadius = radius;
		_clearance = probe.Clearance;
	}

	/// <summary>
	/// Sample both wheel tracks for support, slope and water, and sweep the body for obstructions.
	/// Returns clearance from the vehicle's leading edge, road preference and the blocking object.
	/// </summary>
	private DriveProbe ProbeDirection( GameObject body, Vector3 direction, float reach )
	{
		return ProbeCorridor( body, GetDrivingBounds( body ), direction, reach );
	}

	private DriveProbe ProbeCorridor( GameObject body, BBox bounds, Vector3 direction, float reach, GameObject separatingFrom = null,
		float turnRadius = float.PositiveInfinity, float turnAngle = 0f )
	{
		var road = 0f;
		direction = direction.WithZ( 0f ).Normal;
		reach = MathF.Min( reach, MaxProbeDistance );
		var halfWidth = MathF.Max( 30f, MathF.Min( bounds.Size.x, bounds.Size.y ) * 0.5f );
		var halfLength = MathF.Max( bounds.Size.x, bounds.Size.y ) * 0.5f;
		var side = Vector3.Cross( direction, Vector3.Up );
		var origin = bounds.Center.WithZ( bounds.Mins.z + 35f );
		var previous = origin;
		var groundHeight = bounds.Mins.z;
		var waterStart = origin.WithZ( groundHeight + 12f );
		var safe = 0f;
		var trace = Scene.Trace.IgnoreGameObjectHierarchy( body );
		if ( separatingFrom.IsValid() )
			trace = trace.IgnoreGameObjectHierarchy( separatingFrom );
		var groundTrace = trace.WithoutTags( WaterTags );
		var waterTrace = trace.WithAnyTags( WaterTags ).HitTriggers();
		var hullOffset = side * MathF.Max( halfWidth - 25f, 0f );
		var hull = new Capsule( -hullOffset, hullOffset, 25f );
		var waterOffset = side * MathF.Max( halfWidth - 2f, 0f );
		var waterHull = new Capsule( -waterOffset, waterOffset, 2f );
		var forward = Rotation.FromYaw( body.WorldRotation.Yaw() ).Forward;
		var left = Vector3.Cross( Vector3.Up, forward );
		var arcLength = float.IsFinite( turnRadius ) ? MathF.Abs( turnRadius * turnAngle.DegreeToRadian() ) : 0f;

		for ( var distance = halfLength + 40f; distance <= reach + halfLength; distance += 100f )
		{
			var point = origin + direction * distance;
			if ( arcLength > 0f )
			{
				var along = MathF.Min( distance, arcLength );
				var yaw = along / -turnRadius;
				var tangent = forward * MathF.Cos( yaw ) + left * MathF.Sin( yaw );
				point = origin - turnRadius * (forward * MathF.Sin( yaw ) + left * (1f - MathF.Cos( yaw )))
					+ tangent * (distance - along);
				side = Vector3.Cross( tangent, Vector3.Up );
				hullOffset = side * MathF.Max( halfWidth - 25f, 0f );
				hull = new Capsule( -hullOffset, hullOffset, 25f );
				waterOffset = side * MathF.Max( halfWidth - 2f, 0f );
				waterHull = new Capsule( -waterOffset, waterOffset, 2f );
			}
			var height = 0f;
			var lowestGround = float.MaxValue;
			for ( var lane = -1; lane <= 1; lane++ )
			{
				var sample = (point + side * halfWidth * lane).WithZ( groundHeight );
				var ground = groundTrace.Ray( sample + Vector3.Up * 80f, sample - Vector3.Up * 100f ).Run();
				if ( !ground.Hit || ground.StartedSolid || ground.Normal.z < 0.8f )
					return new( safe, road, ground.GameObject );

				height += ground.EndPosition.z / 3f;
				lowestGround = MathF.Min( lowestGround, ground.EndPosition.z );
				if ( PrefersRoads )
				{
					var surface = ground.Surface?.ResourceName ?? "";
					if ( (ground.GameObject.IsValid() && ground.GameObject.Tags.Has( "road" ))
						|| surface.Contains( "asphalt", StringComparison.OrdinalIgnoreCase )
						|| surface.Contains( "road", StringComparison.OrdinalIgnoreCase ) )
						road += 1f / 30f;
				}
			}

			var end = point.WithZ( height + 35f );
			// One continuous width sweep replaces three overlapping sphere sweeps.
			var obstacle = trace.Capsule( hull, previous, end ).Run();
			if ( obstacle.Hit || obstacle.StartedSolid )
				return new( safe, road, obstacle.GameObject );

			// Check the entire wheel corridor, including water between ground samples.
			var waterEnd = end.WithZ( lowestGround + 12f );
			var water = waterTrace.Capsule( waterHull, waterStart, waterEnd ).Run();
			if ( water.Hit || water.StartedSolid )
				return new( safe, road );

			previous = end;
			waterStart = waterEnd;
			groundHeight = height;
			safe = distance - halfLength;
		}

		return new( safe, road );
	}
}
