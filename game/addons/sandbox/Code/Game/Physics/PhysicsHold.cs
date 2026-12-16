using Sandbox.Physics;

/// <summary>
/// Moves a held rigidbody with a control joint on the instance simulating it.
/// </summary>
public sealed class PhysicsHold
{
	const float MaxLinearAcceleration = 700000.0f;

	Sandbox.Physics.ControlJoint _joint;
	PhysicsBody _anchor;

	/// <summary>
	/// True while there's a joint holding a body.
	/// </summary>
	public bool IsHolding => _joint is not null;

	public void Hold( PhysicsBody body )
	{
		if ( IsHolding ) return;

		_anchor = new PhysicsBody( body.World )
		{
			BodyType = PhysicsBodyType.Keyframed,
			AutoSleep = false,
			Transform = body.Transform.WithPosition( body.MassCenter )
		};

		var mass = body.Mass;
		var inertia = body.Inertia;
		var maxInertia = MathF.Max( inertia.x, MathF.Max( inertia.y, inertia.z ) );
		var maxTorque = MaxLinearAcceleration * MathF.Sqrt( mass * maxInertia );

		_joint = PhysicsJoint.CreateControl( new PhysicsPoint( _anchor ), new PhysicsPoint( body, body.LocalMassCenter ) );
		_joint.LinearSpring = new PhysicsSpring( 32, 1, mass * MaxLinearAcceleration );
		_joint.AngularSpring = new PhysicsSpring( 64, 1, maxTorque );
	}

	public void Move( Transform target ) => _anchor?.Move( target, Time.Delta );

	/// <summary>
	/// Remove the joint and its keyframed anchor, leaving the held body free to move.
	/// </summary>
	public void Release()
	{
		_joint?.Remove();
		_joint = null;

		_anchor?.Remove();
		_anchor = null;
	}

	public static Rotation Stabilize( Rotation rotation )
	{
		var forward = rotation.Forward.WithZ( 0 );
		var up = rotation.Up.WithZ( 0 );

		// looking up the top of the view points backwards, looking down it points forwards
		var heading = forward.LengthSquared >= up.LengthSquared ? forward : (rotation.Forward.z > 0 ? -up : up);
		return Rotation.FromYaw( MathX.RadianToDegree( MathF.Atan2( heading.y, heading.x ) ) );
	}

	public static float GetHoldDistance( Rigidbody body, Vector3 point, Transform eye, float clearance = 50.0f )
	{
		var closest = body.FindClosestPoint( eye.Position );
		return MathF.Max( 0, clearance + Vector3.Dot( point - closest, eye.Forward ) );
	}

	public static void GetConnectedBodies( GameObject source, HashSet<Rigidbody> result )
	{
		foreach ( var rb in source.Root.Components.GetAll<Rigidbody>() )
		{
			if ( !result.Add( rb ) ) continue;

			foreach ( var joint in rb.Joints )
			{
				if ( joint.Object1 != null ) GetConnectedBodies( joint.Object1, result );
				if ( joint.Object2 != null ) GetConnectedBodies( joint.Object2, result );
			}
		}
	}
}

/// <summary>
/// Rotating a held object with the mouse and movement keys while use is held, snapping to 45 degrees when running.
/// </summary>
public sealed class HoldRotation
{
	const float KeyboardRotateSpeed = 240.0f;

	Rotation _spin;
	Rotation _snap;
	bool _isSnapping;

	public void Reset( Rotation offset )
	{
		_spin = offset;
		_snap = offset;
	}

	public void UpdateSnapping()
	{
		var isSnapping = Input.Down( "run" ) || Input.Down( "walk" );
		if ( !isSnapping && _isSnapping ) _spin = _snap;
		_isSnapping = isSnapping;
	}

	public Rotation Rotate( Rotation frame, Vector3 move )
	{
		return Rotate( frame, Input.AnalogLook * -1, move.y * KeyboardRotateSpeed, move.x * KeyboardRotateSpeed );
	}

	public Rotation Rotate( Rotation frame, Angles look, float yawSpeed, float pitchSpeed = 0 )
	{
		if ( _isSnapping )
		{
			if ( MathF.Abs( look.yaw ) > MathF.Abs( look.pitch ) ) look.pitch = 0;
			else look.yaw = 0;
		}

		_spin = Rotation.From( look ) * _spin;

		if ( pitchSpeed != 0 )
			_spin = Rotation.FromPitch( pitchSpeed * Time.Delta ) * _spin;

		if ( yawSpeed != 0 )
		{
			var worldRotation = frame * _spin;
			_spin = frame.Inverse * (Rotation.FromYaw( yawSpeed * Time.Delta ) * worldRotation);
		}

		_snap = _spin;
		if ( _isSnapping )
		{
			var snapAngle = Input.Down( "walk" ) ? 15.0f : 45.0f;
			_snap = frame.Inverse * (frame * _spin).Angles().SnapToGrid( snapAngle );
		}

		return _snap;
	}
}
