using System.Runtime.InteropServices;

namespace Sandbox;

// Geometry that Box3D hands out by pointer. The arrays follow each struct in the same allocation, at the offsets it gives.

[StructLayout( LayoutKind.Sequential )]
internal struct b3HullHalfEdge
{
	public byte next;
	public byte twin;
	public byte origin;
	public byte face;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3HullData
{
	public ulong version;
	public ulong hash;
	public b3AABB aabb;
	public float surfaceArea;
	public float volume;
	public float innerRadius;
	public b3Vec3 center;
	public b3Matrix3 centralInertia;
	public int vertexCount;
	public int vertexOffset;
	public int pointOffset;
	public int edgeCount;
	public int edgeOffset;
	public int faceCount;
	public int planeOffset;
	public int faceOffset;
	public int soaVertexOffset;
	public int soaNormalOffset;
	public int edgeCosineOffset;
	public int byteCount;
	public int padding;

	public static unsafe ReadOnlySpan<Vector3> Points( b3HullData* hull ) => new( (byte*)hull + hull->pointOffset, hull->vertexCount );
	public static unsafe ReadOnlySpan<b3HullHalfEdge> Edges( b3HullData* hull ) => new( (byte*)hull + hull->edgeOffset, hull->edgeCount );

	/// <summary>
	/// An edge of each face.
	/// </summary>
	public static unsafe ReadOnlySpan<byte> Faces( b3HullData* hull ) => new( (byte*)hull + hull->faceOffset, hull->faceCount );
}

/// <summary>
/// A hull with its arrays inline.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3BoxHull
{
	public b3HullData @base;
	fixed byte _arrays[544];
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3MeshData
{
	public ulong version;
	public ulong hash;
	public int byteCount;
	public b3AABB bounds;
	public float surfaceArea;
	public int treeHeight;
	public int degenerateCount;
	public int nodeOffset;
	public int nodeCount;
	public int vertexOffset;
	public int vertexCount;
	public int triangleOffset;
	public int triangleCount;
	public int materialOffset;
	public int materialCount;
	public int flagsOffset;
	public int edgeAngleOffset;
	public int vertexFlagOffset;
	public int vertexRingOffset;

	public static unsafe ReadOnlySpan<Vector3> Vertices( b3MeshData* mesh ) => new( (byte*)mesh + mesh->vertexOffset, mesh->vertexCount );
	public static unsafe ReadOnlySpan<int> Indices( b3MeshData* mesh ) => new( (byte*)mesh + mesh->triangleOffset, mesh->triangleCount * 3 );

	/// <summary>
	/// The material of each triangle.
	/// </summary>
	public static unsafe ReadOnlySpan<byte> Materials( b3MeshData* mesh ) => new( (byte*)mesh + mesh->materialOffset, mesh->triangleCount );
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3MeshNode
{
	public b3Vec3 lowerBound;

	/// <summary>
	/// The split axis in the low two bits, or 3 for a leaf. The rest is the offset of the second child, or a leaf's triangle count.
	/// </summary>
	public uint data;

	public b3Vec3 upperBound;
	public uint triangleOffset;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3Mesh
{
	public b3MeshData* data;
	public b3Vec3 scale;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3HeightFieldDef
{
	public float* heights;
	public byte* materialIndices;
	public b3Vec3 scale;
	public int countX;
	public int countZ;
	public float globalMinimumHeight;
	public float globalMaximumHeight;
	public byte clockwiseWinding;
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3HeightFieldData
{
	/// <summary>
	/// The material of a cell with nothing in it.
	/// </summary>
	internal const byte Hole = 0xFF;

	public ulong version;
	public ulong hash;
	public int byteCount;
	public b3AABB aabb;
	public float minHeight;
	public float maxHeight;
	public float heightScale;
	public b3Vec3 scale;
	public int columnCount;
	public int rowCount;
	public int heightsOffset;
	public int materialOffset;
	public int flagsOffset;
	public int vertexFlagOffset;
	public byte clockwise;
	public byte padding0, padding1, padding2;

	public static unsafe Span<ushort> Heights( b3HeightFieldData* field ) => new( (byte*)field + field->heightsOffset, field->rowCount * field->columnCount );

	/// <summary>
	/// The material of each cell.
	/// </summary>
	public static unsafe Span<byte> Materials( b3HeightFieldData* field )
		=> new( (byte*)field + field->materialOffset, (field->rowCount - 1) * (field->columnCount - 1) );
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3LocalManifoldPoint
{
	public b3Vec3 point;
	public float separation;
	public uint pair;
	public int triangleIndex;
	public byte triangleFeature;
	public byte meshFlags;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3LocalManifold
{
	public b3Vec3 normal;
	public b3Vec3 triangleNormal;
	public b3LocalManifoldPoint* points;
	public int pointCount;
	public int triangleIndex;
	public int feature;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3SimplexCache
{
	public float metric;
	public ushort count;
	public fixed byte indexA[4];
	public fixed byte indexB[4];
}

[StructLayout( LayoutKind.Sequential )]
internal struct b3SATCache
{
	public float separation;
	public byte type;
	public byte indexA;
	public byte indexB;
	public byte hit;
}

unsafe partial class Box3d
{
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3ShapeType b3Shape_GetType( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Sphere b3Shape_GetSphere( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Capsule b3Shape_GetCapsule( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3HullData* b3Shape_GetHull( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3Mesh b3Shape_GetMesh( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3HeightFieldData* b3Shape_GetHeightField( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial float b3Shape_GetDensity( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial int b3Shape_GetMeshMaterialCount( b3ShapeId shapeId );
	[LibraryImport( Library ), SuppressGCTransition] internal static partial b3SurfaceMaterial b3Shape_GetMeshSurfaceMaterial( b3ShapeId shapeId, int index );
	[LibraryImport( Library )] internal static partial void b3Shape_SetMeshMaterial( b3ShapeId shapeId, b3SurfaceMaterial surfaceMaterial, int index );

	[LibraryImport( Library )] internal static partial void b3Shape_SetSphere( b3ShapeId shapeId, b3Sphere* sphere );
	[LibraryImport( Library )] internal static partial void b3Shape_SetCapsule( b3ShapeId shapeId, b3Capsule* capsule );
	[LibraryImport( Library )] internal static partial void b3Shape_SetHull( b3ShapeId shapeId, b3HullData* hull );
	[LibraryImport( Library )] internal static partial void b3Shape_SetMesh( b3ShapeId shapeId, nint mesh, b3Vec3 scale );
	[LibraryImport( Library )] internal static partial void b3Shape_UpdateHeightFieldRegion( b3ShapeId shapeId, int rowBegin, int columnBegin, int rowEnd, int columnEnd );

	[LibraryImport( Library )] internal static partial b3BoxHull b3MakeTransformedBoxHull( float hx, float hy, float hz, b3Transform transform );
	[LibraryImport( Library )] internal static partial nint b3CreateHeightField( b3HeightFieldDef* def );
	[LibraryImport( Library )] internal static partial nint b3RestoreHeightField( void* bytes, int size, int resolution, b3Vec3 scale );
	[LibraryImport( Library )] internal static partial void b3DestroyHeightField( nint heightField );
	[LibraryImport( Library )] internal static partial b3CastOutput b3RayCastHeightFieldSamples( b3HeightFieldData* heightField, ushort* heights, b3RayCastInput* input );
	[LibraryImport( Library )] internal static partial b3CastOutput b3ShapeCast( b3ShapeCastPairInput* input );
	[LibraryImport( Library )] internal static partial b3ShapeId b3CreateHeightFieldShape( b3BodyId bodyId, b3ShapeDef* def, nint heightField );
	[LibraryImport( Library )] internal static partial b3SurfaceMaterial b3DefaultSurfaceMaterial();

	[LibraryImport( Library )] internal static partial b3AABB b3ComputeSphereAABB( b3Sphere* sphere, b3Transform transform );
	[LibraryImport( Library )] internal static partial b3AABB b3ComputeCapsuleAABB( b3Capsule* capsule, b3Transform transform );
	[LibraryImport( Library )] internal static partial b3AABB b3ComputeHullAABB( b3HullData* hull, b3Transform transform );
	[LibraryImport( Library )] internal static partial b3AABB b3ComputeMeshAABB( b3MeshData* mesh, b3Transform transform, b3Vec3 scale );
	[LibraryImport( Library )] internal static partial b3AABB b3ComputeHeightFieldAABB( b3HeightFieldData* heightField, b3Transform transform );

	[LibraryImport( Library )] internal static partial void b3CollideSpheres( b3LocalManifold* manifold, int capacity, b3Sphere* a, b3Sphere* b, b3Transform transformBtoA );
	[LibraryImport( Library )] internal static partial void b3CollideCapsuleAndSphere( b3LocalManifold* manifold, int capacity, b3Capsule* a, b3Sphere* b, b3Transform transformBtoA );
	[LibraryImport( Library )] internal static partial void b3CollideCapsules( b3LocalManifold* manifold, int capacity, b3Capsule* a, b3Capsule* b, b3Transform transformBtoA );
	[LibraryImport( Library )] internal static partial void b3CollideHullAndSphere( b3LocalManifold* manifold, int capacity, b3HullData* a, b3Sphere* b, b3Transform transformBtoA, b3SimplexCache* cache );
	[LibraryImport( Library )] internal static partial void b3CollideHullAndCapsule( b3LocalManifold* manifold, int capacity, b3HullData* a, b3Capsule* b, b3Transform transformBtoA, b3SimplexCache* cache );
	[LibraryImport( Library )] internal static partial void b3CollideHulls( b3LocalManifold* manifold, int capacity, b3HullData* a, b3HullData* b, b3Transform transformBtoA, b3SATCache* cache );

	[LibraryImport( Library )]
	internal static partial void b3QueryMesh( b3Mesh* mesh, b3AABB bounds,
		delegate* unmanaged[Cdecl]< b3Vec3, b3Vec3, b3Vec3, int, void*, byte > callback, void* context );

	[LibraryImport( Library )]
	internal static partial b3TreeStats b3World_OverlapShape( b3WorldId worldId, b3Vec3 origin, b3ShapeProxy* proxy, b3QueryFilter filter,
		delegate* unmanaged[Cdecl]< b3ShapeId, void*, byte > callback, void* context );

	[LibraryImport( Library )] internal static partial b3QueryFilter b3DefaultQueryFilter();
	[LibraryImport( Library )] internal static partial void b3World_EnableContinuous( b3WorldId worldId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library )][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3World_IsContinuousEnabled( b3WorldId worldId );

	[LibraryImport( Library )][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Body_OverlapShape( b3BodyId bodyId, b3Vec3 origin, b3ShapeProxy* proxy, b3QueryFilter filter, b3Transform transform );
	[LibraryImport( Library )] internal static partial float b3Body_GetClosestPoint2( b3BodyId bodyId, b3Vec3* result, b3Vec3 target );
	[LibraryImport( Library )] internal static partial int b3Body_GetContactCapacity( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial int b3Body_GetContactData( b3BodyId bodyId, b3ContactData* contactData, int capacity );
	[LibraryImport( Library )] internal static partial void b3Body_ClearForce( b3BodyId bodyId, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_ClearTorque( b3BodyId bodyId, [MarshalAs( UnmanagedType.U1 )] bool wake );
	[LibraryImport( Library )] internal static partial void b3Body_SetMotionLocks( b3BodyId bodyId, b3MotionLocks locks );
	[LibraryImport( Library )] internal static partial b3MotionLocks b3Body_GetMotionLocks( b3BodyId bodyId );
	[LibraryImport( Library )] internal static partial void b3Body_SetBullet( b3BodyId bodyId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library )] internal static partial void b3Body_EnableContactRecycling( b3BodyId bodyId, [MarshalAs( UnmanagedType.U1 )] bool flag );
	[LibraryImport( Library )][return: MarshalAs( UnmanagedType.U1 )] internal static partial bool b3Shape_IsOverlappingSensor( b3ShapeId shapeId, b3ShapeId sensorId );
}
