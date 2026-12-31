namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// A model's inverse kinematics: chains of joints that reach for something. Older documents have them in a rig, with rules
/// for when they hold on to the ground.
/// </summary>
static class ModelIkData
{
	const uint NoParameter = uint.MaxValue;

	static readonly (string Name, string Title)[] systems = [("IKSYSTEMTYPE_None", "None"), ("IKSYSTEMTYPE_Animgraph", "Animgraph"), ("IKSYSTEMTYPE_SkeletonInstance", "Skeleton Instance")];

	static readonly (string Name, string Title)[] solvers =
	[
		("IKSOLVER_Perlin", "Perlin"), ("IKSOLVER_TwoBone", "Two Bone"), ("IKSOLVER_Fabrik", "FABRIK"), ("IKSOLVER_DogLeg3Bone", "Dog Leg (3-Bone)"), ("IKSOLVER_CCD", "CCD")
	];

	static readonly (string Name, string Title)[] sources = [("Bone", "Bone"), ("Animgraph Parameter", "Animgraph Parameter")];

	static readonly (string Name, string Title)[] axes = [("Left", "Left"), ("Right", "Right"), ("Up", "Up"), ("Down", "Down")];

	public static void Add( ModelContents model, Kv3ObjectValue keys )
	{
		var nodes = model.Document.Singleton( "IKData" ).Below.ToArray();
		foreach ( var node in nodes ) Check( model, node );

		var rig = nodes.FirstOrDefault( x => x.Kind is "IKRigBiped" or "IKRigBug" or "IKRigSimple" );
		var chains = nodes.Where( x => x.Kind == "IKChain" ).ToArray();
		if ( rig is null && chains.Length == 0 ) return;

		// A rig for no system only says there are feet
		if ( rig is not null && OneOf( systems, rig.Data.GetString( "system" ), "IKSYSTEMTYPE_Animgraph" ) == "IKSYSTEMTYPE_None" ) rig = null;
		var old = rig?.Below.Where( x => x.Kind == "IKChainOld" ).ToArray() ?? [];
		keys.Set( "ikdata", new Kv3ObjectValue
		{
			{ "m_ControlRigData", Rig( rig?.Data, old ) },
			{ "m_IKChains", Kv3Format.List( old.Select( AsNew ).Concat( chains.Select( Chain ) ), x => x ) },
		} );
	}

	static void Check( ModelContents model, ModelNode node )
	{
		var data = node.Data;
		switch ( node.Kind )
		{
			case "IKChainOld":
				if ( data.GetString( "end_effector_bone" ).Length == 0 ) model.Error( "It has no end effector bone", node );
				break;
			case "IKChain":
				var joints = node.Below.Count( x => x.Kind == "IKChainJoint" );
				if ( joints < 2 ) model.Error( $"A chain needs at least 2 joints, and it has {joints}", node );
				if ( TargetSource( data ) == "Bone" ) CheckBone( TargetBone( data ), "target bone" );
				break;
			case "IKChainJoint":
				CheckBone( data.GetString( "bone" ), "bone" );
				break;
		}

		void CheckBone( string name, string what )
		{
			if ( name.Length == 0 ) model.Error( $"It has no {what}", node );
			else if ( model.Bones.Find( name ) is null ) model.Error( $"Its {what} \"{name}\" isn't in the model", node );
		}
	}

	static string TargetSource( Kv3Value data ) => OneOf( sources, data.GetString( "m_DefaultTargetSettings.m_TargetSource" ), "Bone" );

	static string TargetBone( Kv3Value data ) => data.Get( "m_DefaultTargetSettings.m_Bone" ).GetString( "m_Name" );

	/// <summary>The name of what someone picked from a list, which may be there by its title.</summary>
	static string OneOf( (string Name, string Title)[] all, string value, string fallback ) =>
		all.FirstOrDefault( x => x.Name.Equals( value, StringComparison.OrdinalIgnoreCase ) || x.Title.Equals( value, StringComparison.OrdinalIgnoreCase ) ).Name ?? fallback;

	static Kv3Value Named( string name ) => new Kv3ObjectValue { { "m_Name", name } };

