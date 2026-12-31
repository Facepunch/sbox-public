using System.Collections.Frozen;
using Sandbox.AssetCompiler.Animation;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Reads how a model is animated from its document.</summary>
static class ModelAnimations
{
	static readonly FrozenSet<string> sequences =
	[
		"AnimFile", "AnimFileReverse", "AnimFrame", "MorphFrame", "AnimCrossfade", "EmptyAnim", "AnimBindPose", "1DBlend", "2DBlend",
		"2DBlendFromAnimation", "AnimGesture", "AnimPosture",
	];

	/// <summary>Whether a kind of node can be played by its name.</summary>
	public static bool IsSequence( string kind ) => sequences.Contains( kind );

	/// <summary>
	/// Adds what other nodes in the document mean for its animations: what's in proxies, bones for IK, and events for
	/// footsteps. The model has its final bones by then.
	/// </summary>
	public static void Prepare( ModelContents model )
	{
		var document = model.Document;
		foreach ( var proxy in document.In( "AnimationList", "AnimProxy" ).ToArray() )
		{
			var sequence = document.Find( ModelDocNamespace.Anim, proxy.Name );
			if ( sequence is null ) model.Error( $"There's no animation called \"{proxy.Name}\"", proxy );
			else foreach ( var child in proxy.Children.ToArray() ) sequence.Add( child );
			proxy.Remove();
		}

		foreach ( var chain in document.In( "IKData", "IKChainOld" ) )
		{
			var bone = model.Bones.Find( DriverOf( chain ) ) ?? model.Bones.Add( DriverOf( chain ), null, Transform.Zero );
			bone.IsKept = true;
		}
		if ( document.Singleton( "IKData" ).Below.Where( x => x.Kind is "IKRigBiped" or "IKRigBug" or "IKRigSimple" ).ToArray() is [var rig] ) AddFootsteps( document, rig );
	}

	static string DriverOf( ModelNode chain ) => $"_iklockdriver_{chain.Name}";

	/// <summary>Adds an event to animations wherever a foot is put down, if that's what its lock says.</summary>
	static void AddFootsteps( ModelDocument document, ModelNode rig )
	{
		foreach ( var step in document.In( "AnimationList", "IKLock" ).Where( x => x.Data.GetBool( "create_footstep_anim_event", true ) ).ToArray() )
		{
			var sequence = step.Parent;
			while ( sequence.Kind == "Folder" ) sequence = sequence.Parent;
			if ( sequence.Data.Get( "dynamic_attributes" ).Has( "DontGenerateFootstepEvents" ) ) continue;
			var chain = rig.Below.FirstOrDefault( x => x.Kind == "IKChainOld" && x.Name.Equals( step.Data.GetString( "chain_name" ), StringComparison.OrdinalIgnoreCase ) )?.Data;
			if ( chain is null ) continue;

			var sound = chain.GetString( "footstep_footstep_sound_type" );
			var hasOwnSound = sound == "(Use Override Sound)";
			var keys = new Kv3ObjectValue { { "attachment", chain.GetString( "footstep_attachment" ) is { Length: > 0 } attachment ? attachment : chain.GetString( "end_effector_bone" ) } };
			if ( hasOwnSound ) keys.Add( "overridesound", chain.GetString( "footstep_sound" ) );
			keys.Add( "foot", (hasOwnSound ? 2 : sound == "Right" ? 1 : 0).ToString() );
			keys.Add( "debug_anim_source", sequence.Name );
			keys.Add( "overridewalktorunspeed", step.Data.GetString( "walktorunspeeddetermination" ) == "Override" ? step.Data.GetFloat( "overridewalktorunspeed", -1 ) : -1f );
			step.Parent.Add( new( "AnimEvent", "", new Kv3ObjectValue { { "event_class", "AE_FOOTSTEP" }, { "event_frame", step.Data.GetInt( "start_frame" ) }, { "event_keys", keys } } ) );
		}
	}

