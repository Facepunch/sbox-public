namespace Sandbox.AssetCompiler.Animation;

/// <summary>One of a model's clips on its way to being compiled.</summary>
/// <param name="name">What its animation is called.</param>
sealed class ModelClipBuild( ModelClip clip, string name )
{
	public const int Unknown = -1;
	public const int BeingFound = -2;

	/// <summary>Clips as long as this are packed in blocks, so playing one doesn't need all of it.</summary>
	const int BlockedFrames = 120;
	const int FramesPerBlock = 30;

	readonly List<(string Message, bool IsError)> problems = [];
	readonly List<(int Start, int End, List<AnimationSegment> Segments)> blocks = [];
	List<MotionSegment> moves = [];
	MotionExtraction motion;
	Vector3[] mins, maxs;
	int framesPerBlock, morphCount;
	float framesPerSecond;

	public ModelClip Clip { get; } = clip;

	public string Name { get; } = name;

	/// <summary>How many others have to be done before it.</summary>
	public int Level { get; set; } = Unknown;

	/// <summary>Another clip is made from it.</summary>
	public bool IsUsed { get; set; }

	/// <summary>Null before it's read, and once nothing needs it any more.</summary>
	public AnimationTracks Tracks { get; set; }

	public int FrameCount { get; private set; }

	/// <summary>The steps of each of the model's feet.</summary>
	public Kv3Value FootMotion { get; private set; } = new Kv3ArrayValue();

	/// <summary>Names of the clips that have to be done first.</summary>
	public IEnumerable<string> MadeFrom
	{
		get
		{
			if ( Clip is CrossfadeAnimation fade ) return [fade.From, fade.To, .. Steps()];
			return Steps();

			IEnumerable<string> Steps() => Clip.Steps.Select( x => x switch
			{
				AlignStep align => align.To,

				// Subtracting a frame of its own uses it as it is by then
				SubtractStep subtract when !IsThis( subtract.Animation ) => subtract.Animation,
				_ => null,
			} ).Where( x => x is not null );
		}
	}

	bool IsThis( string animation ) => Clip.Name.Equals( animation, StringComparison.OrdinalIgnoreCase ) || Name.Equals( animation, StringComparison.OrdinalIgnoreCase );

	public void Warning( string message ) => problems.Add( (message, false) );

	public void Error( string message ) => problems.Add( (message, true) );

	public List<(string Message, bool IsError)> TakeProblems()
	{
		List<(string, bool)> taken = [.. problems];
		problems.Clear();
		return taken;
	}

	/// <summary>Does everything the document says to the clip.</summary>
	/// <param name="find">Finds another clip by name. Those it's made from are done.</param>
	public void Process( ModelAnimation model, Func<string, ModelClipBuild> find )
	{
		if ( Clip is CrossfadeAnimation fade ) Tracks = Crossfade( fade, model, find( fade.From ), find( fade.To ) );
		if ( Tracks is null ) return;
		(FrameCount, framesPerSecond, morphCount) = (Tracks.FrameCount, Tracks.FramesPerSecond, Tracks.Channels.Length);

		if ( Clip.OrderedSteps )
		{
			foreach ( var step in Clip.Steps ) Do( step, model, find );
		}
		else
		{
			foreach ( var step in Clip.Steps.Where( x => !x.IsLate && x is not ExtractMotionStep ) ) Do( step, model, find );
			foreach ( var step in Clip.Steps.OfType<ExtractMotionStep>() ) Do( step, model, find );
			foreach ( var step in Clip.Steps.Where( x => x.IsLate ) ) Do( step, model, find );
		}

		IkDrivers.Write( this, model, moves );
		if ( model.Feet.Count > 0 ) FootMotion = Kv3Format.List( model.Feet.Select( ( x, i ) => FootMotionFinder.Find( this, model, moves, x, i ) ), x => x );
		FindBounds();
	}

