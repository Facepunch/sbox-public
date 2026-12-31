using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>A model's physics as the engine loads it.</summary>
sealed class CompiledPhysics
{
	/// <summary>What the engine calls each kind of joint.</summary>
	enum JointType
	{
		Null,
		Spherical,
		Prismatic,
		Revolute,
		Conical,
		Weld = 6
	}

	/// <summary>A part's <c>m_nFlags</c>.</summary>
	const int Kinematic = 2;

	/// <summary>A joint's <c>m_nFlags</c>.</summary>
	const int FixedToWorld = 1;

	/// <summary>The contents of a PHYS block.</summary>
	public Kv3Value Data { get; }

	/// <summary>The surfaces its shapes are made of, which the model has to list as well.</summary>
	public IReadOnlyList<string> Surfaces { get; }

	/// <summary>The bones its bodies are on, each with where it is in the model.</summary>
	internal IReadOnlyList<(string Name, Transform Place)> Bones { get; }

	/// <summary>There's nothing to collide with.</summary>
	public bool IsEmpty { get; }

	internal CompiledPhysics( List<PhysicsBody> bodies, List<PhysicsJointFrames> joints, List<string> surfaces )
	{
		Surfaces = surfaces;
		IsEmpty = bodies.Count == 0;
		Bones = [.. bodies.Where( x => x.Bone.Length > 0 ).Select( x => (x.Bone, x.Bind) )];

		// A model without bones has nothing to look its one body up by
		var named = bodies.Count > 1 || joints.Count > 0 || bodies.Exists( x => x.Bone.Length > 0 ) ? bodies : [];
		var hashes = named.Select( x => new StringToken( x.Bone ).Value ).ToArray();
		var indices = Enumerable.Range( 0, named.Count );
		Data = new Kv3ObjectValue( [] )
		{
			{ "m_nFlags", 0 },
			{ "m_nRefCounter", 0 },
			{ "m_bonesHash", Kv3Format.List( hashes, x => x ) },
			{ "m_boneNames", Kv3Format.List( named, x => x.Bone ) },
			{ "m_indexNames", Kv3Format.List( indices.OrderBy( x => named[x].Bone, StringComparer.OrdinalIgnoreCase ), x => x ) },
			{ "m_indexHash", Kv3Format.List( indices.OrderBy( x => hashes[x] ), x => x ) },
			{ "m_bindPose", Kv3Format.List( named, x => Pose( x.Bind ) ) },
			{ "m_parts", Kv3Format.List( bodies, Part ) },
			{ "m_constraints2", new Kv3ArrayValue( [] ) },
			{ "m_joints", Kv3Format.List( joints, Joint ) },
			// A body that isn't on another is its own parent
			{ "m_boneParents", Kv3Format.List( indices, x => x ) },
			{ "m_surfacePropertyHashes", Kv3Format.List( surfaces, x => new StringToken( x ).Value ) },
			{ "m_collisionAttributes", new Kv3ArrayValue( IsEmpty ? [] : [new Kv3ObjectValue( [] ) { { "m_PhysicsTagStrings", new Kv3ArrayValue( [] ) } }] ) },
			{ "m_debugPartNames", new Kv3ArrayValue( [] ) },
			{ "m_embeddedKeyvalues", "" },
		};
	}

