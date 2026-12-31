using System.Numerics;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Finds the steps a foot takes in a clip: when it stands and when it's in the air, and how it goes from where it stood to
/// where it stands next. The engine moves feet along these when it changes how far or where a character walks.
/// </summary>
sealed class FootMotionFinder
{
	/// <summary>A foot that goes up less than this never leaves the ground.</summary>
	const float LeastLift = 0.1f;

	/// <summary>A step that goes less than this is on the spot.</summary>
	const float LeastStride = 0.5f;

	readonly ModelClipBuild clip;
	readonly IReadOnlyList<MotionSegment> moves;
	readonly FootTolerance tolerance;
	readonly bool isLooping;
	readonly int last;
	readonly string name;

	/// <summary>Where the foot is at each frame, in the model's space.</summary>
	readonly Sole[] soles;

	/// <summary>Where the character is at each frame of the clip, the first time through and the next.</summary>
	readonly Walk[][] walks;

	/// <summary>
	/// Two points on the bottom of a foot. <paramref name="Base"/> is the toe on the ground, and <paramref name="Direction"/>
	/// is along the ground from the heel to the toe, as long as the foot.
	/// </summary>
	readonly record struct Sole( Vector3 Toe, Vector3 Heel, Vector3 Base, Vector3 Direction )
	{
		public static Sole At( in BoneTransform ankle, ModelFoot foot )
		{
			var toe = ankle.Position + BoneTransform.Rotate( ankle.Rotation, foot.BallOffset * ankle.Scale );
			var heel = ankle.Position + BoneTransform.Rotate( ankle.Rotation, foot.HeelOffset * ankle.Scale );
			var direction = (toe - heel).WithZ( 0 ).Normal * (toe - heel).Length;

			// The other way when the foot is upside down
			var toHeel = heel - toe;
			if ( Vector3.Cross( toHeel, Vector3.Cross( ankle.Position - toe, toHeel ) ).z < 0 ) direction = -direction;
			return new( toe, heel, toe.WithZ( MathF.Min( toe.z, heel.z ) ), direction );
		}

		public float Heading => HeadingOf( Direction );

		/// <summary>How near to straight up or down it points, from 0 to 1.</summary>
		public float Steepness => MathF.Abs( (Toe - Heel).Normal.z );
	}

	/// <summary>Where a character is and which way it faces, in degrees. Turning more than once around adds up.</summary>
	readonly record struct Walk( Vector3 Position, float Yaw )
	{
		static Vector3 Turn( Vector3 point, float yaw )
		{
			var (sin, cos) = MathF.SinCos( yaw.DegreeToRadian() );
			return new( point.x * cos - point.y * sin, point.x * sin + point.y * cos, point.z );
		}

		public Vector3 ToWorld( Vector3 point ) => Turn( point, Yaw ) + Position;

		public Vector3 ToLocal( Vector3 point ) => Turn( point - Position, -Yaw );

		/// <summary>The way from here to there, as seen from here.</summary>
		public Walk To( Walk other ) => new( ToLocal( other.Position ), other.Yaw - Yaw );
	}

	/// <summary>
	/// One step, from standing on the ground to standing on it again. The last four are parts of the step's time: when some
	/// of the foot leaves the ground, all of it has, some of it is back, and all of it is. They're -1 if it never does.
	/// </summary>
	sealed class Stride( int start )
	{
		public int Start { get; } = start;
		public int[] Frames;
		public Vector3 Stance, Middle, ToStart;
		public float Heading, Extent;
		public float Lift = -1, Off = -1, Strike = -1, Land = -1;

		/// <summary>
		/// At each frame of the step, how much of the way it has gone, how far it is from there, and how much it's turned from
		/// going evenly from one direction to the next.
		/// </summary>
		public (Vector3 Offset, float Turn, float Progress)[] Path = [(default, 0, 1)];
	}

	enum Phase
	{
		Moving,
		Still,
		Lifting,
		Landing,

		/// <summary>Still for one frame.</summary>
		Touching,
	}

