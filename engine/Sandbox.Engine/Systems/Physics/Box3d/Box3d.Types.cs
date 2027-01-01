using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

// These mirror engine/ThirdParty/box3d/include/box3d built with SBOX defined. Bools are bytes so every struct is blittable.
// The definitions end in a cookie that Box3D fills in, Box3d.CheckLayout uses it to catch a mismatch.

[StructLayout( LayoutKind.Sequential )]
internal struct b3Vec3
{
	public float x, y, z;

	public static implicit operator Vector3( b3Vec3 v ) => new( v.x, v.y, v.z );
	public static implicit operator b3Vec3( Vector3 v ) => new() { x = v.x, y = v.y, z = v.z };
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Quat
{
	public float x, y, z, w;

	public static implicit operator Rotation( b3Quat q ) => new( q.x, q.y, q.z, q.w );
	public static implicit operator b3Quat( Rotation q ) => new() { x = q.x, y = q.y, z = q.z, w = q.w };
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Transform
{
	public b3Vec3 p;
	public b3Quat q;

	public static implicit operator Transform( b3Transform t ) => new( t.p, t.q );
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Matrix3
{
	public b3Vec3 cx, cy, cz;

	public static b3Matrix3 operator *( b3Matrix3 m, float s ) => new() { cx = (Vector3)m.cx * s, cy = (Vector3)m.cy * s, cz = (Vector3)m.cz * s };
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3AABB
{
	public b3Vec3 lowerBound;
	public b3Vec3 upperBound;

	public static implicit operator BBox( b3AABB b ) => new( b.lowerBound, b.upperBound );
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3WorldId
{
	public ushort index1;
	public ushort generation;
}

[StructLayout( LayoutKind.Sequential )]
internal record struct b3BodyId
{
	public int index1;
	public ushort world0;
	public ushort generation;
}

[StructLayout( LayoutKind.Sequential )]
internal record struct b3ShapeId
{
	public int index1;
	public ushort world0;
	public ushort generation;
}

internal enum b3BodyType
{
	b3_staticBody,
	b3_kinematicBody,
	b3_dynamicBody
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Capacity
{
	public int staticShapeCount;
	public int dynamicShapeCount;
	public int staticBodyCount;
	public int dynamicBodyCount;
	public int contactCount;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3WorldDef
{
	public b3Vec3 gravity;
	public float restitutionThreshold;
	public int restitutionIterations;
	public byte enableRestitutionPropagation;
	public float hitEventThreshold;
	public float contactHertz;
	public float contactDampingRatio;
	public float contactSpeed;
	public float maximumLinearSpeed;
	public float isotropicInertiaTolerance;
	public nint frictionCallback;
	public nint restitutionCallback;
	public byte enableSleep;
	public byte enableContinuous;
	public uint workerCount;
	public nint enqueueTask;
	public nint finishTask;
	public nint userTaskContext;
	public nint userData;
	public nint createDebugShape;
	public nint destroyDebugShape;
	public nint userDebugShapeContext;
	public b3Capacity capacity;
	public int internalValue;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3MotionLocks
{
	public byte linearX;
	public byte linearY;
	public byte linearZ;
	public byte angularX;
	public byte angularY;
	public byte angularZ;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3BodyDef
{
	public b3BodyType type;
	public b3Vec3 position;
	public b3Quat rotation;
	public b3Vec3 linearVelocity;
	public b3Vec3 angularVelocity;
	public float linearDamping;
	public float angularDamping;
	public float gravityScale;
	public float sleepThreshold;
	public float safetyFactor;
	public nint name;
	public nint userData;
	public b3MotionLocks motionLocks;
	public byte enableSleep;
	public byte isAwake;
	public byte isBullet;
	public byte isEnabled;
	public byte allowFastRotation;
	public byte enableContactRecycling;
	public int internalValue;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Filter
{
	public ulong categoryBits;
	public ulong maskBits;
	public int groupIndex;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3QueryFilter
{
	public ulong categoryBits;
	public ulong maskBits;
	public ulong id;
	public nint name;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3SurfaceMaterial
{
	public float friction;
	public float restitution;
	public float rollingResistance;
	public b3Vec3 tangentVelocity;
	public ulong userMaterialId;
	public uint customColor;
	public uint padding;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3ShapeDef
{
	public nint name;
	public nint userData;
	public b3SurfaceMaterial* materials;
	public int materialCount;
	public b3SurfaceMaterial baseMaterial;
	public float density;
	public float explosionScale;
	public b3Filter filter;
	public byte enableCustomFiltering;
	public byte isSensor;
	public byte enableSensorEvents;
	public byte enableContactEvents;
	public byte enableHitEvents;
	public byte enablePreSolveEvents;
	public byte invokeContactCreation;
	public byte updateBodyMass;
	public byte enableSpeculativeContact;
	public int internalValue;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Sphere
{
	public b3Vec3 center;
	public float radius;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Capsule
{
	public b3Vec3 center1;
	public b3Vec3 center2;
	public float radius;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3MeshDef
{
	public b3Vec3* vertices;
	public nuint stride;
	public int* indices;
	public byte* materialIndices;
	public float weldTolerance;
	public int vertexCount;
	public int triangleCount;
	public byte weldVertices;
	public byte useMedianSplit;
	public byte identifyEdges;
	public byte clockWiseWinding;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3MassData
{
	public float mass;
	public b3Vec3 center;
	public b3Matrix3 inertia;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3ShapeProxy
{
	public b3Vec3* points;
	public int count;
	public float radius;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3ShapeCastPairInput
{
	public b3ShapeProxy proxyA;
	public b3ShapeProxy proxyB;
	public b3Transform transform;
	public b3Vec3 translationB;
	public float maxFraction;
	public byte canEncroach;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3RayCastInput
{
	public b3Vec3 origin;
	public b3Vec3 translation;
	public float maxFraction;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3CastOutput
{
	public b3Vec3 normal;
	public b3Vec3 point;
	public float fraction;
	public int iterations;
	public int triangleIndex;
	public int childIndex;
	public int materialIndex;
	public byte hit;
	public byte startSolid;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3RayResult
{
	public b3ShapeId shapeId;
	public b3Vec3 point;
	public b3Vec3 normal;
	public ulong userMaterialId;
	public float fraction;
	public int triangleIndex;
	public int childIndex;
	public int nodeVisits;
	public int leafVisits;
	public byte hit;
	public byte startSolid;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3TreeStats
{
	public int nodeVisits;
	public int leafVisits;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3BodyMoveEvent
{
	public nint userData;
	public b3Transform transform;
	public b3BodyId bodyId;
	public byte fellAsleep;
	public byte wentOutOfBounds;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3BodyEvents
{
	public b3BodyMoveEvent* moveEvents;
	public int moveCount;
}

[StructLayout( LayoutKind.Sequential )]
internal record struct b3ContactId
{
	public int index1;
	public ushort world0;
	public short padding;
	public uint generation;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3SensorTouchEvent
{
	public b3ShapeId sensorShapeId;
	public b3ShapeId visitorShapeId;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3SensorEvents
{
	public b3SensorTouchEvent* beginEvents;
	public b3SensorTouchEvent* endEvents;
	public int beginCount;
	public int endCount;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3ContactTouchEvent
{
	public b3ShapeId shapeIdA;
	public b3ShapeId shapeIdB;
	public b3ContactId contactId;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3ContactHitEvent
{
	public b3ShapeId shapeIdA;
	public b3ShapeId shapeIdB;
	public b3ContactId contactId;
	public b3Vec3 point;
	public b3Vec3 normal;
	public float approachSpeed;
	public ulong userMaterialIdA;
	public ulong userMaterialIdB;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3ContactEvents
{
	public b3ContactTouchEvent* beginEvents;
	public b3ContactTouchEvent* endEvents;
	public b3ContactHitEvent* hitEvents;
	public int beginCount;
	public int endCount;
	public int hitCount;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3ManifoldPoint
{
	public b3Vec3 anchorA;
	public b3Vec3 anchorB;
	public float separation;
	public float normalImpulse;
	public float totalNormalImpulse;
	public float normalVelocity;
	public float baseSeparation;
	public uint featureId;
	public int triangleIndex;
	public byte persisted;
	public byte triangleFeature;
	public byte meshFlags;
}

[InlineArray( MaxPoints )]
internal struct b3ManifoldPoints
{
	internal const int MaxPoints = 4;

	b3ManifoldPoint _point;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3Manifold
{
	public b3ManifoldPoints points;
	public b3Vec3 normal;
	public float twistImpulse;
	public b3Vec3 frictionImpulse;
	public b3Vec3 rollingImpulse;
	public int pointCount;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3ContactData
{
	public b3ContactId contactId;
	public b3ShapeId shapeIdA;
	public b3ShapeId shapeIdB;
	public b3Manifold* manifolds;
	public int manifoldCount;
}
