using Editor;

namespace SceneTests;

[TestClass]
public class DefaultSceneTests
{
	/// <summary>
	/// A new scene has everything needed to see it and stand in it, once each.
	/// </summary>
	[TestMethod]
	public void HasLightSkyFloorAndCamera()
	{
		var scene = Scene.CreateEditorScene();

		try
		{
			DefaultScene.Populate( scene );
			AssertDefault( scene );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A scene made from the asset browser is a file with the same objects.
	/// </summary>
	[TestMethod]
	public void FileLoadsTheSameObjects()
	{
		var file = DefaultScene.CreateFile();
		var scene = Scene.CreateEditorScene();

		try
		{
			using ( scene.Push() )
				scene.Load( file );

			AssertDefault( scene );
		}
		finally
		{
			scene.Destroy();
		}
	}

	static void AssertDefault( Scene scene )
	{
		Assert.AreEqual( 1, scene.GetAllComponents<DirectionalLight>().Count() );
		Assert.AreEqual( 1, scene.GetAllComponents<SkyBox2D>().Count() );
		Assert.AreEqual( 1, scene.GetAllComponents<Fog>().Count() );
		Assert.AreEqual( 1, scene.GetAllComponents<CameraComponent>().Count( x => x.GameObject.Name == "Camera" ) );

		var floor = scene.GetAllComponents<MeshComponent>().Single();
		Assert.AreEqual( 6, floor.Mesh.FaceHandles.Count() );
		Assert.AreEqual( 0, floor.Mesh.CalculateBounds().Maxs.z, 0.01f );
	}
}
