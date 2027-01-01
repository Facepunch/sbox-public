using System.Runtime.InteropServices;

namespace Sandbox;

internal enum b3ShapeType
{
	b3_capsuleShape,
	b3_compoundShape,
	b3_heightShape,
	b3_hullShape,
	b3_meshShape,
	b3_sphereShape
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3DebugShape
{
	public b3ShapeId shapeId;
	public b3ShapeType type;

	/// <summary>
	/// A pointer to the capsule, height field, hull, mesh or sphere.
	/// </summary>
	public void* geometry;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct b3DebugDraw
{
	public delegate* unmanaged[Cdecl]< void*, b3Transform, uint, void*, void > DrawShapeFcn;
	public delegate* unmanaged[Cdecl]< b3Vec3, b3Vec3, uint, void*, void > DrawSegmentFcn;
	public delegate* unmanaged[Cdecl]< b3Transform, void*, void > DrawTransformFcn;
	public delegate* unmanaged[Cdecl]< b3Vec3, float, uint, void*, void > DrawPointFcn;
	public nint DrawSphereFcn;
	public nint DrawCapsuleFcn;
	public delegate* unmanaged[Cdecl]< b3AABB, uint, void*, void > DrawBoundsFcn;
	public nint DrawBoxFcn;
	public delegate* unmanaged[Cdecl]< b3Vec3, byte*, uint, void*, void > DrawStringFcn;
	public b3AABB drawingBounds;
	public float forceScale;
	public float jointScale;
	public byte drawShapes;
	public byte drawJoints;
	public byte drawJointExtras;
	public byte drawBounds;
	public byte drawMass;
	public byte drawSleep;
	public byte drawBodyNames;
	public byte drawContacts;
	public byte drawAnchorA;
	public byte drawGraphColors;
	public byte drawContactFeatures;
	public byte drawContactNormals;
	public byte drawContactForces;
	public byte drawIslands;
	public void* context;
}

unsafe partial class Box3d
{
	[LibraryImport( Library )] internal static partial b3DebugDraw b3DefaultDebugDraw();
	[LibraryImport( Library )] internal static partial void b3World_Draw( b3WorldId worldId, b3DebugDraw* draw, ulong maskBits );
}
