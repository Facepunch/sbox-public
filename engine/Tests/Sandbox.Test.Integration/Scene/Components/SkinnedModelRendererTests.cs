using System;
using System.Collections.Generic;
using NativeEngine;
using Sandbox.Animation;

namespace SceneTests.Components;

#pragma warning disable CS0618

[TestClass]
public class SkinnedRendererTest
{
	private static Model HumanModel => Model.Load( "models/citizen_human/human.vmdl" );

	/// <summary>
	/// Moving a one-frame model preview moves its bones too, including when the overlay reuses the model.
	/// </summary>
	[TestMethod]
	public void MovingOverlayModelMovesItsBones()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			var start = new Transform( new Vector3( 16, 32, 64 ) );
			var end = new Transform( new Vector3( 80, 24, 96 ), Rotation.FromYaw( 90 ) );

			scene.DebugOverlay.Model( HumanModel, transform: start );
			var preview = scene.SceneWorld.SceneObjects.OfType<SceneModel>().Single();
			var bone = start.PointToLocal( preview.GetBoneWorldTransform( 1 ).Position );

			scene.GameTick();
			scene.DebugOverlay.Model( HumanModel, transform: end );

			var moved = scene.SceneWorld.SceneObjects.OfType<SceneModel>().Single( x => x.RenderingEnabled );
			Assert.AreSame( preview, moved );
			Assert.AreEqual( 0f, moved.GetBoneWorldTransform( 1 ).Position.Distance( end.PointToWorld( bone ) ), 0.01f );

			scene.GameTick();
			Assert.IsFalse( moved.IsValid() && moved.RenderingEnabled );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Creates a GameObject with a SkinnedModelRenderer using the human model - the
	/// standard setup used by the tests in this class. The component is created disabled,
	/// given the model, then enabled so the SceneModel spawns with the human straight away.
	/// </summary>
	static SkinnedModelRenderer CreateHumanRenderer( Scene scene, out GameObject go )
	{
		var model = HumanModel;
		if ( model is not { IsValid: true } ) Missing.Content( "The compiled Citizen human model is required." );
		go = scene.CreateObject();
		var smr = go.Components.Create<SkinnedModelRenderer>( false );
		smr.Model = model;
		smr.Enabled = true;
		return smr;
	}

	/// <summary>
	/// An animated model under a static parent isn't a static caster, whose every new pose would redraw the shadow caches.
	/// A plain model there still is.
	/// </summary>
	[TestMethod]
	public void AnimatedModelUnderAStaticParentIsNotStatic()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var parent = scene.CreateObject();
			parent.IsStatic = true;

			// The flag is worked out when the renderer is enabled, so it's enabled again under the parent
			var skinned = CreateHumanRenderer( scene, out var go );
			skinned.Enabled = false;
			go.Parent = parent;
			skinned.Enabled = true;

			var plainObject = scene.CreateObject();
			plainObject.Parent = parent;
			var plain = plainObject.Components.Create<ModelRenderer>();
			plain.Model = HumanModel;

