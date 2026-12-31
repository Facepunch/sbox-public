using System.Numerics;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Animation;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

/// <summary>What's done to an animation between its source and being compressed.</summary>
[TestClass]
public class AnimationTracksTest
{
	static readonly AnimationSkeleton skeleton = new( ["root", "arm", "hand"], [-1, 0, 1],
		[BoneTransform.Identity, new( new( 10, 0, 0 ), Quaternion.Identity ), new( new( 5, 0, 0 ), Quaternion.Identity )] );

	static Quaternion Yaw( float degrees ) => BoneMath.FromEuler( new( 0, 0, degrees.DegreeToRadian() ) );

	static void AreClose( BoneTransform expected, BoneTransform actual, string message = "" )
	{
		Assert.IsTrue( (expected.Position - actual.Position).Length < 1e-3f, $"{message} at {actual.Position}, not {expected.Position}" );
		Assert.IsTrue( MathF.Abs( Quaternion.Dot( expected.Rotation, actual.Rotation ) ) > 0.99999f, $"{message} turned {actual.Rotation}, not {expected.Rotation}" );
		Assert.AreEqual( expected.Scale, actual.Scale, 1e-4f, message );
	}

	static AnimationTracks Make( int frames, Func<int, BoneTransform> root, Func<int, BoneTransform> arm = null )
	{
		var tracks = new AnimationTracks( skeleton, ["blink"], frames );
		for ( var i = 0; i < frames; i++ )
		{
			tracks.Bones[0][i] = root( i );
			if ( arm is not null ) tracks.Bones[1][i] = arm( i );
		}
		return tracks;
	}

	/// <summary>Four frames of a root that moves and an arm that turns. The hand isn't animated.</summary>
	static SourceScene Scene( bool isDelta = false )
	{
		var scene = new SourceScene();
		scene.Nodes.Add( new SourceNode { Name = "rig:Root", IsBone = true, IsJoint = true, Local = Transform.Zero } );
		scene.Nodes.Add( new SourceNode { Name = "arm", Parent = 0, IsBone = true, IsJoint = true, Local = Transform.Zero.WithPosition( new( 20, 0, 0 ) ) } );
		scene.Nodes.Add( new SourceNode { Name = "hand", Parent = 1, IsJoint = true, Local = Transform.Zero.WithPosition( new( 7, 0, 0 ) ) } );

		var animation = new SourceAnimation { FrameCount = 4, FramesPerSecond = 24, IsDelta = isDelta };
		animation.World.Add( 0, [.. Enumerable.Range( 0, 4 ).Select( x => new Transform( new( x * 2, 0, 0 ) ) )] );
		animation.World.Add( 1, [.. Enumerable.Range( 0, 4 ).Select( x => new Transform( new( x * 2 + 20, 0, 0 ), Rotation.FromYaw( x * 30 ), 3 ) )] );
		animation.Morphs.Add( "Blink", [0, 0.25f, 0.5f, 1] );
		scene.Animations.Add( animation );
		return scene;
	}

	[TestMethod]
	public void SamplesRelativeToParents()
	{
		var tracks = AnimationTracks.Sample( Scene(), skeleton, ["blink", "frown"], new() { Scale = 0.5f } );
		Assert.AreEqual( 4, tracks.FrameCount );
		Assert.AreEqual( 24, tracks.FramesPerSecond );
		CollectionAssert.AreEqual( new[] { true, true, false }, tracks.HasBone );
		AreClose( new( new( 3, 0, 0 ), Quaternion.Identity ), tracks.Bones[0][3], "root" );
		AreClose( new( new( 10, 0, 0 ), Yaw( 90 ) ), tracks.Bones[1][3], "arm, which loses its scale" );
		AreClose( skeleton.Pose[2], tracks.Bones[2][3], "hand" );
		AreClose( new( new( 13, 5, 0 ), Yaw( 90 ) ), tracks.WorldAt( 2, 3 ), "hand in the skeleton" );
		CollectionAssert.AreEqual( new[] { 0, 0.25f, 0.5f, 1 }, tracks.Channels[0] );
		CollectionAssert.AreEqual( new float[4], tracks.Channels[1] );

		Assert.AreEqual( 3, AnimationTracks.Sample( Scene(), skeleton, [], new() { KeepScale = true } ).Bones[1][0].Scale );
		AreClose( BoneTransform.Identity, AnimationTracks.Sample( Scene( isDelta: true ), skeleton, [], new() ).Bones[2][1], "hand of an additive source" );
	}

