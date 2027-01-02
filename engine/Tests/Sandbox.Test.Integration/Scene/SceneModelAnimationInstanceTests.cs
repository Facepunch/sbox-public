using System;
using GraphBuilder = Sandbox.Animation.GraphBuilder;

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

	[DataTestMethod]
	[DataRow( "position" )]
	[DataRow( "target point" )]
	[DataRow( "world" )]
	[DataRow( "world position" )]
	[DataRow( "model target" )]
	[DataRow( "bone" )]
	[DataRow( "missing bone" )]
	[DataRow( "relative" )]
	[DataRow( "coincident" )]
	public void LookAtAimsFromReferenceBone( string input )
	{
		var skeleton = Sandbox.Animation.Skeleton.Load( "models/citizen_human/animgraphs/human.skel" );
		var head = skeleton.Bones.First( bone => bone.Name == "head" );
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		var point = head.Transform.Position + new Vector3( 10, 10, 4 );
		var settings = new GraphBuilder.LookAtSettings
		{
			Space = input switch
			{
				"world position" => GraphBuilder.LookAtSpace.World,
				"model target" => GraphBuilder.LookAtSpace.Model,
				_ => GraphBuilder.LookAtSpace.Auto
			},
			ReferenceBone = head.Name,
			ReferenceRotation = head.Transform.Rotation.Inverse * (input == "missing bone" ? Rotation.FromYaw( 45 ) : Rotation.Identity),
			Bones = [new( head.Name, 1 )],
			YawLimit = 180,
			PitchLimit = 180
		};

		var aim = input is "world" or "target point" ? builder.TargetParameter( "aim" ) : null;
		var pose = builder.ReferencePose();
		var expected = (point - head.Transform.Position).Normal;
		GraphBuilder.Node result;
		switch ( input )
		{
			case "relative":
				var origin = builder.ConstantTarget( Placement );
				var other = builder.ConstantTarget( Placement.PointToWorld( new Vector3( 27, 36, 0 ) ), Rotation.Identity );
				var distance = builder.TargetInfo( other, GraphBuilder.TargetInfoType.Distance, origin );
				result = builder.LookAt( pose, builder.Constant( 0f ), distance, settings );
				expected = Rotation.FromYaw( 45 ).Forward;
				break;
			case "bone":
				result = builder.LookAt( pose, builder.BoneTarget( "hand_R" ), settings );
				expected = (skeleton.Bones.First( bone => bone.Name == "hand_R" ).Transform.Position - head.Transform.Position).Normal;
				break;
			case "missing bone":
				result = builder.LookAt( pose, builder.BoneTarget( "missing_bone" ), settings );
				expected = Rotation.FromYaw( 45 ).Forward;
				break;
			case "coincident":
				result = builder.LookAt( pose, builder.BoneTarget( head.Name ), settings );
				expected = Vector3.Forward;
				break;
			case "target point":
				result = builder.LookAt( pose, builder.TargetPoint( aim ), settings );
				break;
			case "world":
				result = builder.LookAt( pose, aim, settings );
				break;
			case "world position":
				result = builder.LookAt( pose, builder.Constant( Placement.PointToWorld( point ) ), settings );
				break;
			case "model target":
				result = builder.LookAt( pose, builder.ConstantTarget( point, Rotation.Identity ), settings );
				break;
			default:
				result = builder.LookAt( pose, builder.Constant( point ), settings );
				break;
		}

		using var graph = builder.Create( result );
		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Human, Placement ) { UseAnimGraph = true };
			model.Animation.Graph = graph;
			if ( aim is not null )
				Assert.IsTrue( model.Animation.Parameters.TrySet( "aim", new Transform( Placement.PointToWorld( point ) ) ) );
			model.Update( 1f / 60 );
			var gaze = (model.GetBoneWorldTransform( head.Name ).Rotation * settings.ReferenceRotation).Forward;
			Assert.AreEqual( 0f, gaze.Distance( Placement.Rotation * expected ), 0.001f, $"Gaze {gaze}, expected {Placement.Rotation * expected}" );
			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}

	[DataTestMethod]
	[DataRow( 0f, GraphBuilder.TransitionTimeMode.None )]
	[DataRow( 0.2f, GraphBuilder.TransitionTimeMode.None )]
	[DataRow( 0.2f, GraphBuilder.TransitionTimeMode.MatchSourceTime )]
	[DataRow( 0.2f, GraphBuilder.TransitionTimeMode.Synchronized )]
	public void TransitionIncludesTriggerFrame( float duration, GraphBuilder.TransitionTimeMode timeMode )
	{
		var skeleton = Sandbox.Animation.Skeleton.Load( "models/citizen_human/animgraphs/human.skel" );
		var hand = skeleton.Bones.First( bone => bone.Name == "hand_R" );
		var frame = skeleton.Bones.Select( bone => bone.LocalTransform ).ToArray();

		// Use two-second clips so normalized sync progress differs from elapsed seconds.
		Sandbox.Animation.Clip Pose() => new Sandbox.Animation.ClipBuilder { Skeleton = skeleton, FrameRate = 0.5f }
			.AddFrame( frame ).AddFrame( frame ).Create();

		using var source = Pose();
		frame[hand.Index].Position += Vector3.Forward * 12;
		using var clip = Pose();
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		var go = builder.BoolParameter( "go" );
		var machine = builder.StateMachine();
		var from = machine.AddState( builder.Clip( source ) );
		var to = machine.AddState( builder.Clip( clip ) );
		machine.AddTransition( from, to, go, new GraphBuilder.TransitionSettings
		{
			Duration = duration,
			TimeMode = timeMode,
			ClampDuration = timeMode == GraphBuilder.TransitionTimeMode.Synchronized
		} );
		using var graph = builder.Create( machine.Build() );
		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Human, Transform.Zero ) { UseAnimGraph = true };
			model.Animation.Graph = graph;
			model.Update( 1f / 60 );
			var start = model.GetBoneWorldTransform( hand.Name ).Position;
			Assert.IsTrue( model.Animation.Parameters.TrySet( "go", true ) );
			for ( int tick = 1; tick <= 13; tick++ )
			{
				model.Update( 1f / 60 );
				var moved = start.Distance( model.GetBoneWorldTransform( hand.Name ).Position );
				Assert.AreEqual( duration == 0 ? 12f : Math.Min( tick, 12 ), moved, 0.01f, $"Tick {tick}" );
			}
			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}

	[DataTestMethod]
	[DataRow( 0.5f )]
	[DataRow( 2f )]
	[DataRow( 4f )]
	public void ClampedSyncBlendFinishesBeforeTheSourceLoops( float targetDuration )
	{
		var skeleton = Sandbox.Animation.Skeleton.Load( "models/citizen_human/animgraphs/human.skel" );
		var hand = skeleton.Bones.First( bone => bone.Name == "hand_R" );
		var rest = skeleton.Bones.Select( bone => bone.LocalTransform ).ToArray();
		var start = rest.ToArray();
		start[hand.Index].Position += Vector3.Forward * 60;

		// The hand approaches rest over two seconds. Sync changes its speed as the target gains weight.
		using var source = new Sandbox.Animation.ClipBuilder { Skeleton = skeleton, FrameRate = 0.5f }
			.AddFrame( start ).AddFrame( rest ).Create();
		using var target = new Sandbox.Animation.ClipBuilder { Skeleton = skeleton, FrameRate = 1f / targetDuration }
			.AddFrame( rest ).AddFrame( rest ).Create();
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		var go = builder.BoolParameter( "go" );
		var machine = builder.StateMachine();
		var from = machine.AddState( builder.Clip( source ) );
		var to = machine.AddState( builder.Clip( target ) );
		machine.AddTransition( from, to, go, new GraphBuilder.TransitionSettings
		{
			Duration = 0.5f,
			TimeMode = GraphBuilder.TransitionTimeMode.Synchronized,
			ClampDuration = true
		} );
		using var graph = builder.Create( machine.Build() );
		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Human, Transform.Zero ) { UseAnimGraph = true };
			model.Animation.Graph = graph;
			for ( int i = 0; i < 96; i++ )
				model.Update( 1f / 60 );

			float Distance() => hand.Transform.Position.Distance( model.GetBoneWorldTransform( hand.Name ).Position );
			var previous = Distance();
			Assert.AreEqual( 12f, previous, 0.01f );
			Assert.IsTrue( model.Animation.Parameters.TrySet( "go", true ) );
			for ( int i = 0; i < 30; i++ )
			{
				model.Update( 1f / 60 );
				var distance = Distance();
				if ( i == 0 )
					Assert.IsTrue( distance > 0 && distance < previous );
				Assert.IsTrue( distance <= previous + 0.01f, $"Tick {i + 1}: hand jumped from {previous} to {distance}" );
				previous = distance;
			}
			Assert.AreEqual( 0f, previous, 0.01f );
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
		var settings = new GraphBuilder.ClipSettings { Looping = true, PlayInReverse = reversed ? builder.Constant( true ) : null };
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
	/// An event handler can delete its own model and run its world's deletes, as loading a scene from one does. Native is
	/// still dispatching from the instance then, so it's destroyed when the dispatch is done and not under it.
	/// </summary>
	[TestMethod]
	public void InstanceOutlivesTheEventHandlerThatDeletesItsModel()
	{
		using var skeleton = Sandbox.Animation.Skeleton.Builder.AddBone( "root", Transform.Zero ).Create();
		var clipBuilder = Sandbox.Animation.Clip.Builder;
		clipBuilder.Skeleton = skeleton;
		clipBuilder.AddFrame( [Transform.Zero], Transform.Zero );
		clipBuilder.AddFrame( [Transform.Zero], Transform.Zero );
		using var clip = clipBuilder.Create();

		// The clip raises its tag from the first update
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		using var graph = builder.Create( builder.Clip( clip, new GraphBuilder.ClipSettings { GraphEvents = ["despawn"] } ) );

		var world = new SceneWorld();
		try
		{
			var rig = Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create();
			var model = new SceneModel( world, rig, Transform.Zero ) { UseAnimGraph = true };
			model.Animation.Graph = graph;

			int raised = 0;
			bool inWorld = true;
			bool hadInstance = false;
			model.OnAnimTagEvent = _ =>
			{
				raised++;
				model.Delete();
				world.DeletePendingObjects();
				inWorld = world.InternalSceneObjects.Contains( model );
				hadInstance = model.animNative.HasInstance;
			};

			model.Update( 1f / 60 );
			model.DispatchTagEvents();

			Assert.AreEqual( 1, raised, "the clip's tag reaches the handler" );
			Assert.IsFalse( inWorld, "the handler's deletes take the model out of its world" );
			Assert.IsTrue( hadInstance, "the instance is kept while native dispatches from it" );
			Assert.IsFalse( model.animNative.HasInstance, "the instance is destroyed once the dispatch is done" );

			// A sequence's events are read from the instance between handlers, and cleared on it after the last. This comes
			// second: native doesn't touch the instance after a tag handler, so one destroyed too early fails an assert above
			// and isn't read here once freed.
			var jumper = new SceneModel( world, Human, Transform.Zero );
			PlaySequence( jumper );
			for ( int i = 0; i < 60 && jumper.animNative.PendingAnimationEvents() < 2; i++ ) jumper.Update( 1f / 30 );

			var pending = jumper.animNative.PendingAnimationEvents();
			Assert.IsTrue( pending >= 2, "the jump's two footsteps wait to be run together" );

			int footsteps = 0;
			int withInstance = 0;
			jumper.OnFootstepEvent = _ =>
			{
				if ( footsteps++ == 0 )
				{
					jumper.Delete();
					world.DeletePendingObjects();
				}

				if ( jumper.animNative.HasInstance ) withInstance++;
			};

			jumper.RunPendingEvents();

			Assert.AreEqual( pending, footsteps, "native reads the rest of the events after the handler that deleted the model" );
			Assert.AreEqual( pending, withInstance, "the instance is kept for every event" );
			Assert.IsFalse( jumper.animNative.HasInstance, "the instance is destroyed once its events have run" );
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

	/// <summary>
	/// A reload of its model puts the scene model on a new instance (native's in-place rebuild breaks the pose): what was set
	/// on the old one carries over, and it keeps animating.
	/// </summary>
	[TestMethod]
	public void ModelReloadKeepsSettings()
	{
		var world = new SceneWorld();
		try
		{
			var model = new SceneModel( world, Human, Placement );
			PlaySequence( model );
			model.PlaybackRate = 0.5f;
			model.LowDetailAnimation = true;
			var graph = model.AnimationGraph;

			// What Model.OnReloaded does for its scene objects, without dropping the shared model's cached data
			SceneObject.ModelReloaded( Human );

			Assert.IsFalse( model.UseAnimGraph );
			Assert.AreEqual( 0.5f, model.PlaybackRate );
			Assert.IsTrue( model.LowDetailAnimation );
			Assert.AreEqual( graph, model.AnimationGraph );
			Assert.AreEqual( "Jump_Standing", model.CurrentSequence.Name );

			var hand = Human.Bones.GetBone( "hand_R" ).Index;
			var start = model.GetBoneWorldTransform( hand );
			for ( int frame = 0; frame < 10; frame++ ) model.Update( 1.0f / 30.0f );
			Assert.IsTrue( model.GetBoneWorldTransform( hand ).Position.Distance( start.Position ) > 0.1f, "animates after the reload" );

			model.Delete();
		}
		finally
		{
			world.Delete();
		}
	}
}
