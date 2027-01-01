using Sandbox.Physics;

namespace Sandbox;

/// <summary>
/// 3D physics joint that talks to Box3D directly. Settings that don't apply to the kind of joint it is are ignored.
/// </summary>
internal sealed unsafe class Box3dJoint : PhysicsJointInternal
{
	b3JointId _id;
	readonly Box3dBody _bodyA;
	readonly Box3dBody _bodyB;

	internal b3JointId Id => _id.index1 != 0 ? _id : throw new InvalidOperationException( "The physics joint has been removed" );

	internal Box3dJoint( Box3dWorld world, b3JointId id, PhysicsJointType type, Box3dBody bodyA, Box3dBody bodyB )
	{
		World = world;
		JointType = type;
		_id = id;
		_bodyA = bodyA;
		_bodyB = bodyB;
	}

	internal Box3dGroup Group { get; set; }

	public override bool IsValid => _id.index1 != 0;
	internal override PhysicsJointType JointType { get; }

	bool Is( PhysicsJointType type ) => IsValid && JointType == type;

	public override PhysicsBody Body1 => IsValid ? _bodyA.Owner : null;
	public override PhysicsBody Body2 => IsValid ? _bodyB.Owner : null;

	public override void Remove()
	{
		if ( !IsValid ) return;

		Box3d.b3DestroyJoint( _id, true );
		OnRemoved();
	}

	/// <summary>
	/// Box3D's side is gone, let go of ours.
	/// </summary>
	internal void OnRemoved()
	{
		Group?.OnJointRemoved( this );
		Group = null;
		((Box3dWorld)World)?.OnJointRemoved( this );
		_bodyA.AttachedJoints.Remove( this );
		_bodyB.AttachedJoints.Remove( this );
		_id = default;
		World = null;
	}

	internal override void WakeBodies()
	{
		if ( !IsValid ) return;
		if ( _bodyA.BodyType != PhysicsBodyType.Static ) _bodyA.Sleeping = false;
		if ( _bodyB.BodyType != PhysicsBodyType.Static ) _bodyB.Sleeping = false;
	}

	/// <summary>
	/// A joint frame Box3D will accept.
	/// </summary>
	internal static b3Transform GetFrame( in Transform frame ) => new()
	{
		p = frame.Position.IsFinite ? frame.Position : Vector3.Zero,
		q = Box3dBody.Normalize( frame.Rotation )
	};

	static void SplitFrame( b3Transform frame, out Vector3 position, out Rotation rotation ) => (position, rotation) = (frame.p, frame.q);

	public override void GetLocalFrameA( out Vector3 position, out Rotation rotation ) => SplitFrame( Box3d.b3Joint_GetLocalFrameA( Id ), out position, out rotation );
	public override void GetLocalFrameB( out Vector3 position, out Rotation rotation ) => SplitFrame( Box3d.b3Joint_GetLocalFrameB( Id ), out position, out rotation );
	public override void SetLocalFrameA( Vector3 position, Rotation rotation ) => Box3d.b3Joint_SetLocalFrameA( Id, new b3Transform { p = position, q = rotation } );
	public override void SetLocalFrameB( Vector3 position, Rotation rotation ) => Box3d.b3Joint_SetLocalFrameB( Id, new b3Transform { p = position, q = rotation } );

	public override bool Collisions
	{
		get => Box3d.b3Joint_GetCollideConnected( Id );
		set => Box3d.b3Joint_SetCollideConnected( Id, value );
	}

	public override float Strength
	{
		get => Box3d.b3Joint_GetForceThreshold( Id );
		set => Box3d.b3Joint_SetForceThreshold( Id, value <= 0 ? float.MaxValue : value );
	}

	public override float AngularStrength
	{
		get => Box3d.b3Joint_GetTorqueThreshold( Id );
		set => Box3d.b3Joint_SetTorqueThreshold( Id, value <= 0 ? float.MaxValue : value );
	}

	internal override float LinearImpulse => ((Vector3)Box3d.b3Joint_GetConstraintForce( Id )).Length;
	internal override float AngularImpulse => ((Vector3)Box3d.b3Joint_GetConstraintTorque( Id )).Length;

	// Springs

