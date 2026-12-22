using Sandbox.Rendering;
using Sandbox.UI;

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

	/// <summary>
	/// <c>r_ui 0</c> hides screen panels: a camera whose only early UI is a screen panel no longer plans that stage.
	/// </summary>
	[TestMethod]
	public void RUiZeroStopsCamerasDrawingScreenPanels()
	{
		Assert.IsNotNull( ConVarSystem.Find( "r_ui" ), "r_ui exists" );
		var previous = ConsoleSystem.GetValue( "r_ui" );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			var panel = scene.CreateObject().Components.Create<ScreenPanel>();
			panel.Timing = ScreenPanel.RenderTiming.BeforePostProcess;

			ConsoleSystem.SetValue( "r_ui", "1" );
			scene.PrepareSceneForRendering();
			camera.InitializeRendering();
			Assert.IsTrue( camera.SceneCamera.Attributes.GetBool( "enableEarlyUI" ), "the screen panel is drawn with r_ui 1" );

			ConsoleSystem.SetValue( "r_ui", "0" );
			scene.PrepareSceneForRendering();
			camera.InitializeRendering();
			Assert.IsFalse( camera.SceneCamera.Attributes.GetBool( "enableEarlyUI" ), "r_ui 0 hides the screen panel" );
		}
		finally
		{
			ConsoleSystem.SetValue( "r_ui", previous ?? "1" );
			scene.Destroy();
		}
	}

	/// <summary>
	/// <c>r_ui 0</c> stops the camera's UI stages submitting screen panels at either timing, even while an EarlyUI command
	/// list keeps that stage running, and <c>r_ui 1</c> draws them again.
	/// </summary>
	[TestMethod]
	public void RUiTogglesScreenPanelDrawSubmissionsAtBothTimings()
	{
		Assert.IsNotNull( ConVarSystem.Find( "r_ui" ), "r_ui exists" );
		var previous = ConsoleSystem.GetValue( "r_ui" );

		var scene = new Scene();
		using var scope = scene.Push();
		var earlyList = new CommandList( "r_ui EarlyUI" );
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.AddCommandList( earlyList, Stage.EarlyUI );

			var hud = scene.CreateObject().Components.Create<ScreenPanel>();
			var early = scene.CreateObject().Components.Create<ScreenPanel>();
			early.Timing = ScreenPanel.RenderTiming.BeforePostProcess;
			var hudRoot = PrepareRoot( hud );
			var earlyRoot = PrepareRoot( early );

			void DrawUIStages( string ui )
			{
				ConsoleSystem.SetValue( "r_ui", ui );
				scene.PrepareSceneForRendering();
				camera.InitializeRendering();
				Assert.IsTrue( camera.SceneCamera.Attributes.GetBool( "enableEarlyUI" ), $"EarlyUI runs for its command list with r_ui {ui}" );

				// The renderer's entry point for each camera stage: EarlyUI draws BeforePostProcess panels, UI the rest
				var managed = (IManagedCamera)camera.SceneCamera;
				managed.OnRenderStage( Stage.EarlyUI );
				managed.OnRenderStage( Stage.UI );
			}

			DrawUIStages( "1" );
			Assert.AreEqual( 1L, earlyRoot.Stats.RenderCount, "BeforePostProcess panel drawn at EarlyUI with r_ui 1" );
			Assert.AreEqual( 1L, hudRoot.Stats.RenderCount, "AfterPostProcess panel drawn at UI with r_ui 1" );

			DrawUIStages( "0" );
			Assert.AreEqual( 1L, earlyRoot.Stats.RenderCount, "r_ui 0 hides the BeforePostProcess panel" );
			Assert.AreEqual( 1L, hudRoot.Stats.RenderCount, "r_ui 0 hides the AfterPostProcess panel" );

			DrawUIStages( "1" );
			Assert.AreEqual( 2L, earlyRoot.Stats.RenderCount, "r_ui 1 draws the BeforePostProcess panel again" );
			Assert.AreEqual( 2L, hudRoot.Stats.RenderCount, "r_ui 1 draws the AfterPostProcess panel again" );
		}
		finally
		{
			ConsoleSystem.SetValue( "r_ui", previous ?? "1" );
			earlyList.Reset();
			scene.Destroy();
		}
	}

	/// <summary>
	/// <c>r_ui</c> changing between a camera's preparation and its render-thread UI stages doesn't split the frame: both
	/// timings follow the value the frame was prepared with, matching its EarlyUI plan.
	/// </summary>
	[TestMethod]
	public void RUiChangedMidFrameKeepsBothScreenPanelTimingsConsistent()
	{
		Assert.IsNotNull( ConVarSystem.Find( "r_ui" ), "r_ui exists" );
		var previous = ConsoleSystem.GetValue( "r_ui" );

		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			var hud = scene.CreateObject().Components.Create<ScreenPanel>();
			var early = scene.CreateObject().Components.Create<ScreenPanel>();
			early.Timing = ScreenPanel.RenderTiming.BeforePostProcess;
			var hudRoot = PrepareRoot( hud );
			var earlyRoot = PrepareRoot( early );

			void DrawFrame( string preparedWith, string renderedWith )
			{
				ConsoleSystem.SetValue( "r_ui", preparedWith );
				scene.PrepareSceneForRendering();
				camera.InitializeRendering();

				// The convar flips after the frame was planned, before the render thread runs its UI stages
				ConsoleSystem.SetValue( "r_ui", renderedWith );
				var managed = (IManagedCamera)camera.SceneCamera;
				managed.OnRenderStage( Stage.EarlyUI );
				managed.OnRenderStage( Stage.UI );
			}

			DrawFrame( "0", "1" );
			Assert.IsFalse( camera.SceneCamera.Attributes.GetBool( "enableEarlyUI" ), "frame prepared with r_ui 0 plans no EarlyUI" );
			Assert.AreEqual( 0L, earlyRoot.Stats.RenderCount, "BeforePostProcess panel stays hidden for a frame prepared with r_ui 0" );
			Assert.AreEqual( 0L, hudRoot.Stats.RenderCount, "AfterPostProcess panel stays hidden for a frame prepared with r_ui 0" );

			DrawFrame( "1", "0" );
			Assert.IsTrue( camera.SceneCamera.Attributes.GetBool( "enableEarlyUI" ), "frame prepared with r_ui 1 plans EarlyUI" );
			Assert.AreEqual( 1L, earlyRoot.Stats.RenderCount, "BeforePostProcess panel drawn for a frame prepared with r_ui 1" );
			Assert.AreEqual( 1L, hudRoot.Stats.RenderCount, "AfterPostProcess panel drawn for a frame prepared with r_ui 1" );
		}
		finally
		{
			ConsoleSystem.SetValue( "r_ui", previous ?? "1" );
			scene.Destroy();
		}
	}

	/// <summary>
	/// Record the root's panel command list with only its render bookkeeping, so each submission of the list counts in
	/// <see cref="RootPanel.Stats"/> without needing a GPU to paint into.
	/// </summary>
	static RootPanel PrepareRoot( ScreenPanel panel )
	{
		var root = (RootPanel)panel.GetPanel();
		var commands = root.PanelCommandList;
		commands.Reset();
		root.BeginRenderStatistics( commands );
		root.EndRenderStatistics( commands, default, System.TimeSpan.Zero );
		Assert.AreEqual( 0L, root.Stats.RenderCount, "recording the list doesn't count as a draw" );
		return root;
	}
}
