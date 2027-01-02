using System.Runtime.InteropServices;

namespace Sandbox;

[StructLayout( LayoutKind.Sequential )]
internal record struct b3JointId
{
	public int index1;
	public ushort world0;
	public ushort generation;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3JointDef
{
	public nint userData;
	public b3BodyId bodyIdA;
	public b3BodyId bodyIdB;
	public b3Transform localFrameA;
	public b3Transform localFrameB;
	public float forceThreshold;
	public float torqueThreshold;
	public float constraintHertz;
	public float constraintDampingRatio;
	public float drawScale;
	public byte collideConnected;
	public int internalValue;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3ParallelJointDef
{
	public b3JointDef baseDef;
	public float hertz;
	public float dampingRatio;
	public float maxTorque;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3DistanceJointDef
{
	public b3JointDef baseDef;
	public float length;
	public byte enableSpring;
	public float lowerSpringForce;
	public float upperSpringForce;
	public float hertz;
	public float dampingRatio;
	public byte enableLimit;
	public float minLength;
	public float maxLength;
	public byte enableMotor;
	public float maxMotorForce;
	public float motorSpeed;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3MotorJointDef
{
	public b3JointDef baseDef;
	public b3Vec3 linearVelocity;
	public float maxVelocityForce;
	public b3Vec3 angularVelocity;
	public float maxVelocityTorque;
	public float linearHertz;
	public float linearDampingRatio;
	public float maxSpringForce;
	public float angularHertz;
	public float angularDampingRatio;
	public float maxSpringTorque;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3FilterJointDef
{
	public b3JointDef baseDef;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3PrismaticJointDef
{
	public b3JointDef baseDef;
	public byte enableSpring;
	public float hertz;
	public float dampingRatio;
	public float targetTranslation;
	public byte enableLimit;
	public float lowerTranslation;
	public float upperTranslation;
	public byte enableMotor;
	public float maxMotorForce;
	public float motorSpeed;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3RevoluteJointDef
{
	public b3JointDef baseDef;
	public float targetAngle;
	public byte enableSpring;
	public float hertz;
	public float dampingRatio;
	public float maxSpringTorque;
	public byte enableLimit;
	public float lowerAngle;
	public float upperAngle;
	public byte enableMotor;
	public float maxMotorTorque;
	public float motorSpeed;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3SphericalJointDef
{
	public b3JointDef baseDef;
	public byte enableSpring;
	public float hertz;
	public float dampingRatio;
	public b3Quat targetRotation;
	public byte enableConeLimit;
	public float coneAngle;
	public byte enableTwistLimit;
	public float lowerTwistAngle;
	public float upperTwistAngle;
	public byte enableMotor;
	public float maxMotorTorque;
	public b3Vec3 motorVelocity;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3WeldJointDef
{
	public b3JointDef baseDef;
	public float linearHertz;
	public float angularHertz;
	public float linearDampingRatio;
	public float angularDampingRatio;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3WheelJointDef
{
	public b3JointDef baseDef;
	public byte enableSuspensionSpring;
	public float suspensionHertz;
	public float suspensionDampingRatio;
	public byte enableSuspensionLimit;
	public float lowerSuspensionLimit;
	public float upperSuspensionLimit;
	public byte enableSpinMotor;
	public float maxSpinTorque;
	public float spinSpeed;
	public byte enableSteering;
	public float steeringHertz;
	public float steeringDampingRatio;
	public float targetSteeringAngle;
	public float maxSteeringTorque;
	public byte enableSteeringLimit;
	public float lowerSteeringLimit;
	public float upperSteeringLimit;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3JointEvent
{
	public b3JointId jointId;
	public nint userData;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3JointEvents
{
	public b3JointEvent* jointEvents;
	public int count;
}
