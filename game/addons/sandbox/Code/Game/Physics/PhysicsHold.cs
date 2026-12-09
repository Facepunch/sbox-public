using Sandbox.Physics;

/// <summary>
/// Moves a held rigidbody with a control joint on the instance simulating it.
/// </summary>
public sealed class PhysicsHold
{
	const float MaxLinearAcceleration = 700000.0f;

	Sandbox.Physics.ControlJoint _joint;
	PhysicsBody _anchor;
	Vector3 _anchorOffset;

	/// <summary>
	/// True while there's a joint holding a body.
	/// </summary>
	public bool IsHolding => _joint is not null;

	/// <summary>
	/// Grab <paramref name="body"/> at a world-space point. A damping ratio of 1 is critically damped.
	/// Beam grabs let light bodies pivot around the grab point.
	/// </summary>
	public void Hold( Rigidbody body, Vector3 grabPoint, float damping = 4.0f, bool beam = false )
	{
		if ( IsHolding ) return;

		var physicsBody = body.PhysicsBody;
		var mass = physicsBody.Mass;
		var localGrab = body.WorldTransform.WithScale( 1.0f ).PointToLocal( grabPoint );
		var localAnchor = beam ? localGrab : physicsBody.LocalMassCenter;

		// Keep the grip on the hit point, but let lighter bodies turn more freely.
		// Keep enough stiffness to rotate a light body under load.
		var angularFrequency = beam ? Math.Clamp( mass, 12f, 32f ) : 64f;
		var accelerationScale = beam ? 1f / MathF.Sqrt( Math.Clamp( mass, 1f, 1600f ) ) : 1f;
		var linearFrequency = 32f * MathF.Sqrt( accelerationScale );
		var acceleration = MaxLinearAcceleration * accelerationScale;

		// Start at the prop so the first move doesn't sweep from the world origin.
		_anchorOffset = localAnchor - localGrab;
		var transform = physicsBody.Transform;
		_anchor = new PhysicsBody( physicsBody.World )
		{
			BodyType = PhysicsBodyType.Keyframed,
			AutoSleep = false,
			UseController = beam,
			Transform = transform.WithPosition( transform.PointToWorld( localAnchor ) )
		};

		var inertia = physicsBody.Inertia;
		var maxInertia = MathF.Max( inertia.x, MathF.Max( inertia.y, inertia.z ) );
		var maxTorque = acceleration * MathF.Sqrt( mass * maxInertia );

		_joint = PhysicsJoint.CreateControl( new PhysicsPoint( _anchor ), new PhysicsPoint( physicsBody, localAnchor ) );
		_joint.LinearSpring = new PhysicsSpring( linearFrequency, damping, mass * acceleration );
		_joint.AngularSpring = new PhysicsSpring( angularFrequency, damping, maxTorque );
	}

	/// <summary>
	/// Move the anchor so the grabbed point follows the target.
	/// </summary>
	public void Move( Transform target )
	{
		if ( _anchor is null ) return;

		var position = target.PointToWorld( _anchorOffset );
		_anchor.Move( target.WithPosition( position ), Time.Delta );
	}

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

	public static float ClampGrabDistance( Rigidbody body, Vector3 point, Transform eye, float distance, float min = 50.0f )
	{
		distance = MathF.Max( 0.0f, distance );
		var closest = body.FindClosestPoint( eye.Position );
		var along = distance + Vector3.Dot( closest - point, eye.Rotation.Forward );
		return along < min ? distance + (min - along) : distance;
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
	public static float KeyboardRotateSpeed => 240.0f;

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

	public Rotation Rotate( Rotation frame, Vector3 move, bool pitchWithKeys )
	{
		var look = Input.AnalogLook * -1;
		var snapAngle = Input.Down( "walk" ) ? 15.0f : 45.0f;

		if ( _isSnapping )
		{
			if ( MathF.Abs( look.yaw ) > MathF.Abs( look.pitch ) ) look.pitch = 0;
			else look.yaw = 0;
		}

		_spin = Rotation.From( look ) * _spin;
		var spinRotation = _spin;

		if ( pitchWithKeys && MathF.Abs( move.x ) > 0.001f )
			spinRotation = Rotation.From( new Angles( move.x * KeyboardRotateSpeed * Time.Delta, 0f, 0f ) ) * spinRotation;

		if ( MathF.Abs( move.y ) > 0.001f )
		{
			var worldRotation = frame * spinRotation;
			worldRotation = Rotation.FromYaw( move.y * KeyboardRotateSpeed * Time.Delta ) * worldRotation;
			spinRotation = frame.Inverse * worldRotation;
		}

		_spin = spinRotation;

		if ( _isSnapping )
		{
			spinRotation = frame * spinRotation;

			var angles = spinRotation.Angles();
			spinRotation = angles.SnapToGrid( snapAngle );

			spinRotation = frame.Inverse * spinRotation;
		}

		// save snap rotation so it can be applied after snap has finished
		_snap = spinRotation;
		return spinRotation;
	}
}
