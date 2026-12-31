using System.Numerics;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>How the movement of a whole character is taken out of its bones, for whatever plays the animation to apply.</summary>
sealed record MotionExtraction
{
	/// <summary>The bone that shows how the character moves. The first root if there's no such bone, or no name.</summary>
	public string Bone { get; init; } = "";

	public MotionAxes Axes { get; init; } = MotionAxes.X | MotionAxes.Y;

	/// <summary>The speed never changes between two of its frames.</summary>
	public bool Linear { get; init; }

	/// <summary>Follows a curve through the middle of each part, rather than a line at a changing speed.</summary>
	public bool Quadratic { get; init; }

	/// <summary>Frames each part of the movement starts on. Null for all of them, so it's followed exactly.</summary>
	public IReadOnlyList<int> Frames { get; init; }
}

/// <summary>A part of the movement taken out of an animation: in a line, speeding up or slowing down steadily.</summary>
/// <param name="EndFrame">The frame it ends on. It starts where the one before ends.</param>
/// <param name="StartSpeed">How far it would go at the speed it starts with.</param>
/// <param name="EndSpeed">How far it would go at the speed it ends with.</param>
/// <param name="Yaw">The way the character faces at the end, in degrees.</param>
/// <param name="Direction">The way it goes.</param>
/// <param name="Position">Where the character is at the end.</param>
readonly record struct MotionSegment( int EndFrame, MotionAxes Axes, float StartSpeed, float EndSpeed, float Yaw, Vector3 Direction, Vector3 Position );

static class MotionExtractor
{
	/// <summary>Takes the movement out of the root bones, and returns it.</summary>
	/// <param name="warn">Told why there's none.</param>
	public static List<MotionSegment> Extract( AnimationTracks tracks, MotionExtraction options, Action<string> warn )
	{
		var moves = new List<MotionSegment>();
		if ( tracks.Bones.Length == 0 )
		{
			warn( "There are no bones to extract motion from" );
			return moves;
		}
		if ( tracks.FrameCount <= 1 )
		{
			warn( "Motion can't be extracted from one frame" );
			return moves;
		}

		var last = tracks.FrameCount - 1;
		var starts = options.Frames is null ? [.. Enumerable.Range( 0, last )] : options.Frames.Where( x => x >= 0 && x <= last ).ToArray();
		if ( starts.Length == 0 )
		{
			warn( "None of the frames to extract motion at are in the animation" );
			return moves;
		}

		var bone = tracks.Skeleton.Find( options.Bone );
		if ( bone < 0 && !string.IsNullOrEmpty( options.Bone ) ) warn( $"The bone to extract motion from, \"{options.Bone}\", isn't in the skeleton" );
		if ( bone < 0 ) bone = 0;

		for ( var i = 0; i < starts.Length; i++ )
		{
			var end = i < starts.Length - 1 ? starts[i + 1] : last;
			if ( starts[i] >= end )
			{
				warn( $"Motion can't be extracted from frame {starts[i]} to {end}" );
				break;
			}
			moves.Add( ExtractPart( tracks, options, bone, starts[i], end, moves.Count > 0 ? moves[^1] : default ) );
		}
		return moves;
	}

	static MotionSegment ExtractPart( AnimationTracks tracks, MotionExtraction options, int bone, int start, int end, MotionSegment before )
	{
		var middle = (start + end) / 2;
		var from = tracks.WorldAt( bone, start );
		var to = tracks.WorldAt( bone, end );
		var half = tracks.WorldAt( bone, middle );
		var halfway = (start + end) % 2 == 0 ? half.Position : Vector3.Lerp( half.Position, tracks.WorldAt( bone, middle + 1 ).Position, 0.5f );

		var turn = Vector3.Zero;
		if ( options.Axes.HasFlag( MotionAxes.RotationX ) ) turn.x = BoneMath.AngleAbout( to.Rotation * Quaternion.Conjugate( from.Rotation ), 0 );
		if ( options.Axes.HasFlag( MotionAxes.RotationY ) ) turn.y = BoneMath.AngleAbout( to.Rotation * Quaternion.Conjugate( from.Rotation ), 1 );
		if ( options.Axes.HasFlag( MotionAxes.RotationZ ) )
		{
			turn.z = BoneMath.AngleAbout( to.Rotation * Quaternion.Conjugate( from.Rotation ), 2 );

			// It went the long way around if halfway through it had turned the other way
			var halfTurn = BoneMath.AngleAbout( half.Rotation * Quaternion.Conjugate( from.Rotation ), 2 );
			if ( halfTurn > MathF.PI / 4 && turn.z < 0 ) turn.z += MathF.Tau;
			else if ( halfTurn < -MathF.PI / 4 && turn.z > 0 ) turn.z -= MathF.Tau;
		}

		// What's left after turning about the origin
		var origin = BoneTransform.Rotate( BoneMath.FromEuler( turn ), from.Position );
		var move = options.Axes.Mask( to.Position - origin );
		var halfMove = options.Axes.Mask( halfway - origin );
		var (distance, halfDistance) = (move.Length, halfMove.Length);

		// Speeds that reach both distances, unless one would be backwards or it's nearly steady
		var startSpeed = 4 * halfDistance - distance;
		var endSpeed = 3 * distance - 4 * halfDistance;
		if ( options.Linear ) startSpeed = endSpeed = distance;
		else if ( startSpeed < 0 ) (startSpeed, endSpeed) = (0, distance * 2);
		else if ( endSpeed < 0 ) (startSpeed, endSpeed) = (distance * 2, 0);
		else if ( startSpeed + endSpeed > 0.01f && MathF.Abs( startSpeed - endSpeed ) / (startSpeed + endSpeed) < 0.2f ) startSpeed = endSpeed = distance;

		// Through nothing at the start, halfMove in the middle and move at the end
		var (curve, slope) = ((move - halfMove * 2) * 2, halfMove * 4 - move);
		var direction = move.Normal;
		var length = (float)(end - start);
		var moved = Vector3.Zero;
		var undo = BoneTransform.Identity;
		for ( var frame = start; frame < tracks.FrameCount; frame++ )
		{
			if ( frame <= end )
			{
				var t = (frame - start) / length;
				moved = options.Quadratic ? curve * (t * t) + slope * t : direction * (startSpeed * t + 0.5f * (endSpeed - startSpeed) * t * t);
				undo = new BoneTransform( moved, BoneMath.FromEuler( turn * t ) ).Inverse();
			}
			tracks.MoveRoots( frame, undo );
		}

		var facing = BoneMath.FromEuler( new( 0, 0, before.Yaw.DegreeToRadian() ) );
		var position = before.Position + BoneTransform.Rotate( facing, moved );
		return new( end, options.Axes, startSpeed, endSpeed, before.Yaw + turn.z.RadianToDegree(), (position - before.Position).Normal, position );
	}

	/// <summary>Where the character is, and faces in degrees, at a frame. Past the last part it's where that ends.</summary>
	public static (Vector3 Position, float Yaw) At( IReadOnlyList<MotionSegment> moves, float frame )
	{
		var (start, position, yaw) = (0f, Vector3.Zero, 0f);
		foreach ( var move in moves )
		{
			if ( move.EndFrame >= frame )
			{
				var t = move.EndFrame > start ? (frame - start) / (move.EndFrame - start) : 0;
				var distance = move.StartSpeed * t + 0.5f * (move.EndSpeed - move.StartSpeed) * t * t;
				return (position + move.Direction * distance, yaw + (move.Yaw - yaw) * t);
			}
			(start, position, yaw) = (move.EndFrame, move.Position, move.Yaw);
		}
		return (position, yaw);
	}
}
