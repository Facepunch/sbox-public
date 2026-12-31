using System.Numerics;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>Which part of a model file's animation to take, and how.</summary>
/// <param name="Take">Which animation in the file. The first if it hasn't got that many.</param>
/// <param name="StartFrame">The first frame, or less than 0 for the file's first.</param>
/// <param name="EndFrame">The last frame, or less than 0 for the file's last. Past the end, the last frame holds.</param>
/// <param name="FramesPerSecond">What the frames play at, or 0 for what the file says. Doesn't change how many there are.</param>
/// <param name="Scale">Applied to positions.</param>
/// <param name="KeepScale">Bones keep the scale they're animated with, rather than none having any.</param>
/// <param name="Holds">Frames of the file to stay on, and for how many more frames each.</param>
sealed record AnimationSampling( int Take = 0, int StartFrame = -1, int EndFrame = -1, bool Reverse = false, float FramesPerSecond = 0, float Scale = 1, bool KeepScale = false,
	IReadOnlyList<(int Frame, int Count)> Holds = null );

/// <summary>What a model does to the bones of every file it's animated from.</summary>
/// <param name="Place">Moves a bone from where the file has it to where the model wants it, both in the model's space. Null to leave them.</param>
/// <param name="KeepPosition">Bones that stay where the skeleton has them on their parent, whatever the file does with them.</param>
/// <param name="KeepRotation">Bones that stay turned the way the skeleton has them.</param>
sealed record BoneRules( Func<Transform, Transform> Place, bool[] KeepPosition, bool[] KeepRotation );

/// <summary>
/// An animation as a transform for every bone of a skeleton at every frame, relative to its parent, and what's done to it
/// before it's compressed.
/// </summary>
sealed class AnimationTracks
{
	public AnimationSkeleton Skeleton { get; }

	public int FrameCount { get; }

	public float FramesPerSecond { get; init; } = 30;

	/// <summary>Each bone's transform at every frame.</summary>
	public BoneTransform[][] Bones { get; }

	/// <summary>Which bones the source had. The rest are in the skeleton's pose.</summary>
	public bool[] HasBone { get; }

	public IReadOnlyList<string> ChannelNames { get; }

	/// <summary>Each channel's value at every frame.</summary>
	public float[][] Channels { get; }

	public AnimationTracks( AnimationSkeleton skeleton, IReadOnlyList<string> channels, int frameCount )
	{
		Skeleton = skeleton;
		FrameCount = frameCount;
		Bones = [.. skeleton.Pose.Select( x => { var track = new BoneTransform[frameCount]; track.AsSpan().Fill( x ); return track; } )];
		HasBone = new bool[skeleton.Count];
		ChannelNames = channels;
		Channels = [.. channels.Select( _ => new float[frameCount] )];
	}

	/// <summary>Samples a model file's animation for a skeleton. A file without any gives one frame of how it's posed.</summary>
	/// <param name="only">Takes just this one of the frames there would be.</param>
	public static AnimationTracks Sample( SourceScene scene, AnimationSkeleton skeleton, IReadOnlyList<string> channels, AnimationSampling sampling, BoneRules rules = null, ClipFrame? only = null )
	{
		var animations = scene.Animations;
		var animation = animations.Count == 0 ? new SourceAnimation { FrameCount = 1 } : animations[sampling.Take >= 0 && sampling.Take < animations.Count ? sampling.Take : 0];
		if ( animation.FrameCount < 1 ) throw new CompileException( "The animation has no frames" );

		var frames = FramesOf( animation, sampling );
		if ( only is { } wanted )
		{
			var frame = wanted.In( frames.Length );
			if ( frame < 0 || frame >= frames.Length ) throw new CompileException( $"There's no frame {frame} in it. It has {frames.Length}" );
			frames = [frames[frame]];
		}

		var tracks = new AnimationTracks( skeleton, channels, frames.Length ) { FramesPerSecond = sampling.FramesPerSecond > 0 ? sampling.FramesPerSecond : animation.FramesPerSecond };
		tracks.SampleBones( scene, animation, frames, sampling, rules ?? new( null, new bool[skeleton.Count], new bool[skeleton.Count] ) );
		for ( var i = 0; i < channels.Count; i++ )
		{
			if ( !animation.Morphs.TryGetValue( channels[i], out var curve ) || curve.Length == 0 ) continue;
			for ( var frame = 0; frame < frames.Length; frame++ ) tracks.Channels[i][frame] = curve[Math.Min( frames[frame], curve.Length - 1 )];
		}
		return tracks;
	}