	void Do( ClipStep step, ModelAnimation model, Func<string, ModelClipBuild> find )
	{
		switch ( step )
		{
			case AlignStep align:
				var to = find( align.To )?.Tracks;
				var bone = string.IsNullOrEmpty( align.Bone ) ? Math.Min( 0, model.Skeleton.Count - 1 ) : model.Skeleton.Find( align.Bone );
				if ( to is null ) Warning( $"It isn't aligned, because the animation for that, \"{align.To}\", isn't in the model" );
				else if ( bone < 0 ) Warning( $"It isn't aligned, because the bone for that, \"{align.Bone}\", isn't in the model" );
				else Tracks.AlignTo( to, bone, align.Frame.In( FrameCount ), align.ToFrame.In( to.FrameCount ), align.Axes );
				break;

			case OffsetStep offset:
				Tracks.MoveRoots( new BoneTransform( offset.Move, BoneMath.FromEuler( offset.Turn * (MathF.PI / 180) ) ) );
				break;

			case StartLoopStep start:
				Tracks.StartLoopAt( start.Frame );
				break;

			case LinearDeltaStep delta:
				if ( FrameCount <= 1 ) Warning( "One frame can't be a linear delta" );
				Tracks.SubtractSteadyMotion( delta.Ease );
				break;

			case ExtractMotionStep extract when motion is not null:
				Warning( "Motion is only extracted once, the way the first ExtractMotion says" );
				break;

			case ExtractMotionStep extract:
				motion = extract.Motion;
				if ( string.IsNullOrEmpty( motion.Bone ) ) motion = motion with { Bone = model.DefaultRootBone };
				moves = MotionExtractor.Extract( Tracks, motion, Warning );
				break;

			case SmoothLoopStep loop:
				Tracks.SmoothLoop( Math.Max( 0, loop.FramesFromStart ), Math.Max( 0, loop.FramesFromEnd ) );
				break;

			case SubtractStep subtract:
				var from = IsThis( subtract.Animation ) ? Tracks : find( subtract.Animation )?.Tracks;
				if ( from is null )
				{
					Warning( $"Nothing is subtracted, because the animation for that, \"{subtract.Animation}\", isn't in the model" );
					break;
				}
				var frame = Math.Clamp( subtract.Frame, 0, from.FrameCount - 1 );

				// What morphs add is the same in any space, but in the model's the engine has always wanted them whole
				Tracks.SubtractPose( [.. from.Bones.Select( x => x[frame] )], subtract.ModelSpace ? null : [.. from.Channels.Select( x => x[frame] )], subtract.ModelSpace, keepSize: true );
				break;
		}
	}

	/// <summary>The end of one animation fading into the start of another.</summary>
	AnimationTracks Crossfade( CrossfadeAnimation fade, ModelAnimation model, ModelClipBuild from, ModelClipBuild to )
	{
		if ( from is null || to is null )
		{
			Error( $"The animation to fade {(from is null ? "from" : "to")}, \"{(from is null ? fade.From : fade.To)}\", isn't in the model" );
			return null;
		}

		// It has said what's wrong with it itself
		if ( from.Tracks is not { } a || to.Tracks is not { } b ) return null;

		var (end, start) = (Math.Clamp( fade.FramesFromEnd, 0, a.FrameCount ), Math.Clamp( fade.FramesFromStart, 0, b.FrameCount ));
		var count = Math.Max( end, start );
		var (before, after) = fade.Full ? (a.FrameCount - end, b.FrameCount - start) : (0, 0);
		if ( before + count + after == 0 )
		{
			Error( "There are no frames to fade" );
			return null;
		}

		// A few that are each made of the one before get very long
		if ( AnimationTracks.ProblemWith( (long)before + count + after ) is { } problem )
		{
			Error( problem );
			return null;
		}

		var tracks = new AnimationTracks( model.Skeleton, model.Morphs, before + count + after ) { FramesPerSecond = a.FramesPerSecond };
		for ( var i = 0; i < tracks.FrameCount; i++ )
		{
			var t = BoneMath.Ease( count > 1 ? Math.Clamp( (i - before) / (count - 1f), 0, 1 ) : 0 );
			var frameA = Math.Min( i - before + a.FrameCount - end, a.FrameCount - 1 );
			var frameB = Math.Clamp( i - before, 0, Math.Max( 0, start - 1 ) );
			if ( i >= before + count ) (t, frameB) = (1, i - before - count + start);
			for ( var bone = 0; bone < tracks.Bones.Length; bone++ )
				tracks.Bones[bone][i] = i < before ? a.Bones[bone][frameA] : i >= before + count ? b.Bones[bone][frameB] : BoneMath.Blend( a.Bones[bone][frameA], b.Bones[bone][frameB], t );
			for ( var channel = 0; channel < tracks.Channels.Length; channel++ )
				tracks.Channels[channel][i] = i < before ? a.Channels[channel][frameA] : float.Lerp( a.Channels[channel][frameA], b.Channels[channel][frameB], t );
		}
		return tracks;
	}

