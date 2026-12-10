namespace Sandbox.Npcs.Driver;

public sealed partial class DriverNpc
{
	private const float MaxProbeDistance = 1600f;
	private static readonly string[] WaterTags = ["water"];
	private static readonly float[] ExploreAngles = [-15f, 15f, -30f, 30f, -45f, 45f, -60f, 60f];

	private float _safeAngle;
	private float _clearance;
	private Vector3 _progressPosition;
	private TimeSince _sinceProgress;
	private TimeUntil _exploreAgain;
	private int _exploreIndex;
	private bool _waitingForTraffic;
	private bool _probeTraffic;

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

	private static bool IsTraffic( GameObject hit )
	{
		return hit.IsValid() && (hit.Components.GetInAncestorsOrSelf<INpcDrivable>().IsValid()
			|| hit.Root.Tags.Has( "npc" ) || hit.Root.Tags.Has( "player" ));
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

	private void ChooseDirection( GameObject body, float reach )
	{
		var desired = 0f;
		if ( !_roaming && Destination is { } destination )
		{
			var local = body.WorldRotation.Inverse * (destination - body.WorldPosition);
			desired = MathF.Atan2( local.y, local.x ).RadianToDegree();
		}

		// One hierarchy walk per sensing pass, shared by every corridor.
		var bounds = GetDrivingBounds( body );
		var forward = Rotation.FromYaw( body.WorldRotation.Yaw() ).Forward;
		var previousAngle = _safeAngle;
		var ahead = ProbeCorridor( body, bounds, forward, reach, out var road );
		_waitingForTraffic = _probeTraffic;
		var bestScore = DirectionScore( 0f, desired, previousAngle, ahead, road );
		_safeAngle = 0f;
		_clearance = ahead;

		// Revalidate the direction we're actually steering into, never a stale cached route.
		if ( MathF.Abs( previousAngle ) > 1f )
			ConsiderDirection( body, bounds, reach, previousAngle, desired, previousAngle, ref bestScore );

		// Explore one alternative at a time, more often when the current trajectory is obstructed.
		// This bounds a sensing pass to three corridors instead of an exhaustive nine-way fan.
		if ( _exploreAgain || ahead < reach - 150f || MathF.Abs( desired ) > 15f )
		{
			_exploreAgain = Game.Random.Float( 0.7f, 0.9f );
			var angle = ExploreAngles[_exploreIndex];
			_exploreIndex = (_exploreIndex + 1) % ExploreAngles.Length;
			// Try the requested heading promptly, while still exploring detours if it is blocked.
			if ( !_roaming && (_exploreIndex & 1) == 0 && MathF.Abs( desired ) > 1f )
				angle = desired.Clamp( -60f, 60f );

			if ( MathF.Abs( angle - previousAngle ) > 1f )
				ConsiderDirection( body, bounds, reach, angle, desired, previousAngle, ref bestScore );
		}

		// Brake for the current trajectory while the wheels turn toward the chosen corridor.
		_clearance = MathF.Min( _clearance, ahead );
	}

	private float DirectionScore( float angle, float desired, float previousAngle, float clearance, float road )
	{
		return clearance - MathF.Abs( angle - desired ) * 3f
			- MathF.Abs( angle - previousAngle ) * 2f + (PrefersRoads ? road.Clamp( 0f, 1f ) * 100f : 0f);
	}

	private void ConsiderDirection( GameObject body, BBox bounds, float reach, float angle, float desired, float previousAngle, ref float bestScore )
	{
		var direction = Rotation.FromYaw( body.WorldRotation.Yaw() + angle ).Forward;
		var clearance = ProbeCorridor( body, bounds, direction, reach, out var road );
		var score = DirectionScore( angle, desired, previousAngle, clearance, road );
		if ( score <= bestScore )
			return;

		bestScore = score;
		_safeAngle = angle;
		_clearance = clearance;
	}

	/// <summary>
	/// Sample both wheel tracks for support, slope and water, and sweep the body for obstructions.
	/// Returns safe travel distance measured from the vehicle's leading edge.
	/// </summary>
	private float ProbeDirection( GameObject body, Vector3 direction, float reach, out float road )
	{
		return ProbeCorridor( body, GetDrivingBounds( body ), direction, reach, out road );
	}

	private float ProbeCorridor( GameObject body, BBox bounds, Vector3 direction, float reach, out float road )
	{
		road = 0f;
		_probeTraffic = false;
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
		var groundTrace = trace.WithoutTags( WaterTags );
		var waterTrace = trace.WithAnyTags( WaterTags ).HitTriggers();
		var hullOffset = side * MathF.Max( halfWidth - 25f, 0f );
		var hull = new Capsule( -hullOffset, hullOffset, 25f );
		var waterOffset = side * MathF.Max( halfWidth - 2f, 0f );
		var waterHull = new Capsule( -waterOffset, waterOffset, 2f );

		for ( var distance = halfLength + 40f; distance <= reach + halfLength; distance += 100f )
		{
			var point = origin + direction * distance;
			var height = 0f;
			var lowestGround = float.MaxValue;
			for ( var lane = -1; lane <= 1; lane++ )
			{
				var sample = (point + side * halfWidth * lane).WithZ( groundHeight );
				var ground = groundTrace.Ray( sample + Vector3.Up * 80f, sample - Vector3.Up * 100f ).Run();
				if ( !ground.Hit || ground.StartedSolid || ground.Normal.z < 0.8f )
				{
					_probeTraffic = IsTraffic( ground.GameObject );
					return safe;
				}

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
			{
				_probeTraffic = IsTraffic( obstacle.GameObject );
				return safe;
			}

			// Check the entire wheel corridor, including water between ground samples.
			var waterEnd = end.WithZ( lowestGround + 12f );
			var water = waterTrace.Capsule( waterHull, waterStart, waterEnd ).Run();
			if ( water.Hit || water.StartedSolid )
				return safe;

			previous = end;
			waterStart = waterEnd;
			groundHeight = height;
			safe = distance - halfLength;
		}

		return safe;
	}
}