	/// <summary>An hour at 60 frames a second, which is past anything real, but what a mistyped end frame easily gets to.</summary>
	const int MaxFrames = 216000;

	/// <summary>What's wrong with an animation of so many frames, or null.</summary>
	public static string ProblemWith( long frames ) => frames > MaxFrames ? $"The animation would have {frames} frames, and can't have more than {MaxFrames}" : null;

	/// <summary>Which frame of the source each frame is.</summary>
	static int[] FramesOf( SourceAnimation animation, AnimationSampling sampling )
	{
		var last = animation.FrameCount - 1;
		var start = Math.Max( 0, sampling.StartFrame );
		var end = sampling.EndFrame < 0 ? last : sampling.EndFrame;
		var holds = (sampling.Holds ?? []).Where( x => x.Count > 0 && x.Frame >= start && x.Frame <= end ).OrderBy( x => x.Frame ).ToArray();
		var count = (long)end - start + 1 + holds.Sum( x => (long)x.Count );
		if ( end < start ) throw new CompileException( $"The animation would start on frame {start}, after it ends on {end}" );
		if ( ProblemWith( count ) is { } problem ) throw new CompileException( problem );

		var frames = new int[count];
		var next = 0;
		var hold = 0;
		for ( var frame = start; next < frames.Length; frame++ )
		{
			frames[next++] = Math.Min( frame, last );
			for ( ; hold < holds.Length && holds[hold].Frame == frame; hold++ )
			{
				for ( var i = 0; i < holds[hold].Count; i++ ) frames[next++] = Math.Min( frame, last );
			}
		}
		if ( sampling.Reverse ) Array.Reverse( frames );
		return frames;
	}

	void SampleBones( SourceScene scene, SourceAnimation animation, int[] frames, AnimationSampling sampling, BoneRules rules )
	{
		// The first node with a bone's name is it
		var sources = new Transform[Skeleton.Count][];
		for ( var node = 0; node < scene.Nodes.Count; node++ )
		{
			var bone = Skeleton.Find( AnimationSkeleton.CleanName( scene.Nodes[node].Name ) );
			if ( bone < 0 || HasBone[bone] || !scene.Nodes[node].IsBone ) continue;
			if ( scene.Animations.Count == 0 ) sources[bone] = [scene.WorldOf( node )];
			else if ( !animation.World.TryGetValue( node, out sources[bone] ) || sources[bone].Length == 0 ) continue;
			HasBone[bone] = true;
		}

		void SampleRange( int from, int to )
		{
			var world = new BoneTransform[Skeleton.Count];
			for ( var frame = from; frame < to; frame++ )
			{
				for ( var bone = 0; bone < world.Length; bone++ )
				{
					var parent = Skeleton.Parents[bone];
					ref var local = ref Bones[bone][frame];
					if ( !HasBone[bone] )
					{
						// Stays where the skeleton has it on whatever its parent does, or adds nothing to that
						if ( animation.IsDelta ) local = BoneTransform.Identity;
						world[bone] = parent < 0 ? local : world[parent] * local;
						continue;
					}

					var source = sources[bone][Math.Min( frames[frame], sources[bone].Length - 1 )];
					var scale = sampling.KeepScale ? MathF.Max( 0.01f, source.Scale.x ) : 1;
					if ( rules.Place is not null ) source = rules.Place( source with { Scale = 1 } );
					world[bone] = BoneTransform.From( source, sampling.Scale ) with { Scale = scale };
					if ( rules.KeepPosition[bone] || rules.KeepRotation[bone] )
					{
						var kept = parent < 0 ? Skeleton.Pose[bone] : world[parent] * Skeleton.Pose[bone];
						if ( rules.KeepPosition[bone] ) world[bone].Position = kept.Position;
						if ( rules.KeepRotation[bone] ) world[bone].Rotation = kept.Rotation;
						if ( rules.KeepPosition[bone] && rules.KeepRotation[bone] ) world[bone].Scale = kept.Scale;
					}
					local = parent < 0 ? world[bone] : world[parent].Inverse() * world[bone];
				}
			}
		}

		const int Chunk = 64;
		if ( (long)frames.Length * Skeleton.Count < 20000 ) SampleRange( 0, frames.Length );
		else Parallel.For( 0, (frames.Length + Chunk - 1) / Chunk, i => SampleRange( i * Chunk, Math.Min( frames.Length, (i + 1) * Chunk ) ) );
	}