	/// <summary>The motion of one of the model's feet in a clip.</summary>
	public static Kv3Value Find( ModelClipBuild clip, ModelAnimation model, IReadOnlyList<MotionSegment> moves, ModelFoot foot, int index )
	{
		var name = string.IsNullOrEmpty( foot.Name ) ? $"UnnamedFoot_{index}" : foot.Name;
		var isAdditive = clip.Clip.Steps.Any( x => x is SubtractStep { ModelSpace: false } );
		var ankle = model.Skeleton.Find( foot.AnkleBone );
		if ( ankle < 0 && !isAdditive ) clip.Warning( $"The ankle of \"{name}\", \"{foot.AnkleBone}\", isn't in the model" );

		List<Stride> strides = [new( 0 ) { Lift = 0, Off = 0, Strike = 0, Land = 0, Path = [default] }];
		if ( !isAdditive && ankle >= 0 )
		{
			var pose = PoseOf( model.Skeleton, ankle );
			if ( foot.Level ) foot = Level( foot, pose );
			strides = new FootMotionFinder( clip, model, moves, foot, ankle, name ).Find( Sole.At( pose, foot ).Base );
		}
		var lastFrame = isAdditive || strides[0].Frames is null ? 0 : clip.FrameCount - 1;
		return new Kv3ObjectValue
		{
			{ "m_strides", Kv3Format.List( strides, x => ToKv3( x, lastFrame ) ) },
			{ "m_name", name },
			{ "m_bAdditive", isAdditive },
		};
	}

	static BoneTransform PoseOf( AnimationSkeleton skeleton, int ankle )
	{
		var world = skeleton.Pose[ankle];
		for ( var bone = skeleton.Parents[ankle]; bone >= 0; bone = skeleton.Parents[bone] ) world = skeleton.Pose[bone] * world;
		return world;
	}

	/// <summary>Puts both points of the foot as high as each other, halfway.</summary>
	static ModelFoot Level( ModelFoot foot, in BoneTransform ankle )
	{
		var apart = BoneTransform.Rotate( ankle.Rotation, foot.BallOffset - foot.HeelOffset ).z;
		var half = BoneTransform.Rotate( Quaternion.Conjugate( ankle.Rotation ), new( 0, 0, apart / 2 ) );
		return foot with { BallOffset = foot.BallOffset - half, HeelOffset = foot.HeelOffset + half };
	}

	/// <param name="lastFrame">The clip's last, or 0 when the foot takes no steps in it.</param>
	static Kv3Value ToKv3( Stride stride, int lastFrame )
	{
		static Kv3Value Cycle( float value ) => new Kv3ObjectValue { { "m_flCycle", value } };
		return new Kv3ObjectValue
		{
			{
				"m_definition", new Kv3ObjectValue
				{
					{ "m_vStancePositionMS", Kv3Format.Vector( stride.Stance ) },
					{ "m_vMidpointPositionMS", Kv3Format.Vector( stride.Middle ) },
					{ "m_flStanceDirectionMS", stride.Heading },
					{ "m_vToStrideStartPos", Kv3Format.Vector( stride.ToStart ) },
					{ "m_flMaxExtent", stride.Extent },
					{ "m_stanceCycle", Cycle( lastFrame > 0 ? stride.Start / (float)lastFrame : -1 ) },
					{ "m_footLiftCycle", Cycle( stride.Lift ) },
					{ "m_footOffCycle", Cycle( stride.Off ) },
					{ "m_footStrikeCycle", Cycle( stride.Strike ) },
					{ "m_footLandCycle", Cycle( stride.Land ) },
				}
			},
			{
				"m_trajectories", new Kv3ObjectValue
				{
					{
						"m_trajectories", Kv3Format.List( stride.Path, x => new Kv3ObjectValue
						{
							{ "m_vOffset", Kv3Format.Vector( x.Offset ) },
							{ "m_flRotationOffset", x.Turn },
							{ "m_flProgression", x.Progress },
						} )
					},
				}
			},
		};
	}

	static float HeadingOf( Vector3 direction ) => direction.WithZ( 0 ).Length < 0.001f ? 0 : MathF.Atan2( direction.y, direction.x ).RadianToDegree();

	readonly ModelFootOverride given;

