namespace PhysicsTests;

[TestClass]
public class DebugSceneWorldTests
{
	[TestMethod]
	public void DeletedSceneWorldIsDropped()
	{
		var physics = new PhysicsWorld();
		var sceneWorld = new SceneWorld();
		try
		{
			physics.DebugSceneWorld = sceneWorld;
			Assert.AreEqual( sceneWorld, physics.DebugSceneWorld );

			sceneWorld.Delete();

			Assert.IsNull( physics.DebugSceneWorld );
			Assert.IsNull( ((PhysicsWorld3d)physics._world).native.GetDebugScene() );

			NativeEngine.CSceneSystem.PerformEndOfFrameDeletes();
			physics.DebugDraw();
			Assert.IsNull( physics.DebugSceneWorld );
		}
		finally
		{
			physics.Delete();
		}
	}

	[TestMethod]
	public void DeletedSceneWorldIsNotAccepted()
	{
		var physics = new PhysicsWorld();
		var sceneWorld = new SceneWorld();
		try
		{
			var deleted = new SceneWorld();
			deleted.Delete();

			physics.DebugSceneWorld = sceneWorld;
			physics.DebugSceneWorld = deleted;

			Assert.IsNull( physics.DebugSceneWorld );
			Assert.IsNull( ((PhysicsWorld3d)physics._world).native.GetDebugScene() );
		}
		finally
		{
			physics.Delete();
			sceneWorld.Delete();
		}
	}
}
