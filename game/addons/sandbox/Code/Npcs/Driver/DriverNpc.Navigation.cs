namespace Sandbox.Npcs.Driver;

public sealed partial class DriverNpc
{
	private float _safeAngle;
	private float _clearance;
	private Vector3 _progressPosition;
	private TimeSince _sinceProgress;

	private bool IsWaterAt( GameObject body, Vector3 point )
	{
		var water = Scene.Trace.Ray( point, point + Vector3.Up )
			.WithAnyTags( "water" ).HitTriggers()
			.IgnoreGameObjectHierarchy( body.Root ).Run();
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

		var bestScore = float.MinValue;
		var previousAngle = _safeAngle;
		for ( var angle = -60f; angle <= 60f; angle += 15f )
		{
			var direction = Rotation.FromYaw( body.WorldRotation.Yaw() + angle ).Forward;
			var clearance = ProbeDirection( body, direction, reach, out var road );
			// Prefer sustained progress and gentle, stable steering. Road metadata is only a hint.
			var score = clearance - MathF.Abs( angle - desired ) * 3f
				- MathF.Abs( angle - previousAngle ) * 2f + (PrefersRoads ? road.Clamp( 0f, 1f ) * 100f : 0f);
			if ( score <= bestScore )
				continue;

			bestScore = score;
			_safeAngle = angle;
			_clearance = clearance;
		}
	}

	/// <summary>
	/// Sample both wheel tracks for support, slope and water, and sweep the body for obstructions.
	/// Returns safe travel distance measured from the vehicle's leading edge.
	/// </summary>
	private float ProbeDirection( GameObject body, Vector3 direction, float reach, out float road )
	{
		road = 0f;
		direction = direction.WithZ( 0f ).Normal;
		var bounds = body.GetBounds();
		var halfWidth = MathF.Max( 30f, MathF.Min( bounds.Size.x, bounds.Size.y ) * 0.5f );
		var halfLength = MathF.Max( bounds.Size.x, bounds.Size.y ) * 0.5f;
		var side = Vector3.Cross( direction, Vector3.Up );
		var origin = bounds.Center.WithZ( bounds.Mins.z + 35f );
		var previous = origin;
		var groundHeight = bounds.Mins.z;
		var safe = 0f;

		for ( var distance = halfLength + 40f; distance <= reach + halfLength; distance += 100f )
		{
			var point = origin + direction * distance;
			var height = 0f;
			for ( var lane = -1; lane <= 1; lane++ )
			{
				var sample = (point + side * halfWidth * lane).WithZ( groundHeight );
				var ground = Scene.Trace.Ray( sample + Vector3.Up * 80f, sample - Vector3.Up * 100f )
					.IgnoreGameObjectHierarchy( body.Root ).WithoutTags( "water" ).Run();
				if ( !ground.Hit || ground.StartedSolid || ground.Normal.z < 0.8f
					|| IsWaterAt( body, ground.EndPosition + Vector3.Up * 12f ) )
					return safe;

				height += ground.EndPosition.z / 3f;
				var surface = ground.Surface?.ResourceName ?? "";
				if ( (ground.GameObject.IsValid() && ground.GameObject.Tags.Has( "road" ))
					|| surface.Contains( "asphalt", StringComparison.OrdinalIgnoreCase )
					|| surface.Contains( "road", StringComparison.OrdinalIgnoreCase ) )
					road += 1f / 30f;
			}

			var end = point.WithZ( height + 35f );
			var obstacle = Scene.Trace.Sphere( 25f, previous, end )
				.IgnoreGameObjectHierarchy( body.Root ).Run();
			if ( obstacle.Hit || obstacle.StartedSolid )
				return safe;

			// Separate side sweeps catch trees and walls outside the centerline.
			for ( var lane = -1; lane <= 1; lane += 2 )
			{
				var offset = side * MathF.Max( halfWidth - 20f, 0f ) * lane;
				if ( Scene.Trace.Sphere( 20f, previous + offset, end + offset )
					.IgnoreGameObjectHierarchy( body.Root ).Run().Hit )
					return safe;
			}

			previous = end;
			groundHeight = height;
			safe = distance - halfLength;
		}

		return safe;
	}
}
