using Sandbox;
using System;
using System.Linq;

namespace SceneTests.GameObjects;

[TestClass]
public class CameraTest
{
	[TestMethod]
	public void MainCamera()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		Assert.IsNull( scene.Camera );

		var go = scene.CreateObject();
		var cam = go.Components.Create<CameraComponent>();

		Assert.IsNotNull( scene.Camera );

		go.Destroy();
		scene.ProcessDeletes();

		Assert.IsNull( scene.Camera );
	}

	/// <summary>
	/// The pole sweeps move pitch 0.05 degrees per step. Orientation errors are checked against
	/// 0.02 degrees so a result that snapped or skipped even one step can't pass.
	/// </summary>
	const float PoleSweepStep = 0.05f;
	const float PoleToleranceDegrees = 0.02f;

	/// <summary>
	/// Issue #2885: a camera looking almost straight up or down snapped to the pole. The view frustum (what the render view
	/// is built from and what screen queries use) is initialised from <c>Rotation.Angles()</c>. Sweep the camera's
	/// WorldRotation through both poles and check that points along the requested orientation's forward / right / up axes
	/// land where they should on screen at every step.
	/// </summary>
	[TestMethod]
	public void CameraViewFollowsRotationThroughPoles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var cam = go.Components.Create<CameraComponent>();
		cam.FieldOfView = 90;
		cam.CustomSize = new Vector2( 100, 100 );

		using var view = new BorealisVulkanView( null );

		var tolerance = PoleToleranceDegrees.DegreeToRadian();

		// At 90 fov, -1..1 view space spans tan( angle ) per unit, so this is ~0.017 degrees, under one sweep step (~0.00087)
		const float ndcTolerance = 0.0003f;

		foreach ( var sign in new[] { 1f, -1f } )
		{
			// 85 -> 95 degrees, as accumulating look input would
			for ( var step = 0; step <= 200; step++ )
			{
				var pitch = (85f + step * PoleSweepStep) * sign;
				var requested = new Angles( pitch, 35f, 25f ).ToRotation();
				var context = $"pitch {pitch}";

				go.WorldRotation = requested;

				AssertSameOrientation( requested, go.WorldRotation, tolerance, $"world rotation {context}" );

				var origin = go.WorldPosition;
				var ahead = origin + requested.Forward * 100f;
				var right = ahead + requested.Right * 20f;
				var up = ahead + requested.Up * 20f;

				// Screen queries (0..1, y down)
				var centre = cam.PointToScreenNormal( ahead );
				Assert.AreEqual( 0.5f, centre.x, ndcTolerance / 2f, $"query forward x {context} {centre}" );
				Assert.AreEqual( 0.5f, centre.y, ndcTolerance / 2f, $"query forward y {context} {centre}" );

				var rightScreen = cam.PointToScreenNormal( right );
				Assert.AreEqual( 0.5f, rightScreen.y, ndcTolerance / 2f, $"query right y {context} {rightScreen}" );
				Assert.IsTrue( rightScreen.x > 0.5f, $"query right x {context} {rightScreen}" );

				var upScreen = cam.PointToScreenNormal( up );
				Assert.AreEqual( 0.5f, upScreen.x, ndcTolerance / 2f, $"query up x {context} {upScreen}" );
				Assert.IsTrue( upScreen.y < 0.5f, $"query up y {context} {upScreen}" );

				// The render view's frustum, set up from the scene camera as a frame does (-1..1, y up)
				cam.UpdateSceneCamera( cam.SceneCamera );
				view.SetCamera( cam.SceneCamera, cam.SceneCamera.Size );

				view.Frustum.WorldToView( ahead, out var viewCentre );
				Assert.AreEqual( 0f, viewCentre.x, ndcTolerance, $"view forward x {context} {viewCentre}" );
				Assert.AreEqual( 0f, viewCentre.y, ndcTolerance, $"view forward y {context} {viewCentre}" );

				view.Frustum.WorldToView( right, out var viewRight );
				Assert.AreEqual( 0f, viewRight.y, ndcTolerance, $"view right y {context} {viewRight}" );
				Assert.IsTrue( viewRight.x > 0f, $"view right x {context} {viewRight}" );

				view.Frustum.WorldToView( up, out var viewUp );
				Assert.AreEqual( 0f, viewUp.x, ndcTolerance, $"view up x {context} {viewUp}" );
				Assert.IsTrue( viewUp.y > 0f, $"view up y {context} {viewUp}" );
			}
		}
	}

	/// <summary>
	/// Issue #2885, the render view itself: sweep the camera's WorldRotation through both poles, build the frame's
	/// render view as the renderer does (SceneBridge.FillView, then Update and FillConstants) and check every orientation
	/// it hands the GPU, including the camera angles constant made from <c>Rotation.Angles()</c>, matches the requested one.
	/// </summary>
	[TestMethod]
	public void RenderViewFollowsRotationThroughPoles()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var cam = go.Components.Create<CameraComponent>();
		cam.FieldOfView = 90;
		cam.CustomSize = new Vector2( 100, 100 );

		var size = new Vector2( 100, 100 );
		var view = new global::Borealis.RenderView();

		var tolerance = PoleToleranceDegrees.DegreeToRadian();

		foreach ( var sign in new[] { 1f, -1f } )
		{
			// 85 -> 95 degrees, as accumulating look input would
			for ( var step = 0; step <= 200; step++ )
			{
				var pitch = (85f + step * PoleSweepStep) * sign;
				var requested = new Angles( pitch, 35f, 25f ).ToRotation();
				var context = $"pitch {pitch}";

				go.WorldRotation = requested;

				AssertSameOrientation( requested, go.WorldRotation, tolerance, $"world rotation {context}" );

				cam.UpdateSceneCamera( cam.SceneCamera );
				Sandbox.Rendering.Bridge.SceneBridge.FillView( view, cam.SceneCamera, new Sandbox.Rendering.ViewSetup(), size );
				view.Update();

				var constants = new global::Borealis.Gpu.ViewConstants();
				view.FillConstants( ref constants, size, 0 );

				AssertSameOrientation( requested, view.Rotation, tolerance, $"view rotation {context}" );

				// World to view: +x right, +y up, looking down -z
				AssertClose( new Vector3( 1, 0, 0 ), constants.WorldToView.TransformNormal( requested.Right ), tolerance, $"world to view right {context}" );
				AssertClose( new Vector3( 0, 1, 0 ), constants.WorldToView.TransformNormal( requested.Up ), tolerance, $"world to view up {context}" );
				AssertClose( new Vector3( 0, 0, -1 ), constants.WorldToView.TransformNormal( requested.Forward ), tolerance, $"world to view forward {context}" );

				AssertClose( requested.Forward, constants.CameraDirWs, tolerance, $"camera dir {context}" );
				AssertClose( requested.Up, constants.CameraUpDirWs, tolerance, $"camera up dir {context}" );

				// g_vCameraAngles (radians), which shaders rebuild the camera's orientation from
				var cameraAngles = new Angles(
					constants.CameraAngles.x.RadianToDegree(),
					constants.CameraAngles.y.RadianToDegree(),
					constants.CameraAngles.z.RadianToDegree() ).ToRotation();

				AssertSameOrientation( requested, cameraAngles, tolerance, $"camera angles {context} {constants.CameraAngles}" );
			}
		}
	}

	static void AssertSameOrientation( Rotation expected, Rotation actual, float tolerance, string message )
	{
		AssertClose( expected.Forward, actual.Forward, tolerance, $"{message} forward" );
		AssertClose( expected.Up, actual.Up, tolerance, $"{message} up" );
	}

	static void AssertClose( Vector3 expected, Vector3 actual, float tolerance, string message )
	{
		var error = (expected - actual).Length;
		Assert.IsTrue( error < tolerance, $"{message} expected {expected} got {actual} error {error}" );
	}
}
