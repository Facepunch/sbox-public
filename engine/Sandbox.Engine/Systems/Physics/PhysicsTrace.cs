using System.Runtime.InteropServices;

internal unsafe static partial class PhysicsTrace
{
	[UnmanagedFunctionPointer( CallingConvention.StdCall )]
	internal delegate byte PhysicsFilterFunction_t( int shapeIdent );

	[StructLayout( LayoutKind.Sequential )]
	internal unsafe struct Request
	{
		public const int NumTagFields = 8;

		public IPhysicsWorld World;
		public NativeEngine.IPhysicsBody Body;
		public Vector3 StartPos;
		public Vector3 EndPos;
		public fixed uint TagRequire[NumTagFields];
		public fixed uint TagAny[NumTagFields];
		public fixed uint TagExclude[NumTagFields];

		/// <summary>
		/// Rule tag bits (<see cref="CollisionTagBits"/>) to reject. Combined with the tag lists by AND.
		/// </summary>
		public ulong RuleExcludeMask;

		/// <summary>
		/// Rule tag bits of which a shape needs one. Same set as <see cref="TagAny"/>: a match in either passes.
		/// </summary>
		public ulong RuleAnyMask;

		public IntPtr FilterDelegate;
		public byte TriggerFilter;
		public ushort ObjectSetMask;
		public byte UseHitPosition;
		public Shape StartShape;

		internal enum ShapeType
		{
			Sphere = 0,
			Box = 1,
			Capsule = 2,
			Cylinder = 3
		}

		[StructLayout( LayoutKind.Sequential )]
		internal struct Shape
		{
			internal ShapeType Type;
			internal Rotation StartRot;
			internal Vector3 Mins;
			internal Vector3 Maxs;
			internal Vector2 Radius;
		}
	}

	[StructLayout( LayoutKind.Sequential )]
	internal unsafe struct Result
	{
		public const int NumTagFields = 16; // SBOX_MAX_COLLISION_TAG_COUNT

		public Vector3 StartPos;
		public Vector3 EndPos;
		public Vector3 HitPos;
		public Vector3 Normal;
		public float Fraction;
		public byte StartedInSolid;
		public int PhysicsBodyHandle;
		public int PhysicsShapeHandle;
		public int SurfaceProperty;
		public int TriangleIndex;
		public fixed uint Tags[NumTagFields];
	}
}
