using Sandbox.ModelDoc.Schema;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// Puts plain animations in the place of the nodes that stand for several made from one file: gestures, postures, and
/// blends of an animation that has a pose in each of its frames.
/// </summary>
sealed class ModelGestures( ModelContents model, ModelFiles files )
{
	/// <summary>What people's weight lists and IK chains are called.</summary>
	const string SpineOnly = "gesture_spine_only", LeftLeg = "left_leg_IKChain", RightLeg = "right_leg_IKChain";

	ModelNode source;
	readonly List<ModelNode> clips = [];

	public static void Open( ModelContents model, ModelFiles files )
	{
		foreach ( var node in model.Document.Singleton( "AnimationList" ).Below.ToArray() )
		{
			var made = new ModelGestures( model, files ) { source = node };
			try
			{
				var sequence = node.Kind switch
				{
					"AnimGesture" => made.Gesture(),
					"AnimPosture" => made.Posture(),
					"2DBlendFromAnimation" => made.Blend(),
					_ => null,
				};
				if ( sequence is not null ) made.Replace( sequence );
			}
			catch ( CompileException exception )
			{
				model.Error( exception.Message, node );
			}
		}
	}

	void Replace( ModelNode sequence )
	{
		foreach ( var child in source.Children.ToArray() ) sequence.Add( child );
		var folder = new ModelNode( "Folder", source.Name + "_folder", new Kv3ObjectValue() );
		foreach ( var clip in clips ) folder.Add( clip );
		var taken = model.Document.Replace( source, [sequence, folder] );
		if ( taken is not null ) throw new CompileException( $"It makes an animation called \"{taken}\", which there already is" );
	}

	static ModelNode Make( string kind, string name, params ReadOnlySpan<(string Key, Kv3Value Value)> values )
	{
		var data = new Kv3ObjectValue();
		foreach ( var (key, value) in values ) data.Add( key, value );
		return new( kind, name, data );
	}

	/// <summary>Part of the file as an animation of its own.</summary>
	ModelNode Clip( string name, string weights, int start, int end )
	{
		var clip = Make( "AnimFile", name, ("source_filename", source.Data.GetString( "source_filename" )), ("start_frame", start), ("end_frame", end), ("weight_list_name", weights) );
		clips.Add( clip );
		return clip;
	}

	ModelNode HiddenClip( string name, string weights, int start, int end, bool loop = false )
	{
		var clip = Clip( name, weights, start, end );
		clip.Set( "hidden", true );
		if ( !loop ) return clip;
		clip.Set( "looping", true );
		clip.Set( "framerate", (float)source.Data.GetInt( "loop_fps", 15 ) );
		if ( source.Data.GetBool( "auto_cycle", true ) ) clip.Add( Make( "AnimCycleOverride", "", ("cycle_type", "Auto Cycle") ) );
		return clip;
	}

	static void Subtract( ModelNode clip, ModelNode from ) => clip.Add( Make( "AnimSubtract", "", ("anim_name", from.Name), ("frame", 0) ) );

	static void Ease( ModelNode clip ) => clip.Add( Make( "AnimLinearDelta", "", ("spline", true) ) );

	static void SmoothLoop( ModelNode clip ) => clip.Add( Make( "AnimSmoothLoop", "", ("frames_from_start", 2), ("frames_from_end", 2) ) );

	static void Layer( ModelNode sequence, ModelNode clip, int start, int peak, int tail, int end, bool ease = false, bool crossFade = false ) =>
		sequence.Add( Make( "AnimBlendLayer", "", ("anim_name", clip.Name), ("start_frame", start), ("peak_frame", peak), ("tail_frame", tail), ("end_frame", end), ("spline", ease), ("xfade", crossFade) ) );

	static void Hold( ModelNode sequence, string chain ) => sequence.Add( Make( "AnimIkLockLocal", "", ("ik_chain_name", chain) ) );

	/// <summary>The sequence everything is layered on, and the file's last frame.</summary>
	(ModelNode Sequence, int Last) Sequence()
	{
		var last = source.Data.GetInt( "last_frame", -1 );
		var count = last;
		if ( last < 0 )
		{
			count = files.Read( source.Data.GetString( "source_filename" ) ).Animations.FirstOrDefault()?.FrameCount ?? 1;
			last = count - 1;
		}
		return (Make( "EmptyAnim", source.Name, ("frame_count", count) ), last);
	}

	int Frame( string key ) => source.Data.GetInt( key, -1 );

