using Editor;

namespace PhysicsTests;

[TestClass]
public class EditorModelPhysicsTest
{
	// Editor scenes never run a component's enable callback, so physics is built through RebuildEditorPhysics.
	[TestMethod]
	public void SimulatesRagdollInEditorScene()
	{
		// Built in memory so the test needs no renderer and loads no materials or textures
		var builder = Model.Builder
			.AddBone( "root", Vector3.Zero, Rotation.Identity )
			.AddBone( "child", Vector3.Up * 16, Rotation.Identity, "root" );
		builder.AddBody( 10, boneName: "root" ).AddBox( new Vector3( 4 ) );
		builder.AddBody( 10, boneName: "child" ).SetBindPose( new Transform( Vector3.Up * 16 ) ).AddBox( new Vector3( 4 ) );
		builder.AddBallJoint( 0, 1 );
		var model = builder.Create();
		Assert.AreEqual( 2, model.Physics.Parts.Count );

		var scene = Scene.CreateEditorScene();
		using var scope = scene.Push();

		var groundObject = new GameObject( true, "ground" );
		groundObject.WorldPosition = Vector3.Down * 64;
		var ground = groundObject.AddComponent<BoxCollider>();
		ground.Scale = new Vector3( 1024, 1024, 128 );
		ground.Static = true;

		var modelObject = new GameObject( true, "model" );
		var physics = modelObject.AddComponent<ModelPhysics>();
		physics.Model = model;
		physics.RebuildEditorPhysics();

		Assert.AreEqual( model.Physics.Parts.Count, physics.Bodies.Count );

		scene.EnableEditorPhysics( true );

		foreach ( var body in physics.Bodies )
			scene.EnableEditorRigidBody( body.Component, true );

		var root = physics.Bodies[0].Component;
		var start = root.WorldPosition;

		var time = 0.0f;
		for ( var frame = 0; frame < 120; frame++ )
		{
			time += 1 / 60.0f;
			scene.EditorTick( time, 1 / 60.0f );
		}

		Assert.IsTrue( Vector3.DistanceBetween( start, root.WorldPosition ) > 1.0f, "the ragdoll did not fall" );

		scene.DisableEditorRigidBodies();
		scene.EnableEditorPhysics( false );
		scene.Destroy();
	}
}