	static Kv3Value Part( PhysicsBody body ) => new Kv3ObjectValue( [] )
	{
		{ "m_nFlags", body.IsKinematic ? Kinematic : 0 },
		{ "m_flMass", body.Settings.Mass },
		{ "m_rnShape", new Kv3ObjectValue( [] )
		{
			{ "m_spheres", Kv3Format.List( body.Spheres, x => Shape( x.Surface, "m_Sphere", new( [] ) { { "m_vCenter", Kv3Format.Vector( x.Center ) }, { "m_flRadius", x.Radius } } ) ) },
			{ "m_capsules", Kv3Format.List( body.Capsules, x => Shape( x.Surface, "m_Capsule", new( [] ) { { "m_vCenter", new Kv3ArrayValue( [Kv3Format.Vector( x.From ), Kv3Format.Vector( x.To )] ) }, { "m_flRadius", x.Radius } } ) ) },
			{ "m_hulls", Kv3Format.List( body.Hulls, x => Shape( x.Surface, "m_Hull", Hull( x.Hull ) ) ) },
			{ "m_meshes", Kv3Format.List( body.Meshes, x => Shape( x.Surface, "m_Mesh", Mesh( x.Mesh ) ) ) },
			{ "m_CollisionAttributeIndices", new Kv3ArrayValue( [] ) },
		} },
		{ "m_nCollisionAttributeIndex", 0 },
		{ "m_nReserved", 0 },
		{ "m_flInertiaScale", body.Settings.InertiaScale },
		{ "m_flLinearDamping", body.Settings.LinearDamping },
		{ "m_flAngularDamping", body.Settings.AngularDamping },
		{ "m_bOverrideMassCenter", body.Settings.OverrideMassCenter },
		{ "m_vMassCenterOverride", Kv3Format.Vector( body.Settings.MassCenter ) },
		{ "m_flGravityScale", body.Settings.GravityScale },
	};

	static Kv3Value Shape( int surface, string name, Kv3ObjectValue shape ) => new Kv3ObjectValue( [] )
	{
		{ "m_nCollisionAttributeIndex", 0 },
		{ "m_nSurfacePropertyIndex", surface },
		{ "m_UserFriendlyName", "" },
		{ name, shape },
	};

	static Kv3ObjectValue Hull( CollisionHull hull ) => new( [] )
	{
		{ "m_vCentroid", Kv3Format.Vector( hull.Center ) },
		{ "m_flMaxAngularRadius", hull.Radius },
		{ "m_Vertices", Kv3Format.List( hull.Vertices, Kv3Format.Vector ) },
		{ "m_Planes", Kv3Format.List( hull.Planes, x => new Kv3ObjectValue( [] ) { { "m_vNormal", Kv3Format.Vector( x.Normal ) }, { "m_flOffset", x.Offset } } ) },
		{ "m_Edges", Kv3Format.List( hull.Edges, x => new Kv3ObjectValue( [] ) { { "m_nNext", (int)x.Next }, { "m_nTwin", (int)x.Twin }, { "m_nOrigin", (int)x.Origin }, { "m_nFace", (int)x.Face } } ) },
		{ "m_Faces", Kv3Format.List( hull.Faces, x => new Kv3ObjectValue( [] ) { { "m_nEdge", (int)x } } ) },
		{ "m_vOrthographicAreas", Kv3Format.Vector( new Vector3( 0.25f ) ) },
		{ "m_MassProperties", new Kv3ArrayValue( [
			hull.Inertia.X.x, hull.Inertia.X.y, hull.Inertia.X.z, hull.MassCenter.x,
			hull.Inertia.Y.x, hull.Inertia.Y.y, hull.Inertia.Y.z, hull.MassCenter.y,
			hull.Inertia.Z.x, hull.Inertia.Z.y, hull.Inertia.Z.z, hull.MassCenter.z] ) },
		{ "m_flVolume", hull.Volume },
		{ "m_flMaxMotionRadius", hull.Radius },
		{ "m_flMinMotionThickness", hull.InnerRadius },
		{ "m_Bounds", new Kv3ObjectValue( [] ) { { "m_vMinBounds", Kv3Format.Vector( hull.Min ) }, { "m_vMaxBounds", Kv3Format.Vector( hull.Max ) } } },
		{ "m_nFlags", 0 },
	};

	static Kv3ObjectValue Mesh( CollisionMesh mesh ) => new( [] )
	{
		{ "m_vMin", Kv3Format.Vector( mesh.Min ) },
		{ "m_vMax", Kv3Format.Vector( mesh.Max ) },
		{ "m_TriangleFlags", Kv3Format.List( mesh.Flags, x => (int)x ) },
		{ "m_Materials", Kv3Format.List( mesh.Materials ?? [], x => (int)x ) },
		{ "m_vOrthographicAreas", Kv3Format.Vector( Vector3.Zero ) },
		{ "m_Nodes", MemoryMarshal.AsBytes( mesh.Nodes.AsSpan() ).ToArray() },
		{ "m_Triangles", MemoryMarshal.AsBytes( mesh.Triangles.AsSpan() ).ToArray() },
		{ "m_Vertices", MemoryMarshal.AsBytes( mesh.Vertices.AsSpan() ).ToArray() },
	};

