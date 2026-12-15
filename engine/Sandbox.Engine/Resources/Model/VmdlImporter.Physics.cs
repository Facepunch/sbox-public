using Borealis.Source2.Models;
using System.IO;
using System.Runtime.InteropServices;

namespace Sandbox;

internal static partial class VmdlImporter
{
	// Without a cloth solver, bind generated cloth bones to their authored rigid drivers.
	static void ReadClothParents( Dictionary<string, object> physics, ref Dictionary<string, string> parents )
	{
		if ( physics.GetValueOrDefault( "m_pFeModel" ) is not Dictionary<string, object> cloth
			|| cloth.GetValueOrDefault( "m_CtrlName" ) is not object[] names ) return;

		foreach ( var offset in Kv.Objects( cloth.GetValueOrDefault( "m_CtrlOffsets" ) ) )
		{
			if ( !offset.TryGetValue( "nCtrlChild", out var child ) || !offset.TryGetValue( "nCtrlParent", out var parent ) ) continue;
			if ( names.ElementAtOrDefault( (int)Kv.Number( child ) ) is not string bone || !bone.StartsWith( "$cloth_", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( names.ElementAtOrDefault( (int)Kv.Number( parent ) ) is not string driver ) continue;
			(parents ??= new( StringComparer.OrdinalIgnoreCase )).TryAdd( bone, driver );
		}
	}

	static int AddPhysics( ModelBuilder builder, Dictionary<string, object> physics, int bodyOffset, ref Dictionary<int, Vector3> massCenters,
		Func<uint, Surface> resolveSurface, ref int surfaceOffset )
	{
		if ( physics.GetValueOrDefault( "m_parts" ) is not object[] { Length: > 0 } parts ) return 0;
		var names = physics.GetValueOrDefault( "m_boneNames" ) as object[];
		var poses = physics.GetValueOrDefault( "m_bindPose" ) as object[];
		var hashes = physics.GetValueOrDefault( "m_surfacePropertyHashes" ) as object[] ?? [];
		var surfaces = new Surface[hashes.Length];
		for ( int slot = 0; slot < hashes.Length; slot++ )
		{
			uint hash = unchecked((uint)Kv.Number( hashes[slot] ));
			surfaces[slot] = resolveSurface?.Invoke( hash ) ?? Surface.All.Values.FirstOrDefault( s => s.NameHash == hash );
		}

		bool addedTable = false;

		for ( int i = 0; i < parts.Length; i++ )
		{
			var part = (Dictionary<string, object>)parts[i];
			var shapes = (Dictionary<string, object>)part["m_rnShape"];
			var body = builder.AddBody( (float)Kv.Number( part.GetValueOrDefault( "m_flMass" ) ), boneName: names?.ElementAtOrDefault( i ) as string );
			if ( poses?.ElementAtOrDefault( i ) is { } pose )
				body.BindPose = ((Matrix)Kv.Matrix3x4( pose )).ExtractTransform();
			if ( part.GetValueOrDefault( "m_bOverrideMassCenter" ) is true && part.TryGetValue( "m_vMassCenterOverride", out var center ) )
				(massCenters ??= new())[bodyOffset + i] = Kv.Vector3( center );
			var inertia = (float)Kv.Number( part.GetValueOrDefault( "m_flInertiaScale" ) );
			if ( inertia > 0 ) body.InertiaScale = inertia;
			var firstShape = new[] { "m_spheres", "m_capsules", "m_hulls", "m_meshes" }
				.SelectMany( key => Kv.Objects( shapes.GetValueOrDefault( key ) ) ).FirstOrDefault();
			var slot = (int)Kv.Number( firstShape?.GetValueOrDefault( "m_nSurfacePropertyIndex" ) );
			body.Surface = surfaces.ElementAtOrDefault( slot );
			body.SetDamping( (float)Kv.Number( part.GetValueOrDefault( "m_flLinearDamping" ) ), (float)Kv.Number( part.GetValueOrDefault( "m_flAngularDamping" ) ) );
			foreach ( var entry in Kv.Objects( shapes.GetValueOrDefault( "m_capsules" ) ) )
			{
				var shape = (Dictionary<string, object>)entry["m_Capsule"];
				var centers = (object[])shape["m_vCenter"];
				body.AddCapsule( new Capsule( Kv.Vector3( centers[0] ), Kv.Vector3( centers[1] ), (float)Kv.Number( shape["m_flRadius"] ) ) );
			}
			foreach ( var entry in Kv.Objects( shapes.GetValueOrDefault( "m_spheres" ) ) )
			{
				var shape = (Dictionary<string, object>)entry["m_Sphere"];
				body.AddSphere( new Sphere( Kv.Vector3( shape["m_vCenter"] ), (float)Kv.Number( shape["m_flRadius"] ) ) );
			}
			foreach ( var entry in Kv.Objects( shapes.GetValueOrDefault( "m_hulls" ) ) )
			{
				var hull = (Dictionary<string, object>)entry["m_Hull"];
				var points = CollisionVertices( hull );
				// Rebuilding a hull can split faces. A convex with V vertices has at most
				// 3V - 6 edges. Only run vertex reduction if we could exceed 128 edges.
				body.AddHull( points, simplify: 3 * points.Length - 6 > 128
					? new PhysicsBodyBuilder.HullSimplify { Method = PhysicsBodyBuilder.SimplifyMethod.IVR }
					: null );
			}
			foreach ( var entry in Kv.Objects( shapes.GetValueOrDefault( "m_meshes" ) ) )
			{
				var mesh = (Dictionary<string, object>)entry["m_Mesh"];
				if ( !AddCollisionMesh( body, mesh, surfaces.Length, surfaceOffset ) || addedTable ) continue;
				foreach ( var surface in surfaces ) builder.AddSurface( surface );
				addedTable = true;
			}
		}

		if ( addedTable ) surfaceOffset += surfaces.Length;

		if ( physics.GetValueOrDefault( "m_joints" ) is object[] { Length: > 0 } joints )
		{
			foreach ( var joint in Kv.Objects( joints ) )
				AddJoint( builder, joint, bodyOffset, parts.Length );
		}
		else
		{
			foreach ( var constraint in Kv.Objects( physics.GetValueOrDefault( "m_constraints2" ) ) )
				AddLegacyConstraint( builder, constraint, bodyOffset, parts.Length );
		}
		return parts.Length;
	}

	internal static Vector3[] CollisionVertices( Dictionary<string, object> shape )
	{
		bool aligned = shape.TryGetValue( "m_AlignedVertices", out var vertices );
		vertices ??= shape.GetValueOrDefault( "m_VertexPositions" ) ?? shape["m_Vertices"];
		if ( vertices is object[] rows ) return rows.Select( row => (Vector3)Kv.Vector3( row ) ).ToArray();

		var bytes = Blob( vertices );
		int stride = aligned ? 16 : 12;
		if ( bytes.Length % stride != 0 ) throw new InvalidDataException( "Invalid collision vertex stride" );
		var points = new Vector3[bytes.Length / stride];
		for ( int i = 0; i < points.Length; i++ )
			points[i] = MemoryMarshal.Read<Vector3>( bytes.Slice( i * stride ) );
		return points;
	}

	internal static bool AddCollisionMesh( PhysicsBodyBuilder body, Dictionary<string, object> mesh, int surfaceCount, int surfaceOffset )
	{
		var triangles = CollisionTriangles( mesh );
		var materials = TriangleMaterials( mesh.GetValueOrDefault( "m_Materials" ), triangles.Length / 3, surfaceCount, surfaceOffset );
		body.AddMesh( CollisionVertices( mesh ), triangles, materials );
		return materials.Length > 0;
	}

	// Each group numbers surfaces from zero. If its optional triangle table can't be represented
	// in the combined byte indices, keep the collision geometry and use the body's surface.
	static byte[] TriangleMaterials( object data, int count, int surfaceCount, int surfaceOffset )
	{
		if ( surfaceCount == 0 || surfaceOffset > byte.MaxValue ) return [];
		int limit = Math.Min( surfaceCount, byte.MaxValue + 1 - surfaceOffset );
		if ( data is byte[] bytes && bytes.Length == count )
		{
			foreach ( var index in bytes )
				if ( index >= limit ) return [];
			return surfaceOffset == 0 ? bytes : Array.ConvertAll( bytes, index => (byte)(index + surfaceOffset) );
		}

		if ( data is not object[] values || values.Length != count ) return [];
		var materials = new byte[count];
		for ( int i = 0; i < count; i++ )
		{
			var index = Kv.Number( values[i], -1 );
			if ( !(index >= 0 && index < limit) || index != Math.Truncate( index ) ) return [];
			materials[i] = (byte)(index + surfaceOffset);
		}
		return materials;
	}

	static uint[] CollisionTriangles( Dictionary<string, object> mesh )
	{
		var triangles = mesh["m_Triangles"];
		if ( triangles is object[] rows )
			return rows.Cast<Dictionary<string, object>>().SelectMany( t => (object[])t["m_nIndex"] ).Select( i => checked((uint)Kv.Number( i )) ).ToArray();

		int stride = mesh.GetValueOrDefault( "identifyEdges" ) is true ? 4 : 3;
		var bytes = Blob( triangles );
		if ( bytes.Length % (stride * sizeof( uint )) != 0 ) throw new InvalidDataException( "Invalid collision triangle stride" );
		var words = MemoryMarshal.Cast<byte, uint>( bytes );
		if ( stride == 3 ) return words.ToArray();
		var indices = new uint[words.Length / stride * 3];
		for ( int i = 0; i < words.Length / stride; i++ )
			words.Slice( i * stride, 3 ).CopyTo( indices.AsSpan( i * 3 ) );
		return indices;
	}

	static ReadOnlySpan<byte> Blob( object value ) => value as byte[] ?? throw new InvalidDataException( "Invalid packed collision data" );

	// Older VPHYS files store six-axis constraints. The two frames are ordered child, parent.
	static void AddLegacyConstraint( ModelBuilder builder, Dictionary<string, object> constraint, int offset, int partCount )
	{
		int parent = (int)Kv.Number( constraint.GetValueOrDefault( "m_nParent" ), -1 );
		int child = (int)Kv.Number( constraint.GetValueOrDefault( "m_nChild" ), -1 );
		if ( (uint)parent >= partCount || (uint)child >= partCount || parent == child ) return;
		if ( constraint.GetValueOrDefault( "m_params" ) is not Dictionary<string, object> data
			|| data.GetValueOrDefault( "m_anchor" ) is not object[] { Length: 2 } anchors
			|| data.GetValueOrDefault( "m_axes" ) is not object[] { Length: 2 } axes ) return;

		// Two bits per axis, ordered twist X, swing Y, swing Z. Only locked and limited rotations apply here.
		int motion = (int)Kv.Number( data.GetValueOrDefault( "m_nRotateMotion" ) );
		const int twist = 1, swingY = 4, swingZ = 16;
		if ( Kv.Number( data.GetValueOrDefault( "m_nTranslateMotion" ) ) != 0 || (motion & ~(twist | swingY | swingZ)) != 0 ) return;

		Transform Frame( int i ) => new( Kv.Vector3( anchors[i] ), Kv.Quaternion( axes[i] ) );
		float Degrees( string key ) => ((float)Kv.Number( data.GetValueOrDefault( key ) )).RadianToDegree();
		var a = Frame( 1 );
		var b = Frame( 0 );
		parent += offset;
		child += offset;
		if ( motion == 0 )
		{
			builder.AddFixedJoint( parent, child, a, b );
			return;
		}

		// s&box uses local Z for both the hinge and the twist axis.
		var axis = motion switch
		{
			swingZ => Rotation.Identity,
			swingY => Rotation.FromAxis( Vector3.Forward, -90 ),
			_ => Rotation.FromAxis( Vector3.Left, 90 )
		};
		a.Rotation *= axis;
		b.Rotation *= axis;
		float min = (motion & twist) != 0 ? Degrees( "m_twistLowLimitValue" ) : 0;
		float max = (motion & twist) != 0 ? Degrees( "m_twistHighLimitValue" ) : 0;
		float y = (motion & swingY) != 0 ? Degrees( "m_swing1LimitValue" ) : 0;
		float z = (motion & swingZ) != 0 ? Degrees( "m_swing2LimitValue" ) : 0;
		if ( motion is twist or swingY or swingZ )
		{
			var hinge = builder.AddHingeJoint( parent, child, a, b );
			if ( motion == twist ) hinge.WithTwistLimit( min, max );
			else hinge.WithTwistLimit( -(y + z), y + z );
			return;
		}

		// A ball joint has one circular swing cone. Valve's newer versions use the mean of the two extents.
		builder.AddBallJoint( parent, child, a, b ).WithTwistLimit( min, max ).WithSwingLimit( (y + z) * 0.5f );
	}

	internal static void AddJoint( ModelBuilder builder, Dictionary<string, object> data, int offset, int partCount )
	{
		float Number( string key ) => (float)Kv.Number( data.GetValueOrDefault( key ) );
		bool Flag( string key ) => Number( key ) != 0;
		Vector2 Limit( string key )
		{
			if ( data.GetValueOrDefault( key ) is not Dictionary<string, object> range ) return default;
			return new Vector2( (float)Kv.Number( range.GetValueOrDefault( "m_flMin" ) ), (float)Kv.Number( range.GetValueOrDefault( "m_flMax" ) ) );
		}

		// A world anchor has no corresponding body in a freely spawned model. Index zero is not its parent.
		const int worldAnchor = 1;
		if ( ((int)Number( "m_nFlags" ) & worldAnchor) != 0 ) return;

		var type = (PhysicsJointType)(int)Number( "m_nType" );
		int body1 = (int)Number( "m_nBody1" ), body2 = (int)Number( "m_nBody2" );
		if ( (uint)body1 >= partCount || (uint)body2 >= partCount || body1 == body2 ) return;
		body1 += offset;
		body2 += offset;
		if ( type == PhysicsJointType.FILTER_JOINT )
		{
			builder.AddCollisionExclusion( body1, body2 );
			return;
		}

		PhysicsJointBuilder joint = type switch
		{
			PhysicsJointType.REVOLUTE_JOINT => builder.AddHingeJoint( body1, body2 ),
			PhysicsJointType.WELD_JOINT => builder.AddFixedJoint( body1, body2 ),
			PhysicsJointType.PRISMATIC_JOINT => builder.AddSliderJoint( body1, body2 ),
			PhysicsJointType.SPHERICAL_JOINT or PhysicsJointType.CONICAL_JOINT or PhysicsJointType.QUAT_ORTHOTWIST_JOINT => builder.AddBallJoint( body1, body2 ),
			_ => null
		};

		if ( joint is null ) return;

		joint.Desc = new PhysicsJointBuilder.JointDesc
		{
			Type = type,
			Body1 = body1,
			Body2 = body2,
			Frame1 = JointFrame( data.GetValueOrDefault( "m_Frame1" ) ),
			Frame2 = JointFrame( data.GetValueOrDefault( "m_Frame2" ) ),
			EnableCollision = Flag( "m_bEnableCollision" ),
			EnableLinearLimit = Flag( "m_bEnableLinearLimit" ),
			LinearLimit = Limit( "m_LinearLimit" ),
			EnableSwingLimit = Flag( "m_bEnableSwingLimit" ),
			SwingLimit = Limit( "m_SwingLimit" ) * MathX.toDegrees,
			EnableTwistLimit = Flag( "m_bEnableTwistLimit" ),
			TwistLimit = Limit( "m_TwistLimit" ) * MathX.toDegrees,
			EnableLinearMotor = Flag( "m_bEnableLinearMotor" ),
			LinearTargetVelocity = Kv.Vector3( data.GetValueOrDefault( "m_vLinearTargetVelocity" ) ),
			MaxForce = Number( "m_flMaxForce" ),
			EnableAngularMotor = Flag( "m_bEnableAngularMotor" ),
			AngularTargetVelocity = Kv.Vector3( data.GetValueOrDefault( "m_vAngularTargetVelocity" ) ),
			MaxTorque = Number( "m_flMaxTorque" ),
			LinearFrequency = Number( "m_flLinearFrequency" ),
			LinearDamping = Number( "m_flLinearDampingRatio" ),
			AngularFrequency = Number( "m_flAngularFrequency" ),
			AngularDamping = Number( "m_flAngularDampingRatio" ),
			LinearStrength = Number( "m_flLinearStrength" ),
			AngularStrength = Number( "m_flAngularStrength" ),
			LinearMotorIsSpring = Flag( "m_bLinearMotorIsSpring" ),
			LinearTargetPosition = Number( "m_flLinearTargetPosition" ),
			AngularMotorIsSpring = Flag( "m_bAngularMotorIsSpring" ),
			AngularTargetAngle = Number( "m_flAngularTargetAngle" ).RadianToDegree(),
			AngularTargetRotation = Kv.Quaternion( data.GetValueOrDefault( "m_qAngularTargetRotation" ) ),
			// Valve resources store joint friction directly. s&box also has an explicit override flag.
			OverrideFriction = data.ContainsKey( "m_bOverrideFriction" ) ? Flag( "m_bOverrideFriction" ) : data.ContainsKey( "m_flFriction" ),
			Friction = Number( "m_flFriction" )
		};

		// Old VPHYS ragdolls use paired zero-speed motors for friction. Driving a constrained
		// ball joint at rest can fight its limits. Let the ball joint apply passive friction.
		ref var desc = ref joint.Desc;
		if ( type == PhysicsJointType.QUAT_ORTHOTWIST_JOINT && !data.ContainsKey( "m_flFriction" )
			&& desc.EnableLinearMotor && desc.EnableAngularMotor && !desc.LinearMotorIsSpring && !desc.AngularMotorIsSpring
			&& !desc.MaxForce.AlmostEqual( 0 ) && !desc.MaxTorque.AlmostEqual( 0 )
			&& desc.LinearTargetVelocity == Vector3.Zero && desc.AngularTargetVelocity == Vector3.Zero )
		{
			desc.EnableLinearMotor = false;
			desc.EnableAngularMotor = false;
		}
	}

	static Transform JointFrame( object value )
	{
		if ( value is null ) return Transform.Zero;
		if ( value is not object[] { Length: 7 or 8 } components ) throw new InvalidDataException( "Invalid physics joint frame" );
		float At( int i ) => (float)Kv.Number( components[i] );
		var q = components.Length - 4;
		// Older transforms have padding instead of scale, and scaled models can have non-unit rotations.
		var scale = q == 4 && At( 3 ) > 0 ? At( 3 ) : 1f;
		var rotation = new Rotation( At( q ), At( q + 1 ), At( q + 2 ), At( q + 3 ) );
		return new Transform( new Vector3( At( 0 ), At( 1 ), At( 2 ) ), rotation.Normal, scale );
	}
}