	/// <summary>How far every bone gets, for the engine to know how big the model can be.</summary>
	void FindBounds()
	{
		mins = new Vector3[Tracks.Bones.Length];
		maxs = new Vector3[Tracks.Bones.Length];
		var world = new BoneTransform[Tracks.Bones.Length];
		for ( var frame = 0; frame < FrameCount; frame++ )
		{
			for ( var bone = 0; bone < world.Length; bone++ )
			{
				var local = Tracks.Bones[bone][frame];
				world[bone] = Tracks.Skeleton.Parents[bone] is >= 0 and var parent ? world[parent] * local : local;
				var position = world[bone].Position;
				mins[bone] = frame == 0 ? position : Vector3.Min( mins[bone], position );
				maxs[bone] = frame == 0 ? position : Vector3.Max( maxs[bone], position );
				if ( !float.IsFinite( position.LengthSquared + local.Rotation.LengthSquared() + local.Scale ) )
				{
					Error( $"\"{Tracks.Skeleton.Names[bone]}\" is animated to somewhere that isn't a number, at frame {frame}" );
					return;
				}
			}
		}
		if ( Tracks.Channels.Any( x => x.Any( y => !float.IsFinite( y ) ) ) ) Error( "A morph is animated to something that isn't a number" );
	}

	public void Pack( ModelChannels channels )
	{
		if ( Tracks is null || problems.Any( x => x.IsError ) ) return;

		var last = FrameCount - 1;
		if ( FrameCount < BlockedFrames ) AddBlock( 0, last );
		else
		{
			// Each has the first frame of the next, to go between them with. The last is only that frame
			framesPerBlock = FramesPerBlock;
			for ( var i = 0; i < FrameCount / FramesPerBlock + 2; i++ ) AddBlock( Math.Min( i * FramesPerBlock, last ), Math.Min( (i + 1) * FramesPerBlock, last ) );
		}
		if ( !IsUsed ) Tracks = null;

		void AddBlock( int start, int end ) => blocks.Add( (start, end, channels.Pack( Tracks, start, end - start + 1, Clip.DisableCompression, Clip.EnableScale )) );
	}

	public Kv3Value ToKv3( CompileContext context, SegmentPool pool )
	{
		var isWrapped = Name != Clip.Name;
		return new Kv3ObjectValue
		{
			{ "m_name", Name },
			{
				"m_flags", new Kv3ObjectValue
				{
					{ "m_bLooping", Clip.IsLooping },
					{ "m_bAllZeros", false },
					{ "m_bHidden", Clip.IsHidden },
					{ "m_bDelta", Clip.IsDelta && !isWrapped },
					{ "m_bLegacyWorldspace", Clip.IsWorldSpace },
					{ "m_bModelDoc", true },
					{ "m_bDisableInterpolation", Clip.DisableInterpolation },
				}
			},
			{ "fps", framesPerSecond },
			{
				"m_pData", new Kv3ObjectValue
				{
					{ "m_fileName", "" },
					{ "m_nFrames", FrameCount },
					{ "m_nFramesPerBlock", framesPerBlock },
					{
						"m_frameblockArray", Kv3Format.List( blocks, x => new Kv3ObjectValue
						{
							{ "m_nStartFrame", x.Start },
							{ "m_nEndFrame", x.End },
							{ "m_segmentIndexArray", Kv3Format.List( x.Segments, y => pool.Add( y ) ) },
						} )
					},
					{
						"m_usageDifferences", new Kv3ObjectValue
						{
							{ "m_boneArray", new Kv3ArrayValue() },
							{ "m_morphArray", new Kv3ArrayValue() },
							{ "m_userArray", new Kv3ArrayValue() },
							{ "m_bHasRotationBitArray", AllOf( mins.Length ) },
							{ "m_bHasMovementBitArray", AllOf( mins.Length ) },
							{ "m_bHasMorphBitArray", AllOf( morphCount ) },
							{ "m_bHasUserBitArray", new Kv3ArrayValue() },
						}
					},
				}
			},
			{ "m_movementArray", Kv3Format.List( moves, MoveToKv3 ) },
			{ "m_eventArray", Kv3Format.List( Clip.Events, x => EventToKv3( context, x ) ) },
			{ "m_activityArray", isWrapped ? new Kv3ArrayValue() : SequenceGroup.Activities( Clip ) },
			{ "m_hierarchyArray", Kv3Format.List( Clip.Reparents.Where( x => !string.IsNullOrEmpty( x.Bone ) ), x => ReparentToKv3( context, x ) ) },
			{ "framestalltime", 0f },
			{ "m_vecRootMin", Kv3Format.Vector( mins.FirstOrDefault() ) },
			{ "m_vecRootMax", Kv3Format.Vector( maxs.FirstOrDefault() ) },
			{ "m_vecBoneWorldMin", Kv3Format.List( mins, Kv3Format.Vector ) },
			{ "m_vecBoneWorldMax", Kv3Format.List( maxs, Kv3Format.Vector ) },
			{ "m_sequenceParams", new Kv3ObjectValue { { "m_flFadeInTime", Clip.FadeInTime }, { "m_flFadeOutTime", Clip.FadeOutTime } } },
		};
	}