	public override PhysicsSpring SpringLinear
	{
		get => JointType switch
		{
			PhysicsJointType.SPRING => new Vector3( Box3d.b3DistanceJoint_GetSpringHertz( Id ), Box3d.b3DistanceJoint_GetSpringDampingRatio( Id ), Box3d.b3DistanceJoint_GetLength( Id ) ),
			PhysicsJointType.WELD_JOINT => new Vector3( Box3d.b3WeldJoint_GetLinearHertz( Id ), Box3d.b3WeldJoint_GetLinearDampingRatio( Id ), 0 ),
			_ => Vector3.Zero
		};
		set => SetLinearSpring( value );
	}

	public override void SetLinearSpring( Vector3 parameters )
	{
		switch ( JointType )
		{
			case PhysicsJointType.SPRING:
				Box3d.b3DistanceJoint_SetSpringHertz( Id, parameters.x );
				Box3d.b3DistanceJoint_SetSpringDampingRatio( Id, parameters.y );
				Box3d.b3DistanceJoint_SetLength( Id, parameters.z );
				break;
			case PhysicsJointType.WELD_JOINT:
				Box3d.b3WeldJoint_SetLinearHertz( Id, parameters.x );
				Box3d.b3WeldJoint_SetLinearDampingRatio( Id, parameters.y );
				break;
			case PhysicsJointType.PRISMATIC_JOINT:
				Box3d.b3PrismaticJoint_EnableMotor( Id, false );
				Box3d.b3PrismaticJoint_EnableSpring( Id, true );
				Box3d.b3PrismaticJoint_SetSpringHertz( Id, parameters.x );
				Box3d.b3PrismaticJoint_SetSpringDampingRatio( Id, parameters.y );
				Box3d.b3PrismaticJoint_SetTargetTranslation( Id, parameters.z );
				break;
		}
	}

	public override PhysicsSpring SpringAngular
	{
		get => JointType switch
		{
			PhysicsJointType.WELD_JOINT => new Vector3( Box3d.b3WeldJoint_GetAngularHertz( Id ), Box3d.b3WeldJoint_GetAngularDampingRatio( Id ), 0 ),
			PhysicsJointType.REVOLUTE_JOINT => new Vector3( Box3d.b3RevoluteJoint_GetTargetAngle( Id ), Box3d.b3RevoluteJoint_GetSpringHertz( Id ), Box3d.b3RevoluteJoint_GetSpringDampingRatio( Id ) ),
			_ => Vector3.Zero
		};
		set => SetAngularSpring( value );
	}

	public override void SetAngularSpring( Vector3 parameters )
	{
		switch ( JointType )
		{
			case PhysicsJointType.WELD_JOINT:
				Box3d.b3WeldJoint_SetAngularHertz( Id, parameters.x );
				Box3d.b3WeldJoint_SetAngularDampingRatio( Id, parameters.y );
				break;
			case PhysicsJointType.REVOLUTE_JOINT:
				Box3d.b3RevoluteJoint_EnableMotor( Id, false );
				Box3d.b3RevoluteJoint_EnableSpring( Id, true );
				Box3d.b3RevoluteJoint_SetTargetAngle( Id, parameters.x );
				Box3d.b3RevoluteJoint_SetSpringHertz( Id, parameters.y );
				Box3d.b3RevoluteJoint_SetSpringDampingRatio( Id, parameters.z );
				break;
		}
	}

	// Limits

	public override float MinLength
	{
		get => JointType switch
		{
			PhysicsJointType.SPRING => Box3d.b3DistanceJoint_GetMinLength( Id ),
			PhysicsJointType.PRISMATIC_JOINT => Box3d.b3PrismaticJoint_GetLowerLimit( Id ),
			PhysicsJointType.REVOLUTE_JOINT => Box3d.b3RevoluteJoint_GetLowerLimit( Id ),
			_ => 0
		};
		set => SetLengthRange( value, MaxLength );
	}

	public override float MaxLength
	{
		get => JointType switch
		{
			PhysicsJointType.SPRING => Box3d.b3DistanceJoint_GetMaxLength( Id ),
			PhysicsJointType.PRISMATIC_JOINT => Box3d.b3PrismaticJoint_GetUpperLimit( Id ),
			PhysicsJointType.REVOLUTE_JOINT => Box3d.b3RevoluteJoint_GetUpperLimit( Id ),
			_ => 0
		};
		set => SetLengthRange( MinLength, value );
	}