	[TestMethod]
	public void TakesPartOfTheSource()
	{
		static float[] Frames( AnimationSampling sampling ) => [.. AnimationTracks.Sample( Scene(), skeleton, [], sampling ).Bones[0].Select( x => x.Position.x / 2 )];

		CollectionAssert.AreEqual( new float[] { 1, 2 }, Frames( new( StartFrame: 1, EndFrame: 2 ) ) );
		CollectionAssert.AreEqual( new float[] { 3, 2, 1, 0 }, Frames( new( Reverse: true ) ) );
		CollectionAssert.AreEqual( new float[] { 2, 3, 3, 3 }, Frames( new( StartFrame: 2, EndFrame: 5 ) ), "The last frame holds" );
		CollectionAssert.AreEqual( new float[] { 0, 1, 2, 3 }, Frames( new( Take: 7 ) ), "There's only one take" );
		Assert.ThrowsException<CompileException>( () => Frames( new( StartFrame: 3, EndFrame: 1 ) ) );
		Assert.ThrowsException<CompileException>( () => Frames( new( EndFrame: int.MaxValue ) ) );

		var scene = Scene();
		scene.Animations.Clear();
		var still = AnimationTracks.Sample( scene, skeleton, [], new() );
		Assert.AreEqual( 1, still.FrameCount );
		AreClose( new( new( 20, 0, 0 ), Quaternion.Identity ), still.Bones[1][0], "A file with no takes is a pose" );
	}

	[TestMethod]
	public void ExtractedMotionPutsItBack()
	{
		static BoneTransform Walk( int i ) => new( new( i * i, i * 3, 4 ), Yaw( i * 20 ) );
		foreach ( var frames in new IReadOnlyList<int>[] { null, [0, 5] } )
		{
			var tracks = Make( 11, Walk );
			var moves = MotionExtractor.Extract( tracks, new() { Axes = MotionAxes.X | MotionAxes.Y | MotionAxes.RotationZ, Frames = frames }, x => Assert.Fail( x ) );
			Assert.AreEqual( frames?.Count ?? 10, moves.Count );
			foreach ( var i in frames is null ? Enumerable.Range( 0, 11 ) : [0, 5, 10] )
			{
				var (position, yaw) = MotionExtractor.At( moves, i );
				AreClose( Walk( i ), new BoneTransform( position, Yaw( yaw ) ) * tracks.Bones[0][i], $"frame {i}" );
				AreClose( new( new( 0, 0, 4 ), Quaternion.Identity ), tracks.Bones[0][i], $"what's left of frame {i}" );
			}
		}

		// Nothing past what was asked for
		var sideways = Make( 5, x => new( new( x, x, x ), Quaternion.Identity ) );
		MotionExtractor.Extract( sideways, new() { Axes = MotionAxes.X, Linear = true }, x => Assert.Fail( x ) );
		AreClose( new( new( 0, 4, 4 ), Quaternion.Identity ), sideways.Bones[0][4] );

		var warnings = 0;
		Assert.AreEqual( 0, MotionExtractor.Extract( Make( 1, Walk ), new(), _ => warnings++ ).Count );
		Assert.AreEqual( 0, MotionExtractor.Extract( Make( 5, Walk ), new() { Frames = [9] }, _ => warnings++ ).Count );
		Assert.AreEqual( 2, warnings );
	}

	[TestMethod]
	public void LinesUpWithAnother()
	{
		var tracks = Make( 3, x => new( new( x + 5, 2, 1 ), Yaw( 30 ) ) );
		var other = Make( 2, x => new( new( 100, 50, 9 ), Yaw( 120 ) ) );
		tracks.AlignTo( other, 1, 0, 1, MotionAxes.X | MotionAxes.Y | MotionAxes.RotationZ );
		AreClose( new( other.WorldAt( 1, 1 ).Position.WithZ( 1 ), Yaw( 120 ) ), tracks.WorldAt( 1, 0 ) );
		AreClose( new( new( 10, 0, 0 ), Quaternion.Identity ), tracks.Bones[1][0], "Only the roots move" );
	}