	FootMotionFinder( ModelClipBuild clip, ModelAnimation model, IReadOnlyList<MotionSegment> moves, ModelFoot foot, int ankle, string name )
	{
		this.clip = clip;
		this.moves = moves;
		this.name = name;
		isLooping = clip.Clip.IsLooping;
		last = clip.FrameCount - 1;
		given = clip.Clip.FootOverrides.FirstOrDefault( x => x.Foot == name );
		tolerance = given?.Tolerance ?? model.FootTolerance;

		// Nothing is ever perfectly still
		tolerance = tolerance with { Movement = tolerance.Movement > 0 ? tolerance.Movement : 0.001f, Height = tolerance.Height > 0 ? tolerance.Height : 0.001f };
		soles = [.. Enumerable.Range( 0, clip.FrameCount ).Select( x => Sole.At( clip.Tracks.WorldAt( ankle, x ), foot ) )];
		walks = [[.. Enumerable.Range( 0, clip.FrameCount ).Select( x => WalkAt( x, 0 ) )], [.. Enumerable.Range( 0, clip.FrameCount ).Select( x => WalkAt( x, 1 ) )]];
	}

	Walk WalkAt( float frame, int loop )
	{
		if ( moves.Count == 0 ) return default;
		var (position, yaw) = MotionExtractor.At( moves, frame );
		var walk = new Walk( position, yaw );
		if ( loop == 0 ) return walk;
		return new( new Walk( moves[^1].Position, moves[^1].Yaw ).ToWorld( position ), yaw + moves[^1].Yaw );
	}

	/// <summary>Where the character is some frames into the clip, which can be into the next time around.</summary>
	Walk WalkAfter( int frame ) => frame > last ? walks[1][frame - last] : walks[0][frame];

	/// <param name="pose">Where the foot stands in the skeleton's pose.</param>
	List<Stride> Find( Vector3 pose )
	{
		float DistanceFromPose( int frame ) => (soles[frame].Base - pose).WithZ( 0 ).Length;

		var lowest = soles.Min( x => MathF.Min( x.Toe.z, x.Heel.z ) );
		var highest = soles.Max( x => MathF.Max( x.Toe.z, x.Heel.z ) );
		var steps = last < 1 || highest - lowest <= LeastLift ? [] : given?.Cycles is { Count: > 0 } ? GivenSteps() : FindSteps( lowest, highest );
		if ( steps.Count == 0 )
		{
			var toe = soles[0].Toe;
			return [new( 0 ) { Stance = toe, Middle = toe, Heading = HeadingOf( toe - soles[0].Heel ), Extent = DistanceFromPose( 0 ) }];
		}

		foreach ( var stride in steps )
		{
			stride.Stance = soles[stride.Start].Base;
			stride.Heading = soles[stride.Start].Heading;
			stride.Extent = stride.Frames.Max( DistanceFromPose );
		}
		for ( var i = 0; i < steps.Count; i++ )
		{
			FindPath( steps[i], steps[(i + 1) % steps.Count] );
			steps[i].Middle = MiddleOf( steps[i] );
			if ( tolerance.Sanitize ) Sanitize( steps[i] );
		}
		return steps;
	}

	/// <summary>
	/// The frames from one until another, going around the end of the clip to get there. The clip's first frame is its last
	/// one again, so it isn't one of them then.
	/// </summary>
	int[] FramesBetween( int start, int end )
	{
		if ( end > start ) return [.. Enumerable.Range( start, end - start + 1 )];
		return [.. Enumerable.Range( start, last - start + 1 ), .. Enumerable.Range( 1, end )];
	}

	void SetFrames( List<Stride> steps )
	{
		for ( var i = 0; i < steps.Count; i++ ) steps[i].Frames = FramesBetween( steps[i].Start, steps[(i + 1) % steps.Count].Start );
	}