	void SetLengthRange( float min, float max )
	{
		// Both at zero means unlimited
		var enabled = !min.AlmostEqual( 0 ) || !max.AlmostEqual( 0 );
		switch ( JointType )
		{
			case PhysicsJointType.SPRING:
				Box3d.b3DistanceJoint_SetLengthRange( Id, min, max );
				break;
			case PhysicsJointType.PRISMATIC_JOINT:
				Box3d.b3PrismaticJoint_EnableLimit( Id, enabled );
				if ( enabled ) Box3d.b3PrismaticJoint_SetLimits( Id, min, max );
				break;
			case PhysicsJointType.REVOLUTE_JOINT:
				Box3d.b3RevoluteJoint_EnableLimit( Id, enabled );
				if ( enabled ) Box3d.b3RevoluteJoint_SetLimits( Id, min, max );
				break;
		}
	}

	(float Min, float Max) ForceRange
	{
		get
		{
			if ( !Is( PhysicsJointType.SPRING ) ) return default;

			float min, max;
			Box3d.b3DistanceJoint_GetSpringForceRange( _id, &min, &max );
			return (min, max);
		}
		set
		{
			if ( Is( PhysicsJointType.SPRING ) ) Box3d.b3DistanceJoint_SetSpringForceRange( _id, value.Min, value.Max );
		}
	}

	public override float MinForce
	{
		get => ForceRange.Min;
		set => ForceRange = (value, ForceRange.Max);
	}

	public override float MaxForce
	{
		get => ForceRange.Max;
		set => ForceRange = (ForceRange.Min, value);
	}

	public override void SetSwingLimit( float angleDegrees )
	{
		if ( Is( PhysicsJointType.SPHERICAL_JOINT ) ) Box3d.b3SphericalJoint_SetConeLimit( _id, angleDegrees.Clamp( 0, 90 ).DegreeToRadian() );
	}

	public override void SetSwingLimitEnabled( bool enabled )
	{
		if ( Is( PhysicsJointType.SPHERICAL_JOINT ) ) Box3d.b3SphericalJoint_EnableConeLimit( _id, enabled );
	}

	public override void SetTwistLimits( float minDegrees, float maxDegrees )
	{
		var (min, max) = (minDegrees.DegreeToRadian(), maxDegrees.DegreeToRadian());
		if ( Is( PhysicsJointType.REVOLUTE_JOINT ) ) Box3d.b3RevoluteJoint_SetLimits( _id, min, max );
		else if ( Is( PhysicsJointType.SPHERICAL_JOINT ) ) Box3d.b3SphericalJoint_SetTwistLimits( _id, min, max );
	}

	public override void SetTwistLimitEnabled( bool enabled )
	{
		if ( Is( PhysicsJointType.REVOLUTE_JOINT ) ) Box3d.b3RevoluteJoint_EnableLimit( _id, enabled );
		else if ( Is( PhysicsJointType.SPHERICAL_JOINT ) ) Box3d.b3SphericalJoint_EnableTwistLimit( _id, enabled );
	}

	public override void SetLinearLimits( float min, float max )
	{
		if ( Is( PhysicsJointType.PRISMATIC_JOINT ) ) Box3d.b3PrismaticJoint_SetLimits( _id, min, max );
	}

	public override void SetLinearLimitEnabled( bool enabled )
	{
		if ( Is( PhysicsJointType.PRISMATIC_JOINT ) ) Box3d.b3PrismaticJoint_EnableLimit( _id, enabled );
	}

	public override float Angle => Is( PhysicsJointType.REVOLUTE_JOINT ) ? Box3d.b3RevoluteJoint_GetAngle( _id ) : 0;

	// Motors

	public override void SetAngularMotor( float targetVelocity, float maxTorque )
	{
		if ( !Is( PhysicsJointType.REVOLUTE_JOINT ) ) return;
		Box3d.b3RevoluteJoint_EnableSpring( _id, false );
		Box3d.b3RevoluteJoint_EnableMotor( _id, true );
		Box3d.b3RevoluteJoint_SetMotorSpeed( _id, targetVelocity );
		Box3d.b3RevoluteJoint_SetMaxMotorTorque( _id, maxTorque );
	}

