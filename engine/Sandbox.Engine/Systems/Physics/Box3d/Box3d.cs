using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// Box3D's C API, called directly in box3d.dll. engine2 loads the same module, so the allocator, length units and other
/// globals it sets up apply here too.
/// </summary>
internal static unsafe partial class Box3d
{
	const string Library = "box3d";

	/// <summary>
	/// Box3D writes this at the end of every definition it initializes.
	/// </summary>
	const int DefinitionCookie = 1152023;

	/// <summary>
	/// Throw if our definitions don't line up with the ones box3d.dll was built with.
	/// </summary>
	internal static void CheckLayout()
	{
		if ( b3DefaultWorldDef().internalValue != DefinitionCookie
			|| b3DefaultBodyDef().internalValue != DefinitionCookie
			|| b3DefaultShapeDef().internalValue != DefinitionCookie
			|| b3DefaultWeldJointDef().baseDef.internalValue != DefinitionCookie
			|| b3GetMaxManifoldPoints() != b3ManifoldPoints.MaxPoints )
			throw new InvalidOperationException( "box3d.dll doesn't match the engine's Box3D bindings" );
	}

	[LibraryImport( Library )] internal static partial int b3GetMaxManifoldPoints();

	// World

	[LibraryImport( Library )] internal static partial b3WorldDef b3DefaultWorldDef();
	[LibraryImport( Library )] internal static partial b3WorldId b3CreateWorld( b3WorldDef* def );
	[LibraryImport( Library )] internal static partial void b3DestroyWorld( b3WorldId worldId );
	[LibraryImport( Library )] internal static partial void b3World_Step( b3WorldId worldId, float timeStep, int subStepCount );
	[LibraryImport( Library )] internal static partial b3BodyEvents b3World_GetBodyEvents( b3WorldId worldId );
	[LibraryImport( Library )] internal static partial b3ContactEvents b3World_GetContactEvents( b3WorldId worldId );
	[LibraryImport( Library )] internal static partial b3SensorEvents b3World_GetSensorEvents( b3WorldId worldId );
	[LibraryImport( Library )] internal static partial void b3World_SetGravity( b3WorldId worldId, b3Vec3 gravity );
	[LibraryImport( Library )] internal static partial void b3World_SetMaximumLinearSpeed( b3WorldId worldId, float speed );
	[LibraryImport( Library )] internal static partial void b3World_EnableSleeping( b3WorldId worldId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library )][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3World_IsSleepingEnabled( b3WorldId worldId );

	[LibraryImport( Library )]
	internal static partial void b3World_SetCustomFilterCallback( b3WorldId worldId,
		delegate* unmanaged[Cdecl]< b3ShapeId, b3ShapeId, void*, byte > callback, void* context );

	[LibraryImport( Library )]
	internal static partial b3RayResult b3World_CastRayClosest( b3WorldId worldId, b3Vec3 origin, b3Vec3 translation, b3QueryFilter filter );

	[LibraryImport( Library )]
	internal static partial b3TreeStats b3World_CastRay( b3WorldId worldId, b3Vec3 origin, b3Vec3 translation, b3QueryFilter filter,
		delegate* unmanaged[Cdecl]< b3ShapeId, b3Vec3, b3Vec3, float, byte, ulong, int, int, void*, float > callback, void* context );

	[LibraryImport( Library )]
	internal static partial b3TreeStats b3World_CastShape( b3WorldId worldId, b3Vec3 origin, b3ShapeProxy* proxy, b3Vec3 translation, b3QueryFilter filter,
		delegate* unmanaged[Cdecl]< b3ShapeId, b3Vec3, b3Vec3, float, byte, ulong, int, int, void*, float > callback, void* context );

	// Body

	[LibraryImport( Library )] internal static partial b3BodyDef b3DefaultBodyDef();
	[LibraryImport( Library )] internal static partial b3BodyId b3CreateBody( b3WorldId worldId, b3BodyDef* def );
	[LibraryImport( Library )] internal static partial void b3DestroyBody( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial void b3Body_SetType( b3BodyId bodyId, b3BodyType type );
	[LibraryImport( Library )] internal static partial void b3Body_SetTransform( b3BodyId bodyId, b3Vec3 position, b3Quat rotation );
	[LibraryImport( Library )] internal static partial void b3Body_SetTargetTransform( b3BodyId bodyId, b3Transform target, float timeStep, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_SetLinearVelocity( b3BodyId bodyId, b3Vec3 velocity );
	[LibraryImport( Library )] internal static partial void b3Body_SetAngularVelocity( b3BodyId bodyId, b3Vec3 velocity );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyForce( b3BodyId bodyId, b3Vec3 force, b3Vec3 point, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyForceToCenter( b3BodyId bodyId, b3Vec3 force, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyTorque( b3BodyId bodyId, b3Vec3 torque, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyLinearImpulse( b3BodyId bodyId, b3Vec3 impulse, b3Vec3 point, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyLinearImpulseToCenter( b3BodyId bodyId, b3Vec3 impulse, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyAngularImpulse( b3BodyId bodyId, b3Vec3 impulse, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_SetMassData( b3BodyId bodyId, b3MassData massData );
	[LibraryImport( Library )] internal static partial b3MassData b3Body_GetMassData( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial void b3Body_ApplyMassFromShapes( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial void b3Body_SetLinearDamping( b3BodyId bodyId, float damping );
	[LibraryImport( Library )] internal static partial void b3Body_SetAngularDamping( b3BodyId bodyId, float damping );
	[LibraryImport( Library )] internal static partial void b3Body_SetGravityScale( b3BodyId bodyId, float scale );
	[LibraryImport( Library )] internal static partial void b3Body_SetAwake( b3BodyId bodyId, [MarshalAs( UnmanagedType.U1 )] bool awake );
	[LibraryImport( Library )] internal static partial void b3Body_EnableSleep( b3BodyId bodyId, [MarshalAs( UnmanagedType.U1 )] bool enable );
	[LibraryImport( Library )] internal static partial void b3Body_SetSleepThreshold( b3BodyId bodyId, float threshold );
	[LibraryImport( Library )] internal static partial void b3Body_Disable( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial void b3Body_Enable( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial b3AABB b3Body_ComputeAABB( b3BodyId bodyId );

	// These only read a few fields, so they skip the switch to preemptive GC mode, which would cost more than the call.

	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Body_GetPosition( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Quat b3Body_GetRotation( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Transform b3Body_GetTransform( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Body_GetLinearVelocity( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Body_GetAngularVelocity( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Body_GetWorldPointVelocity( b3BodyId bodyId, b3Vec3 point );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Body_GetLocalCenter( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Vec3 b3Body_GetWorldCenter( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Body_GetMass( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Body_GetLinearDamping( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Body_GetAngularDamping( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Body_GetSleepThreshold( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Body_GetGravityScale( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Matrix3 b3Body_GetLocalRotationalInertia( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Body_IsAwake( b3BodyId bodyId );
	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Body_IsEnabled( b3BodyId bodyId );

	// Shape

	[LibraryImport( Library )] internal static partial b3ShapeDef b3DefaultShapeDef();
	[LibraryImport( Library )] internal static partial b3ShapeId b3CreateSphereShape( b3BodyId bodyId, b3ShapeDef* def, b3Sphere* sphere );
	[LibraryImport( Library )] internal static partial b3ShapeId b3CreateCapsuleShape( b3BodyId bodyId, b3ShapeDef* def, b3Capsule* capsule );
	[LibraryImport( Library )] internal static partial b3ShapeId b3CreateHullShape( b3BodyId bodyId, b3ShapeDef* def, nint hull );
	[LibraryImport( Library )] internal static partial b3ShapeId b3CreateMeshShape( b3BodyId bodyId, b3ShapeDef* def, nint mesh, b3Vec3 scale );
	[LibraryImport( Library )] internal static partial void b3DestroyShape( b3ShapeId shapeId, [MarshalAs( UnmanagedType.U1 )] bool updateBodyMass );
	[LibraryImport( Library )] internal static partial void b3Shape_SetFilter( b3ShapeId shapeId, b3Filter filter, [MarshalAs( UnmanagedType.U1 )] bool invokeContacts );
	[LibraryImport( Library )] internal static partial void b3Shape_SetSurfaceMaterial( b3ShapeId shapeId, b3SurfaceMaterial material );
	[LibraryImport( Library )] internal static partial void b3Shape_SetDensity( b3ShapeId shapeId, float density, [MarshalAs( UnmanagedType.U1 )] bool updateBodyMass );
	[LibraryImport( Library )] internal static partial void b3Shape_EnableContactEvents( b3ShapeId shapeId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library )] internal static partial void b3Shape_EnableHitEvents( b3ShapeId shapeId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library )] internal static partial b3AABB b3Shape_GetAABB( b3ShapeId shapeId );

	// Contact

	[LibraryImport( Library ), SuppressGCTransition][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Contact_IsValid( b3ContactId id );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3ContactData b3Contact_GetData( b3ContactId contactId );

	// Geometry

	[LibraryImport( Library )] internal static partial nint b3CreateHull( b3Vec3* points, int pointCount, int maxVertexCount );
	[LibraryImport( Library )] internal static partial b3ShapeId b3CreateTransformedHullShape( b3BodyId bodyId, b3ShapeDef* def, nint hull, b3Transform transform, b3Vec3 scale );
	[LibraryImport( Library )] internal static partial b3HullData* b3AllocateHull( int vertexCount, int edgeCount, int faceCount );
	[LibraryImport( Library )][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3FinalizeHull( b3HullData* hull );
	[LibraryImport( Library )] internal static partial b3MeshData* b3AllocateMesh( int nodeCount, int vertexCount, int triangleCount );
	[LibraryImport( Library )] internal static partial b3MeshData* b3FinalizeMesh( b3MeshData* mesh );
	[LibraryImport( Library )] internal static partial void b3DestroyHull( nint hull );
	[LibraryImport( Library )] internal static partial nint b3CreateMesh( b3MeshDef* def, int* degenerateTriangleIndices, int degenerateCapacity );
	[LibraryImport( Library )] internal static partial void b3DestroyMesh( nint mesh );
}