			Assert.IsTrue( go.IsStatic, "the parent makes it static" );
			Assert.IsFalse( skinned.SceneObject.Flags.IsStatic, "skinned" );
			Assert.IsTrue( plain.SceneObject.Flags.IsStatic, "plain" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void ExternalPoseFollowsItsOwnParentParameters()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var skeleton = Skeleton.Load( "models/citizen_human/animgraphs/human.skel" );
			var frame = skeleton.Bones.Select( bone => bone.LocalTransform ).ToArray();
			var hand = skeleton.Bones.First( bone => bone.Name == "hand_R" ).Index;
			frame[hand] = frame[hand].WithPosition( frame[hand].Position + Vector3.Up * 20 );
			var clip = new ClipBuilder { Skeleton = skeleton }.AddFrame( frame ).AddFrame( frame ).Create();
			var child = Graph.Builder.WithSkeleton( skeleton );
			var weight = child.FloatParameter( "weight", 0, 1 );
			var pose = child.Create( child.Blend( child.ReferencePose(), child.Pose( clip, new GraphBuilder.PoseSettings() ), weight ) );
			var parent = Graph.Builder.WithSkeleton( skeleton );
			parent.FloatParameter( "weight", 0, 1 );
			var graph = parent.Create( parent.ExternalGraphSlot( "pose", parent.ReferencePose() ) );
			var first = CreateHumanRenderer( scene, out _ );
			var second = CreateHumanRenderer( scene, out _ );
			first.Animation.Graph = second.Animation.Graph = graph;
			first.Animation.ExternalGraphs.Connect( "pose", pose );
			second.Animation.ExternalGraphs.Connect( "pose", pose );
			Assert.IsTrue( first.Animation.Parameters.TrySet( "weight", 1f ) );
			scene.GameTick();
			Assert.IsTrue( first.TryGetBoneTransform( "hand_R", out var moved ) );
			Assert.IsTrue( second.TryGetBoneTransform( "hand_R", out var rest ) );
			Assert.AreEqual( 20f, moved.Position.Distance( rest.Position ), 0.1f );
			first.Animation.ExternalGraphs.Disconnect( "pose" );
			scene.GameTick();
			Assert.IsTrue( first.TryGetBoneTransform( "hand_R", out var fallback ) );
			Assert.AreEqual( 0f, fallback.Position.Distance( rest.Position ), 0.1f );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Bone name lookups keep their behaviour: every bone resolves to itself (case-insensitively),
	/// and missing or null names fail, including through the renderer's string overloads.
	/// </summary>
	[TestMethod]
	public void BoneNameLookupResolvesEveryBoneAndRejectsMissing()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			var smr = CreateHumanRenderer( scene, out _ );
			var bones = HumanModel.Bones;

			foreach ( var bone in bones.AllBones )
			{
				var found = bones.GetBone( bone.NameToken );
				Assert.IsNotNull( found, $"{bone.Name} should resolve" );
				Assert.IsTrue( found.IsNamed( bone.Name ) );
				Assert.AreSame( found, bones.GetBone( (StringToken)bone.Name.ToUpperInvariant() ), $"{bone.Name} should resolve case-insensitively" );
			}

			Assert.IsNull( bones.GetBone( "not_a_real_bone" ) );
			Assert.IsNull( bones.GetBone( null ) );
			Assert.IsFalse( bones.HasBone( "not_a_real_bone" ) );

			Assert.IsTrue( smr.TryGetBoneTransformLocal( "HAND_R", out var local ) );
			Assert.IsTrue( smr.TryGetBoneTransformLocal( bones.GetBone( "hand_R" ), out var direct ) );
			Assert.IsTrue( local == direct, "String and bone overloads agree" );

			Assert.IsFalse( smr.TryGetBoneTransformLocal( "not_a_real_bone", out var missingLocal ) );
			Assert.IsTrue( missingLocal == global::Transform.Zero );
			Assert.IsFalse( smr.TryGetBoneTransform( "not_a_real_bone", out var missingWorld ) );
			Assert.IsTrue( missingWorld == global::Transform.Zero );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void BoneReadsRejectMissingNativePoseEntries()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var renderer = CreateHumanRenderer( scene, out _ );
			var bone = renderer.Model.Bones.AllBones[1];
			Assert.IsTrue( renderer.TryGetBoneTransform( bone, out _ ) );

			// Model replacement can leave the managed skeleton ahead of the native pose.
			var smaller = Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create();
			var instance = renderer.SceneModel.animNative.Instance;
			instance.SetModel( smaller.native, Transform.Zero );
			Assert.IsFalse( renderer.TryGetBoneTransform( bone, out var world ) );
			Assert.AreEqual( Transform.Zero, world );
			Assert.IsFalse( renderer.TryGetBoneTransformLocal( bone, out var local ) );
			Assert.AreEqual( Transform.Zero, local );
			Assert.IsFalse( renderer.TryGetBoneTransformAnimation( bone, out var animation ) );
			Assert.AreEqual( Transform.Zero, animation );

			Assert.IsFalse( renderer.TrySetBoneTransform( bone.NameToken, Transform.Zero ) );
			renderer.SetBoneTransform( bone, Transform.Zero );
			Assert.IsFalse( renderer.SceneModel.HasBoneOverrides() );

			instance.SetModel( default, Transform.Zero );
			Assert.IsFalse( renderer.TryGetBoneTransform( renderer.Model.Bones.Root, out _ ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void BoneOverridesAndVelocitiesRequireTheRenderersCurrentModel()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var renderer = CreateHumanRenderer( scene, out _ );
			var bone = renderer.Model.Bones.Root;
			var token = bone.NameToken;
			var pose = renderer.SceneModel;
			var other = Model.Load( "models/citizen_clothes/hair/hair_longbob/models/hair_longbob_m_human.vmdl" );
			if ( other is not { IsValid: true } || other.IsError ) Missing.Content( "The compiled Citizen long bob model is required." );

			// The index exists in both skeletons. Only the scene model has changed.
			pose.Model = other;
			Assert.AreNotSame( renderer.Model, pose.Model );
			pose.SetBoneWorldTransform( bone.Index, new Transform( Vector3.Up * 128 ) );
			pose.GetBoneVelocity( bone.Index, out var moving, out _ );
			Assert.AreNotEqual( Vector3.Zero, moving );
			Assert.IsFalse( renderer.TryGetBoneTransform( token, out _ ) );
			Assert.IsFalse( renderer.TryGetBoneTransformLocal( token, out _ ) );
			Assert.IsFalse( renderer.TryGetBoneTransformAnimation( token, out _ ) );
			Assert.AreEqual( default( SkinnedModelRenderer.BoneVelocity ), renderer.GetBoneVelocities()[bone.Index] );
			Assert.AreEqual( default( SkinnedModelRenderer.BoneVelocity ), renderer.GetBoneVelocity( token ) );
			Assert.AreEqual( default( SkinnedModelRenderer.BoneVelocity ), renderer.GetBoneVelocity( bone ) );
			Assert.IsFalse( renderer.TrySetBoneTransform( token, Transform.Zero ) );
			renderer.SetBoneTransform( bone, Transform.Zero );
			Assert.IsFalse( pose.HasBoneOverrides() );

			pose.Model = renderer.Model;
			pose.SetBoneWorldTransform( bone.Index, new Transform( Vector3.Up * 128 ) );
			pose.GetBoneVelocity( bone.Index, out var expected, out _ );
			Assert.AreNotEqual( Vector3.Zero, expected );
			Assert.AreEqual( expected, renderer.GetBoneVelocity( token ).Linear );
			Assert.AreEqual( expected, renderer.GetBoneVelocity( bone ).Linear );
			Assert.IsTrue( renderer.TrySetBoneTransform( token, Transform.Zero ) );
			Assert.IsTrue( pose.HasBoneOverrides() );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void BoneTokensReadIdentityAndRejectForeignAndStaleBones()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var renderer = CreateHumanRenderer( scene, out _ );
			var model = renderer.Model;
			var root = model.Bones.Root;
			var token = root.NameToken;
			renderer.SceneModel.SetBoneWorldTransform( root.Index, Transform.Zero );
			Assert.IsTrue( renderer.TryGetBoneTransform( token, out var world ) );
			Assert.AreEqual( Transform.Zero, world );
			Assert.IsTrue( renderer.TryGetBoneTransformLocal( token, out var local ) );
			Assert.AreEqual( Transform.Zero, local );
			Assert.IsTrue( renderer.TryGetBoneTransform( root, out world ) );
			Assert.AreEqual( Transform.Zero, world );
			Assert.IsTrue( renderer.TryGetBoneTransformAnimation( token, out _ ) );
			Assert.AreEqual( world, renderer.SceneModel.GetBoneWorldTransform( token ) );
			Assert.AreEqual( local, renderer.SceneModel.GetBoneLocalTransform( token ) );

			var foreign = Model.Builder.AddBone( root.Name, Vector3.Zero, Rotation.Identity ).Create().Bones.Root;
			Assert.IsFalse( renderer.TryGetBoneTransform( foreign, out _ ) );
			Assert.IsFalse( renderer.TryGetBoneTransformLocal( foreign, out _ ) );
			Assert.IsFalse( renderer.TryGetBoneTransformAnimation( foreign, out _ ) );
			renderer.SetBoneTransform( foreign, Transform.Zero );
			Assert.IsFalse( renderer.SceneModel.HasBoneOverrides() );

			model.OnReloaded();
			Assert.IsFalse( renderer.TryGetBoneTransform( root, out _ ) );
			renderer.SetBoneTransform( root, Transform.Zero );
			Assert.IsFalse( renderer.SceneModel.HasBoneOverrides() );
			Assert.IsTrue( renderer.TryGetBoneTransform( token, out _ ) );
			var current = model.Bones.GetBone( token );
			Assert.IsTrue( renderer.TryGetBoneTransform( current, out _ ) );
			renderer.SetBoneTransform( current, Transform.Zero );
			Assert.IsTrue( renderer.SceneModel.HasBoneOverrides() );
			Assert.IsTrue( renderer.TrySetBoneTransform( token, Transform.Zero ) );
			Assert.IsFalse( renderer.TrySetBoneTransform( "absent", Transform.Zero ) );

			renderer.Model = Model.Cube;
			Assert.IsFalse( renderer.TryGetBoneTransform( token, out world ) );
			Assert.AreEqual( Transform.Zero, world );
			renderer.Model = model;
			Assert.IsTrue( renderer.TryGetBoneTransform( token, out _ ) );
			renderer.Model = null;
			Assert.IsFalse( renderer.TryGetBoneTransform( token, out _ ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void RepeatedBoneTokenReadsDoNotAllocate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var renderer = CreateHumanRenderer( scene, out _ );
			StringToken hand = "hand_R";
			StringToken missing = "absent";
			Allocations.AssertSettles( "Bone token lookup and pose reads", () =>
			{
				for ( int i = 0; i < 100; i++ )
				{
					if ( !renderer.TryGetBoneTransform( hand, out _ ) || !renderer.TryGetBoneTransformLocal( hand, out _ )
						|| !renderer.TryGetBoneTransformAnimation( hand, out _ ) || renderer.TryGetBoneTransform( missing, out _ )
						|| renderer.Model.Bones.GetBone( hand ) is null )
						Assert.Fail( "Bone lookup changed while reading the same pose." );
				}
			} );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Picks the human's "Jump_Standing" sequence from the runtime sequence list. The
	/// authored human animation list ships this animation (with AE_FOOTSTEP events at
	/// frames 1 and 13), so it must be present on the compiled model.
	/// </summary>
	static string FindJumpStandingSequence( SkinnedModelRenderer smr )
	{
		var name = smr.Sequence.SequenceNames.FirstOrDefault( x => string.Equals( x, "Jump_Standing", StringComparison.OrdinalIgnoreCase ) );
		Assert.IsNotNull( name, "The human model should compile the authored Jump_Standing animation into its sequence list" );
		return name;
	}

	/// <summary>
	/// Destroying a preview scene from another object's destroy callback must finish
	/// disabling its renderer while the preview's animation system is still available.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DestroyPreviewSceneFromDestroyCallback( bool disableRendererFirst )
	{
		var scene = new Scene();
		var preview = new Scene();

		try
		{
			var renderer = preview.CreateObject().AddComponent<SkinnedModelRenderer>();
			var disabledWithAnimationSystem = false;
			renderer.OnComponentDisabled = () => disabledWithAnimationSystem = renderer.Scene?.GetSystem<SceneAnimationSystem>() is not null;

			var owner = scene.CreateObject().AddComponent<ModelRenderer>();
			var rendererDestroyed = false;
			owner.OnComponentDestroy = () =>
			{
				if ( disableRendererFirst )
				{
					renderer.Enabled = false;
				}

				preview.Destroy();
				rendererDestroyed = renderer.GameObject is null;
			};

			owner.GameObject.DestroyImmediate();

			Assert.IsTrue( disabledWithAnimationSystem );
			Assert.IsTrue( rendererDestroyed );
			Assert.IsNull( renderer.SceneModel );
		}
		finally
		{
			if ( preview.IsValid ) preview.Destroy();
			scene.Destroy();
		}
	}

	/// <summary>
	/// Enabling a SkinnedModelRenderer creates a SceneModel scene object carrying the
	/// assigned model, with the embedded human animgraph live and the component defaults
	/// (UseAnimGraph on, PlaybackRate 1) pushed through. Disabling deletes the scene object
	/// and nulls the SceneModel property, re-enabling creates a fresh one, and destroying
	/// the GameObject tears everything down.
	/// </summary>
	[TestMethod]
	public void SceneModelLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		var so = smr.SceneModel;
		Assert.IsNotNull( so, "Enabling should create a SceneModel" );
		Assert.IsTrue( so.IsValid() );
		Assert.AreSame( so, smr.SceneObject, "SceneModel is the renderer's scene object" );
		Assert.AreEqual( HumanModel, so.Model, "The human model should be on the scene object" );
		Assert.IsNotNull( so.AnimationGraph, "The human model embeds human.vanmgrph, available as soon as the scene model spawns" );

		Assert.IsTrue( smr.UseAnimGraph, "UseAnimGraph defaults on" );
		Assert.IsTrue( so.UseAnimGraph, "The default is synced to the scene model" );
		Assert.AreEqual( 1.0f, smr.PlaybackRate );
		Assert.AreEqual( 1.0f, so.PlaybackRate, 0.001f, "Playback rate is applied on creation" );

		smr.Enabled = false;

		Assert.IsNull( smr.SceneModel, "Disabling should null the scene model" );
		Assert.IsFalse( so.IsValid(), "Disabling should delete the scene object" );

		smr.Enabled = true;

		var second = smr.SceneModel;
		Assert.IsNotNull( second, "Re-enabling should create a new scene model" );
		Assert.IsTrue( second.IsValid() );
		Assert.AreNotSame( so, second );

		go.Destroy();
		scene.ProcessDeletes();

		Assert.IsFalse( second.IsValid(), "Destroying the GameObject should delete the scene model" );
	}

	/// <summary>
	/// PlaybackRate and UseAnimGraph write straight through to the live SceneModel, and
	/// values set while the component is disabled are applied when the scene model is
	/// recreated on enable.
	/// </summary>
	[TestMethod]
	public void PlaybackRateAndUseAnimGraphPropagation()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		smr.PlaybackRate = 2.0f;
		Assert.AreEqual( 2.0f, smr.PlaybackRate );
		Assert.AreEqual( 2.0f, smr.SceneModel.PlaybackRate, 0.001f, "Playback rate should write through to the scene model" );

		smr.UseAnimGraph = false;
		Assert.IsFalse( smr.UseAnimGraph );
		Assert.IsFalse( smr.SceneModel.UseAnimGraph, "UseAnimGraph should write through to the scene model" );

		smr.Enabled = false;

		smr.PlaybackRate = 0.25f;
		smr.UseAnimGraph = true;

		smr.Enabled = true;

		Assert.AreEqual( 0.25f, smr.SceneModel.PlaybackRate, 0.001f, "Values set while disabled are applied to the new scene model" );
		Assert.IsTrue( smr.SceneModel.UseAnimGraph );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Enabling CreateBoneObjects on a renderer that has no live SceneModel (here, because
	/// its GameObject is disabled) must still place the generated bone GameObjects at their
	/// bind-pose transforms. With no SceneModel the per-frame bone sync never runs, so without
	/// seeding the objects would sit at identity and anything parented to a bone (e.g. a
	/// collider) would be offset. Regression test for sbox-public issue #593.
	/// </summary>
	[TestMethod]
	public void CreateBoneObjectsWhileDisabledUsesBindPose()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.Enabled = false;

		var smr = go.Components.Create<SkinnedModelRenderer>();
		smr.Model = HumanModel;
		smr.CreateBoneObjects = true;

		Assert.IsNull( smr.SceneModel, "A renderer on a disabled GameObject has no live scene model to drive bones" );

		var offsetBones = 0;

		foreach ( var bone in HumanModel.Bones.AllBones )
		{
			var boneObject = smr.GetBoneObject( bone.Index );
			Assert.IsNotNull( boneObject, $"A bone object should be created for '{bone.Name}'" );

			var expected = bone.Parent is { } parent
				? parent.LocalTransform.ToLocal( bone.LocalTransform )
				: bone.LocalTransform;

			Assert.IsTrue( boneObject.LocalTransform.AlmostEqual( expected, 0.01f ),
				$"Bone '{bone.Name}' should be at its bind pose, was {boneObject.LocalTransform.Position} expected {expected.Position}" );

			if ( expected.Position.Length > 0.1f )
				offsetBones++;
		}

		Assert.IsTrue( offsetBones > 0, "The human bind pose has plenty of offset bones - if none registered the test isn't proving anything (all-identity would trivially pass)" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The human animgraph parameter defaults are readable as soon as the renderer is
	/// enabled (b_grounded true, duck 0, hit_bone 20, aim_eyes (100,0,0), identity ik
	/// rotation), every parameter type round trips through Set/Get against the live graph,
	/// and unknown parameter names read back as zero / identity from the native side while
	/// still being stored in the component's parameter dictionary.
	/// </summary>
	[TestMethod]
	public void AnimGraphParameterDefaultsAndRoundTrips()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		// Authored defaults from human.vanmgrph
		Assert.IsTrue( smr.GetBool( "b_grounded" ), "b_grounded defaults to true in the human graph" );
		Assert.AreEqual( 0.0f, smr.GetFloat( "duck" ), "duck defaults to 0" );
		Assert.AreEqual( 20, smr.GetInt( "hit_bone" ), "hit_bone defaults to 20" );
		Assert.AreEqual( new Vector3( 100, 0, 0 ), smr.GetVector( "aim_eyes" ), "aim_eyes defaults to (100,0,0)" );
		Assert.AreEqual( Rotation.Identity, smr.GetRotation( "ik.hand_right.rotation" ), "ik rotations default to identity" );

		// Round trips for every parameter type
		smr.Set( "b_grounded", false );
		Assert.IsFalse( smr.GetBool( "b_grounded" ) );

		smr.Set( "duck", 0.5f );
		Assert.AreEqual( 0.5f, smr.GetFloat( "duck" ) );

		smr.Set( "move_x", -25.0f );
		Assert.AreEqual( -25.0f, smr.GetFloat( "move_x" ) );

		smr.Set( "hit_bone", 5 );
		Assert.AreEqual( 5, smr.GetInt( "hit_bone" ) );

		smr.Set( "aim_eyes", new Vector3( 1, 2, 3 ) );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), smr.GetVector( "aim_eyes" ) );

		var rot = Rotation.From( 10, 20, 30 );
		smr.Set( "ik.hand_right.rotation", rot );
		Assert.IsTrue( smr.GetRotation( "ik.hand_right.rotation" ).Distance( rot ) < 0.1f, "Rotation parameters should round trip" );

		// Enum parameters accept ints
		smr.Set( "holdtype", 2 );
		Assert.AreEqual( 2, smr.GetInt( "holdtype" ), "Enum parameters round trip through the int accessors" );

		// Unknown parameters: nothing on the native side, getters return defaults
		Assert.IsFalse( smr.GetBool( "not_a_parameter" ) );
		Assert.AreEqual( 0.0f, smr.GetFloat( "not_a_parameter" ) );
		Assert.AreEqual( 0, smr.GetInt( "not_a_parameter" ) );
		Assert.AreEqual( Vector3.Zero, smr.GetVector( "not_a_parameter" ) );
		Assert.AreEqual( Rotation.Identity, smr.GetRotation( "not_a_parameter" ) );

		// Setting an unknown parameter still stores it in the component dictionary, but
		// the native graph never sees it so the getter keeps returning zero.
		smr.Parameters.Set( "not_a_parameter", 2.5f );
		Assert.IsTrue( smr.Parameters.Contains( "not_a_parameter" ), "Unknown parameters are stored for a later graph" );
		Assert.AreEqual( 0.0f, smr.GetFloat( "not_a_parameter" ), "The graph has no such parameter, so the native value stays zero" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Parameters set while the component is disabled are stored in the component and
	/// applied to the animgraph when the scene model spawns on enable, pinning the
	/// "set before spawn" path through ApplyStoredAnimParameters.
	/// </summary>
	[TestMethod]
	public void ParametersStoredBeforeEnableApplyOnSpawn()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var smr = go.Components.Create<SkinnedModelRenderer>( false );
		smr.Model = HumanModel;

		smr.Set( "duck", 0.5f );
		smr.Set( "b_grounded", false );

		Assert.IsTrue( smr.Parameters.Contains( "duck" ), "Parameters set while disabled are stored" );
		Assert.AreEqual( 0.0f, smr.GetFloat( "duck" ), "With no scene model the getters fall back to defaults" );

		smr.Enabled = true;

		Assert.AreEqual( 0.5f, smr.GetFloat( "duck" ), "Stored parameters should be applied when the scene model spawns" );
		Assert.IsFalse( smr.GetBool( "b_grounded" ) );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// ClearParameters wipes the component's stored parameter dictionary and resets the
	/// native graph parameters back to their authored defaults.
	/// </summary>
	[TestMethod]
	public void ClearParametersResetsGraphState()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		smr.Parameters.Set( "b_grounded", false );
		smr.Parameters.Set( "duck", 1.5f );

		Assert.IsFalse( smr.GetBool( "b_grounded" ) );
		Assert.AreEqual( 1.5f, smr.GetFloat( "duck" ) );

		smr.Parameters.Clear();

		Assert.IsFalse( smr.Parameters.Contains( "b_grounded" ), "Clearing should empty the stored dictionary" );
		Assert.IsFalse( smr.Parameters.Contains( "duck" ) );
		Assert.IsTrue( smr.GetBool( "b_grounded" ), "Clearing should reset the graph back to authored defaults" );
		Assert.AreEqual( 0.0f, smr.GetFloat( "duck" ) );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The Sequence accessor: an unknown sequence name is kept on the component but fails
	/// the native lookup (null native name, zero duration), a valid sequence resolves with
	/// a real duration, TimeNormalized round trips, scene ticks advance playback while
	/// UseAnimGraph is off, and PlaybackRate zero freezes it. Sequence.PlaybackRate aliases
	/// the renderer's PlaybackRate.
	/// </summary>
	[TestMethod]
	public void SequenceStateAndPlayback()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );
		smr.UseAnimGraph = false;

		Assert.IsTrue( smr.Sequence.SequenceNames.Count > 0, "The human model should list its sequences" );

		smr.Sequence.Name = "not_a_sequence";
		Assert.AreEqual( "not_a_sequence", smr.Sequence.Name, "The accessor keeps whatever name was set" );
		Assert.IsNull( smr.SceneModel.CurrentSequence.Name, "The native lookup fails for an unknown sequence" );
		Assert.AreEqual( 0.0f, smr.Sequence.Duration, "An unknown sequence has no duration" );

		var seqName = FindJumpStandingSequence( smr );
		smr.Sequence.Name = seqName;

		Assert.AreEqual( seqName, smr.SceneModel.CurrentSequence.Name, "A valid sequence resolves natively" );
		Assert.IsTrue( smr.Sequence.Duration > 0.2f, "Jump_Standing should have a real duration" );

		smr.Sequence.TimeNormalized = 0.25f;
		Assert.AreEqual( 0.25f, smr.Sequence.TimeNormalized, 0.001f, "The cycle should round trip" );

		scene.GameTick();

		Assert.IsTrue( smr.Sequence.TimeNormalized > 0.25f, "A scene tick should advance sequence playback" );
		Assert.IsFalse( smr.Sequence.IsFinished, "A looping sequence never finishes" );

		smr.PlaybackRate = 0.0f;
		var frozen = smr.Sequence.TimeNormalized;

		scene.GameTick();

		Assert.AreEqual( frozen, smr.Sequence.TimeNormalized, 0.0001f, "PlaybackRate zero should freeze playback" );

		smr.Sequence.PlaybackRate = 1.5f;
		Assert.AreEqual( 1.5f, smr.PlaybackRate, "Sequence.PlaybackRate aliases the renderer's PlaybackRate" );

		var sequence = smr.Sequence;
		go.Destroy();
		scene.ProcessDeletes();

		Assert.AreEqual( 0, sequence.SequenceNames.Count );
	}

	/// <summary>
	/// Playing the human's Jump_Standing sequence headless delivers its authored
	/// AE_FOOTSTEP events through OnFootstepEvent: the events are queued by the animation
	/// update during GameTick and dispatched on the main thread, so a couple of seconds of
	/// looping sim time is guaranteed to cross the footstep frames.
	/// </summary>
	[TestMethod]
	public void FootstepEventsFromSequencePlayback()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );
		smr.UseAnimGraph = false;
		smr.Sequence.Name = FindJumpStandingSequence( smr );

		var count = 0;
		smr.OnFootstepEvent = e =>
		{
			count++;
			Assert.IsTrue( e.FootId == 0 || e.FootId == 1, "Footstep events carry a left/right foot id" );
		};

		for ( int i = 0; i < 20 && count == 0; i++ )
		{
			scene.GameTick();
		}

		Assert.IsTrue( count > 0, "Jump_Standing has AE_FOOTSTEP events that should dispatch during ticks" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// CreateBoneObjects builds a GameObject hierarchy mirroring the human skeleton:
	/// bones resolve by name, index and bone reference to the same flagged GameObject under
	/// the renderer's GameObject, out-of-range and unknown lookups return null, and turning
	/// the option back off clears the lookup and strips the Bone flag while leaving the
	/// GameObjects themselves alive.
	/// </summary>
	[TestMethod]
	public void BoneObjectLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		Assert.IsFalse( smr.CreateBoneObjects, "Bone objects are off by default" );
		Assert.IsNull( smr.GetBoneObject( "pelvis" ), "No bone objects exist until CreateBoneObjects is enabled" );

		smr.CreateBoneObjects = true;

		var pelvis = smr.GetBoneObject( "pelvis" );
		Assert.IsNotNull( pelvis, "The human pelvis bone should have a GameObject" );
		Assert.IsTrue( pelvis.IsValid() );
		Assert.IsTrue( string.Equals( "pelvis", pelvis.Name, StringComparison.OrdinalIgnoreCase ), "Bone objects take their bone's name" );
		Assert.IsTrue( pelvis.Flags.HasFlag( GameObjectFlags.Bone ), "Bone objects are flagged as bones" );
		Assert.IsTrue( go.IsDescendant( pelvis ), "Bone objects live under the renderer's GameObject" );

		var bone = HumanModel.Bones.GetBone( "pelvis" );
		Assert.IsNotNull( bone );
		Assert.AreSame( pelvis, smr.GetBoneObject( bone.Index ), "Index lookup should agree with name lookup" );
		Assert.AreSame( pelvis, smr.GetBoneObject( bone ), "Bone reference lookup should agree too" );

		Assert.IsNull( smr.GetBoneObject( -1 ), "Negative indices return null" );
		Assert.IsNull( smr.GetBoneObject( HumanModel.Bones.AllBones.Count ), "Out of range indices return null" );
		Assert.IsNull( smr.GetBoneObject( "not_a_bone" ), "Unknown bone names return null" );

		smr.CreateBoneObjects = false;

		Assert.IsNull( smr.GetBoneObject( "pelvis" ), "Disabling clears the bone lookup" );
		Assert.IsTrue( pelvis.IsValid(), "Clearing bone proxies does not destroy the GameObjects" );
		Assert.IsFalse( pelvis.Flags.HasFlag( GameObjectFlags.Bone ), "Clearing strips the Bone flag" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Bone transform queries work as soon as the renderer is enabled - the human's
	/// hand bone resolves in world and local space, the bulk accessors return one entry per
	/// model bone, unknown bone names fail the Try pattern - and ticking the scene plays
	/// the human's idle graph headless, visibly moving the hand bone over two seconds of
	/// sim time.
	/// </summary>
	[TestMethod]
	public void BoneTransformsAnimateOverTime()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		Assert.IsTrue( smr.TryGetBoneTransform( "hand_R", out var initial ), "The human hand bone should resolve" );
		Assert.IsTrue( smr.TryGetBoneTransformLocal( "hand_R", out _ ), "Local-space bone transforms should resolve too" );
		Assert.IsFalse( smr.TryGetBoneTransform( "not_a_bone", out _ ), "Unknown bones fail the lookup" );

		Assert.AreEqual( HumanModel.BoneCount, smr.GetBoneTransforms( true ).Length, "One world transform per bone" );
		Assert.AreEqual( HumanModel.BoneCount, smr.GetBoneTransforms( false ).Length, "One local transform per bone" );
		Assert.AreEqual( HumanModel.BoneCount, smr.GetBoneVelocities().Length, "One velocity per bone" );

		var maxDelta = 0.0f;

		for ( int i = 0; i < 20; i++ )
		{
			scene.GameTick();

			if ( smr.TryGetBoneTransform( "hand_R", out var tx ) )
			{
				maxDelta = MathF.Max( maxDelta, tx.Position.Distance( initial.Position ) );
			}
		}

		Assert.IsTrue( maxDelta > 0.01f, "The idle animation should move the hand bone over two seconds of sim time" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	[TestMethod]
	public void BatchedLocalAttachmentsFollowNamesAndOrder()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var renderer = CreateHumanRenderer( scene, out var go );
			go.WorldTransform = new Transform( new Vector3( 100, 20, 10 ), Rotation.FromYaw( 30 ) );
			renderer.CreateAttachments = true;
			scene.GameTick();

			var model = renderer.SceneModel;
			var names = renderer.Model.Attachments.All.Select( a => a.Name ).Reverse().Append( "HAND_r" ).ToArray();
			var tokens = names.Select( name => (StringToken)name ).ToArray();
			var transforms = new Transform[names.Length];
			Assert.IsTrue( model.GetLocalAttachments( tokens, transforms ) );
			for ( int i = 0; i < names.Length; i++ )
				Assert.AreEqual( model.GetAttachment( names[i], false ).Value, transforms[i], names[i] );

			Assert.IsFalse( model.GetLocalAttachments( tokens, transforms.AsSpan( 1 ) ) );
			tokens[0] = "not_an_attachment";
			Assert.IsFalse( model.GetLocalAttachments( tokens, transforms ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// GetAttachment resolves the human's authored hand_R attachment near the model in
	/// world space, returns local space when asked, follows the GameObject when it moves,
	/// returns null for unknown attachment names, and returns null once the component is
	/// disabled because the scene model is gone.
	/// </summary>
	[TestMethod]
	public void AttachmentLookup()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		var attachment = smr.GetAttachment( "hand_R" );
		Assert.IsTrue( attachment.HasValue, "The human ships a hand_R attachment" );
		Assert.IsTrue( attachment.Value.Position.Length < 200.0f, "With the GameObject at the origin the attachment should be near the model" );

		Assert.IsNull( smr.GetAttachment( "not_an_attachment" ), "Unknown attachments return null" );

		var offset = new Vector3( 1000, 500, 0 );
		go.WorldPosition = offset;
		scene.GameTick();

		var moved = smr.GetAttachment( "hand_R" );
		Assert.IsTrue( moved.HasValue );
		Assert.IsTrue( moved.Value.Position.Distance( offset ) < 200.0f, "World-space attachments follow the GameObject" );

		var local = smr.GetAttachment( "hand_R", false );
		Assert.IsTrue( local.HasValue );
		Assert.IsTrue( local.Value.Position.Length < 200.0f, "Local-space attachments stay relative to the scene object" );

		go.WorldRotation = Rotation.FromYaw( 90 );
		scene.GameTick();
		var world = smr.GetAttachment( "HAND_r" );
		Assert.IsTrue( world.HasValue, "Attachment names are case insensitive" );
		var fromLocal = go.WorldTransform.ToWorld( smr.GetAttachment( "hand_R", false ).Value );
		Assert.IsTrue( world.Value.Position.Distance( fromLocal.Position ) < 0.01f, "World space is the local attachment moved by the object's transform" );
		Assert.IsTrue( world.Value.Rotation.Distance( fromLocal.Rotation ) < 0.01f );

		smr.Enabled = false;

		Assert.IsNull( smr.GetAttachment( "hand_R" ), "No scene model means no attachments" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Bone merging: assigning self as BoneMergeTarget is ignored, assigning a target
	/// merges immediately (the child's scene model snaps to the target's transform), the
	/// merge is maintained by the animation system every tick so the child's scene model
	/// follows the target GameObject around while the child GameObject stays put, and
	/// clearing the target releases the child back to its own transform.
	/// </summary>
	[TestMethod]
	public void BoneMergeFollowsTarget()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var target = CreateHumanRenderer( scene, out var targetGo );
		var child = CreateHumanRenderer( scene, out var childGo );

		child.BoneMergeTarget = child;
		Assert.IsNull( child.BoneMergeTarget, "Assigning self as the merge target is ignored" );

		child.BoneMergeTarget = target;
		Assert.AreEqual( target, child.BoneMergeTarget );
		Assert.IsTrue( target.HasBoneMergeChildren, "The target should track its merge children" );
		Assert.IsTrue( child.SceneModel.Transform.Position.Distance( target.SceneModel.Transform.Position ) < 0.001f, "Assigning a target merges immediately" );

		var offset = new Vector3( 500, 0, 0 );
		targetGo.WorldPosition = offset;
		scene.GameTick();

		Assert.IsTrue( child.SceneModel.Transform.Position.Distance( offset ) < 0.1f, "The merged scene model follows the target's transform" );
		Assert.IsTrue( childGo.WorldPosition.Length < 0.001f, "The child GameObject itself does not move" );

		child.BoneMergeTarget = null;
		Assert.IsFalse( target.HasBoneMergeChildren, "Clearing the target releases the child" );

		scene.GameTick();

		Assert.IsTrue( child.SceneModel.Transform.Position.Length < 0.1f, "An unmerged scene model returns to its own GameObject transform" );

		targetGo.Destroy();
		childGo.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Morph overrides on the human face: the model ships flex controllers, Set stores
	/// an override on the component and writes it through to the scene model immediately,
	/// Clear removes the component override - but the native side keeps the last override
	/// target (only the blend alpha fades back to animation), so Get falls through to that
	/// stale native value. Unknown morph names read zero.
	/// </summary>
	[TestMethod]
	public void MorphOverrideStateAndQuirks()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );

		Assert.IsTrue( HumanModel.MorphCount > 0, "The human has face morphs" );
		Assert.IsTrue( HumanModel.Morphs.Names.Any( x => string.Equals( x, "mouthSmile_L", StringComparison.OrdinalIgnoreCase ) ), "The human face ships the mouthSmile_L flex controller" );

		Assert.IsFalse( smr.Morphs.ContainsOverride( "mouthSmile_L" ), "No overrides initially" );
		Assert.AreEqual( 0.0f, smr.Morphs.Get( "mouthSmile_L" ), "The native override value starts at zero" );

		smr.Morphs.Set( "mouthSmile_L", 0.75f );

		Assert.IsTrue( smr.Morphs.ContainsOverride( "mouthSmile_L" ) );
		Assert.AreEqual( 0.75f, smr.Morphs.Get( "mouthSmile_L" ) );
		Assert.AreEqual( 0.75f, smr.SceneModel.Morphs.Get( "mouthSmile_L" ), 0.001f, "The override writes through to the scene model immediately" );

		smr.Morphs.Clear( "mouthSmile_L" );

		Assert.IsFalse( smr.Morphs.ContainsOverride( "mouthSmile_L" ), "Clear removes the component override" );
		Assert.AreEqual( 0.75f, smr.Morphs.Get( "mouthSmile_L" ), 0.001f, "Quirk: clearing only fades the blend alpha - the native override target survives and Get falls through to it" );

		Assert.AreEqual( 0.0f, smr.SceneModel.Morphs.Get( "not_a_morph" ), "Unknown morphs read zero" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A SkinnedModelRenderer with a non-default model, playback rate, animgraph
	/// parameters, morph override and sequence settings survives a serialize/deserialize
	/// round trip: the accessor dictionaries are restored, the stored parameters are
	/// applied to the freshly spawned scene model, and the playback rate carries over to
	/// the native side.
	/// </summary>
	[TestMethod]
	public void SerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out var go );
		smr.PlaybackRate = 0.5f;
		smr.Parameters.Set( "duck", 0.5f );
		smr.Parameters.Set( "b_grounded", false );
		smr.Parameters.Set( "hit_bone", 5 );
		smr.Parameters.Set( "aim_eyes", new Vector3( 1, 2, 3 ) );
		smr.Morphs.Set( "mouthSmile_L", 0.75f );
		smr.Sequence.Name = "Jump_Standing";
		smr.Sequence.Looping = false;

		var clone = RenderTestUtility.SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<SkinnedModelRenderer>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a SkinnedModelRenderer" );
		Assert.AreEqual( HumanModel.Name, loaded.Model?.Name, "Model should round trip by path" );
		Assert.AreEqual( 0.5f, loaded.PlaybackRate );
		Assert.IsTrue( loaded.UseAnimGraph, "UseAnimGraph default round trips" );

		Assert.IsNotNull( loaded.SceneModel, "The enabled clone should spawn its scene model" );
		Assert.AreEqual( 0.5f, loaded.SceneModel.PlaybackRate, 0.001f, "Playback rate is applied to the new scene model" );

		Assert.IsTrue( loaded.Parameters.Contains( "duck" ), "Parameters round trip into the stored dictionary" );
		Assert.AreEqual( 0.5f, loaded.GetFloat( "duck" ), "Restored parameters are applied to the new graph instance" );
		Assert.IsFalse( loaded.GetBool( "b_grounded" ) );
		Assert.AreEqual( 5, loaded.GetInt( "hit_bone" ) );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), loaded.GetVector( "aim_eyes" ) );

		Assert.IsTrue( loaded.Morphs.ContainsOverride( "mouthSmile_L" ), "Morph overrides round trip" );
		Assert.AreEqual( 0.75f, loaded.Morphs.Get( "mouthSmile_L" ) );

		Assert.AreEqual( "Jump_Standing", loaded.Sequence.Name, "The sequence name round trips" );
		Assert.IsFalse( loaded.Sequence.Looping, "The looping flag round trips" );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// GetClosestBone resolves the nearest bone natively - a point at head height and a point at the
	/// feet pick different bones, and the native answer matches a managed scan over the same bone
	/// transforms.
	/// </summary>
	[TestMethod]
	public void GetClosestBoneFindsNearestBone()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var smr = CreateHumanRenderer( scene, out _ );

		var headPoint = new Vector3( 0, 0, 64 );
		var headBone = smr.GetClosestBone( headPoint );
		var footBone = smr.GetClosestBone( new Vector3( 0, 0, 2 ) );

		Assert.IsNotNull( headBone );
		Assert.IsNotNull( footBone );
		Assert.AreNotEqual( headBone, footBone, "head and feet resolve to different bones" );

		var bones = smr.GetBoneTransforms( true );
		var closest = -1;
		var closestDist = float.MaxValue;

		for ( var i = 0; i < bones.Length; i++ )
		{
			var dist = bones[i].Position.Distance( headPoint );
			if ( dist < closestDist )
			{
				closestDist = dist;
				closest = i;
			}
		}

		Assert.AreEqual( closest, headBone.Index, "the native answer matches a managed scan" );
	}

	public static IEnumerable<object[]> AnimVariantConversionData => ((IEnumerable<AnimVariant[]>)
	[
		// boolean to int/float/byte
		[false, 0],
		[true, 1],
		[false, 0f],
		[true, 1f],
		[false, (byte)0],
		[true, (byte)1],

		// int to boolean/float/byte
		[0, false],
		[1, true],
		[100, 100f],
		[100, (byte)100],

		// float to boolean/int/byte
		[0f, false],
		[1f, true],
		[100f, 100],
		[100f, (byte)100],

		// byte to boolean/int/float
		[(byte)0, false],
		[(byte)1, true],
		[(byte)100, 100],
		[(byte)100, 100f]
	]).Select( object[] ( x ) => [x[0], x[1]] );

	/// <summary>
	/// Tests converting <see cref="AnimVariant"/>s between scalar types.
	/// </summary>
	[TestMethod]
	[DynamicData( nameof( AnimVariantConversionData ) )]
	public void AnimVariantScalarConversion( object source, object expected )
	{
		var sourceVariant = (AnimVariant)source;
		var expectedVariant = (AnimVariant)expected;

		try
		{
			Assert.IsTrue( sourceVariant.TryConvertTo( expectedVariant.Type, out var convertedVariant ), $"Failed to convert {sourceVariant.Type} to {expectedVariant.Type}." );
			Assert.AreEqual( expectedVariant, convertedVariant, $"Conversion result for {sourceVariant.Type} to {expectedVariant.Type} does not match expected value." );
		}
		catch ( Exception ex )
		{
			Assert.Fail( $"Exception occurred during conversion from {sourceVariant.Type} to {expectedVariant.Type}: {ex.Message}" );
		}
	}
}
