namespace Sandbox.Npcs.Driver;

public sealed partial class DriverNpc
{
	private Vector3 _jamPosition;
	private TimeSince _sinceJamProgress;
	private TimeUntil _separationAgain;
	private bool _separating;
	private INpcDrivable _separationPeer;
	private Vector3 _separationStart;
	private float _separationSign;
	private TimeUntil _separationDone;
	private TimeUntil _separationCheck;

	private bool TryTrafficSeparation( INpcDrivable vehicle, float speed )
	{
		if ( !_blocked || !_waitingForTraffic || _sinceJamProgress < 4f )
			return false;

		// Unlike ordinary traffic waiting, this clock only resets on actual displacement.
		// A completely boxed-in or disabled vehicle must not retain its driver forever.
		if ( _sinceJamProgress > 60f )
		{
			AbandonVehicle( vehicle );
			return true;
		}

		if ( !_separationAgain || MathF.Abs( speed ) > 20f )
			return false;

		_separationAgain = Game.Random.Float( 1f, 2f );
		var peer = _trafficVehicle;
		if ( !peer.IsValid() || MathF.Abs( peer.ForwardSpeed ) > 20f )
			return false;

		// Prefer moving away longitudinally; beside another car, either end may be clear.
		var away = vehicle.GameObject.WorldPosition - peer.GameObject.WorldPosition;
		var sign = Vector3.Dot( away, vehicle.GameObject.WorldRotation.Forward ) >= 0f ? 1f : -1f;
		if ( !CanSeparate( vehicle.GameObject, peer, sign ) )
		{
			sign = -sign;
			if ( !CanSeparate( vehicle.GameObject, peer, sign ) )
				return false;
		}

		_separating = true;
		_separationPeer = peer;
		_separationSign = sign;
		_separationStart = vehicle.GameObject.WorldPosition;
		_separationDone = 4f;
		_separationCheck = 0f;
		_backingOut = false;
		ContinueSeparation( vehicle, speed );
		return true;
	}

	private bool CanSeparate( GameObject body, INpcDrivable peer, float sign )
	{
		if ( !peer.IsValid() )
			return false;

		var direction = Rotation.FromYaw( body.WorldRotation.Yaw() ).Forward * sign;
		var away = (body.WorldPosition - peer.GameObject.WorldPosition).WithZ( 0f );
		// Never deliberately drive further into the neighbour to escape.
		if ( Vector3.Dot( direction, away.Normal ) < -0.01f )
			return false;

		var bounds = GetDrivingBounds( body );
		var travel = MathF.Max( 260f, MathF.Max( bounds.Size.x, bounds.Size.y ) + 60f );
		if ( travel > 500f )
			return false;

		// Only the touching car is omitted, only during this short manoeuvre.
		// Terrain, water, people, scenery and every other vehicle still block it.
		if ( ProbeCorridor( body, bounds, direction, travel, peer.GameObject ).Clearance < travel - 100f )
			return false;

		// The entire vehicle must fit at the exit, including clearance from the peer.
		var size = bounds.Size.WithZ( MathF.Max( bounds.Size.z - 12f, 20f ) );
		var end = bounds.Center + direction * travel + Vector3.Up * 6f;
		var fit = Scene.Trace.Box( size, end, end ).IgnoreGameObjectHierarchy( body ).Run();
		return !fit.Hit && !fit.StartedSolid;
	}

	private void ContinueSeparation( INpcDrivable vehicle, float speed )
	{
		var body = vehicle.GameObject;
		if ( _separationDone || body.WorldPosition.DistanceSquared( _separationStart ) >= 220f * 220f )
		{
			EndSeparation( vehicle, speed );
			return;
		}

		if ( _separationCheck )
		{
			_separationCheck = 0.2f;
			if ( !_separationPeer.IsValid() || MathF.Abs( _separationPeer.ForwardSpeed ) > 40f
				|| !CanSeparate( body, _separationPeer, _separationSign ) )
			{
				EndSeparation( vehicle, speed );
				return;
			}
		}

		// Straight, walking-speed movement, with physics collisions still fully enabled.
		var moving = speed * _separationSign;
		if ( moving > 90f )
			Hold( vehicle, speed );
		else
			vehicle.SetDriverInput( _separationSign > 0f && moving < 70f ? 0.25f : 0f,
				_separationSign < 0f && moving < 70f ? 0.25f : 0f, 0f );
	}

	private void EndSeparation( INpcDrivable vehicle, float speed )
	{
		_separating = false;
		_separationPeer = null;
		_sinceMoving = 0f;
		_sinceProgress = 0f;
		_sinceBlocked = 0f;
		_lookAgain = 0f;
		Hold( vehicle, speed );
	}
}
