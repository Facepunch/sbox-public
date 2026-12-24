using Borealis;
using Sandbox.Rendering;
using Sandbox.Rendering.Bridge;

namespace SceneTests;

[TestClass]
public class SceneCameraProjectionTest
{
	[TestMethod]
	public void InfinitePerspectiveKeepsFiniteViewBounds()
	{
		using var camera = new SceneCamera { InfiniteFarPlane = true, ZNear = 2, ZFar = 1_000_000, FieldOfView = 90 };
		var view = new RenderView();
		var size = new Vector2( 1600, 800 );
		var distant = Vector3.Forward * 10_000_000;

		SceneBridge.FillView( view, camera, default, size );
		view.Update();
		Assert.AreEqual( camera.ZFar, view.ZFar );
		Assert.AreEqual( 0f, view.ViewToProjection.M33 );
		Assert.AreEqual( camera.ZNear, view.ViewToProjection.M43 );
		Assert.AreEqual( 2f, view.ViewToProjection.M22, 0.0001f );
		Assert.IsTrue( view.Frustum.Intersects( distant, Vector3.One ) );
		Assert.IsFalse( view.Frustum.Intersects( Vector3.Forward, Vector3.Zero ) );
		Assert.IsFalse( view.Frustum.Intersects( distant + Vector3.Up * 6_000_000, Vector3.One ) );
		Assert.IsTrue( view.SquareViewToProjection.M33 > 0 );

		SceneBridge.FillView( view, camera, new ViewSetup { ZFar = 500 }, size );
		view.Update();
		Assert.IsFalse( view.Frustum.Intersects( Vector3.Forward * 600, Vector3.One ) );

		camera.Ortho = true;
		SceneBridge.FillView( view, camera, default, size );
		Assert.IsNull( view.Projection );

		camera.Ortho = false;
		camera.InfiniteFarPlane = false;
		SceneBridge.FillView( view, camera, default, size );
		view.Update();
		Assert.IsFalse( view.Frustum.Intersects( distant, Vector3.One ) );
	}

	[TestMethod]
	public void ProjectionFollowsEveryCameraChange()
	{
		using var camera = new SceneCamera( "test" ) { Size = new Vector2( 100, 100 ), FieldOfView = 90, ZNear = 1, ZFar = 1000 };
		var point = new Vector3( 100, 20, 10 );

		var before = camera.ToScreenNormal( point );
		camera.Position = camera.Position;
		camera.Rotation = camera.Rotation;
		Assert.AreEqual( before, camera.ToScreenNormal( point ), "setting the same values changed the projection" );

		camera.Position = new Vector3( 0, 10, 0 );
		var moved = camera.ToScreenNormal( point );
		Assert.AreNotEqual( before, moved );

		camera.Angles = new Angles( 0, 10, 0 );
		var turned = camera.ToScreenNormal( point );
		Assert.AreNotEqual( moved, turned );

		camera.FieldOfView = 60;
		var zoomed = camera.ToScreenNormal( point );
		Assert.AreNotEqual( turned, zoomed );

		camera.Ortho = true;
		camera.OrthoHeight = 100;
		var ortho = camera.ToScreenNormal( point );
		camera.OrthoHeight = 200;
		Assert.AreNotEqual( ortho, camera.ToScreenNormal( point ) );
	}
}
