using System;

namespace SceneTests;

#pragma warning disable CS0618

/// <summary>
/// A scene model managed code makes animates on its own <c>ModelAnimationInstance</c>; it has no native object.
/// </summary>
[TestClass]
public class SceneModelAnimationInstanceTests
{
	static Model Human => Model.Load( "models/citizen_human/human.vmdl" );

	static readonly Transform Placement = new( new Vector3( 120, -40, 8 ), Rotation.From( 0, 35, 0 ), 1.25f );

	/// <summary>
	/// Play a sequence instead of the animgraph.
	/// </summary>
	static void PlaySequence( SceneModel model )
	{
		model.UseAnimGraph = false;
		model.CurrentSequence.Name = "Jump_Standing";
		model.CurrentSequence.Looping = true;
	}

	static void AssertSameBox( BBox a, BBox b, string what )
	{
		Assert.IsTrue( a.Mins.Distance( b.Mins ) < 0.01f && a.Maxs.Distance( b.Maxs ) < 0.01f, $"{what}: {a} vs {b}" );
	}

	/// <summary>
	/// Every scene model managed code makes animates on an instance of its own.
	/// </summary>
	[TestMethod]
	public void InstanceIsTheDefault()
	{
		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Human, Placement );
			Assert.IsTrue( model.animNative.HasInstance );
			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A backward step holds a looping animgraph clip where it is, keeping the playback rate, so its float channels are
	/// decoded from the clip's frames. Running the clip's time back past its start would select a frame before the first.
	/// </summary>
	[TestMethod]
	public void NegativePlaybackRateHoldsLoopingClipWithFloatChannels()
	{
		using var skeleton = Sandbox.Animation.Skeleton.Builder.AddBone( "root", Transform.Zero ).AddFloatChannelSet( "curve", "frame" ).Create();
		var clipBuilder = Sandbox.Animation.Clip.Builder;
		clipBuilder.Skeleton = skeleton;

		// Eleven still frames whose channel holds the frame number: sampling decodes only the channel, as in the reported crash.
		// A clip time of -0.1 or below selects frame -1 or earlier.
		var frames = new float[11];
		for ( int i = 0; i < frames.Length; i++ )
		{
			frames[i] = i;
			clipBuilder.AddFrame( [Transform.Zero] );
		}
		using var clip = clipBuilder.AddFloatChannelTrack( "curve", "frame", frames ).Create();
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		var node = builder.Clip( clip, new Sandbox.Animation.GraphBuilder.ClipSettings { Looping = true } );
		using var graph = builder.Create( node );

		var world = new SceneWorld();
		try
		{
			var rig = Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create();
			var model = new SceneModel( world, rig, Transform.Zero ) { UseAnimGraph = true };
			model.Animation.Graph = graph;

			// The graph's output channel against the clip's own sample, which only takes a time within 0-1
			void AssertSampledAt( float time )
			{
				Assert.IsTrue( model.Animation.Debug.TryGetFloatChannel( "curve", "frame", out var sampled ), "the graph outputs the channel" );
				Assert.IsTrue( clip.TryGetFloatChannel( time, "curve", "frame", out var expected ) );
				Assert.AreEqual( expected, sampled, 0.001f, $"channel at clip time {time}" );
			}

			model.Update( 0.1f );
			Assert.IsTrue( model.Animation.Debug.TryGetNode( node.Index, out var started ) );
			Assert.IsTrue( started.IsValid, "the clip plays" );
			var held = started.NormalizedTime;
			Assert.IsTrue( held > 0.0f && held < 1.0f, $"the clip is partway through: {held}" );
			AssertSampledAt( held );
			Assert.IsTrue( model.Animation.Debug.TryGetFloatChannel( "curve", "frame", out var channel ) && channel > 0.0f, $"the channel is animated: {channel}" );

			// Three steps back take the clip's time from 0.3 past zero
			model.PlaybackRate = -1.0f;
			for ( int step = 0; step < 3; step++ )
			{
				model.Update( 0.05f );
				Assert.IsTrue( model.Animation.Debug.TryGetNode( node.Index, out var back ) );
				Assert.AreEqual( held, back.NormalizedTime, $"held after step back {step}" );
				Assert.AreEqual( -1.0f, model.PlaybackRate, "keeps the playback rate" );
				AssertSampledAt( back.NormalizedTime );
			}

			model.PlaybackRate = 1.0f;
			model.Update( 0.05f );
			Assert.IsTrue( model.Animation.Debug.TryGetNode( node.Index, out var forward ) );
			Assert.IsTrue( forward.NormalizedTime > held && forward.NormalizedTime <= 1.0f, $"a positive rate still plays the clip: {held} to {forward.NormalizedTime}" );
			AssertSampledAt( forward.NormalizedTime );

			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A scene model managed code makes has no native object: the instance animates through updates and a model change, and
	/// the bounds are the pose's, kept in managed code.
	/// </summary>
	[TestMethod]
	public void AnimatesWithoutANativeObject()
	{
		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Model.Load( "models/dev/box.vmdl" ), Placement );
			Assert.IsTrue( model.animNative.HasInstance, "animates on its own instance" );

			model.Model = Human;
			PlaySequence( model );

			var hand = Human.Bones.GetBone( "hand_R" ).Index;
			var start = model.GetBoneWorldTransform( hand );
			for ( int frame = 0; frame < 10; frame++ ) model.Update( 1.0f / 30.0f );

			Assert.IsTrue( model.GetBoneWorldTransform( hand ).Position.Distance( start.Position ) > 0.1f, "the instance animates" );
			Assert.IsTrue( model.animNative.HasInstance, "still on its own instance after a model change" );

			var pose = model.AnimatedWorldBounds;
			var quantised = new BBox( new Vector3( MathF.Floor( pose.Mins.x ), MathF.Floor( pose.Mins.y ), MathF.Floor( pose.Mins.z ) ),
				new Vector3( MathF.Ceiling( pose.Maxs.x ), MathF.Ceiling( pose.Maxs.y ), MathF.Ceiling( pose.Maxs.z ) ) );
			AssertSameBox( quantised, model.Bounds, "kept bounds" );

			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}
}