	ModelNode Gesture()
	{
		var (sequence, last) = Sequence();
		var (enter, loop, loopEnd, leave) = (Frame( "in_frame" ), Frame( "loop_start_frame" ), Frame( "loop_end_frame" ), Frame( "out_frame" ));
		var accent = Frame( "accent_frame" ) is >= 0 and var frame ? frame : enter + (loop - enter) / 2;
		var (kind, noOutro) = (source.Data.GetString( "gesture_type" ), source.Data.GetBool( "ignore_outro" ));
		var (arms, body, head) = kind switch
		{
			"Left" => ("gesture_leftarmonly", "gesture_fullbodyleftarm", ""),
			"Right" => ("gesture_rightarmonly", "gesture_fullbodyrightarm", ""),
			"Head" => ("", "", "gesture_head"),
			_ => ("gesture_arms_only", "gesture_fullbody", ""),
		};

		ModelNode Pose( string part, string weights, int start, int end, bool looping = false ) => HiddenClip( source.Name + part, weights, start, end, looping );

		if ( kind == "Head" )
		{
			var zero = Pose( "_zero", "", 0, 0 );
			Layer( sequence, Added( "_inDelta", head, 0, loop ), 0, 0, loop, loop );
			Layer( sequence, From( zero, "_loopDelta", head, loop, loopEnd, true ), 0, loop, loopEnd, noOutro ? last : leave, ease: true );
			if ( !noOutro ) Layer( sequence, Added( "_outDelta", head, leave, last ), leave, leave, loopEnd, last );
		}
		else if ( noOutro )
		{
			var zero = Pose( "_zero", SpineOnly, 0, 0 );
			Layer( sequence, Pose( "_inFrameArms", arms, enter, enter ), 0, enter, enter, loop, ease: true, crossFade: true );
			Layer( sequence, From( zero, "_InFrameSpine", SpineOnly, enter, enter ), 0, enter, enter, loop, ease: true );
			Layer( sequence, Pose( "_loopArms", arms, loop, loopEnd, true ), enter, loop, loopEnd, last, ease: true );
			Layer( sequence, From( zero, "_loopSpine", SpineOnly, loop, loopEnd, true ), enter, loop, loopEnd, last, ease: true );
			Layer( sequence, Added( "_inDelta", body, 0, enter ), 0, 0, enter, enter );
		}
		else
		{
			var zero = Pose( "_zero", SpineOnly, 0, 0 );
			Layer( sequence, Pose( "_inFrameArms", arms, enter, enter ), 0, enter, enter, loop, ease: true, crossFade: true );
			Layer( sequence, From( zero, "_InFrameSpine", SpineOnly, enter, enter ), 0, enter, enter, loop, ease: true );
			Layer( sequence, Pose( "_loopFrameArms", arms, loop, loop ), enter, loop, loopEnd, leave, ease: true, crossFade: true );
			Layer( sequence, From( zero, "_loopFrameSpine", SpineOnly, loop, loop ), enter, loop, loopEnd, leave, ease: true );
			Layer( sequence, Pose( "_outFrameArms", arms, leave, leave ), loopEnd, leave, leave, last, ease: true );
			Layer( sequence, From( zero, "_outFrameSpine", SpineOnly, leave, leave ), loopEnd, leave, leave, last, ease: true );
			Layer( sequence, Added( "_inDelta", body, 0, enter ), 0, 0, enter, enter );
			Layer( sequence, Added( "_inLoopDelta", body, enter, loop ), enter, enter, loop, loop );
			Layer( sequence, Added( "_loopDelta", body, loop, loopEnd, true ), enter, loop, loopEnd, leave, ease: true );
			Layer( sequence, Added( "_outLoopDelta", body, loopEnd, leave ), loopEnd, loopEnd, leave, leave );
			Layer( sequence, Added( "_outDelta", body, leave, last ), leave, leave, last, last );
		}
		Layer( sequence, Added( "_accent", body, accent, loop ), enter, enter, loop, loop );
		Hold( sequence, LeftLeg );
		Hold( sequence, RightLeg );
		sequence.Add( Make( "FaceposerKeys", "", ("key_type", "gesture"), ("entry", enter), ("accent", accent), ("start_loop", loop), ("end_loop", loopEnd), ("exit", leave), ("thumbnail_frame", accent) ) );
		return sequence;

		// What's different from the file's first frame
		ModelNode From( ModelNode zero, string part, string weights, int start, int end, bool looping = false )
		{
			var clip = Pose( part + "_delta", weights, start, end, looping );
			clip.Set( "delta", true );
			Subtract( clip, zero );
			return clip;
		}

		// How it moves other than straight from its first frame to its last
		ModelNode Added( string part, string weights, int start, int end, bool looping = false )
		{
			var clip = Pose( part + "_spline_delta", weights, start, end, looping );
			clip.Set( "delta", true );
			if ( end > 2 ) Ease( clip );
			if ( looping && end > 4 ) SmoothLoop( clip );
			return clip;
		}
	}