	/// <summary>Where a bone is in the skeleton's space. A frame that isn't there is the nearest one.</summary>
	public BoneTransform WorldAt( int bone, int frame )
	{
		frame = Math.Clamp( frame, 0, FrameCount - 1 );
		var world = Bones[bone][frame];
		for ( var parent = Skeleton.Parents[bone]; parent >= 0; parent = Skeleton.Parents[parent] ) world = Bones[parent][frame] * world;
		return world;
	}

	/// <summary>Moves the whole skeleton at one frame.</summary>
	public void MoveRoots( int frame, in BoneTransform by )
	{
		for ( var bone = 0; bone < Bones.Length; bone++ )
		{
			if ( Skeleton.Parents[bone] < 0 ) Bones[bone][frame] = by * Bones[bone][frame];
		}
	}

	/// <summary>Moves the whole skeleton all the way through.</summary>
	public void MoveRoots( in BoneTransform by )
	{
		for ( var frame = 0; frame < FrameCount; frame++ ) MoveRoots( frame, by );
	}

	/// <summary>
	/// Moves the whole animation so a bone is where it is in another one. Only what <paramref name="moves"/> has is matched.
	/// </summary>
	public void AlignTo( AnimationTracks other, int bone, int frame, int otherFrame, MotionAxes moves )
	{
		var target = other.WorldAt( bone, otherFrame );
		var from = WorldAt( bone, frame );

		var angles = Vector3.Zero;
		if ( (moves & MotionAxes.Rotation) != 0 )
		{
			var turn = BoneMath.Subtract( from.Rotation, target.Rotation );
			if ( (moves & MotionAxes.Rotation) == MotionAxes.Rotation ) angles = BoneMath.ToEuler( turn );
			else
			{
				if ( moves.HasFlag( MotionAxes.RotationX ) ) angles.x = BoneMath.AngleAbout( turn, 0 );
				if ( moves.HasFlag( MotionAxes.RotationY ) ) angles.y = BoneMath.AngleAbout( turn, 1 );
				if ( moves.HasFlag( MotionAxes.RotationZ ) ) angles.z = BoneMath.AngleAbout( turn, 2 );
			}
		}

		var back = Quaternion.Conjugate( BoneMath.FromEuler( angles ) );
		MoveRoots( new BoneTransform( moves.Mask( target.Position - BoneTransform.Rotate( back, from.Position ) ), back ) );
	}

	/// <summary>Starts a loop on another of its frames.</summary>
	public void StartLoopAt( int frame )
	{
		if ( frame < 0 || frame >= FrameCount ) return;
		foreach ( var track in Bones ) Rotate( track, frame );
		foreach ( var track in Channels ) Rotate( track, frame );

		// The last frame is the first one again
		static void Rotate<T>( T[] track, int frame )
		{
			var first = track[frame];
			var rotated = new T[track.Length];
			for ( var i = 0; i < track.Length - 1; i++ ) rotated[i] = track[(i + frame) % (track.Length - 1)];
			rotated[^1] = first;
			rotated.CopyTo( track, 0 );
		}
	}