	[TestMethod]
	public void Loops()
	{
		var tracks = Make( 21, x => new( new( x, 0, 0 ), Yaw( x ) ) );
		for ( var i = 0; i < 21; i++ ) tracks.Channels[0][i] = i;
		tracks.SmoothLoop( 5, 5 );
		AreClose( tracks.Bones[0][0], tracks.Bones[0][20] );
		AreClose( new( new( 10, 0, 0 ), Yaw( 10 ) ), tracks.Bones[0][10], "The middle is left alone" );
		Assert.AreEqual( tracks.Channels[0][0], tracks.Channels[0][20], 1e-4f );

		tracks = Make( 5, x => new( new( x % 4, 0, 0 ), Quaternion.Identity ) );
		tracks.StartLoopAt( 2 );
		CollectionAssert.AreEqual( new float[] { 2, 3, 0, 1, 2 }, tracks.Bones[0].Select( x => x.Position.x ).ToArray() );
	}

	[TestMethod]
	public void AddsUpToWhatItWas()
	{
		BoneTransform Root( int i ) => new( new( i, 2, 0 ), Yaw( 40 + i ) );
		BoneTransform Arm( int i ) => new( new( 10, i, 0 ), BoneMath.FromEuler( new( 0.1f * i, 0.3f, 1 ) ) );
		var pose = Make( 1, _ => Root( 7 ), _ => Arm( 3 ) ).Bones.Select( x => x[0] ).ToArray();

		var tracks = Make( 4, Root, Arm );
		tracks.SubtractPose( pose, [0.5f], false );
		AreClose( Arm( 2 ), new( pose[1].Position + tracks.Bones[1][2].Position, pose[1].Rotation * tracks.Bones[1][2].Rotation, 1 + tracks.Bones[1][2].Scale ) );
		Assert.AreEqual( -0.5f, tracks.Channels[0][0] );

		// Turned and moved as seen from the skeleton, given where the bone above is
		tracks = Make( 4, Root, Arm );
		tracks.SubtractPose( pose, [0], true );
		var (above, added) = (Root( 2 ).Rotation, tracks.Bones[1][2]);
		AreClose( new( Root( 2 ).Position + BoneTransform.Rotate( above, Arm( 2 ).Position ), above * Arm( 2 ).Rotation ),
			new( Root( 2 ).Position + BoneTransform.Rotate( above, pose[1].Position ) + added.Position, added.Rotation * (above * pose[1].Rotation) ) );
	}

	[TestMethod]
	public void SteadyMotionLeavesNothing()
	{
		var tracks = Make( 9, x => new( new( x * 2, -x, 0 ), Yaw( x * 10 ) ) );
		tracks.SubtractSteadyMotion( false );
		foreach ( var left in tracks.Bones[0] ) AreClose( BoneTransform.Identity, left );
	}

	[TestMethod]
	public void RotationsSurvivePacking()
	{
		var random = new Random( 1 );
		var packed = new ushort[3];
		for ( var i = 0; i < 2000; i++ )
		{
			// With each component as the largest, of both signs, and ties
			var q = Quaternion.Normalize( new( random.Next( -3, 4 ) + random.NextSingle(), random.Next( -3, 4 ), random.Next( -3, 4 ), random.Next( -3, 4 ) + 0.01f ) );
			ClipCompression.EncodeRotation( q, packed );
			Assert.IsTrue( MathF.Abs( Quaternion.Dot( q, Unpack( packed ) ) ) > 0.999999f, $"{q} came back as {Unpack( packed )}" );
		}
	}

	/// <summary>As the engine does it.</summary>
	public static Quaternion Unpack( ReadOnlySpan<ushort> packed )
	{
		const float Largest = 0.70710678118f;
		Span<float> values = stackalloc float[4];
		var left = (packed[0] >> 15) * 2 + (packed[1] >> 15);
		var (at, sum) = (0, 0f);
		for ( var i = 0; i < 4; i++ )
		{
			if ( i == left ) continue;
			values[i] = (packed[at++] & 0x7FFF) * (2 * Largest / 0x7FFF) - Largest;
			sum += values[i] * values[i];
		}
		values[left] = MathF.Sqrt( MathF.Max( 0, 1 - sum ) );
		return new( values[0], values[1], values[2], values[3] );
	}
}