	/// <param name="data">Null for the defaults.</param>
	static Kv3Value Rig( Kv3Value data, ModelNode[] chains ) => new Kv3ObjectValue
	{
		{ "m_ChainData", Kv3Format.List( chains, OldChain ) },
		{ "m_TiltBone", Named( data.GetString( "tilt_bone" ) ) },
		{ "m_flInitialMasterBlendAmount", data.GetFloat( "initial_master_blend_amount", 1 ) },
		{ "m_flInitialTiltBoneInfluence", 1f },
		{ "m_flDefaultTiltSpringStrength", data.GetFloat( "default_tilt_spring_strength", 5 ) },
		{ "m_SequenceNameForNeutralReferencePose", "" },
		{ "m_flAbsOriginDropHeight", data.GetFloat( "abs_origin_drop_height", 24 ) },
		{ "m_flAbsOriginDropSpringStrength", data.GetFloat( "abs_origin_drop_height_spring_strength", 500 ) },
		{ "m_SystemType", OneOf( systems, data.GetString( "system" ), "IKSYSTEMTYPE_Animgraph" ) },
		{ "m_MasterBlendAnimgraphParameterName", data.GetString( "animgraph_master_blend_parameter_name" ) },
	};

	static string Solver( Kv3Value data, string key ) => OneOf( solvers, data.GetString( key ), "IKSOLVER_TwoBone" );

	static Kv3Value OldChain( ModelNode node )
	{
		var data = node.Data;
		return new Kv3ObjectValue
		{
			{ "m_Name", node.Name },
			{ "m_SolverType", Solver( data, "solver" ) },
			{ "m_bBonesOrientAlongPositiveX", true },
			{ "m_flEndEffectorZOffsetFromFloor", 0f },
			{ "m_LockBoneInfluenceDriver", Named( "" ) },
			{ "m_BoneInfluenceDriver", Named( "" ) },
			{ "m_ReverseFootLockBone", Named( data.GetString( "reverse_footlock_bone" ) ) },
			{ "m_EndEffectorBone", Named( data.GetString( "end_effector_bone" ) ) },
			{ "m_EndEffectorTargetBone", Named( data.GetString( "end_effector_target_bone" ) ) },
			{ "m_RootBone", Named( data.GetString( "root_bone" ) ) },
			{ "m_flHyperExtensionLockReleaseDotThreshold", data.GetFloat( "hyperextension_release_dot_threshold", MathF.Cos( data.GetFloat( "hyperextension_break_angle_threshold", 170 ).DegreeToRadian() ) ) },
			{ "m_flMaxLockDistanceToTarget", data.GetFloat( "max_lock_distance_to_target", 6 ) },
			{ "m_flUseTargetInsteadOfLockThreshold", data.GetFloat( "use_target_instead_of_lock_threshold", 1 ) },
			{ "m_flBreakRestorationTime", data.GetFloat( "break_restoration_time", 0.5f ) },
			{ "m_flSoftenPercentage", data.GetFloat( "soften_percentage", 0.1f ) },
			{ "m_flSoftenTime", data.GetFloat( "soften_time", 0.5f ) },
			{ "m_vPole", Kv3Format.Vector( Vector3.Forward ) },
			{ "m_JointConstraintPairs", Kv3Format.List( node.Below.Where( IsLimit ), x => new Kv3ObjectValue { { "m_Bone", Named( x.Data.GetString( "constrained_joint" ) ) }, { "m_pJointConstraintData", Limit( x ) } } ) },
			{ "m_RuleData", Kv3Format.List( node.Below.Select( Rule ).OfType<Kv3Value>(), x => x ) },
		};
	}

	/// <summary>What an old chain is to things that only know new ones. Its joints are worked out from its bones when it's loaded.</summary>
	static Kv3Value AsNew( ModelNode node )
	{
		var target = node.Data.GetString( "end_effector_target_bone" );
		return Chain( node.Name, new Kv3ArrayValue(), "", true, Solver( node.Data, "solver" ), "Bone", target.Length > 0 ? target : node.Data.GetString( "end_effector_bone" ), NoParameter, true );
	}

	static Kv3Value Chain( ModelNode node )
	{
		var data = node.Data;
		return Chain( node.Name,
			Kv3Format.List( node.Below.Where( x => x.Kind == "IKChainJoint" ), x => Joint( x.Data.GetString( "bone" ), Kv3Format.List( x.InFolders.Where( IsLimit ), Limit ) ) ),
			data.Get( "m_Data.m_EndEffectorFixedOffsetAttachment" ).GetString( "m_Name" ),
			data.GetBool( "m_bDoBonesOrientAlongPositiveX", true ),
			// The space is there in every document
			Solver( data, "m_DefaultSolverSettings.m_SolverType " ),
			TargetSource( data ),
			TargetBone( data ),
			(uint)data.Get( "m_Data.m_DefaultTargetSettings.m_AnimgraphParameterNamePosition" ).Get( "m_id" ).AsInteger( NoParameter ),
			data.GetBool( "m_Data.m_bParentJointRequiresAlignment", true ) );
	}