	/// <summary>The steps an artist gave, when they aren't found well.</summary>
	List<Stride> GivenSteps()
	{
		var cycles = given.Cycles.OrderBy( x => x.Start ).ToArray();
		foreach ( var cycle in cycles )
		{
			foreach ( var (part, frame) in (ReadOnlySpan<(string, int)>)[("starts", cycle.Start), ("lifts its toe", cycle.ToeLift), ("lands its toe", cycle.ToeLand), ("lifts its heel", cycle.HeelLift), ("lands its heel", cycle.HeelLand)] )
			{
				if ( frame >= 0 && frame <= last ) continue;
				clip.Error( $"A step of \"{name}\" {part} on frame {frame}, and the animation has {last + 1}" );
				return [];
			}
		}

		List<Stride> steps = [.. cycles.Select( x => new Stride( x.Start ) )];
		SetFrames( steps );
		for ( var i = 0; i < steps.Count; i++ )
		{
			var (stride, cycle) = (steps[i], cycles[i]);
			int After( int frame ) => frame < cycle.Start ? frame - cycle.Start + last + 1 : frame - cycle.Start;
			SetTimes( stride, After( cycle.ToeLift ), After( cycle.ToeLand ), After( cycle.HeelLift ), After( cycle.HeelLand ) );
			if ( stride.Lift <= stride.Off && stride.Off <= stride.Strike && stride.Strike <= stride.Land ) continue;
			clip.Error( $"The step \"{name}\" starts on frame {cycle.Start} lifts and lands in the wrong order" );
			return [];
		}
		return steps;
	}

	static void SetTimes( Stride stride, int toeLift, int toeLand, int heelLift, int heelLand )
	{
		if ( toeLift < 0 || toeLand < 0 || heelLift < 0 || heelLand < 0 ) return;
		var length = MathF.Max( stride.Frames.Length - 1, 1 );
		stride.Lift = Math.Min( toeLift, heelLift ) / length;
		stride.Off = Math.Max( toeLift, heelLift ) / length;
		stride.Strike = Math.Min( toeLand, heelLand ) / length;
		stride.Land = Math.Max( toeLand, heelLand ) / length;

		// A foot that turns on the spot can have its toe down before its heel is up. What's between is the nearest to being off
		if ( stride.Off > stride.Strike ) (stride.Off, stride.Strike) = (stride.Strike, stride.Off);
	}

	List<Stride> FindSteps( float lowest, float highest )
	{
		var phases = PhasesOf( [.. soles.Select( x => x.Base )], null );
		var toes = PhasesOf( [.. soles.Select( x => x.Toe )], phases );
		var heels = PhasesOf( [.. soles.Select( x => x.Heel )], phases );

		List<Stride> steps = [.. FindStances( phases, lowest, highest ).Concat( given?.Inserted?.Where( x => x >= 0 && x <= last ) ?? [] ).Distinct().Order().Select( x => new Stride( x ) )];
		SetFrames( steps );
		foreach ( var stride in steps )
		{
			SetTimes( stride, Lift( toes ), Land( toes ), Lift( heels ), Land( heels ) );

			// Already in the air when the step starts, or still when it ends
			int Lift( Phase[] of ) => of[stride.Frames[0]] is Phase.Moving or Phase.Touching ? 0 : Array.FindIndex( stride.Frames, x => of[x] == Phase.Lifting );
			int Land( Phase[] of ) => of[stride.Frames[^1]] is Phase.Moving or Phase.Touching ? stride.Frames.Length - 1 : Array.FindLastIndex( stride.Frames, x => of[x] == Phase.Landing );

			// It can land before it lifts when it goes over the ground without leaving it. That's all in the order it happens
			Span<float> times = [stride.Lift, stride.Off, stride.Strike, stride.Land];
			times.Sort();
			(stride.Lift, stride.Off, stride.Strike, stride.Land) = (times[0], times[1], times[2], times[3]);
		}
		return steps;
	}

	/// <summary>What a point of the foot is doing at each frame.</summary>
	/// <param name="whole">What the whole foot is doing. Part of it is only still when all of it is.</param>
	Phase[] PhasesOf( Vector3[] points, Phase[] whole )
	{
		var ground = points.Min( x => x.z );
		var still = new bool[points.Length];
		for ( var i = 0; i < points.Length; i++ )
		{
			var (frame, same, before, after) = Around( i );
			var movement = MathF.Min( Distance( before, same ), Distance( frame, after ) );
			still[i] = (whole is null || whole[i] == Phase.Still) && movement / tolerance.Movement + (points[frame].z - ground) / tolerance.Height <= 2;
		}

		var phases = new Phase[points.Length];
		for ( var i = 0; i < points.Length; i++ )
		{
			var (_, _, before, after) = Around( i );
			phases[i] = !still[i] ? Phase.Moving : (still[before], still[after]) switch
			{
				(false, false ) => Phase.Touching,
				(true, false ) => Phase.Lifting,
				(false, true ) => Phase.Landing,
				_ => Phase.Still,
			};
		}
		return phases;

		// How far it goes in the world. An earlier frame is the next time around
		float Distance( int from, int to ) => (walks[to < from ? 1 : 0][to].ToWorld( points[to] ) - walks[0][from].ToWorld( points[from] )).Length;

		// The first and last frame of a loop are the same one, so each is also the other
		(int Frame, int Same, int Before, int After) Around( int i )
		{
			if ( !isLooping ) return (i, i, Math.Max( i - 1, 0 ), Math.Min( i + 1, last ));
			var (frame, same) = (i == last ? 0 : i, i == 0 ? last : i);
			return (frame, same, same - 1, frame + 1);
		}
	}

