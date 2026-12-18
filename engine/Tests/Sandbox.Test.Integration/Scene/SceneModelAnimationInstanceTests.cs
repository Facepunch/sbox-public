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