	static Kv3Value Joint( PhysicsJointFrames frames )
	{
		var joint = frames.Joint;
		var weld = joint as WeldJoint;
		return new Kv3ObjectValue( [] )
		{
			{ "m_nType", (int)TypeOf( joint ) },
			{ "m_nBody1", frames.Parent },
			{ "m_nBody2", frames.Child },
			{ "m_nFlags", frames.IsFixedToWorld ? FixedToWorld : 0 },
			{ "m_Frame1", Frame( frames.ParentFrame ) },
			{ "m_Frame2", Frame( frames.ChildFrame ) },
			{ "m_bEnableCollision", joint.Collides },
			{ "m_bEnableLinearLimit", frames.Slide.Min < frames.Slide.Max },
			{ "m_LinearLimit", Range( frames.Slide ) },
			{ "m_bEnableLinearMotor", frames.MaxForce > 0 },
			{ "m_vLinearTargetVelocity", Kv3Format.Vector( Vector3.Zero ) },
			{ "m_flMaxForce", frames.MaxForce },
			{ "m_bEnableSwingLimit", frames.Swing > 0 },
			{ "m_SwingLimit", Range( (0, frames.Swing) ) },
			{ "m_bEnableTwistLimit", frames.Twist.Min < frames.Twist.Max },
			{ "m_TwistLimit", Range( frames.Twist ) },
			{ "m_bEnableAngularMotor", frames.MaxTorque > 0 },
			{ "m_vAngularTargetVelocity", Kv3Format.Vector( Vector3.Zero ) },
			{ "m_flMaxTorque", frames.MaxTorque },
			{ "m_flLinearFrequency", weld?.LinearFrequency ?? 0 },
			{ "m_flLinearDampingRatio", weld?.LinearDampingRatio ?? 0 },
			{ "m_flAngularFrequency", weld?.AngularFrequency ?? 0 },
			{ "m_flAngularDampingRatio", weld?.AngularDampingRatio ?? 0 },
			{ "m_flLinearStrength", joint.LinearStrength },
			{ "m_flAngularStrength", joint.AngularStrength },
			{ "m_bLinearMotorIsSpring", false },
			{ "m_bAngularMotorIsSpring", false },
			{ "m_flLinearTargetPosition", 0f },
			{ "m_flAngularTargetAngle", 0f },
			{ "m_qAngularTargetRotation", Kv3Format.Quaternion( Rotation.Identity ) },
			{ "m_bOverrideFriction", false },
			{ "m_flFriction", 0f },
		};

		static Kv3Value Range( (float Min, float Max) range ) => new Kv3ObjectValue( [] ) { { "m_flMin", range.Min }, { "m_flMax", range.Max } };
	}

	static JointType TypeOf( PhysicsJoint joint ) => joint switch
	{
		SphericalJoint => JointType.Spherical,
		PrismaticJoint => JointType.Prismatic,
		RevoluteJoint => JointType.Revolute,
		ConicalJoint => JointType.Conical,
		WeldJoint => JointType.Weld,
		_ => JointType.Null,
	};

	/// <summary>Position, scale and rotation.</summary>
	static Kv3Value Frame( in Transform transform ) => new Kv3ArrayValue( [
		transform.Position.x, transform.Position.y, transform.Position.z, 1f,
		transform.Rotation.x, transform.Rotation.y, transform.Rotation.z, transform.Rotation.w] );

	/// <summary>Three rows of a matrix.</summary>
	static Kv3Value Pose( in Transform transform )
	{
		var matrix = Matrix3x4.From( transform );
		return new Kv3ArrayValue( [.. new[] { matrix.Row0, matrix.Row1, matrix.Row2 }.SelectMany( x => new Kv3Value[] { x.x, x.y, x.z, x.w } )] );
	}
}
