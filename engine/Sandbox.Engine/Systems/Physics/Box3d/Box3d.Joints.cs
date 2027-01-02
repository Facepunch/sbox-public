using System.Runtime.InteropServices;

namespace Sandbox;

internal static unsafe partial class Box3d
{
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3JointEvents b3World_GetJointEvents( b3WorldId worldId );
	[LibraryImport( Library )] internal static partial void b3DestroyJoint( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool wakeAttached );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Joint_IsValid( b3JointId id );
	[LibraryImport( Library )] internal static partial void b3Joint_SetLocalFrameA( b3JointId jointId, b3Transform localFrame );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Transform b3Joint_GetLocalFrameA( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3Joint_SetLocalFrameB( b3JointId jointId, b3Transform localFrame );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Transform b3Joint_GetLocalFrameB( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3Joint_SetCollideConnected( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool shouldCollide );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Joint_GetCollideConnected( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Joint_GetConstraintForce( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Joint_GetConstraintTorque( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3Joint_SetForceThreshold( b3JointId jointId, float threshold );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Joint_GetForceThreshold( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3Joint_SetTorqueThreshold( b3JointId jointId, float threshold );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Joint_GetTorqueThreshold( b3JointId jointId );

	// Parallel

	[LibraryImport( Library )] internal static partial b3ParallelJointDef b3DefaultParallelJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateParallelJoint( b3WorldId worldId, b3ParallelJointDef* def );
	[LibraryImport( Library )] internal static partial void b3ParallelJoint_SetSpringHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3ParallelJoint_GetSpringHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3ParallelJoint_SetSpringDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3ParallelJoint_GetSpringDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3ParallelJoint_SetMaxTorque( b3JointId jointId, float force );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3ParallelJoint_GetMaxTorque( b3JointId jointId );

	// Distance

	[LibraryImport( Library )] internal static partial b3DistanceJointDef b3DefaultDistanceJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateDistanceJoint( b3WorldId worldId, b3DistanceJointDef* def );
	[LibraryImport( Library )] internal static partial void b3DistanceJoint_SetLength( b3JointId jointId, float length );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3DistanceJoint_GetLength( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3DistanceJoint_SetSpringForceRange( b3JointId jointId, float lowerForce, float upperForce );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial void b3DistanceJoint_GetSpringForceRange( b3JointId jointId, float* lowerForce, float* upperForce );
	[LibraryImport( Library )] internal static partial void b3DistanceJoint_SetSpringHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3DistanceJoint_GetSpringHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3DistanceJoint_SetSpringDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3DistanceJoint_GetSpringDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3DistanceJoint_SetLengthRange( b3JointId jointId, float minLength, float maxLength );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3DistanceJoint_GetMinLength( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3DistanceJoint_GetMaxLength( b3JointId jointId );

	// Motor

	[LibraryImport( Library )] internal static partial b3MotorJointDef b3DefaultMotorJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateMotorJoint( b3WorldId worldId, b3MotorJointDef* def );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetLinearVelocity( b3JointId jointId, b3Vec3 velocity );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3MotorJoint_GetLinearVelocity( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetAngularVelocity( b3JointId jointId, b3Vec3 velocity );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3MotorJoint_GetAngularVelocity( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetMaxVelocityForce( b3JointId jointId, float maxForce );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetMaxVelocityForce( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetMaxVelocityTorque( b3JointId jointId, float maxTorque );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetMaxVelocityTorque( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetLinearHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetLinearHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetLinearDampingRatio( b3JointId jointId, float damping );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetLinearDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetAngularHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetAngularHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetAngularDampingRatio( b3JointId jointId, float damping );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetAngularDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetMaxSpringForce( b3JointId jointId, float maxForce );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetMaxSpringForce( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3MotorJoint_SetMaxSpringTorque( b3JointId jointId, float maxTorque );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3MotorJoint_GetMaxSpringTorque( b3JointId jointId );

	// Filter

	[LibraryImport( Library )] internal static partial b3FilterJointDef b3DefaultFilterJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateFilterJoint( b3WorldId worldId, b3FilterJointDef* def );

	// Prismatic

	[LibraryImport( Library )] internal static partial b3PrismaticJointDef b3DefaultPrismaticJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreatePrismaticJoint( b3WorldId worldId, b3PrismaticJointDef* def );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_EnableSpring( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableSpring );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_SetSpringHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_SetSpringDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_SetTargetTranslation( b3JointId jointId, float targetTranslation );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_EnableLimit( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableLimit );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_SetLimits( b3JointId jointId, float lower, float upper );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3PrismaticJoint_GetLowerLimit( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3PrismaticJoint_GetUpperLimit( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_EnableMotor( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableMotor );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_SetMotorSpeed( b3JointId jointId, float motorSpeed );
	[LibraryImport( Library )] internal static partial void b3PrismaticJoint_SetMaxMotorForce( b3JointId jointId, float force );

	// Revolute

	[LibraryImport( Library )] internal static partial b3RevoluteJointDef b3DefaultRevoluteJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateRevoluteJoint( b3WorldId worldId, b3RevoluteJointDef* def );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_EnableSpring( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableSpring );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_SetSpringHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3RevoluteJoint_GetSpringHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_SetSpringDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3RevoluteJoint_GetSpringDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_SetTargetAngle( b3JointId jointId, float targetRadians );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3RevoluteJoint_GetTargetAngle( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3RevoluteJoint_GetAngle( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_EnableLimit( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableLimit );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_SetLimits( b3JointId jointId, float lowerLimitRadians, float upperLimitRadians );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3RevoluteJoint_GetLowerLimit( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3RevoluteJoint_GetUpperLimit( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_EnableMotor( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableMotor );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_SetMotorSpeed( b3JointId jointId, float motorSpeed );
	[LibraryImport( Library )] internal static partial void b3RevoluteJoint_SetMaxMotorTorque( b3JointId jointId, float torque );

	// Spherical

	[LibraryImport( Library )] internal static partial b3SphericalJointDef b3DefaultSphericalJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateSphericalJoint( b3WorldId worldId, b3SphericalJointDef* def );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_EnableConeLimit( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableLimit );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetConeLimit( b3JointId jointId, float angleRadians );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_EnableTwistLimit( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableLimit );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetTwistLimits( b3JointId jointId, float lowerLimitRadians, float upperLimitRadians );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_EnableSpring( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableSpring );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetSpringHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetSpringDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetTargetRotation( b3JointId jointId, b3Quat targetRotation );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_EnableMotor( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool enableMotor );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetMotorVelocity( b3JointId jointId, b3Vec3 motorVelocity );
	[LibraryImport( Library )] internal static partial void b3SphericalJoint_SetMaxMotorTorque( b3JointId jointId, float torque );

	// Weld

	[LibraryImport( Library )] internal static partial b3WeldJointDef b3DefaultWeldJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateWeldJoint( b3WorldId worldId, b3WeldJointDef* def );
	[LibraryImport( Library )] internal static partial void b3WeldJoint_SetLinearHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WeldJoint_GetLinearHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WeldJoint_SetLinearDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WeldJoint_GetLinearDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WeldJoint_SetAngularHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WeldJoint_GetAngularHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WeldJoint_SetAngularDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WeldJoint_GetAngularDampingRatio( b3JointId jointId );

	// Wheel

	[LibraryImport( Library )] internal static partial b3WheelJointDef b3DefaultWheelJointDef();
	[LibraryImport( Library )] internal static partial b3JointId b3CreateWheelJoint( b3WorldId worldId, b3WheelJointDef* def );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_EnableSuspension( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3WheelJoint_IsSuspensionEnabled( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSuspensionHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSuspensionHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSuspensionDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSuspensionDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_EnableSuspensionLimit( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3WheelJoint_IsSuspensionLimitEnabled( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetLowerSuspensionLimit( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetUpperSuspensionLimit( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSuspensionLimits( b3JointId jointId, float lower, float upper );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_EnableSpinMotor( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3WheelJoint_IsSpinMotorEnabled( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSpinMotorSpeed( b3JointId jointId, float speed );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSpinMotorSpeed( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetMaxSpinTorque( b3JointId jointId, float torque );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetMaxSpinTorque( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSpinSpeed( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSpinTorque( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_EnableSteering( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3WheelJoint_IsSteeringEnabled( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSteeringHertz( b3JointId jointId, float hertz );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSteeringHertz( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSteeringDampingRatio( b3JointId jointId, float dampingRatio );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSteeringDampingRatio( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetMaxSteeringTorque( b3JointId jointId, float torque );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetMaxSteeringTorque( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_EnableSteeringLimit( b3JointId jointId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3WheelJoint_IsSteeringLimitEnabled( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetLowerSteeringLimit( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetUpperSteeringLimit( b3JointId jointId );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetSteeringLimits( b3JointId jointId, float lowerRadians, float upperRadians );
	[LibraryImport( Library )] internal static partial void b3WheelJoint_SetTargetSteeringAngle( b3JointId jointId, float radians );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetTargetSteeringAngle( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSteeringAngle( b3JointId jointId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3WheelJoint_GetSteeringTorque( b3JointId jointId );
}