	/// <param name="skeleton">The bones the animations are made for.</param>
	/// <param name="morphs">What the model's morph controls are called.</param>
	public static ModelAnimation Read( ModelContents model, ModelFiles files, AnimationSkeleton skeleton, IReadOnlyList<string> morphs )
	{
		var document = model.Document;
		var feet = document.In( "GameDataList", "Feet" ).FirstOrDefault();
		return new()
		{
			Path = model.Context.ResourceName,
			Skeleton = skeleton,
			Morphs = morphs,
			Load = files.ReadAnimation,
			Place = model.Place,
			BoneMarkup = [.. document.In( "BoneMarkupList", "BoneMarkup" ).Select( x => new ModelBoneMarkup( x.Data.GetString( "target_bone" ), x.Data.GetBool( "ignore_Translation" ), x.Data.GetBool( "ignore_rotation" ) ) )],
			Sequences = [.. document.Singleton( "AnimationList" ).Below.Where( x => IsSequence( x.Kind ) ).Select( x => Sequence( model, x ) )],
			PoseParameters = [.. document.In( "PoseParamList", "PoseParam" ).Select( x =>
				new ModelPoseParameter( x.Name, x.Data.GetFloat( "poseparam_min" ), x.Data.GetFloat( "poseparam_max", 1 ), x.Data.GetBool( "poseparam_looping" ), x.Data.GetFloat( "poseparam_loop" ) ) )],
			WeightLists = [.. document.In( "WeightListList", "WeightList" ).Select( WeightList )],
			DefaultRootBone = document.Singleton( "AnimationList" ).Data.GetString( "default_root_bone_name" ),
			IkChains = [.. document.Singleton( "IKData" ).Below.Where( x => x.Kind is "IKChain" or "IKChainOld" ).Select( IkChain )],
			Feet = feet is null ? [] : [.. feet.InFolders.Where( x => x.Kind == "Foot" ).Select( x =>
				new ModelFoot( x.Name, x.Data.GetString( "anklebone" ), x.Data.GetVector3( "balloffset" ), x.Data.GetVector3( "heeloffset" ), x.Data.GetBool( "autolevel", true ) ) )],
			FootTolerance = feet is null ? new() : new( feet.Data.GetFloat( "locktolerance", 0.6f ), feet.Data.GetFloat( "heighttolerance", 2 ), feet.Data.GetBool( "sanitizetrajectories" ) ),
		};
	}

	static ModelWeightList WeightList( ModelNode node ) => new( node.Name, node.Data.GetFloat( "default_weight" ),
		[.. node.Data.GetArray( "weights" ).Select( x => (x.GetString( "bone" ), x.GetFloat( "weight" )) )], node.Data.GetFloat( "master_morph_weight", -1 ), MorphWeights( node ) );

	static (string Morph, float Weight)[] MorphWeights( ModelNode node ) => [.. node.Data.GetArray( "morph_weights" ).Select( x => (x.GetString( "morph" ), x.GetFloat( "weight" )) )];

	static ModelIkChain IkChain( ModelNode node )
	{
		if ( node.Kind == "IKChainOld" ) return new( node.Name, node.Data.GetString( "end_effector_bone" ), DriverOf( node ) );
		var joints = node.InFolders.Where( x => x.Kind == "IKChainJoint" ).ToArray();
		return new( node.Name, joints.LastOrDefault()?.Data.GetString( "bone" ) ?? "", null, joints.Length );
	}