	/// <summary>The frames where it stands most firmly, once for every time it's on the ground.</summary>
	List<int> FindStances( Phase[] phases, float lowest, float highest )
	{
		var stances = new List<int>();
		int[] frames;
		if ( !isLooping )
		{
			// The first and last frame are always the start and end of a step
			stances.Add( 0 );
			frames = FramesBetween( 1, last );
			if ( last == 1 ) frames = [1];
		}
		else
		{
			// All the way around from where it lands
			var landing = Array.FindLastIndex( phases, x => x is Phase.Landing or Phase.Touching );
			frames = landing < 0 ? [] : FramesBetween( landing, (landing + last) % (last + 1) );
		}

		for ( var i = 0; i < frames.Length; i++ )
		{
			if ( phases[frames[i]] == Phase.Touching ) stances.Add( frames[i] );
			else if ( phases[frames[i]] == Phase.Landing )
			{
				var lift = Array.FindIndex( frames, i + 1, x => phases[x] == Phase.Lifting );
				if ( lift < 0 ) continue;
				stances.Add( FirmestIn( FramesBetween( frames[i], frames[lift] ), lowest, highest ) );
				i = lift;
			}
		}
		if ( !isLooping ) stances.Add( last );
		return stances;
	}

	/// <summary>The frame the foot is lowest at, and nearest to the middle of where it goes under the character.</summary>
	int FirmestIn( int[] frames, float lowest, float highest )
	{
		Vector2 At( int frame ) => new( soles[frame].Base.x, soles[frame].Base.y );

		var middle = Vector2.Zero;
		foreach ( var frame in frames ) middle += At( frame ) / frames.Length;
		var oneEnd = frames.Select( At ).MaxBy( x => (x - middle).Length );
		var axis = frames.Select( At ).MaxBy( x => (x - oneEnd).Length ) - oneEnd;
		var length = axis.Length;

		var best = frames[0];
		var bestCost = float.MaxValue;
		for ( var i = 0; i < frames.Length; i++ )
		{
			var sole = soles[frames[i]];
			var height = (MathF.Max( sole.Toe.z, sole.Heel.z ) - lowest) / (highest - lowest);

			// How far along it's from the middle, or how far in time when it doesn't go anywhere
			var half = (frames.Length - 1) * 0.5f;
			var off = length > 0.001f ? MathF.Abs( Vector2.Dot( At( frames[i] ) - middle, axis / length ) ) / length : half > 0 ? MathF.Abs( i - half ) / half : 0;
			if ( height + off >= bestCost ) continue;
			(best, bestCost) = (frames[i], height + off);
		}
		return best;
	}