	public override void SetLinearMotor( float targetVelocity, float maxForce )
	{
		if ( !Is( PhysicsJointType.PRISMATIC_JOINT ) ) return;
		Box3d.b3PrismaticJoint_EnableSpring( _id, false );
		Box3d.b3PrismaticJoint_EnableMotor( _id, true );
		Box3d.b3PrismaticJoint_SetMotorSpeed( _id, targetVelocity );
		Box3d.b3PrismaticJoint_SetMaxMotorForce( _id, maxForce );
	}

	public override void SetMotorVelocity( Vector3 velocity, float maxTorque )
	{
		if ( !Is( PhysicsJointType.SPHERICAL_JOINT ) ) return;
		Box3d.b3SphericalJoint_EnableSpring( _id, false );
		Box3d.b3SphericalJoint_EnableMotor( _id, true );
		Box3d.b3SphericalJoint_SetMotorVelocity( _id, velocity );
		Box3d.b3SphericalJoint_SetMaxMotorTorque( _id, maxTorque );
	}

	public override void SetTargetRotation( Rotation rotation, float hertz, float damping )
	{
		if ( !Is( PhysicsJointType.SPHERICAL_JOINT ) ) return;
		Box3d.b3SphericalJoint_EnableSpring( _id, true );
		Box3d.b3SphericalJoint_EnableMotor( _id, false );
		Box3d.b3SphericalJoint_SetTargetRotation( _id, rotation );
		Box3d.b3SphericalJoint_SetSpringHertz( _id, hertz );
		Box3d.b3SphericalJoint_SetSpringDampingRatio( _id, damping );
	}

	/// <summary>
	/// A motor that tries to stop the joint, as strong as this much friction would be with the second body's weight on it.
	/// </summary>
	public override float Friction
	{
		set
		{
			if ( !IsValid ) return;

			var mass = _bodyB.Mass;
			var weight = mass * World.Gravity.Length;
			if ( JointType == PhysicsJointType.PRISMATIC_JOINT )
			{
				SetLinearMotor( 0, value * weight );
				return;
			}

			if ( JointType is not (PhysicsJointType.REVOLUTE_JOINT or PhysicsJointType.SPHERICAL_JOINT) ) return;

			var inertia = Box3d.b3Body_GetLocalRotationalInertia( _bodyB.Id );
			var inertiaLever = mass > 0 ? MathF.Sqrt( (inertia.cx.x + inertia.cy.y + inertia.cz.z) / (mass * 3) ) : 0;
			var jointLever = (_bodyB.LocalMassCenter - (Vector3)Box3d.b3Joint_GetLocalFrameB( _id ).p).Length;
			var torque = value * weight * MathF.Max( inertiaLever, jointLever );

			if ( JointType == PhysicsJointType.REVOLUTE_JOINT )
				SetAngularMotor( 0, torque * Box3d.b3Body_GetGravityScale( _bodyB.Id ) );
			else
				SetMotorVelocity( Vector3.Zero, torque );
		}
	}

	// Control joint