	ModelNode Posture()
	{
		var (sequence, last) = Sequence();
		var (loop, loopEnd) = (Frame( "loop_start_frame" ), Frame( "loop_end_frame" ));
		var weights = source.Data.GetBool( "with_hands", true ) ? "" : "posture_nohands";

		var enter = Added( "_in", 0, loop );
		var hold = HiddenClip( $"@{source.Name}_loop", "", loop, loopEnd, true );
		if ( source.Data.GetBool( "additive" ) )
		{
			hold.Set( "delta", true );
			Subtract( hold, HiddenClip( $"@{hold.Name}_zero", "", 0, 0 ) );
		}
		if ( loopEnd > 4 ) SmoothLoop( hold );
		var leave = Added( "_out", loopEnd, last );

		Layer( sequence, hold, 0, loop, loopEnd, last, ease: true );
		Layer( sequence, enter, 0, 0, loop, loop );
		Layer( sequence, leave, loopEnd, loopEnd, last, last );
		if ( source.Data.GetBool( "lock_left_foot" ) ) Hold( sequence, LeftLeg );
		if ( source.Data.GetBool( "lock_right_foot" ) ) Hold( sequence, RightLeg );
		sequence.Add( Make( "FaceposerKeys", "", ("key_type", "posture"), ("entry", Frame( "apex_frame" )), ("start_loop", loop), ("end_loop", loopEnd), ("thumbnail_frame", loop) ) );
		return sequence;

		ModelNode Added( string part, int start, int end )
		{
			var clip = HiddenClip( $"@{source.Name}{part}_spline_delta", weights, start, end );
			clip.Set( "delta", true );
			Ease( clip );
			return clip;
		}
	}

	/// <summary>
	/// The frames are three rows of poses from the bottom right to the top left, or from the left if they go from right to
	/// left. The one in the middle is what the others are different from, and there can be one for straight up.
	/// </summary>
	ModelNode Blend()
	{
		const int Middle = 4, Up = 10;
		var weights = source.Data.GetString( "weight_list_name" );
		var (hasUp, reversed) = (source.Data.GetBool( "has_up_frame" ), source.Data.GetBool( "right_to_left" ));

		var zero = Clip( $"@{source.Name}_zero", weights, Middle, Middle );
		var poses = new string[9];
		for ( var i = poses.Length - 1; i >= 0; i-- ) poses[i] = Pose( i.ToString(), i );
		var rows = new List<string[]>();
		if ( hasUp ) rows.Add( [.. Enumerable.Repeat( Pose( "up", Up ), 3 )] );
		for ( var i = 8; i > 0; i -= 3 ) rows.Add( reversed ? [poses[i - 2], poses[i - 1], poses[i]] : [poses[i], poses[i - 1], poses[i - 2]] );

		var (rowName, rowRange) = Parameter( "vertical_pose_param_name" );
		var (columnName, columnRange) = Parameter( "horizontal_pose_param_name" );
		var blend = Make( "2DBlend", source.Name,
			("row_pose_param_name", rowName),
			("row_weight_list", Kv3Format.List( Enumerable.Range( 0, rows.Count ), i => rowRange.x + (rowRange.y - rowRange.x) * i / (rows.Count - 1) )),
			("col_pose_param_name", columnName),
			("col_weight_list", Kv3Format.List( Enumerable.Range( 0, 3 ), i => columnRange.x + (columnRange.y - columnRange.x) * i / 2 )),
			("blend_anim_list", Kv3Format.List( rows, x => Kv3Format.List( x, y => y ) )),
			("delta", true),
			("weight_list_name", weights) );
		if ( source.Data.GetBool( "auto_layer" ) ) blend.Add( Make( "AnimAutoLayer", "" ) );
		return blend;

		string Pose( string part, int frame )
		{
			var clip = Clip( $"@{source.Name}_{part}", weights, frame, frame );
			Subtract( clip, zero );
			return clip.Name;
		}

		(string Name, Vector2 Range) Parameter( string key )
		{
			var name = source.Data.GetString( key );
			var node = model.Document.In( "PoseParamList", "PoseParam" ).FirstOrDefault( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) )
				?? throw new CompileException( $"There's no pose parameter called \"{name}\"" );
			return (name, new( node.Data.GetFloat( "poseparam_min" ), node.Data.GetFloat( "poseparam_max", 1 ) ));
		}
	}
}