	static ModelSequence Sequence( ModelContents model, ModelNode node )
	{
		var data = node.Data;
		var below = node.InFolders.ToArray();
		IEnumerable<Kv3Value> Of( string kind ) => below.Where( x => x.Kind == kind ).Select( x => x.Data );

		var sequence = Create( model, node );
		sequence.Name = node.Name;
		sequence.IsLooping = data.GetBool( "looping" );
		sequence.IsHidden = data.GetBool( "hidden" );
		sequence.IsDelta = data.GetBool( "delta" );
		sequence.IsWorldSpace = data.GetBool( "worldSpace" );
		sequence.FadeInTime = data.GetFloat( "fade_in_time", 0.2f );
		sequence.FadeOutTime = data.GetFloat( "fade_out_time", 0.2f );
		sequence.Activity = data.GetString( "activity_name" );
		sequence.ActivityWeight = data.GetInt( "activity_weight", 1 );
		sequence.ActivityModifiers = [.. Of( "ActivityModifier" ).Select( x => (x.GetString( "activity_name" ), x.GetInt( "activity_weight", 1 )) )];
		sequence.WeightList = data.GetString( "weight_list_name" );
		sequence.Layers = [.. below.Select( Layer ).OfType<ModelLayer>()];
		sequence.IsAutoLayer = Of( "AnimAutoLayer" ).Any();
		if ( Of( "AnimCycleOverride" ).FirstOrDefault() is { } cycle ) sequence.Cycle = new( cycle.GetString( "cycle_type" ) == "Auto Cycle" ? null : cycle.GetString( "pose_param_name" ) );
		sequence.IkHolds = [.. Of( "AnimIkLockLocal" ).Select( x => new ModelIkHold( x.GetString( "ik_chain_name" ), x.GetFloat( "translation_weight", 1 ), x.GetFloat( "rotation_weight", 1 ) ) )];
		sequence.Keys = SequenceKeys.Read( model, below );
		if ( Of( "FaceposerFolder" ).FirstOrDefault() is { } folder ) sequence.Folder = folder.GetString( "folder_name" );
		else if ( sequence is FileAnimation && !sequence.IsHidden && node.Parent.Kind == "Folder" ) sequence.Folder = node.Parent.Name;

		if ( sequence is not ModelClip clip ) return sequence;

		clip.Events = [.. below.Where( x => x.Kind == "AnimEvent" ).Select( x => new ModelEvent( x.Data.GetString( "event_class" ), x.Data.GetInt( "event_frame" ), ModelGameData.EventKeys( model, x ) ) )];
		clip.OrderedSteps = data.GetBool( "anim_markup_ordered" );
		clip.DisableCompression = data.GetBool( "disable_compression" );
		clip.DisableInterpolation = data.GetBool( "disable_interpolation" );
		clip.EnableScale = data.GetBool( "enable_scale" );
		clip.Steps = [.. below.Select( Step ).OfType<ClipStep>()];
		clip.Reparents = [.. Of( "LocalHierarchy" ).Select( x =>
			new ModelReparent( x.GetString( "bone_name" ), x.GetString( "new_parent_bone_name" ), x.GetInt( "start_frame" ), x.GetInt( "peak_frame" ), x.GetInt( "tail_frame" ), x.GetInt( "end_frame" ) ) )];
		clip.IkLocks = [.. Of( "IKLock" ).Select( x => new ModelIkLock( x.GetString( "chain_name" ), x.GetInt( "start_frame" ), x.GetInt( "tail_frame" ), x.GetInt( "end_frame" ) ) )];
		clip.FootOverrides = [.. below.Where( x => x.Kind == "FootCycle Override" ).Select( FootOverride )];
		return clip;
	}

	/// <summary>A node with only what its own kind has.</summary>
	static ModelSequence Create( ModelContents model, ModelNode node )
	{
		var data = node.Data;
		switch ( node.Kind )
		{
			case "AnimFile" or "AnimFileReverse":
				return new FileAnimation
				{
					File = data.GetString( "source_filename" ),
					Sampling = new( data.GetInt( "take" ), data.GetInt( "start_frame", -1 ), data.GetInt( "end_frame", -1 ), data.GetBool( "reverse" ) != (node.Kind == "AnimFileReverse"), MathF.Max( 0, data.GetFloat( "framerate", -1 ) ),
						Holds: [.. data.GetArray( "anim_hold_list" ).Select( x => (x.GetInt( "frame" ), x.GetInt( "frame_count" )) )] ),
				};
			case "AnimFrame":
				return new FrameAnimation { Animation = data.GetString( "src_anim_name" ), Frame = Frame( data, "frame_type", "frame" ) };
			case "MorphFrame":
				return new MorphAnimation { Weights = MorphWeights( node ) };
			case "AnimCrossfade":
				return new CrossfadeAnimation
				{
					From = data.GetString( "anim_a" ),
					To = data.GetString( "anim_b" ),
					FramesFromEnd = data.GetInt( "frames_from_end_of_a" ),
					FramesFromStart = data.GetInt( "frames_from_start_of_b" ),
					Full = data.GetBool( "full" ),
				};
			case "1DBlend":
				var list = data.GetArray( "blendList" );
				return new BlendSequence { RowParameter = data.GetString( "poseParam" ), Rows = [.. list.Select( x => x.GetFloat( "weight" ) )], Names = [.. list.Select( x => (string[])[x.GetString( "name" )] )] };
			case "2DBlend":
				return new BlendSequence
				{
					RowParameter = data.GetString( "row_pose_param_name" ),
					ColumnParameter = data.GetString( "col_pose_param_name" ),
					Rows = [.. data.GetArray( "row_weight_list" ).Select( x => (float)x.AsDouble() )],
					Columns = [.. data.GetArray( "col_weight_list" ).Select( x => (float)x.AsDouble() )],
					Names = [.. data.GetArray( "blend_anim_list" ).Select( x => (string[])[.. x.Items().Select( y => y.AsString() )] )],
				};
		}
		return new EmptySequence { FrameCount = data.GetInt( "frame_count", 1 ), FramesPerSecond = data.GetInt( "frame_rate", 30 ) };
	}

