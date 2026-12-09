using System.Linq;

namespace PhysicsTests;

[TestClass]
public class DebugOverlayTest
{
	[TestMethod]
	public void CollisionMeshReusesBuffersAcrossTransformsAndReplacesChangedGeometry()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var overlay = scene.DebugOverlay;
			Vector3[] vertices = [Vector3.Zero, Vector3.Up, Vector3.Right];
			int[] indices = [0, 1, 2];
			void Draw( Transform transform ) => overlay.DrawCollisionMesh( vertices, indices, true, Color.White, transform );
			SceneMeshObject Visible() => scene.SceneWorld.InternalSceneObjects.OfType<SceneMeshObject>().Single( x => x.RenderingEnabled );

			Draw( Transform.Zero );
			var original = Visible();
			Assert.AreEqual( 3, original.IndexCount );
			scene.Signal( GameObjectSystem.Stage.StartUpdate );
			var moved = new Transform( Vector3.Up * 100 );
			Draw( moved );
			Assert.AreSame( original, Visible() );
			Assert.AreEqual( moved, original.Transform );

			scene.Signal( GameObjectSystem.Stage.StartUpdate );
			vertices[1] *= 2;
			Draw( moved );
			Assert.AreNotSame( original, Visible() );
			var replacement = Visible();
			scene.Signal( GameObjectSystem.Stage.StartUpdate );
			Assert.IsFalse( replacement.RenderingEnabled );
			scene.Signal( GameObjectSystem.Stage.StartUpdate );
			Assert.IsFalse( replacement.IsValid() );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
