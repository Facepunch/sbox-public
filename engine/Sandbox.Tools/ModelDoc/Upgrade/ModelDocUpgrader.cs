using System;
using System.Collections.Generic;
using System.Globalization;

namespace Sandbox;

public static class ModelDocUpgrader
{
	private const string ClassMemberName = "_class";

	// Indexed by source version.
	private static readonly Action<UpgradeContext>[] s_conversionSteps =
	[
		Convert0To1,
		Convert1To2,
		Convert2To3,
		Convert3To4,
		Convert4To5,
		Convert5To6,
		Convert6To7,
		Convert7To8,
		Convert8To9,
		Convert9To10,
		Convert10To11,
		Convert11To12,
		Convert12To13,
		Convert13To14,
		Convert14To15,
		Convert15To16,
		Convert16To17,
		Convert17To18,
		Convert18To19,
		Convert19To20,
		Convert20To21,
		Convert21To22,
		Convert22To23,
		Convert23To24,
		Convert24To25,
		Convert25To26,
		Convert26To27,
		Convert27To28,
		Convert28To29,
		Convert29To30
	];

	private static readonly Fmt16Fixup[] s_fmt16Fixups =
	[
		new( Fmt16Class.BreakCommand, "break_uniform_burst", "burst_scale", Fmt16Type.Float ),
		new( Fmt16Class.BreakCommand, "break_uniform_burst", "burst_randomize", Fmt16Type.Float ),
		new( Fmt16Class.BreakCommand, "break_create_joint_revolute", "anchor_position", Fmt16Type.Float3 ),
		new( Fmt16Class.BreakCommand, "break_create_joint_revolute", "anchor_angles", Fmt16Type.Float3 ),
		new( Fmt16Class.BreakCommand, "break_create_joint_revolute", "friction", Fmt16Type.Float ),
		new( Fmt16Class.BreakCommand, "break_create_joint_revolute", "enable_limit", Fmt16Type.Bool ),
		new( Fmt16Class.BreakCommand, "break_create_joint_revolute", "min_angle", Fmt16Type.Float ),
		new( Fmt16Class.BreakCommand, "break_create_joint_revolute", "max_angle", Fmt16Type.Float ),
		new( Fmt16Class.BreakCommand, "create_particle", "name", Fmt16Type.Resource ),
		new( Fmt16Class.BreakCommand, "create_particle", "attachment_offset", Fmt16Type.Float3 ),
		new( Fmt16Class.GameData, "physgun_interactions", "preferred_carryangles", Fmt16Type.Float3 ),
		new( Fmt16Class.GameData, "prop_data", "blockLOS", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "prop_data", "AIWalkable", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "prop_data", "allowstatic", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "prop_data", "dmg.bullets", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "dmg.club", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "dmg.explosive", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "dmg.fire", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "health", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "explosive_damage", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "explosive_radius", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "explosion_delay", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "prop_data", "glow", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "prop_data", "breakable_count", Fmt16Type.Int ),
		new( Fmt16Class.GameData, "prop_data", "spawn_motion_disabled", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "nav_data", "nav_attribute_avoid", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "eye", "radius", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "eye", "yaw", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "cable", "width", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "cable", "material", Fmt16Type.Resource ),
		new( Fmt16Class.GameData, "cable", "numsegments", Fmt16Type.Int ),
		new( Fmt16Class.GameData, "cable", "gravity", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "cable", "length", Fmt16Type.Int ),
		new( Fmt16Class.GameData, "cable", "texturescale", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "particle", "name", Fmt16Type.Resource ),
		new( Fmt16Class.GameData, "particle", "attachment_offset", Fmt16Type.Float3 ),
		new( Fmt16Class.GameData, "dynamic_interaction", "origin_relative", Fmt16Type.Float3 ),
		new( Fmt16Class.GameData, "dynamic_interaction", "origin_max_delta", Fmt16Type.Float ),
		new( Fmt16Class.GameData, "dynamic_interaction", "test_angles_relative", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "dynamic_interaction", "angles_relative", Fmt16Type.Float3 ),
		new( Fmt16Class.GameData, "dynamic_interaction", "loop_in_action", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "dynamic_interaction", "loop_break_on_damage", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "dynamic_interaction", "loop_break_on_flashlight", Fmt16Type.Bool ),
		new( Fmt16Class.GameData, "dynamic_interaction", "delay", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_CL_BODYGROUP_SET_VALUE", "value", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_EFFECT", "name", Fmt16Type.Resource ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_EFFECT", "stop_on_seq_change", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_EFFECT", "stop_immediately", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_CL_STOP_PARTICLE_EFFECT", "name", Fmt16Type.Resource ),
		new( Fmt16Class.AnimEvent, "AE_CL_STOP_PARTICLE_EFFECT", "stop_instantly", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_CL_STOP_PARTICLE_EFFECT", "play_endcap", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_CL_ADD_PARTICLE_EFFECT_CP", "name", Fmt16Type.Resource ),
		new( Fmt16Class.AnimEvent, "AE_CL_ADD_PARTICLE_EFFECT_CP", "control_point", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_CL_PLAYSOUND_LOOPING", "emitFromWorld", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_IK_SET_LOCK_ROTATION_ALPHA", "lockRotationAlpha", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_SCRIPT_EVENT_FIREEVENT", "eventindex", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_EFFECT_CFG", "name", Fmt16Type.Resource ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_EFFECT_CFG", "stop_on_seq_change", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_EFFECT_CFG", "stop_immediately", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_NPC_BECOME_TEMPORARY_RAGDOLL", "auto_unragdoll_duration", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_NPC_BECOME_TEMPORARY_RAGDOLL", "invert_orientation", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_NPC_HURT_INTERACTION_PARTNER", "hurt_me", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_NPC_HURT_INTERACTION_PARTNER", "hurt_them", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_NPC_HURT_INTERACTION_PARTNER", "damage", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_ZOMBIE_POPHEADCRAB", "speed", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_BLIND_ZOMBIE_SNIFF", "last_sniff", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_HIDE_WEAPON", "duration", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_SV_DUSTTRAIL", "duration", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_SV_DUSTTRAIL", "size", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_DOTA_SUPPRESS_CONSTANT_LAYER", "suppress", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_NPC_WEAPON_FIRE", "secondary", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_NPC_WEAPON_SET_SEQUENCE_NUMBER", "sequence_number", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_NPC_SET_INTERACTION_CANTDIE", "cantdie", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_ZOMBIE_TOGGLE_HEAD", "headtype", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_VORTIGAUNT_START_HEAL_GLOW", "handindex", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_VORTIGAUNT_START_HURT_GLOW", "handindex", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_VORTIGAUNT_ZAP_POWERUP", "handindex", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_VORTIGAUNT_ZAP_SHOOT", "handindex", Fmt16Type.Int ),
		new( Fmt16Class.AnimEvent, "AE_PASSENGER_PHYSICS_PUSH", "force", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_MELEE_DAMAGE", "yaw_start", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_MELEE_DAMAGE", "yaw_end", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_CL_CREATE_PARTICLE_BRASS", "name", Fmt16Type.Resource ),
		new( Fmt16Class.AnimEvent, "AE_IK_ALLOW_PLANE_TILT_NORMAL_UPDATES", "bUpdate", Fmt16Type.Bool ),
		new( Fmt16Class.AnimEvent, "AE_IK_SET_MASTER_BLEND_AMOUNT", "blendamount", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_IK_SET_CHAIN_BLEND_AMOUNT", "blendamount", Fmt16Type.Float ),
		new( Fmt16Class.AnimEvent, "AE_ACTION_SET_TURN_RATE_SCALE", "turn_rate", Fmt16Type.Float )
	];

	public static Kv3Document UpgradeToCurrent( Kv3Document document ) => UpgradeToVersion( document, ModelDocFormats.CurrentVersion );

	public static Kv3Document UpgradeToVersion( Kv3Document document, int targetVersion )
	{
		ArgumentNullException.ThrowIfNull( document );

		if ( document.Root is not Kv3ObjectValue )
			throw new ModelDocUpgradeException( "Malformed ModelDoc structure: root value must be an object." );

		var currentFormat = ModelDocFormats.ResolveFromHeader( document.Header );

		if ( targetVersion < currentFormat.Version || targetVersion > ModelDocFormats.CurrentVersion )
		{
			throw new ModelDocUpgradeException(
				$"Cannot upgrade from modeldoc{currentFormat.Version} to modeldoc{targetVersion}. Target must be in range [{currentFormat.Version}, {ModelDocFormats.CurrentVersion}]." );
		}

		var context = new UpgradeContext( document );
		for ( var version = currentFormat.Version; version < targetVersion; version++ )
		{
			s_conversionSteps[version]( context );
			var nextFormat = ModelDocFormats.GetByVersion( version + 1 );
			document.Header.FormatName = nextFormat.Name;
			document.Header.FormatVersion = nextFormat.Guid.ToString( "D" );
		}

		return document;
	}

	private static void Convert0To1( UpgradeContext context )
	{
		var rootChildren = TryGetRootChildrenForRead( context.Document );
		if ( rootChildren is null )
			return;

		var procedureCopies = new List<Kv3Value>();
		for ( var iRootChild = 0; iRootChild < rootChildren.Values.Count; )
		{
			var rootChild = rootChildren.Values[iRootChild];
			if ( IsClass( rootChild, "CommandProcedure" ) )
			{
				procedureCopies.Add( rootChild.Clone() );
				rootChildren.Values.RemoveAt( iRootChild );
			}
			else
			{
				iRootChild++;
			}
		}

		if ( procedureCopies.Count == 0 )
			return;

		var procedureList = CreateClassNode( "CommandProcedureList" );
		var procedureListChildren = FindOrCreateArrayMember( procedureList, "children" );
		foreach ( var procedure in procedureCopies )
		{
			procedureListChildren.Values.Add( procedure );
		}

		rootChildren.Values.Add( procedureList );
	}

	private static void Convert1To2( UpgradeContext context )
	{
		var physicsNodeTypes = new HashSet<string>( StringComparer.Ordinal )
		{
			"PhysicsFileReference",
			"BasePhysicsShape",
			"PhysicsShapeCapsule",
			"PhysicsShapeHull",
			"PhysicsShapeMesh",
			"PhysicsShapeSphere"
		};

		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClassInSet( node, physicsNodeTypes ) )
				continue;

			var surfaceProp = node.Find( "surface_prop" );
			if ( surfaceProp is not null && NativeEqualsValueFromString( surfaceProp.Value, string.Empty ) )
			{
				surfaceProp.Value = new Kv3StringValue( "default" );
			}

			var collisionProp = node.Find( "collision_prop" );
			if ( collisionProp is not null && NativeEqualsValueFromString( collisionProp.Value, string.Empty ) )
			{
				collisionProp.Value = new Kv3StringValue( "default" );
			}
		}
	}

	private static void Convert2To3( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "Animation" ) )
				continue;

			SetClass( node, "AnimFile" );

			var loopMember = node.Find( "loop" );
			if ( loopMember is not null )
			{
				loopMember.Value = new Kv3StringValue( "looping" );
			}
		}
	}

	private static void Convert3To4( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( IsClass( node, "PhysicsFileReference" ) )
			{
				SetClass( node, "PhysicsFile" );
			}
		}
	}

	private static void Convert4To5( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( IsClass( node, "SequenceMarkup" ) )
			{
				SetClass( node, "AnimProxy" );
			}
		}

		var rootChildren = TryGetRootChildrenForRead( context.Document );
		if ( rootChildren is null )
			return;

		var sequenceMarkupListIndex = FindArrayElementOfClass( rootChildren, "SequenceMarkupList" );
		if ( sequenceMarkupListIndex == -1 )
			return;

		var animationListIndex = FindArrayElementOfClass( rootChildren, "AnimationList" );
		if ( animationListIndex == -1 )
		{
			throw new ModelDocUpgradeException(
				"Malformed ModelDoc structure: expected rootNode.children to contain AnimationList for modeldoc4->modeldoc5 conversion." );
		}

		var sequenceMarkupList = RequireObject( rootChildren.Values[sequenceMarkupListIndex], "SequenceMarkupList array element must be an object." );
		var animationList = RequireObject( rootChildren.Values[animationListIndex], "AnimationList array element must be an object." );

		var sequenceMarkupListChildren = FindOrCreateArrayMember( sequenceMarkupList, "children" );
		var animationListChildren = FindOrCreateArrayMember( animationList, "children" );

		for ( var iMarkup = 0; iMarkup < sequenceMarkupListChildren.Values.Count; iMarkup++ )
		{
			animationListChildren.Values.Add( sequenceMarkupListChildren.Values[iMarkup].Clone() );
		}

		rootChildren.Values.RemoveAt( sequenceMarkupListIndex );
	}

	private static void Convert5To6( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( IsClass( node, "AnimFile" ) || IsClass( node, "Anim" ) )
			{
				var sequenceName = node.Find( "sequence_name" );
				if ( sequenceName is null )
					continue;

				var animName = NativeGetValueAsString( sequenceName.Value );
				if ( animName.Length == 0 )
				{
					animName = GetMemberAsString( node, "name" );
				}

				SetMemberValue( node, "anim_name", new Kv3StringValue( animName ) );
				RemoveMember( node, "sequence_name" );
			}
			else if ( IsClass( node, "AnimProxy" ) )
			{
				var sequenceName = node.Find( "sequence_name" );
				if ( sequenceName is null )
					continue;

				var animName = NativeGetValueAsString( sequenceName.Value );
				SetMemberValue( node, "anim_name", new Kv3StringValue( animName ) );
				RemoveMember( node, "sequence_name" );
			}
		}
	}

	private static void Convert6To7( UpgradeContext context )
	{
		var rootChildren = TryGetRootChildrenForRead( context.Document );
		if ( rootChildren is null )
			return;

		var blendListIndex = FindArrayElementOfClass( rootChildren, "BlendList" );
		if ( blendListIndex == -1 )
			return;

		var blendList = RequireObject( rootChildren.Values[blendListIndex], "BlendList array element must be an object." );
		var blendListChildren = FindArrayMember( blendList, "children" );
		if ( blendListChildren is null )
			return;

		var animationListIndex = FindArrayElementOfClass( rootChildren, "AnimationList" );
		if ( animationListIndex == -1 )
		{
			throw new ModelDocUpgradeException(
				"Malformed ModelDoc structure: expected rootNode.children to contain AnimationList for modeldoc6->modeldoc7 conversion." );
		}

		var animationList = RequireObject( rootChildren.Values[animationListIndex], "AnimationList array element must be an object." );
		var animationListChildren = FindOrCreateArrayMember( animationList, "children" );

		for ( var iBlendListChild = 0; iBlendListChild < blendListChildren.Values.Count; iBlendListChild++ )
		{
			animationListChildren.Values.Add( blendListChildren.Values[iBlendListChild].Clone() );
		}

		rootChildren.Values.RemoveAt( blendListIndex );
	}

	private static void Convert7To8( UpgradeContext context )
	{
		var animNodeTypes = new HashSet<string>( StringComparer.Ordinal )
		{
			"AnimProxy",
			"1DBlend",
			"Anim",
			"AnimFile",
			"EmptyAnim"
		};

		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClassInSet( node, animNodeTypes ) )
				continue;

			var animName = node.Find( "anim_name" );
			if ( animName is null )
				continue;

			SetMemberValue( node, "name", new Kv3StringValue( NativeGetValueAsString( animName.Value ) ) );
			RemoveMember( node, "anim_name" );
		}
	}

	private static void Convert8To9( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "AnimDelta" ) )
				continue;

			SetClass( node, "AnimFile" );

			var animA = FindNodeByNameAndClass( context.Document.Root, GetMemberString( node, "anim_name_a" ), "AnimFile" );
			var animB = FindNodeByNameAndClass( context.Document.Root, GetMemberString( node, "anim_name_b" ), "AnimFile" );

			SetMemberValue( node, "delta", new Kv3BooleanValue( GetMemberBool( node, "composite" ) ) );
			SetMemberValue( node, "source_filename", new Kv3StringValue( animA is not null ? GetMemberString( animA, "source_filename" ) : string.Empty ) );

			var children = FindOrCreateArrayMember( node, "children" );
			var subtract = CreateClassNode( "Subtract" );
			SetMemberValue( subtract, "name", new Kv3StringValue( string.Empty ) );
			SetMemberValue( subtract, "anim_name", new Kv3StringValue( animB is not null ? GetMemberString( animB, "name" ) : string.Empty ) );
			SetMemberValue( subtract, "frame", new Kv3IntValue( 0 ) );
			children.Values.Add( subtract );

			RemoveMember( node, "anim_name_a" );
			RemoveMember( node, "anim_name_b" );
			RemoveMember( node, "composite" );
		}
	}

	private static void Convert9To10( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( IsClass( node, "PhysicsFile" ) )
			{
				SetMemberValue( node, "recenter_on_parent_bone", new Kv3BooleanValue( true ) );
			}
		}
	}

	private static void Convert10To11( UpgradeContext context )
	{
		var renames = new Dictionary<string, string>( StringComparer.Ordinal )
		{
			["Align"] = "AnimAlign",
			["AnimCommonParams"] = "AnimBaseParams",
			["LinearDelta"] = "AnimLinearDelta",
			["Subtract"] = "AnimSubtract",
			["IkLockLocal"] = "AnimIkLockLocal",
			["AnimLayer"] = "AnimLayerBase",
			["AddLayer"] = "AnimAddLayer",
			["BlendLayerBase"] = "AnimBlendLayerBase",
			["BlendLayer"] = "AnimBlendLayer",
			["BlendLayerPoseParam"] = "AnimBlendLayerPoseParam",
			["AutoLayer"] = "AnimAutoLayer",
			["CycleOverride"] = "AnimCycleOverride",
			["SmoothLoop"] = "AnimSmoothLoop",
			["StartLoop"] = "AnimStartLoop",
			["Offset"] = "AnimOffset",
			["IKRig"] = "BaseIKRig",
			["PhysicsBoneMarkup"] = "PhysicsBodyMarkup"
		};

		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			var className = GetClassName( node );
			if ( className.Length == 0 || !renames.TryGetValue( className, out var newClassName ) )
				continue;

			SetClass( node, newClassName );
		}
	}

	private static void Convert11To12( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "PhysicsFile" ) )
				continue;

			var shapeType = GetMemberAsString( node, "shapeType" );
			if ( shapeType.Contains( "mesh", StringComparison.OrdinalIgnoreCase ) )
			{
				SetClass( node, "PhysicsMeshFile" );
				RemoveMember( node, "faceMergeAngle" );
			}
			else
			{
				SetClass( node, "PhysicsHullFile" );
				SetMemberValue( node, "maxHullVertices", new Kv3IntValue( GetMemberInt( node, "maxVerticesPerHull", 0 ) ) );
			}

			RemoveMember( node, "shapeType" );
			RemoveMember( node, "maxVerticesPerHull" );
		}
	}

	private static void Convert12To13( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			Kv3ObjectValue clothShape = null;

			if ( GetMemberBool( node, "cloth_collide", false ) )
			{
				if ( IsClass( node, "PhysicsShapeCapsule" ) )
				{
					var shapeList = FindOrCreateSingleton( context, "ClothShapeList" );
					clothShape = AddChildOfType( shapeList, "ClothShapeCapsule" );
					SetMemberFloat( clothShape, "radius0", GetMemberFloat( node, "radius", 1.0f ) );
					SetMemberFloat( clothShape, "radius1", GetMemberFloat( node, "radius", 1.0f ) );
					SetMemberFloatArray( clothShape, "point0", GetMemberVectorOutStyle( node, "point0" ) );
					SetMemberFloatArray( clothShape, "point1", GetMemberVectorOutStyle( node, "point1" ) );
				}
				else if ( IsClass( node, "PhysicsShapeSphere" ) )
				{
					var shapeList = FindOrCreateSingleton( context, "ClothShapeList" );
					clothShape = AddChildOfType( shapeList, "ClothShapeSphere" );
					SetMemberFloat( clothShape, "radius", GetMemberFloat( node, "radius", 1.0f ) );
					SetMemberFloatArray( clothShape, "center", GetMemberVectorOutStyle( node, "center" ) );
				}
			}

			if ( clothShape is not null )
			{
				SetMemberValue( clothShape, "name", new Kv3StringValue( GetMemberString( node, "name" ) ) );
				SetMemberValue( clothShape, "parent_bone", new Kv3StringValue( GetMemberString( node, "parent_bone" ) ) );
				SetMemberValue( clothShape, "cloth_collision_layer0", new Kv3BooleanValue( GetMemberBool( node, "cloth_collision_layer0" ) ) );
				SetMemberValue( clothShape, "cloth_collision_layer1", new Kv3BooleanValue( GetMemberBool( node, "cloth_collision_layer1" ) ) );
				SetMemberValue( clothShape, "cloth_collision_layer2", new Kv3BooleanValue( GetMemberBool( node, "cloth_collision_layer2" ) ) );
				SetMemberValue( clothShape, "cloth_collision_layer3", new Kv3BooleanValue( GetMemberBool( node, "cloth_collision_layer3" ) ) );
			}

			if ( IsClass( node, "PhysicsShapeCapsule" ) || IsClass( node, "PhysicsShapeSphere" ) )
			{
				RemoveMember( node, "cloth_collide" );
				RemoveMember( node, "cloth_collision_layer0" );
				RemoveMember( node, "cloth_collision_layer1" );
				RemoveMember( node, "cloth_collision_layer2" );
				RemoveMember( node, "cloth_collision_layer3" );
			}

			if ( IsClass( node, "PhysicsBodyMarkup" ) )
			{
				RemoveMember( node, "body_type" );
			}
		}
	}

	private static void Convert13To14( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "BreakPieceExternal" ) && !IsClass( node, "BreakPieceEmbedded" ) )
				continue;

			if ( GetMemberBool( node, "is_debris", false ) )
			{
				SetMemberValue( node, "collision_group", new Kv3StringValue( "debris" ) );
			}

			var health = GetMemberInt( node, "health", -1 );
			if ( health > 0 )
			{
				var healthCommand = AddChildOfType( node, "BreakCommand" );
				SetMemberValue( healthCommand, "game_class", new Kv3StringValue( "health_override" ) );
				var gameKeys = FindOrCreateObjectMember( healthCommand, "game_keys" );
				SetMemberValue( gameKeys, "health", new Kv3IntValue( health ) );
			}

			var burstScale = GetMemberFloat( node, "burst_scale", 0.0f );
			var burstRandomize = GetMemberFloat( node, "burst_randomize", 0.0f );
			if ( burstScale > 0.0 || burstRandomize > 0.0 )
			{
				var burstCommand = AddChildOfType( node, "BreakCommand" );
				SetMemberValue( burstCommand, "game_class", new Kv3StringValue( "uniform_burst" ) );
				var gameKeys = FindOrCreateObjectMember( burstCommand, "game_keys" );
				SetMemberFloat( gameKeys, "burst_scale", burstScale );
				SetMemberFloat( gameKeys, "burst_randomize", burstRandomize );
			}
		}
	}

	private static void Convert14To15( UpgradeContext context )
	{
		var physNodeTypes = new[]
		{
			"PhysicsHullFile",
			"PhysicsMeshFile",
			"PhysicsShapeCapsule",
			"PhysicsShapeHull",
			"PhysicsShapeMesh",
			"PhysicsShapeSphere"
		};

		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "BreakPieceEmbedded" ) )
				continue;

			if ( HasImmediateChildOfType( node, physNodeTypes ) )
				continue;

			var surfaceProp = GetMemberString( node, "surface_prop", "default" );
			var collisionProp = GetMemberString( node, "collision_prop", "default" );
			if ( string.Equals( surfaceProp, "default", StringComparison.OrdinalIgnoreCase ) &&
				string.Equals( collisionProp, "default", StringComparison.OrdinalIgnoreCase ) )
			{
				continue;
			}

			var hullFromRender = AddChildOfType( node, "PhysicsHullFromRender" );
			SetMemberValue( hullFromRender, "surface_prop", new Kv3StringValue( surfaceProp ) );
			SetMemberValue( hullFromRender, "collision_prop", new Kv3StringValue( collisionProp ) );
		}
	}

	private static void Convert15To16( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			foreach ( var fixup in s_fmt16Fixups )
			{
				if ( !TryFindFmt16DataMember( node, fixup, out var dataMember ) )
					continue;

				var stringValue = NativeGetValueAsString( dataMember.Value );
				dataMember.Value = ConvertFmt16Value( stringValue, fixup.Type );
			}
		}
	}

	private static void Convert16To17( UpgradeContext context )
	{
		foreach ( var bodyGroup in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( bodyGroup, "BodyGroup" ) )
				continue;

			var oldMeshesMember = bodyGroup.Find( "meshes" );
			if ( oldMeshesMember is null )
				continue;

			if ( oldMeshesMember.Value is not Kv3ArrayValue oldMeshes )
			{
				throw new ModelDocUpgradeException(
					"Malformed ModelDoc structure: BodyGroup.meshes must be an array for modeldoc16->modeldoc17 conversion." );
			}

			for ( var i = 0; i < oldMeshes.Values.Count; i++ )
			{
				var choice = AddChildOfType( bodyGroup, "BodyGroupChoice" );
				var choiceMeshes = FindOrCreateArrayMember( choice, "meshes" );
				var oldMeshName = GetNativeStringValue( oldMeshes.Values[i] );
				if ( oldMeshName.Length > 0 )
				{
					choiceMeshes.Values.Add( new Kv3StringValue( oldMeshName ) );
				}
			}

			RemoveMember( bodyGroup, "meshes" );
		}
	}

	private static void Convert17To18( UpgradeContext context )
	{
		RemoveNodesOfClassRecursive( context.Document.Root, "BentNormalData" );
	}

	private static void Convert18To19( UpgradeContext context )
	{
		foreach ( var gameData in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( gameData, "GenericGameData" ) )
				continue;

			if ( !string.Equals( GetMemberString( gameData, "game_class" ), "prop_data", StringComparison.Ordinal ) )
				continue;

			var gameKeys = FindObjectMember( gameData, "game_keys" );
			if ( gameKeys is null )
				continue;

			RemoveMember( gameKeys, "breakable_model" );
			RemoveMember( gameKeys, "breakable_skin" );
			RemoveMember( gameKeys, "breakable_count" );
		}
	}

	private static void Convert19To20( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			var children = FindArrayMember( node, "children" );
			if ( children is null )
				continue;

			var newChildrenToAdd = new List<Kv3ObjectValue>();
			for ( var iChild = 0; iChild < children.Values.Count; iChild++ )
			{
				var gameDataChild = children.Values[iChild] as Kv3ObjectValue;
				if ( gameDataChild is null || !IsClass( gameDataChild, "GenericGameData" ) )
					continue;

				if ( !string.Equals( GetMemberString( gameDataChild, "game_class" ), "prop_data", StringComparison.Ordinal ) )
					continue;

				var gameKeys = FindObjectMember( gameDataChild, "game_keys" );
				if ( gameKeys is null )
					continue;

				var carryType = GetMemberString( gameKeys, "carry_type", "-1" );
				if ( !string.IsNullOrEmpty( carryType ) && !string.Equals( carryType, "-1", StringComparison.Ordinal ) )
				{
					var vrCarryType = CreateClassNode( "GenericGameData" );
					SetMemberValue( vrCarryType, "game_class", new Kv3StringValue( "vr_carry_type" ) );
					var carryKeys = FindOrCreateObjectMember( vrCarryType, "game_keys" );
					SetMemberValue( carryKeys, "carry_type", new Kv3StringValue( carryType ) );
					newChildrenToAdd.Add( vrCarryType );
				}

				var explosionType = GetMemberString( gameKeys, "explosion_type" );
				var explosiveDamage = GetMemberFloat( gameKeys, "explosive_damage", -1.0f );
				var explosiveRadius = GetMemberFloat( gameKeys, "explosive_radius", -1.0f );
				var explosionDelay = GetMemberFloat( gameKeys, "explosion_delay", -1.0f );
				var explosionBuildup = GetMemberString( gameKeys, "explosion_buildup" );
				if ( !string.IsNullOrEmpty( explosionType ) ||
					explosiveDamage > 0.0 ||
					explosiveRadius > 0.0 ||
					explosionDelay > 0.0 ||
					!string.IsNullOrEmpty( explosionBuildup ) )
				{
					var explosionBehavior = CreateClassNode( "GenericGameData" );
					SetMemberValue( explosionBehavior, "game_class", new Kv3StringValue( "explosion_behavior" ) );
					var explosionKeys = FindOrCreateObjectMember( explosionBehavior, "game_keys" );
					SetMemberValue( explosionKeys, "explosion_type", new Kv3StringValue( explosionType ) );
					SetMemberFloat( explosionKeys, "explosive_damage", explosiveDamage );
					SetMemberFloat( explosionKeys, "explosive_radius", explosiveRadius );
					SetMemberFloat( explosionKeys, "explosion_delay", explosionDelay );
					SetMemberValue( explosionKeys, "explosion_buildup", new Kv3StringValue( explosionBuildup ) );
					newChildrenToAdd.Add( explosionBehavior );
				}

				RemoveMember( gameKeys, "glow" );
				RemoveMember( gameKeys, "blockLOS" );
				RemoveMember( gameKeys, "AIWalkable" );
				RemoveMember( gameKeys, "carry_type" );
				RemoveMember( gameKeys, "explosion_type" );
				RemoveMember( gameKeys, "explosive_damage" );
				RemoveMember( gameKeys, "explosive_radius" );
				RemoveMember( gameKeys, "explosion_delay" );
				RemoveMember( gameKeys, "explosion_buildup" );
				RemoveMember( gameKeys, "physicsmode" );
				RemoveMember( gameKeys, "multiplayer_break" );
			}

			foreach ( var child in newChildrenToAdd )
			{
				children.Values.Add( child );
			}
		}
	}

	private static void Convert20To21( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "BreakPieceExternal" ) && !IsClass( node, "BreakPieceEmbedded" ) )
				continue;

			var placementBone = GetMemberString( node, "placement_bone" );
			var placementAttachment = GetMemberString( node, "placement_attach" );
			if ( placementBone.Length > 0 )
			{
				SetMemberValue( node, "placement_mode", new Kv3StringValue( "bone" ) );
			}
			else if ( placementAttachment.Length > 0 )
			{
				SetMemberValue( node, "placement_mode", new Kv3StringValue( "attachment" ) );
			}
		}
	}

	private static void Convert21To22( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( IsClass( node, "IKChain" ) )
			{
				SetClass( node, "IKChainOld" );
			}
		}
	}

	private static void Convert22To23( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "IKRigSimple" ) &&
				!IsClass( node, "IKRigBiped" ) &&
				!IsClass( node, "IKRigBug" ) &&
				!IsClass( node, "BaseIKRig" ) )
			{
				continue;
			}

			var rootChildren = TryGetRootChildrenForRead( context.Document );
			if ( rootChildren is null )
				continue;

			for ( var n = 0; n < rootChildren.Values.Count; n++ )
			{
				if ( !ReferenceEquals( rootChildren.Values[n], node ) )
					continue;

				var parentNode = FindOrCreateSingleton( context, "IKData" );
				var parentChildren = FindOrCreateArrayMember( parentNode, "children" );
				parentChildren.Values.Add( node.Clone() );
				rootChildren.Values.RemoveAt( n );
				break;
			}
		}
	}

	private static void Convert23To24( UpgradeContext _ )
	{
	}

	private static void Convert24To25( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( IsClass( node, "WeightList" ) )
			{
				SetMemberFloat( node, "master_morph_weight", 1.0f );
			}
		}
	}

	private static void Convert25To26( UpgradeContext context )
	{
		foreach ( var parentNode in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( parentNode, "RenderMeshFile" ) && !IsClass( parentNode, "VSNAPFile" ) )
				continue;

			var children = FindArrayMember( parentNode, "children" );
			if ( children is null )
				continue;

			var numChildren = children.Values.Count;
			var bonesToRemove = new List<string>( numChildren );
			for ( var iChild = numChildren - 1; iChild >= 0; iChild-- )
			{
				var childNode = children.Values[iChild] as Kv3ObjectValue;
				if ( childNode is null || !IsClass( childNode, "RemoveBoneAndChildren" ) )
					continue;

				if ( childNode.Find( "bone_name" ) is not null )
				{
					var boneName = GetMemberString( childNode, "bone_name" );
					if ( boneName.Length > 0 )
					{
						bonesToRemove.Add( boneName );
					}
				}

				children.Values.RemoveAt( iChild );
			}

			if ( bonesToRemove.Count == 0 )
				continue;

			var removeBonesNode = CreateClassNode( "RemoveBoneAndChildren" );
			var boneNames = FindOrCreateArrayMember( removeBonesNode, "bone_names" );
			for ( var iBone = bonesToRemove.Count - 1; iBone >= 0; iBone-- )
			{
				boneNames.Values.Add( new Kv3StringValue( bonesToRemove[iBone] ) );
			}

			children.Values.Add( removeBonesNode );
		}
	}

	private static void Convert26To27( UpgradeContext context )
	{
		var previewPresetList = FindOrCreateSingleton( context, "PreviewPresetList", createIfMissing: false );
		if ( previewPresetList is null )
			return;

		var previewPresetChildren = FindArrayMember( previewPresetList, "children" );
		if ( previewPresetChildren is null )
			return;

		var dynamicConfigList = FindOrCreateSingleton( context, "DynamicConfigList" );
		var dynamicConfigListChildren = FindOrCreateArrayMember( dynamicConfigList, "children" );

		foreach ( var child in previewPresetChildren.Values )
		{
			if ( child is Kv3ObjectValue childObject && IsClass( childObject, "PreviewPreset" ) )
			{
				var dest = new Kv3ObjectValue();
				ConvertPreviewPresetToEditorDynamicConfig( childObject, dest );
				dynamicConfigListChildren.Values.Add( dest );
			}
			else
			{
				dynamicConfigListChildren.Values.Add( child.Clone() );
			}
		}

		RemoveNodesOfClassRecursive( context.Document.Root, "PreviewPresetList" );
	}

	private static void Convert27To28( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "AnimEvent" ) )
				continue;

			if ( !string.Equals( GetMemberString( node, "event_class" ), "AE_NPC_START_POWERED_RAGDOLL", StringComparison.Ordinal ) )
				continue;

			var gameKeys = FindObjectMember( node, "event_keys" );
			if ( gameKeys is null )
				continue;

			var wasPoseControl = GetMemberBool( gameKeys, "pose_control" );
			RemoveMember( gameKeys, "pose_control" );
			SetMemberValue( gameKeys, "pose_control_type",
				new Kv3StringValue( wasPoseControl ? "AbsolutePoseControl" : "NoPoseControl" ) );
		}
	}

	private static void Convert28To29( UpgradeContext context )
	{
		foreach ( var node in SnapshotObjects( context.Document.Root ) )
		{
			if ( !IsClass( node, "ClothEffectAnimEvent" ) )
				continue;

			if ( GetMemberBool( node, "persistent" ) )
			{
				SetMemberValue( node, "operation", new Kv3IntValue( 1 ) );
			}
		}
	}

	private static void Convert29To30( UpgradeContext context )
	{
		RemoveNodesOfClassRecursive( context.Document.Root, "JiggleBoneList" );
		RemoveNodesOfClassRecursive( context.Document.Root, "Softbody" );
		RemoveNodesOfClassRecursive( context.Document.Root, "ClothShapeList" );
	}

	private static void ConvertPreviewPresetToEditorDynamicConfig( Kv3ObjectValue previewPreset, Kv3ObjectValue targetConfig )
	{
		SetClass( targetConfig, "EditorDynamicConfig" );
		SetMemberValue( targetConfig, "name", new Kv3StringValue( GetMemberString( previewPreset, "name" ) ) );

		var previewPresetChildren = FindArrayMember( previewPreset, "children" );
		if ( previewPresetChildren is null )
			return;

		var targetConfigChildren = FindOrCreateArrayMember( targetConfig, "children" );
		foreach ( var srcChild in previewPresetChildren.Values )
		{
			if ( srcChild is not Kv3ObjectValue srcChildObject )
			{
				targetConfigChildren.Values.Add( srcChild.Clone() );
				continue;
			}

			var isMerge = IsClass( srcChildObject, "PreviewBoneMergedModel" );
			var isBone = IsClass( srcChildObject, "PreviewBoneAttachedModel" );
			var isAttachment = IsClass( srcChildObject, "PreviewAttachmentModel" );
			if ( !isMerge && !isBone && !isAttachment )
			{
				targetConfigChildren.Values.Add( srcChildObject.Clone() );
				continue;
			}

			var destChild = CreateClassNode( "ConfigAttachedModel" );
			SetMemberValue( destChild, "name", new Kv3StringValue( GetMemberString( srcChildObject, "name" ) ) );
			SetMemberValue( destChild, "model_name", new Kv3StringValue( GetMemberString( srcChildObject, "model_name" ) ) );

			if ( isMerge )
			{
				SetMemberValue( destChild, "attachment_type", new Kv3StringValue( "bonemerge" ) );
			}
			else
			{
				SetMemberValue( destChild, "attachment_type", new Kv3StringValue( "attach" ) );
				SetMemberValue( destChild, "attach_point", new Kv3StringValue( GetMemberString( srcChildObject, "attach_point" ) ) );
				SetMemberValue( destChild, "use_additional_offset", new Kv3BooleanValue( GetMemberBool( srcChildObject, "use_additional_offset" ) ) );
				SetMemberFloatArray( destChild, "relative_origin", GetMemberVectorValueStyle( srcChildObject, "relative_origin" ) );
				SetMemberFloatArray( destChild, "relative_angles", GetMemberVectorValueStyle( srcChildObject, "relative_angles" ) );
			}

			targetConfigChildren.Values.Add( destChild );
		}
	}

	private static bool TryFindFmt16DataMember( Kv3ObjectValue node, Fmt16Fixup fixup, out Kv3Member dataMember )
	{
		dataMember = null;

		if ( fixup.Class is Fmt16Class.BreakCommand or Fmt16Class.GameData )
		{
			if ( fixup.Class == Fmt16Class.BreakCommand && !IsClass( node, "BreakCommand" ) )
				return false;

			if ( fixup.Class == Fmt16Class.GameData && !IsClass( node, "GenericGameData" ) )
				return false;

			if ( !string.Equals( GetMemberString( node, "game_class" ), fixup.ClassName, StringComparison.Ordinal ) )
				return false;

			var gameKeys = FindObjectMember( node, "game_keys" );
			if ( gameKeys is null )
				return false;

			dataMember = gameKeys.Find( fixup.MemberName );
			return dataMember is not null;
		}

		if ( !IsClass( node, "AnimEvent" ) )
			return false;

		if ( !string.Equals( GetMemberString( node, "event_class" ), fixup.ClassName, StringComparison.Ordinal ) )
			return false;

		var eventKeys = FindObjectMember( node, "event_keys" );
		if ( eventKeys is null )
			return false;

		dataMember = eventKeys.Find( fixup.MemberName );
		return dataMember is not null;
	}

	private static Kv3Value ConvertFmt16Value( string stringValue, Fmt16Type type )
	{
		return type switch
		{
			Fmt16Type.Bool => new Kv3BooleanValue( NativeSetValueBoolFromString( stringValue ) ),
			Fmt16Type.Int => NativeSetValueIntFromString( stringValue ),
			Fmt16Type.Float => new Kv3DoubleValue( NativeSetValueFloatFromString( stringValue ) ),
			Fmt16Type.Float3 => NativeSetValueFloatArrayFromString( 3, stringValue ),
			Fmt16Type.Resource => new Kv3TypedValue( "resource", new Kv3StringValue( stringValue ) ),
			_ => new Kv3StringValue( stringValue )
		};
	}

	private static Kv3ObjectValue FindNodeByNameAndClass( Kv3Value root, string name, string className )
	{
		foreach ( var node in SnapshotObjects( root ) )
		{
			if ( !IsClass( node, className ) )
				continue;

			var nodeName = GetMemberAsString( node, "name" );
			if ( string.Equals( nodeName, name, StringComparison.OrdinalIgnoreCase ) )
			{
				return node;
			}
		}

		return null;
	}

	private static bool HasImmediateChildOfType( Kv3ObjectValue node, IReadOnlyList<string> classList )
	{
		var children = FindArrayMember( node, "children" );
		if ( children is null )
			return false;

		foreach ( var child in children.Values )
		{
			foreach ( var className in classList )
			{
				if ( IsClass( child, className ) )
				{
					return true;
				}
			}
		}

		return false;
	}

	private static Kv3ObjectValue FindOrCreateSingleton( UpgradeContext context, string className, bool createIfMissing = true )
	{
		var rootNodeMember = ((Kv3ObjectValue)context.Document.Root).Find( "rootNode" );
		if ( rootNodeMember is null || rootNodeMember.Value is not Kv3ObjectValue rootNode )
		{
			throw new ModelDocUpgradeException(
				$"Malformed ModelDoc structure: rootNode object is required for conversion to {className}." );
		}

		var children = FindOrCreateArrayMember( rootNode, "children" );
		for ( var i = 0; i < children.Values.Count; i++ )
		{
			if ( children.Values[i] is not Kv3ObjectValue child )
				continue;

			if ( IsClass( child, className ) )
				return child;
		}

		if ( !createIfMissing )
			return null;

		var singleton = CreateClassNode( className );
		children.Values.Add( singleton );
		return singleton;
	}

	private static Kv3ObjectValue AddChildOfType( Kv3ObjectValue node, string className )
	{
		var children = FindOrCreateArrayMember( node, "children" );
		var child = CreateClassNode( className );
		children.Values.Add( child );
		return child;
	}

	private static void RemoveNodesOfClassRecursive( Kv3Value value, string className )
	{
		if ( value is Kv3ArrayValue array )
		{
			for ( var i = array.Values.Count - 1; i >= 0; i-- )
			{
				var element = array.Values[i];
				if ( IsClass( element, className ) )
				{
					array.Values.RemoveAt( i );
				}
				else
				{
					RemoveNodesOfClassRecursive( element, className );
				}
			}
		}

		if ( value is Kv3ObjectValue obj )
		{
			for ( var i = obj.Members.Count - 1; i >= 0; i-- )
			{
				var memberValue = obj.Members[i].Value;
				if ( IsClass( memberValue, className ) )
				{
					obj.Members.RemoveAt( i );
				}
				else
				{
					RemoveNodesOfClassRecursive( memberValue, className );
				}
			}
		}

		if ( value is Kv3TypedValue typed )
		{
			RemoveNodesOfClassRecursive( typed.Value, className );
		}
	}

	private static Kv3ArrayValue TryGetRootChildrenForRead( Kv3Document document )
	{
		var rootNodeMember = ((Kv3ObjectValue)document.Root).Find( "rootNode" );
		if ( rootNodeMember is null )
			return null;

		if ( rootNodeMember.Value is not Kv3ObjectValue rootNode )
		{
			throw new ModelDocUpgradeException(
				"Malformed ModelDoc structure: rootNode must be an object when present." );
		}

		var childrenMember = rootNode.Find( "children" );
		if ( childrenMember is null )
			return null;

		if ( childrenMember.Value is not Kv3ArrayValue children )
		{
			throw new ModelDocUpgradeException(
				"Malformed ModelDoc structure: rootNode.children must be an array when present." );
		}

		return children;
	}

	private static int FindArrayElementOfClass( Kv3ArrayValue array, string className )
	{
		for ( var i = 0; i < array.Values.Count; i++ )
		{
			if ( IsClass( array.Values[i], className ) )
			{
				return i;
			}
		}

		return -1;
	}

	private static string GetClassName( Kv3ObjectValue node )
	{
		var member = node.Find( ClassMemberName );
		return member?.Value is Kv3StringValue stringValue ? stringValue.Value : string.Empty;
	}

	private static bool IsClass( Kv3Value value, string className )
	{
		if ( value is not Kv3ObjectValue node )
			return false;

		var member = node.Find( ClassMemberName );
		return member?.Value is Kv3StringValue classValue &&
			string.Equals( classValue.Value, className, StringComparison.Ordinal );
	}

	private static bool IsClassInSet( Kv3ObjectValue node, HashSet<string> classSet )
	{
		var className = GetClassName( node );
		return className.Length > 0 && classSet.Contains( className );
	}

	private static void SetClass( Kv3ObjectValue node, string className )
	{
		SetMemberValue( node, ClassMemberName, new Kv3StringValue( className ) );
	}

	private static Kv3ObjectValue CreateClassNode( string className )
	{
		var node = new Kv3ObjectValue();
		SetClass( node, className );
		return node;
	}

	private static string GetMemberString( Kv3ObjectValue node, string memberName, string defaultValue = "" )
	{
		var member = node.Find( memberName );
		return member is null ? defaultValue : GetNativeStringValue( member.Value, defaultValue );
	}

	private static string GetMemberAsString( Kv3ObjectValue node, string memberName, string defaultValue = "" )
	{
		var member = node.Find( memberName );
		return member is null ? defaultValue : NativeGetValueAsString( member.Value );
	}

	private static bool GetMemberBool( Kv3ObjectValue node, string memberName, bool defaultValue = false )
	{
		var member = node.Find( memberName );
		return member is null ? defaultValue : NativeGetValueBool( member.Value );
	}

	private static int GetMemberInt( Kv3ObjectValue node, string memberName, int defaultValue = 0 )
	{
		var member = node.Find( memberName );
		return member is null ? defaultValue : NativeGetValueInt( member.Value );
	}

	private static float GetMemberFloat( Kv3ObjectValue node, string memberName, float defaultValue = 0f )
	{
		var member = node.Find( memberName );
		return member is null ? defaultValue : NativeGetValueFloat( member.Value );
	}

	private static float[] GetMemberVectorOutStyle( Kv3ObjectValue node, string memberName )
	{
		var values = new float[3];
		var member = node.Find( memberName );
		if ( member is null )
			return values;

		NativeGetValueFloatArray( member.Value, 3, values );
		return values;
	}

	private static float[] GetMemberVectorValueStyle( Kv3ObjectValue node, string memberName )
	{
		var values = new float[3];
		var member = node.Find( memberName );
		if ( member is null )
			return values;

		var success = NativeGetValueFloatArray( member.Value, 3, values );
		return success ? values : new float[3];
	}

	private static void SetMemberFloat( Kv3ObjectValue node, string memberName, float value )
	{
		SetMemberValue( node, memberName, new Kv3DoubleValue( value ) );
	}

	private static void SetMemberFloatArray( Kv3ObjectValue node, string memberName, IReadOnlyList<float> values )
	{
		var arrayValue = new Kv3ArrayValue();
		for ( var i = 0; i < values.Count; i++ )
		{
			arrayValue.Values.Add( new Kv3DoubleValue( values[i] ) );
		}

		SetMemberValue( node, memberName, arrayValue );
	}

	private static Kv3ObjectValue FindObjectMember( Kv3ObjectValue node, string memberName )
	{
		var member = node.Find( memberName );
		if ( member is null )
			return null;

		if ( member.Value is not Kv3ObjectValue objectValue )
		{
			throw new ModelDocUpgradeException(
				$"Malformed ModelDoc structure: member '{memberName}' must be an object." );
		}

		return objectValue;
	}

	private static Kv3ArrayValue FindArrayMember( Kv3ObjectValue node, string memberName )
	{
		var member = node.Find( memberName );
		if ( member is null )
			return null;

		if ( member.Value is not Kv3ArrayValue arrayValue )
		{
			throw new ModelDocUpgradeException(
				$"Malformed ModelDoc structure: member '{memberName}' must be an array." );
		}

		return arrayValue;
	}

	private static Kv3ObjectValue FindOrCreateObjectMember( Kv3ObjectValue node, string memberName )
	{
		var member = node.Find( memberName );
		if ( member is null )
		{
			var objectValue = new Kv3ObjectValue();
			node.Members.Add( new Kv3Member( memberName, objectValue ) );
			return objectValue;
		}

		if ( member.Value is not Kv3ObjectValue objectMember )
		{
			throw new ModelDocUpgradeException(
				$"Malformed ModelDoc structure: member '{memberName}' must be an object." );
		}

		return objectMember;
	}

	private static Kv3ArrayValue FindOrCreateArrayMember( Kv3ObjectValue node, string memberName )
	{
		var member = node.Find( memberName );
		if ( member is null )
		{
			var arrayValue = new Kv3ArrayValue();
			node.Members.Add( new Kv3Member( memberName, arrayValue ) );
			return arrayValue;
		}

		if ( member.Value is not Kv3ArrayValue arrayMember )
		{
			throw new ModelDocUpgradeException(
				$"Malformed ModelDoc structure: member '{memberName}' must be an array." );
		}

		return arrayMember;
	}

	private static void SetMemberValue( Kv3ObjectValue node, string memberName, Kv3Value value )
	{
		for ( var i = 0; i < node.Members.Count; i++ )
		{
			var member = node.Members[i];
			if ( !string.Equals( member.Name, memberName, StringComparison.Ordinal ) )
				continue;

			member.Value = value;
			return;
		}

		node.Members.Add( new Kv3Member( memberName, value ) );
	}

	private static bool RemoveMember( Kv3ObjectValue node, string memberName )
	{
		for ( var i = 0; i < node.Members.Count; i++ )
		{
			if ( !string.Equals( node.Members[i].Name, memberName, StringComparison.Ordinal ) )
				continue;

			node.Members.RemoveAt( i );
			return true;
		}

		return false;
	}

	private static Kv3ObjectValue RequireObject( Kv3Value value, string message )
	{
		if ( value is not Kv3ObjectValue objectValue )
			throw new ModelDocUpgradeException( message );

		return objectValue;
	}

	private static bool NativeGetValueBool( Kv3Value value )
	{
		return value switch
		{
			Kv3BooleanValue boolValue => boolValue.Value,
			_ => NativeGetValueInt( value ) != 0
		};
	}

	private static int NativeGetValueInt( Kv3Value value )
	{
		return value switch
		{
			Kv3BooleanValue boolValue => boolValue.Value ? 1 : 0,
			Kv3IntValue intValue => unchecked((int)intValue.Value),
			Kv3UIntValue uintValue => unchecked((int)uintValue.Value),
			Kv3DoubleValue doubleValue => unchecked((int)doubleValue.Value),
			Kv3StringValue stringValue => unchecked((int)NativeAtof64( stringValue.Value )),
			Kv3TypedValue typedValue => NativeGetValueInt( typedValue.Value ),
			Kv3NullValue => 0,
			_ => 0
		};
	}

	private static float NativeGetValueFloat( Kv3Value value )
	{
		return value switch
		{
			Kv3BooleanValue boolValue => boolValue.Value ? 1f : 0f,
			Kv3IntValue intValue => intValue.Value,
			Kv3UIntValue uintValue => uintValue.Value,
			Kv3DoubleValue doubleValue => (float)doubleValue.Value,
			Kv3StringValue stringValue => (float)NativeAtof64( stringValue.Value ),
			Kv3TypedValue typedValue => NativeGetValueFloat( typedValue.Value ),
			Kv3NullValue => 0f,
			_ => 0f
		};
	}

	private static bool NativeGetValueFloatArray( Kv3Value value, int expectedCount, float[] output )
	{
		switch ( value )
		{
			case Kv3NullValue:
				{
					Array.Fill( output, 0f );
					return false;
				}
			case Kv3StringValue stringValue:
				{
					return NativeGetValueFloatArrayFromString( stringValue.Value, expectedCount, output );
				}
			case Kv3TypedValue typedValue when string.Equals( typedValue.TypeName, "resource", StringComparison.Ordinal ) &&
				typedValue.Value is Kv3StringValue resourceString:
				{
					return NativeGetValueFloatArrayFromString( resourceString.Value, expectedCount, output );
				}
			case Kv3ArrayValue arrayValue:
				{
					var nArrayCount = arrayValue.Values.Count;
					var nCount = Math.Min( nArrayCount, expectedCount );
					for ( var i = 0; i < nCount; i++ )
					{
						output[i] = NativeGetValueFloat( arrayValue.Values[i] );
					}

					for ( var i = nCount; i < expectedCount; i++ )
					{
						output[i] = 0f;
					}

					return nArrayCount == expectedCount;
				}
			case Kv3TypedValue typedValue:
				{
					return NativeGetValueFloatArray( typedValue.Value, expectedCount, output );
				}
			default:
				{
					throw new ModelDocUpgradeException( "Malformed ModelDoc structure: vector/qangle members must be string, array, or null." );
				}
		}
	}

	private static bool NativeGetValueFloatArrayFromString( string source, int expectedCount, float[] output )
	{
		var split = NativeSplitOnSingleSpace( source );
		var splitCount = split.Count;
		var nNumToUse = Math.Min( expectedCount, splitCount );

		for ( var i = 0; i < nNumToUse; i++ )
		{
			output[i] = (float)NativeAtof64( split[i] );
		}

		if ( nNumToUse == expectedCount )
			return expectedCount == splitCount;

		for ( var i = nNumToUse; i < expectedCount; i++ )
		{
			output[i] = 0f;
		}

		return false;
	}

	private static string NativeGetValueAsString( Kv3Value value )
	{
		switch ( value )
		{
			case Kv3BooleanValue boolValue:
				return boolValue.Value ? "true" : "false";
			case Kv3IntValue intValue:
				return intValue.Value.ToString( CultureInfo.InvariantCulture );
			case Kv3UIntValue uintValue:
				return uintValue.Value.ToString( CultureInfo.InvariantCulture );
			case Kv3DoubleValue doubleValue:
				{
					if ( double.IsNaN( doubleValue.Value ) )
						return "nan";

					if ( double.IsPositiveInfinity( doubleValue.Value ) )
						return "inf";

					if ( double.IsNegativeInfinity( doubleValue.Value ) )
						return "-inf";

					return doubleValue.Value.ToString( "g6", CultureInfo.InvariantCulture );
				}
			case Kv3StringValue stringValue:
				return stringValue.Value;
			case Kv3TypedValue typedValue when string.Equals( typedValue.TypeName, "resource", StringComparison.Ordinal ) &&
				typedValue.Value is Kv3StringValue resourceString:
				return resourceString.Value;
			case Kv3TypedValue typedValue:
				return NativeGetValueAsString( typedValue.Value );
			default:
				return string.Empty;
		}
	}

	private static string GetNativeStringValue( Kv3Value value, string defaultValue = "" )
	{
		return value switch
		{
			Kv3StringValue stringValue => stringValue.Value,
			Kv3TypedValue typedValue when string.Equals( typedValue.TypeName, "resource", StringComparison.Ordinal ) &&
				typedValue.Value is Kv3StringValue resourceString => resourceString.Value,
			_ => defaultValue
		};
	}

	private static bool NativeEqualsValueFromString( Kv3Value value, string source )
	{
		var parsedValue = NativeParseValueFromString( value, source );
		return value.SemanticEquals( parsedValue );
	}

	private static Kv3Value NativeParseValueFromString( Kv3Value value, string source )
	{
		source ??= string.Empty;
		switch ( value )
		{
			case Kv3NullValue:
				return Kv3NullValue.Instance;
			case Kv3ArrayValue:
				{
					var split = NativeSplitOnSingleSpace( source );
					var parsedArray = new Kv3ArrayValue();
					for ( var i = 0; i < split.Count; i++ )
					{
						parsedArray.Values.Add( Kv3NullValue.Instance );
					}

					return parsedArray;
				}
			case Kv3IntValue:
				return new Kv3IntValue( NativeAtoi64( source ) );
			case Kv3UIntValue:
				return new Kv3IntValue( unchecked((long)NativeAtoui64( source )) );
			case Kv3DoubleValue:
				return new Kv3DoubleValue( NativeAtof64( source ) );
			case Kv3StringValue:
				return new Kv3StringValue( source );
			case Kv3BooleanValue:
				return new Kv3BooleanValue( NativeSetValueBoolFromString( source ) );
			case Kv3TypedValue typedValue:
				{
					var parsedInner = NativeParseValueFromString( typedValue.Value, source );
					return new Kv3TypedValue( typedValue.TypeName, typedValue.Flags, parsedInner );
				}
			default:
				return value.Clone();
		}
	}

	private static bool NativeSetValueBoolFromString( string source )
	{
		source ??= string.Empty;
		if ( source.Equals( "true", StringComparison.OrdinalIgnoreCase ) )
			return true;

		if ( source.Equals( "false", StringComparison.OrdinalIgnoreCase ) )
			return false;

		return NativeAtoi( source ) != 0;
	}

	private static Kv3Value NativeSetValueIntFromString( string source )
	{
		if ( string.IsNullOrEmpty( source ) )
			return new Kv3IntValue( 0 );

		if ( source[0] == '-' )
			return new Kv3IntValue( NativeAtoi64( source ) );

		if ( source[0] == '+' )
		{
			source = source[1..];
			if ( source.Length == 0 )
				return new Kv3IntValue( 0 );
		}

		var unsignedValue = NativeAtoui64( source );
		return unsignedValue > long.MaxValue
			? new Kv3UIntValue( unsignedValue )
			: new Kv3IntValue( (long)unsignedValue );
	}

	private static double NativeSetValueFloatFromString( string source )
	{
		source ??= string.Empty;
		if ( TryParseSpecialFloat( source, out var specialValue ) )
			return specialValue;

		return NativeAtof64( source );
	}

	private static Kv3ArrayValue NativeSetValueFloatArrayFromString( int count, string source )
	{
		var split = NativeSplitOnSingleSpace( source );
		var output = new Kv3ArrayValue();
		for ( var i = 0; i < count; i++ )
		{
			var value = i < split.Count
				? NativeSetValueFloatFromString( split[i] )
				: 0.0;
			output.Values.Add( new Kv3DoubleValue( value ) );
		}

		return output;
	}

	private static List<string> NativeSplitOnSingleSpace( string source )
	{
		source ??= string.Empty;
		var tokens = new List<string>();
		var tokenStart = 0;
		for ( var i = 0; i < source.Length; i++ )
		{
			if ( source[i] != ' ' )
				continue;

			if ( i > tokenStart )
			{
				tokens.Add( source[tokenStart..i] );
			}

			tokenStart = i + 1;
		}

		if ( tokenStart < source.Length )
		{
			tokens.Add( source[tokenStart..] );
		}

		return tokens;
	}

	private static int NativeAtoi( string source )
	{
		return unchecked((int)NativeAtoi64( source ));
	}

	private static long NativeAtoi64( string source )
	{
		if ( source is null )
			return 0;

		var index = 0;
		while ( index < source.Length && (source[index] == ' ' || source[index] == '\t') )
		{
			index++;
		}

		long sign;
		if ( index < source.Length && source[index] == '-' )
		{
			sign = -1;
			index++;
		}
		else if ( index < source.Length && source[index] == '+' )
		{
			sign = 1;
			index++;
		}
		else
		{
			sign = 1;
		}

		long value = 0;

		if ( index + 1 < source.Length &&
			source[index] == '0' &&
			(source[index + 1] == 'x' || source[index + 1] == 'X') )
		{
			index += 2;
			while ( index < source.Length )
			{
				var current = source[index++];
				if ( current is >= '0' and <= '9' )
				{
					value = unchecked((value << 4) + (current - '0'));
				}
				else if ( current is >= 'a' and <= 'f' )
				{
					value = unchecked((value << 4) + (current - 'a') + 10);
				}
				else if ( current is >= 'A' and <= 'F' )
				{
					value = unchecked((value << 4) + (current - 'A') + 10);
				}
				else
				{
					return unchecked(value * sign);
				}
			}

			return unchecked(value * sign);
		}

		if ( index < source.Length && source[index] == '\'' )
		{
			var charValue = index + 1 < source.Length ? source[index + 1] : '\0';
			return unchecked(sign * charValue);
		}

		while ( true )
		{
			if ( index >= source.Length )
				return unchecked(value * sign);

			var current = source[index++];
			if ( current < '0' || current > '9' )
				return unchecked(value * sign);

			value = unchecked(value * 10 + current - '0');
		}
	}

	private static ulong NativeAtoui64( string source )
	{
		source ??= string.Empty;

		var index = 0;
		while ( index < source.Length && (source[index] == ' ' || source[index] == '\t') )
		{
			index++;
		}

		ulong value = 0;

		if ( index + 1 < source.Length &&
			source[index] == '0' &&
			(source[index + 1] == 'x' || source[index + 1] == 'X') )
		{
			index += 2;
			while ( index < source.Length )
			{
				var current = source[index++];
				if ( current is >= '0' and <= '9' )
				{
					value = unchecked((value << 4) + (uint)(current - '0'));
				}
				else if ( current is >= 'a' and <= 'f' )
				{
					value = unchecked((value << 4) + (uint)(current - 'a') + 10U);
				}
				else if ( current is >= 'A' and <= 'F' )
				{
					value = unchecked((value << 4) + (uint)(current - 'A') + 10U);
				}
				else
				{
					return value;
				}
			}

			return value;
		}

		if ( index < source.Length && source[index] == '\'' )
		{
			return index + 1 < source.Length ? source[index + 1] : 0U;
		}

		while ( true )
		{
			if ( index >= source.Length )
				return value;

			var current = source[index++];
			if ( current < '0' || current > '9' )
				return value;

			value = unchecked(value * 10 + (uint)(current - '0'));
		}
	}

	private static double NativeAtof64( string source )
	{
		if ( string.IsNullOrEmpty( source ) )
			return 0;

		var index = 0;
		while ( index < source.Length && char.IsWhiteSpace( source[index] ) )
		{
			index++;
		}

		var sign = 1;
		if ( index < source.Length && source[index] == '-' )
		{
			sign = -1;
			index++;
		}
		else if ( index < source.Length && source[index] == '+' )
		{
			sign = 1;
			index++;
		}

		double value = 0;

		if ( index + 1 < source.Length &&
			source[index] == '0' &&
			(source[index + 1] == 'x' || source[index + 1] == 'X') )
		{
			index += 2;
			while ( index < source.Length )
			{
				var current = source[index++];
				if ( current is >= '0' and <= '9' )
				{
					value = value * 16 + (current - '0');
				}
				else if ( current is >= 'a' and <= 'f' )
				{
					value = value * 16 + (current - 'a') + 10;
				}
				else if ( current is >= 'A' and <= 'F' )
				{
					value = value * 16 + (current - 'A') + 10;
				}
				else
				{
					return value * sign;
				}
			}

			return value * sign;
		}

		if ( index < source.Length && source[index] == '\'' )
		{
			return sign * (index + 1 < source.Length ? source[index + 1] : 0);
		}

		var decimalIndex = -1;
		var totalDigits = 0;
		var exponent = 0;
		while ( true )
		{
			if ( index >= source.Length )
				break;

			var current = source[index++];
			if ( current == '.' )
			{
				decimalIndex = totalDigits;
				continue;
			}

			if ( current < '0' || current > '9' )
			{
				if ( current == 'e' )
				{
					exponent = NativeAtoi( source[index..] );
				}

				break;
			}

			value = value * 10 + (current - '0');
			totalDigits++;
		}

		if ( exponent != 0 )
		{
			value *= Math.Pow( 10.0, exponent );
		}

		if ( decimalIndex == -1 )
			return value * sign;

		while ( totalDigits > decimalIndex )
		{
			value /= 10;
			totalDigits--;
		}

		return value * sign;
	}

	private static bool TryParseSpecialFloat( string source, out double value )
	{
		value = 0;
		if ( source is null || source.Length < 3 )
			return false;

		if ( source.Equals( "nan", StringComparison.OrdinalIgnoreCase ) )
		{
			value = double.NaN;
			return true;
		}

		if ( source.Equals( "inf", StringComparison.OrdinalIgnoreCase ) ||
			source.Equals( "+inf", StringComparison.OrdinalIgnoreCase ) )
		{
			value = double.PositiveInfinity;
			return true;
		}

		if ( source.Equals( "-inf", StringComparison.OrdinalIgnoreCase ) )
		{
			value = double.NegativeInfinity;
			return true;
		}

		return false;
	}

	private static List<Kv3ObjectValue> SnapshotObjects( Kv3Value root )
	{
		var snapshot = new List<Kv3ObjectValue>();
		CollectObjects( root, snapshot );
		return snapshot;
	}

	private static void CollectObjects( Kv3Value value, List<Kv3ObjectValue> output )
	{
		if ( value is Kv3ObjectValue objectValue )
		{
			output.Add( objectValue );
			for ( var i = 0; i < objectValue.Members.Count; i++ )
			{
				CollectObjects( objectValue.Members[i].Value, output );
			}

			return;
		}

		if ( value is Kv3ArrayValue arrayValue )
		{
			for ( var i = 0; i < arrayValue.Values.Count; i++ )
			{
				CollectObjects( arrayValue.Values[i], output );
			}

			return;
		}

		if ( value is Kv3TypedValue typedValue )
		{
			CollectObjects( typedValue.Value, output );
		}
	}

	private sealed class UpgradeContext( Kv3Document document )
	{
		public Kv3Document Document { get; } = document;
	}

	private enum Fmt16Class
	{
		BreakCommand,
		GameData,
		AnimEvent
	}

	private enum Fmt16Type
	{
		Bool,
		Int,
		Float,
		Float3,
		Resource
	}

	private readonly record struct Fmt16Fixup( Fmt16Class Class, string ClassName, string MemberName, Fmt16Type Type );
}