	public override Vector3 Motor_LinearVelocity
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetLinearVelocity( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetLinearVelocity( _id, value ); }
	}

	public override Vector3 Motor_AngularVelocity
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetAngularVelocity( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetAngularVelocity( _id, value ); }
	}

	public override float Motor_MaxVelocityForce
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetMaxVelocityForce( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetMaxVelocityForce( _id, value ); }
	}

	public override float Motor_MaxVelocityTorque
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetMaxVelocityTorque( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetMaxVelocityTorque( _id, value ); }
	}

	public override float Motor_LinearHertz
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetLinearHertz( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetLinearHertz( _id, value ); }
	}

	public override float Motor_LinearDampingRatio
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetLinearDampingRatio( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetLinearDampingRatio( _id, value ); }
	}

	public override float Motor_AngularHertz
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetAngularHertz( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetAngularHertz( _id, value ); }
	}

	public override float Motor_AngularDampingRatio
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetAngularDampingRatio( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetAngularDampingRatio( _id, value ); }
	}

	public override float Motor_MaxSpringForce
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetMaxSpringForce( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetMaxSpringForce( _id, value ); }
	}

	public override float Motor_MaxSpringTorque
	{
		get => Is( PhysicsJointType.MOUSE_JOINT ) ? Box3d.b3MotorJoint_GetMaxSpringTorque( _id ) : default;
		set { if ( Is( PhysicsJointType.MOUSE_JOINT ) ) Box3d.b3MotorJoint_SetMaxSpringTorque( _id, value ); }
	}

	// Wheel joint

	public override bool Wheel_EnableSuspension
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_IsSuspensionEnabled( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_EnableSuspension( _id, value ); }
	}

	public override float Wheel_SuspensionHertz
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSuspensionHertz( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSuspensionHertz( _id, value ); }
	}

	public override float Wheel_SuspensionDampingRatio
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSuspensionDampingRatio( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSuspensionDampingRatio( _id, value ); }
	}

	public override bool Wheel_EnableSuspensionLimit
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_IsSuspensionLimitEnabled( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_EnableSuspensionLimit( _id, value ); }
	}

	public override float Wheel_LowerSuspensionLimit => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetLowerSuspensionLimit( _id ) : 0;
	public override float Wheel_UpperSuspensionLimit => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetUpperSuspensionLimit( _id ) : 0;

	public override void Wheel_SetSuspensionLimits( float lower, float upper )
	{
		if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSuspensionLimits( _id, lower, upper );
	}

	public override bool Wheel_EnableSpinMotor
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_IsSpinMotorEnabled( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_EnableSpinMotor( _id, value ); }
	}

	public override float Wheel_SpinMotorSpeed
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSpinMotorSpeed( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSpinMotorSpeed( _id, value ); }
	}

	public override float Wheel_MaxSpinTorque
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetMaxSpinTorque( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetMaxSpinTorque( _id, value ); }
	}

	public override bool Wheel_EnableSteering
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_IsSteeringEnabled( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_EnableSteering( _id, value ); }
	}

	public override float Wheel_SteeringHertz
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSteeringHertz( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSteeringHertz( _id, value ); }
	}

	public override float Wheel_SteeringDampingRatio
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSteeringDampingRatio( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSteeringDampingRatio( _id, value ); }
	}

	public override float Wheel_MaxSteeringTorque
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetMaxSteeringTorque( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetMaxSteeringTorque( _id, value ); }
	}

	public override bool Wheel_EnableSteeringLimit
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_IsSteeringLimitEnabled( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_EnableSteeringLimit( _id, value ); }
	}

	public override float Wheel_LowerSteeringLimit => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetLowerSteeringLimit( _id ) : 0;
	public override float Wheel_UpperSteeringLimit => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetUpperSteeringLimit( _id ) : 0;

	public override void Wheel_SetSteeringLimits( float lower, float upper )
	{
		if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetSteeringLimits( _id, lower, upper );
	}

	public override float Wheel_TargetSteeringAngle
	{
		get => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetTargetSteeringAngle( _id ) : default;
		set { if ( Is( PhysicsJointType.WHEEL_JOINT ) ) Box3d.b3WheelJoint_SetTargetSteeringAngle( _id, value ); }
	}

	public override float Wheel_SpinSpeed => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSpinSpeed( _id ) : 0;
	public override float Wheel_SpinTorque => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSpinTorque( _id ) : 0;
	public override float Wheel_SteeringAngle => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSteeringAngle( _id ) : 0;
	public override float Wheel_SteeringTorque => Is( PhysicsJointType.WHEEL_JOINT ) ? Box3d.b3WheelJoint_GetSteeringTorque( _id ) : 0;

	// Upright joint

	public override float Parallel_Hertz
	{
		get => Is( PhysicsJointType.PARALLEL_JOINT ) ? Box3d.b3ParallelJoint_GetSpringHertz( _id ) : default;
		set { if ( Is( PhysicsJointType.PARALLEL_JOINT ) ) Box3d.b3ParallelJoint_SetSpringHertz( _id, value ); }
	}

	public override float Parallel_DampingRatio
	{
		get => Is( PhysicsJointType.PARALLEL_JOINT ) ? Box3d.b3ParallelJoint_GetSpringDampingRatio( _id ) : default;
		set { if ( Is( PhysicsJointType.PARALLEL_JOINT ) ) Box3d.b3ParallelJoint_SetSpringDampingRatio( _id, value ); }
	}

	public override float Parallel_MaxTorque
	{
		get => Is( PhysicsJointType.PARALLEL_JOINT ) ? Box3d.b3ParallelJoint_GetMaxTorque( _id ) : default;
		set { if ( Is( PhysicsJointType.PARALLEL_JOINT ) ) Box3d.b3ParallelJoint_SetMaxTorque( _id, value ); }
	}
}