	/// <summary>Follows the foot from one stance to the next.</summary>
	void FindPath( Stride stride, Stride next )
	{
		var start = walks[0][stride.Start];
		var end = start.To( WalkAfter( next.Start <= stride.Start ? next.Start + last : next.Start ) );
		var axis = end.ToWorld( next.Stance ) - stride.Stance;
		var length = axis.Length;
		var isStride = length > LeastStride;
		var nextHeading = end.Yaw + next.Heading;
		var heading = stride.Heading;

		// Turns the way the step goes to be forward
		var flat = axis.WithZ( 0 ).Length;
		var (ahead, up) = isStride ? (flat / length, axis.z / length) : (1, 0);
		var along = isStride && flat > 0.0001f ? new Vector2( axis.x, axis.y ) / flat : new Vector2( 1, 0 );
		Vector3 Forward( Vector3 move )
		{
			var (x, y) = (move.x * along.x + move.y * along.y, move.y * along.x - move.x * along.y);
			return new( ahead * x + up * move.z, y, ahead * move.z - up * x );
		}

		stride.ToStart = end.ToLocal( stride.Stance ) - next.Stance;
		stride.Path = new (Vector3, float, float)[stride.Frames.Length];
		for ( var i = 0; i < stride.Path.Length; i++ )
		{
			var frame = stride.Frames[i];
			var sole = soles[frame];
			var walk = start.To( WalkAfter( i > 0 && frame <= stride.Start ? frame + last : frame ) );
			var offset = Forward( walk.ToWorld( sole.Base ) - stride.Stance );
			var time = stride.Path.Length > 1 ? i / (stride.Path.Length - 1f) : 0;

			// A step on the spot goes from start to end while it's in the air
			var progress = isStride ? offset.x / length : stride.Off < 0 ? time : time <= stride.Off ? 0 : time >= stride.Strike ? 1 : (time - stride.Off) / (stride.Strike - stride.Off);
			progress = Math.Clamp( progress, 0, 1 );

			// The direction of a foot that points up or down means less the steeper it is
			var even = HeadingAt( progress );
			var steep = Math.Clamp( (sole.Steepness - 0.5f) / 0.4f, 0, 1 );
			var turned = float.Lerp( walk.Yaw + sole.Heading, even, steep );
			if ( steep > 0 && sole.Toe.z > sole.Heel.z )
			{
				// The toe is only on the ground by being over it, so it goes where the direction says it is
				var (sin, cos) = MathF.SinCos( (turned - walk.Yaw).DegreeToRadian() );
				offset = Forward( walk.ToWorld( sole.Heel + new Vector3( cos, sin, 0 ) * (sole.Toe - sole.Heel).Length ) - stride.Stance );
			}

			// The same way around as the frame before
			turned = heading - MathF.IEEERemainder( heading - turned, 360 );
			heading = turned;
			stride.Path[i] = (offset with { x = offset.x - progress * length }, turned - even, progress);
		}

		float HeadingAt( float progress ) => stride.Heading + (nextHeading - stride.Heading) * progress;
	}

	/// <summary>Where the foot is halfway through the step.</summary>
	Vector3 MiddleOf( Stride stride )
	{
		var frame = (float)stride.Start;
		var after = Array.FindIndex( stride.Path, 1, x => x.Progress > 0.5f );
		if ( after > 0 )
		{
			var (from, to) = (stride.Path[after - 1].Progress, stride.Path[after].Progress);
			frame += after - 1 + (to != from ? Math.Clamp( (0.5f - from) / (to - from), 0, 1 ) : 1);
		}
		if ( frame > last ) frame -= last;

		var low = (int)frame;
		var high = low < last ? low + 1 : isLooping ? 0 : last;
		return Vector3.Lerp( soles[low].Base, soles[high].Base, frame - low );
	}

	/// <summary>Keeps the foot where it stands until it lifts and once it has landed, spreading what that changes over the step.</summary>
	static void Sanitize( Stride stride )
	{
		if ( stride.Path.Length <= 1 || stride.Lift < 0 || stride.Land < 0 ) return;
		var path = stride.Path;
		var end = path.Length - 1;
		var (lift, strike, land) = ((int)MathF.Round( stride.Lift * end ), (int)MathF.Round( stride.Strike * end ), (int)MathF.Round( stride.Land * end ));
		float Gone( int i ) => land > lift ? (i - lift) / (float)(land - lift) : 1;

		var (first, early) = (path[lift].Offset, path[lift].Progress);
		for ( var i = lift; i <= land; i++ )
		{
			path[i].Progress = MathF.Max( 0, path[i].Progress - early * (1 - Gone( i )) );
			path[i].Offset -= first * (1 - Gone( i ));
		}
		var landed = path[land].Offset;
		for ( var i = lift; i <= land; i++ ) path[i].Offset -= landed * Gone( i );
		for ( var i = 0; i < lift; i++ ) (path[i].Offset, path[i].Progress) = (default, 0);
		for ( var i = land + 1; i <= end; i++ ) (path[i].Offset, path[i].Progress) = (default, 1);

		// It doesn't slide back once some of it is on the ground
		for ( var i = strike + 1; i <= land; i++ ) path[i].Progress = MathF.Max( path[i].Progress, path[i - 1].Progress );
	}
}
