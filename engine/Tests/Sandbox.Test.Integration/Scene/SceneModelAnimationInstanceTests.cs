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

	[DataTestMethod]
	[DataRow( false, false )]
	[DataRow( false, true )]
	[DataRow( true, false )]
	[DataRow( true, true )]
	public void TwoBoneIKOffsetsTransformTarget( bool followRotation, bool useVectorInput )
	{
		var skeleton = Sandbox.Animation.Skeleton.Load( "models/citizen_human/animgraphs/human.skel" );
		var hand = skeleton.Bones.First( bone => bone.Name == "hand_R" );
		var elbow = skeleton.Bones[hand.ParentIndex];
		var shoulder = skeleton.Bones[elbow.ParentIndex].Transform.Position;

		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		var target = new Transform( shoulder + new Vector3( 12, 0, 0 ), Rotation.FromYaw( 90 ) );
		var offset = new Vector3( 3, 0, 0 );
		var rotation = Rotation.FromPitch( 30 );
		var input = useVectorInput ? builder.VectorParameter( "offset" ) : null;
		var effector = builder.TargetOffset( builder.ConstantTarget( target ), useVectorInput ? Vector3.Up : offset, rotation,
			boneSpace: true, translation: input, followTargetRotation: followRotation );
		using var graph = builder.Create( builder.TwoBoneIK( builder.ReferencePose(), hand.Name, effector, new() { BlendTime = 0 } ) );

		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Human, Transform.Zero ) { UseAnimGraph = true };
			model.Animation.Graph = graph;
			if ( useVectorInput )
				Assert.IsTrue( model.Animation.Parameters.TrySet( "offset", offset ) );
			model.Update( 1f / 30f );

			var actual = model.GetBoneWorldTransform( hand.Name );
			var expected = target.Position + (followRotation ? target.Rotation * offset : offset);
			Assert.AreEqual( 0f, actual.Position.Distance( expected ), 0.01f, $"Hand position {actual.Position}, expected {expected}" );
			Assert.AreEqual( 0f, actual.Rotation.Distance( target.Rotation * rotation ), 0.1f );
			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A negative playback rate rewinds a looping animgraph clip past its start and on from its end, on its own, in a blend
	/// or playing in reverse. Its float channels decode from the clip's own frames, its root motion runs the other way, and
	/// only the events it passes fire.
	/// </summary>
	[DataTestMethod]
	[DataRow( "clip" )]
	[DataRow( "blend" )]
	[DataRow( "reversed" )]
	public void NegativePlaybackRateRewindsLoopingClip( string kind )
	{
		Game.TypeLibrary.AddAssembly( typeof( ResourceTests.ProceduralTestEvent ).Assembly, false );

		using var skeleton = Sandbox.Animation.Skeleton.Builder.AddBone( "root", Transform.Zero ).AddFloatChannelSet( "curve", "frame" ).Create();
		var clipBuilder = Sandbox.Animation.Clip.Builder;
		clipBuilder.Skeleton = skeleton;

		// Eleven still frames whose channel holds the frame number, moving 100 units over the clip, with an event halfway.
		// Sampling decodes only the channel, as in the reported crash: a clip time of -0.1 or below selects frame -1 or earlier.
		var frames = new float[11];
		for ( int i = 0; i < frames.Length; i++ )
		{
			frames[i] = i;
			clipBuilder.AddFrame( [Transform.Zero], new Transform( new Vector3( i * 10, 0, 0 ) ) );
		}
		using var clip = clipBuilder.AddFloatChannelTrack( "curve", "frame", frames ).AddEvent( 0.5f, new ResourceTests.ProceduralTestEvent() ).Create();

		var reversed = kind == "reversed";
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		var settings = new Sandbox.Animation.GraphBuilder.ClipSettings { Looping = true, PlayInReverse = reversed ? builder.Constant( true ) : null };
		var node = builder.Clip( clip, settings );
		if ( kind == "blend" ) node = builder.Blend( node, builder.Clip( clip, settings ), 0.5f );
		using var graph = builder.Create( node );

		var world = new SceneWorld();
		try
		{
			var rig = Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create();
			var model = new SceneModel( world, rig, Transform.Zero ) { UseAnimGraph = true };
			model.Animation.Graph = graph;

			void Step( float seconds, float time, float motion, int events )
			{
				model.Update( seconds );

				Assert.IsTrue( model.Animation.Debug.TryGetNode( node.Index, out var info ) );
				Assert.IsTrue( info.IsValid, "the clip plays" );
				Assert.AreEqual( time, info.NormalizedTime, 0.001f, "clip time" );

				// The graph's output channel against the clip's own sample
				Assert.IsTrue( model.Animation.Debug.TryGetFloatChannel( "curve", "frame", out var sampled ), "the graph outputs the channel" );
				Assert.IsTrue( clip.TryGetFloatChannel( reversed ? 1 - time : time, "curve", "frame", out var expected ) );
				Assert.AreEqual( expected, sampled, 0.02f, $"channel at clip time {time}" );

				Assert.AreEqual( reversed ? -motion : motion, model.RootMotion.Position.x, 0.1f, $"root motion at clip time {time}" );
				Assert.AreEqual( events, model.animNative.PendingAnimationEvents(), $"events at clip time {time}" );
			}

			// The clip lasts a third of a second, so 0.04 seconds is 12% of it
			Step( 0.1f, 0.3f, 30, 0 );

			model.PlaybackRate = -1.0f;
			Step( 0.04f, 0.18f, -12, 0 );
			Step( 0.04f, 0.06f, -12, 0 );
			Step( 0.04f, 0.94f, -12, 0 );
			Step( 0.04f, 0.82f, -12, 0 );
			Step( 0.04f, 0.70f, -12, 0 );
			Step( 0.04f, 0.58f, -12, 0 );
			Step( 0.04f, 0.46f, -12, 1 );
			Assert.AreEqual( -1.0f, model.PlaybackRate, "keeps the playback rate" );

			model.PlaybackRate = 1.0f;
			Step( 0.04f, 0.58f, 12, 1 );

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