	/// <summary>Makes the last frame match the first, by spreading what's between them over frames near both ends.</summary>
	public void SmoothLoop( int framesFromStart, int framesFromEnd )
	{
		var last = FrameCount - 1;
		if ( last <= 1 ) return;
		if ( (long)framesFromEnd + framesFromStart > FrameCount )
		{
			framesFromStart = FrameCount - framesFromEnd;
			if ( framesFromStart < 0 ) (framesFromStart, framesFromEnd) = (0, last);
		}
		if ( framesFromStart + framesFromEnd <= 0 ) return;

		var weights = new float[FrameCount];
		var all = (float)(framesFromEnd + framesFromStart);
		for ( var n = 1; n <= framesFromEnd; n++ ) weights[last - framesFromEnd + n] = -BoneMath.Ease( n / all );
		for ( var n = framesFromStart; n > 0; n-- ) weights[framesFromStart - n] += BoneMath.Ease( n / all );

		foreach ( var track in Bones )
		{
			var turn = BoneMath.Subtract( track[last].Rotation, track[0].Rotation );
			var move = track[last].Position - track[0].Position;
			var grow = track[last].Scale - track[0].Scale;
			for ( var i = 0; i < track.Length; i++ )
			{
				if ( weights[i] == 0 ) continue;
				track[i] = new( track[i].Position + move * weights[i], BoneMath.Add( weights[i], turn, track[i].Rotation ), track[i].Scale + grow * weights[i] );
			}
		}
		foreach ( var track in Channels )
		{
			var change = track[last] - track[0];
			for ( var i = 0; i < track.Length; i++ ) track[i] += change * weights[i];
		}
	}

	/// <summary>
	/// Leaves what it adds to a pose, with a scale of 0 where it's the same size. In model space, that's how each bone is
	/// turned and moved as seen from the skeleton, so it adds the same whatever the bones above it are doing.
	/// </summary>
	/// <param name="values">What to take from each channel. Null leaves them as they are.</param>
	/// <param name="keepSize">Leaves how big bones are out of it, for whatever isn't added to that.</param>
	public void SubtractPose( BoneTransform[] pose, float[] values, bool modelSpace, bool keepSize = false )
	{
		var turned = new Quaternion[Bones.Length];
		for ( var frame = 0; frame < FrameCount; frame++ )
		{
			for ( var bone = 0; bone < Bones.Length; bone++ )
			{
				var from = pose[bone];
				ref var transform = ref Bones[bone][frame];
				var back = Quaternion.Conjugate( from.Rotation );
				var move = transform.Position - from.Position;
				var turn = back * transform.Rotation;
				if ( modelSpace )
				{
					var above = Skeleton.Parents[bone] is >= 0 and var parent ? turned[parent] : Quaternion.Identity;
					turned[bone] = above * transform.Rotation;
					turn = above * (transform.Rotation * back) * Quaternion.Conjugate( above );
					move = BoneTransform.Rotate( above, move );
				}
				var size = keepSize ? modelSpace ? 1 : transform.Scale : (from.Scale != 0 ? transform.Scale / from.Scale : transform.Scale) - 1;
				transform = new( move, turn, size );
			}
		}
		if ( values is null ) return;
		for ( var i = 0; i < Channels.Length; i++ )
		{
			for ( var frame = 0; frame < FrameCount; frame++ ) Channels[i][frame] -= values[i];
		}
	}

	/// <summary>Leaves how it differs from moving steadily (or easing) from its first frame to its last.</summary>
	public void SubtractSteadyMotion( bool ease )
	{
		if ( FrameCount <= 1 ) return;
		float Along( int frame )
		{
			var t = frame / (float)(FrameCount - 1);
			return ease ? BoneMath.Ease( t ) : t;
		}

		foreach ( var track in Bones )
		{
			var (first, last) = (track[0], track[^1]);
			for ( var i = 0; i < track.Length; i++ )
			{
				var steady = BoneMath.Blend( first, last, Along( i ) );
				track[i] = new( track[i].Position - steady.Position, BoneMath.Add( -1, steady.Rotation, track[i].Rotation ), track[i].Scale );
			}
		}
		foreach ( var track in Channels )
		{
			// The other way around from bones, which is how the engine has always had it
			var (first, last) = (track[0], track[^1]);
			for ( var i = 0; i < track.Length; i++ ) track[i] = first + (last - first) * Along( i ) - track[i];
		}
	}
}

/// <summary>Directions something moves and turns in.</summary>
[Flags]
enum MotionAxes
{
	None = 0,
	X = 1,
	Y = 2,
	Z = 4,
	RotationX = 8,
	RotationY = 16,
	RotationZ = 32,
	Rotation = RotationX | RotationY | RotationZ,
}

static class MotionAxesExtensions
{
	public static Vector3 Mask( this MotionAxes axes, Vector3 move ) =>
		new( axes.HasFlag( MotionAxes.X ) ? move.x : 0, axes.HasFlag( MotionAxes.Y ) ? move.y : 0, axes.HasFlag( MotionAxes.Z ) ? move.z : 0 );
}