	static Kv3Value Chain( string name, Kv3Value joints, string offsetAttachment, bool alongX, string solver, string targetSource, string targetBone, uint targetParameter, bool alignParent ) => new Kv3ObjectValue
	{
		{ "m_Name", name },
		{ "m_Joints", joints },
		{ "m_EndEffectorFixedOffsetAttachment", Named( offsetAttachment ) },
		{ "m_ParentJoint", Joint( "", new Kv3ArrayValue() ) },
		{ "m_bDoBonesOrientAlongPositiveX", alongX },
		{ "m_DefaultSolverSettings", new Kv3ObjectValue { { "m_SolverType", solver } } },
		{ "m_DefaultTargetSettings", new Kv3ObjectValue
		{
			{ "m_TargetSource", targetSource },
			{ "m_Bone", Named( targetBone ) },
			{ "m_AnimgraphParameterNamePosition", new Kv3ObjectValue { { "m_id", targetParameter } } },
			{ "m_TargetCoordSystem", "World Space" },
		} },
		{ "m_bParentJointRequiresAlignment", alignParent },
	};

	static Kv3Value Joint( string bone, Kv3Value limits ) => new Kv3ObjectValue
	{
		{ "m_Bone", Named( bone ) },
		{ "m_JointConstraintData", limits },
		{ "m_qFixupRotation", Kv3Format.Quaternion( Rotation.Identity ) },
	};

	static bool IsLimit( ModelNode node ) => node.Kind is "IKJointConstraint_Hinge" or "IKJointConstraint_Plane";

	/// <summary>How far a joint can turn, or the side of a plane it stays on.</summary>
	static Kv3Value Limit( ModelNode node )
	{
		var data = node.Data;
		if ( node.Kind == "IKJointConstraint_Plane" )
		{
			var plane = data.GetVector4( "plane", new( 0, 0, 1, 0 ) );
			var normal = new Vector3( plane.x, plane.y, plane.z ).Normal;
			if ( normal.IsNearZeroLength ) normal = Vector3.Up;
			return new Kv3ObjectValue { { "_class", "CIKJointConstraintData_Plane" }, { "m_Plane", Kv3Format.Vector( new Vector4( normal, plane.w ) ) } };
		}

		var inDegrees = data.Has( "min_degrees" );
		return new Kv3ObjectValue
		{
			{ "_class", "CIKJointConstraintData_Hinge" },
			{ "m_flMinRadians", inDegrees ? data.GetFloat( "min_degrees" ).DegreeToRadian() : data.GetFloat( "min_radians", -MathF.PI / 2 ) },
			{ "m_flMaxRadians", inDegrees ? data.GetFloat( "max_degrees", 90 ).DegreeToRadian() : data.GetFloat( "max_radians", MathF.PI / 2 ) },
			{ "m_HingeAxis", OneOf( axes, data.GetString( "hinge_axis" ), "Up" ) },
		};
	}

	/// <summary>What an old chain does, or null if the node isn't a rule.</summary>
	static Kv3Value Rule( ModelNode node ) => node.Kind switch
	{
		"IKRuleGround" => new Kv3ObjectValue
		{
			{ "_class", "CIKRuleData_Ground_VirtualPlanes" },
			{ "m_flRaycastHeight", node.Data.GetFloat( "trace_height", -1 ) },
			{ "m_flRaycastRadius", node.Data.GetFloat( "trace_radius", -1 ) },
			{ "m_flZSpringStiffness", node.Data.GetFloat( "z_spring_strength", -1 ) },
			{ "m_flNormalSpringStiffness", node.Data.GetFloat( "normal_spring_strength", -1 ) },
			{ "m_LockBoneInfluenceDriver", Named( "" ) },
		},
		"IKRuleFollowAnimation" => new Kv3ObjectValue { { "_class", "CIKRuleData_FollowAnimation" } },
		"IKRuleDebug" => new Kv3ObjectValue { { "_class", "CIKRuleData_Debug" } },
		_ => null,
	};
}
