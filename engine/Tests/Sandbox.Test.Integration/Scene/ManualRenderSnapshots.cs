using Sandbox.Rendering;

namespace SceneTests;

/// <summary>
/// Cameras rendered by hand receive current render callbacks and screen panels without ticking their scene.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ManualRenderSnapshotsTests
{
	/// <summary>
	/// Render preparation collects scene state on the engine's main thread.
	/// </summary>
	[TestInitialize]
	public void Initialize() => ThreadSafe.MarkMainThread();

	sealed class RenderProbe : Component.IRenderThread
	{
		/// <summary>
		/// Number of draw-eligibility queries delivered by the scene.
		/// </summary>
		public int Calls { get; private set; }

		void Component.IRenderThread.OnRenderStage( CameraComponent camera, Stage stage ) { }

		bool Component.IRenderThread.DrawsAt( CameraComponent camera, Stage stage )
		{
			Calls++;
			return false;
		}
	}

	/// <summary>
	/// Manual preparation captures newly added callbacks and drops removed callbacks on the next capture.
	/// </summary>
	[TestMethod]
	public void ManualCaptureRefreshesCallbacksWithoutATick()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			var first = new RenderProbe();
			scene.AddObjectToDirectory( first );

			scene.PrepareSceneForRendering();
			scene.RenderThreadEventDrawsAt( camera, Stage.AfterUI );
			Assert.AreEqual( 1, first.Calls );

			var second = new RenderProbe();
			scene.RemoveObjectFromDirectory( first );
			scene.AddObjectToDirectory( second );
			scene.PrepareSceneForRendering();
			scene.RenderThreadEventDrawsAt( camera, Stage.AfterUI );
			Assert.AreEqual( 1, first.Calls, "the removed callback is absent from the next capture" );
			Assert.AreEqual( 1, second.Calls, "callbacks added after the first capture are included" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Manual capture respects panel draw order, order changes and disabled panels without PreRender.
	/// </summary>
	[TestMethod]
	public void ManualCaptureRefreshesScreenPanelOrder()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var first = scene.CreateObject().Components.Create<ScreenPanel>();
			var second = scene.CreateObject().Components.Create<ScreenPanel>();
			first.ZIndex = 20;
			second.ZIndex = 10;
			scene.PrepareSceneForRendering();
			CollectionAssert.AreEqual( new[] { second, first }, scene.renderScreenPanels.ToArray() );

			first.ZIndex = 0;
			scene.PrepareSceneForRendering();
			CollectionAssert.AreEqual( new[] { first, second }, scene.renderScreenPanels.ToArray() );
			second.Enabled = false;
			scene.PrepareSceneForRendering();
			CollectionAssert.AreEqual( new[] { first }, scene.renderScreenPanels.ToArray() );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