	static ModelLayer Layer( ModelNode node )
	{
		var data = node.Data;
		if ( node.Kind == "AnimAddLayer" ) return new( data.GetString( "anim_name" ) );
		if ( node.Kind is not ("AnimBlendLayer" or "AnimBlendLayerPoseParam") ) return null;

		var byParameter = node.Kind == "AnimBlendLayerPoseParam";
		LayerSpan? span = byParameter
			? new( data.GetFloat( "start_cycle" ), data.GetFloat( "peak_cycle" ), data.GetFloat( "tail_cycle", 1 ), data.GetFloat( "end_cycle", 1 ) )
			: new( data.GetInt( "start_frame", -1 ), data.GetInt( "peak_frame", -1 ), data.GetInt( "tail_frame", -1 ), data.GetInt( "end_frame", -1 ) );
		if ( !byParameter && (span == new LayerSpan( -1, -1, -1, -1 ) || span == default( LayerSpan )) ) span = null;
		return new( data.GetString( "anim_name" ), span, byParameter ? data.GetString( "pose_param_name" ) : null, data.GetBool( "spline" ), data.GetBool( "xfade" ), data.GetBool( "no_blend" ), data.GetBool( "local_space" ) );
	}

	static ModelFootOverride FootOverride( ModelNode node ) => new( node.Data.GetString( "footname" ),
		new( node.Data.GetFloat( "locktolerance", 0.6f ), node.Data.GetFloat( "verticaltolerance", 2 ), node.Data.GetBool( "sanitizetrajectories" ) ),
		[.. node.InFolders.Where( x => x.Kind == "Foot Cycle" ).Select( x => x.Data ).Select( x => new FootCycle( x.GetInt( "cyclestart" ), x.GetInt( "toelift" ), x.GetInt( "toeland" ), x.GetInt( "heellift" ), x.GetInt( "heelland" ) ) )],
		[.. node.InFolders.Where( x => x.Kind == "Insert Foot Cycle" ).Select( x => x.Data.GetInt( "cyclestart" ) )] );

	static ClipFrame Frame( Kv3Value data, string type, string number ) => data.GetString( type, "FirstFrame" ) switch
	{
		"FirstFrame" => ClipFrame.First,
		"LastFrame" => ClipFrame.Last,
		_ => new( data.GetInt( number ) ),
	};

	static MotionAxes Axes( Kv3Value data, string start )
	{
		MotionAxes Of( string name, MotionAxes axis ) => data.GetBool( start + name ) ? axis : 0;
		return Of( "tx", MotionAxes.X ) | Of( "ty", MotionAxes.Y ) | Of( "tz", MotionAxes.Z ) | Of( "rx", MotionAxes.RotationX ) | Of( "ry", MotionAxes.RotationY ) | Of( "rz", MotionAxes.RotationZ );
	}

	/// <summary>What a node does to the animation it's in, or null when it isn't one that does.</summary>
	static ClipStep Step( ModelNode node )
	{
		var data = node.Data;
		return node.Kind switch
		{
			"AnimAlign" => new AlignStep( data.GetString( "align_to_anim" ), data.GetString( "bone" ), Axes( data, "align_" ), Frame( data, "align_frame_type", "frame" ), Frame( data, "align_to_frame_type", "align_to_frame" ) ),
			"AnimSubtract" => new SubtractStep( data.GetString( "anim_name" ), data.GetInt( "frame" ) ),
			"AnimSubtractModelSpace" => new SubtractStep( data.GetString( "anim_name" ), data.GetInt( "frame" ), true ),
			"AnimSmoothLoop" => new SmoothLoopStep( data.GetInt( "frames_from_start" ), data.GetInt( "frames_from_end" ) ),
			"AnimStartLoop" => new StartLoopStep( data.GetInt( "start_loop_frame" ) ),
			"AnimOffset" => new OffsetStep( data.GetVector3( "translation" ), data.GetVector3( "rotation_xyz" ) ),
			"AnimLinearDelta" => new LinearDeltaStep( data.GetBool( "spline" ) ),
			"ExtractMotion" => new ExtractMotionStep( new()
			{
				Bone = data.GetString( "root_bone_name" ),
				Axes = Axes( data, "extract_" ),
				Linear = data.GetBool( "linear" ),
				Quadratic = data.GetBool( "quadratic" ),
				Frames = data.GetString( "motion_type", "Single" ) switch
				{
					"Uniform" => null,
					"Single" => [0],
					_ => [.. data.GetArray( "motion_samples" ).Select( x => (int)x.AsInteger() )],
				},
			} ),
			_ => null,
		};
	}
}