	Kv3Value MoveToKv3( MotionSegment move )
	{
		const int X = 0x40, Y = 0x80, Z = 0x100, RotationX = 0x200, RotationY = 0x400, RotationZ = 0x800, Linear = 0x1000, Quadratic = 0x2000;
		var flags = (motion.Linear ? Linear : 0) | (motion.Quadratic ? Quadratic : 0);
		foreach ( var (axis, flag) in (ReadOnlySpan<(MotionAxes, int)>)[(MotionAxes.X, X), (MotionAxes.Y, Y), (MotionAxes.Z, Z), (MotionAxes.RotationX, RotationX), (MotionAxes.RotationY, RotationY), (MotionAxes.RotationZ, RotationZ)] )
		{
			if ( move.Axes.HasFlag( axis ) ) flags |= flag;
		}
		return new Kv3ObjectValue
		{
			{ "endframe", move.EndFrame },
			{ "motionflags", flags },
			{ "v0", move.StartSpeed },
			{ "v1", move.EndSpeed },
			{ "angle", move.Yaw },
			{ "vector", Kv3Format.Vector( move.Direction ) },
			{ "position", Kv3Format.Vector( move.Position ) },
		};
	}

	Kv3Value EventToKv3( CompileContext context, ModelEvent item )
	{
		if ( item.Frame < 0 || item.Frame >= FrameCount ) context.Warning( $"The event {item.Class} is on frame {item.Frame}, and there are only {FrameCount}", Clip.Name );
		return new Kv3ObjectValue
		{
			{ "m_nFrame", item.Frame },
			{ "m_flCycle", FrameCount > 1 ? item.Frame / (float)(FrameCount - 1) : 0 },
			{ "m_EventData", item.Keys?.Clone() ?? Kv3NullValue.Instance },
			{ "m_sOptions", "" },
			{ "m_sEventName", item.Class },
		};
	}

	Kv3Value ReparentToKv3( CompileContext context, ModelReparent item )
	{
		var last = FrameCount - 1;
		int Late( int frame ) => frame < 0 ? last : Math.Min( frame, last );
		var (start, peak, tail, end) = (Math.Max( 0, item.StartFrame ), Math.Max( 0, item.PeakFrame ), Late( item.TailFrame ), Late( item.EndFrame ));
		if ( start > peak || peak > tail || tail > end )
			context.Warning( $"\"{item.Bone}\" follows \"{item.Parent}\" over frames that aren't in order: {start}, {peak}, {tail}, {end}", Clip.Name );
		return new Kv3ObjectValue
		{
			{ "m_sBone", item.Bone },
			{ "m_sNewParent", item.Parent },
			{ "m_nStartFrame", start },
			{ "m_nPeakFrame", peak },
			{ "m_nTailFrame", tail },
			{ "m_nEndFrame", end },
		};
	}

	/// <summary>A list of bytes as long as there are bits, all set, with the bits in the first of the bytes. That's how the engine has it.</summary>
	static Kv3Value AllOf( int count ) => Kv3Format.List( Enumerable.Range( 0, count ), x => (1 << Math.Clamp( count - x * 8, 0, 8 )) - 1 );
}
