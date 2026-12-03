using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A camera's command lists across a hand-over (docs/reference/borealis-render-thread.md): the frame handed to the render
/// thread runs the registrations, and their flags, the camera was prepared with, while the next update changes them.
/// </summary>
[TestClass, DoNotParallelize]
public class CameraCommandListHandOverTests
{
	[TestMethod]
	public void AFrameHandedOverRunsTheCommandListsItWasPreparedWith()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.EnablePostProcessing = false;

			var removed = new CommandList( "removed" );
			var flagged = new CommandList( "flagged" );
			var added = new CommandList( "added" );
			camera.AddCommandList( removed, Stage.AfterOpaque );
			camera.AddCommandList( flagged, Stage.AfterTransparent );

			// Frame N is prepared at the extract and handed to the render thread
			camera.InitializeRendering();
			var view = camera.SceneCamera;
			RenderSync.RenderThreadDrawing = true;

			// Update N+1 removes an effect, adds one, marks another post processing (which this camera has off) and prepares
			// the camera again (a render to a texture would), while frame N draws
			camera.RemoveCommandList( removed );
			camera.AddCommandList( added, Stage.AfterOpaque );
			flagged.Flags = CommandList.Flag.PostProcess;
			camera.InitializeRendering();

			// Frame N's stages
			Assert.IsTrue( view.HasCommandLists( Stage.AfterOpaque ) );
			Assert.IsTrue( view.MayDrawAt( Stage.AfterTransparent ) );
			view.OnRenderStageHook( Stage.AfterOpaque, view );
			view.OnRenderStageHook( Stage.AfterTransparent, view );
			Assert.AreEqual( 1, removed.Replays, "frame N runs the list removed after it was handed over" );
			Assert.AreEqual( 0, added.Replays, "not the one added after" );
			Assert.AreEqual( 1, flagged.Replays, "with the flags it was prepared with" );

			// Frame N is drawn; frame N+1 is prepared with the update's changes
			RenderSync.RenderThreadDrawing = false;
			camera.InitializeRendering();
			view.OnRenderStageHook( Stage.AfterOpaque, view );
			view.OnRenderStageHook( Stage.AfterTransparent, view );
			Assert.AreEqual( 1, removed.Replays, "frame N+1 doesn't run the removed list" );
			Assert.AreEqual( 1, added.Replays, "it runs the added one" );
			Assert.AreEqual( 1, flagged.Replays, "and skips the list now marked post processing" );
		}
		finally
		{
			RenderSync.RenderThreadDrawing = false;
			scene.Destroy();
		}
	}

	/// <summary>
	/// A list disabled, another enabled, and a list inserted in a third disabled, in update N+1 while frame N draws: frame N
	/// runs them as they were enabled when it was handed over, on their own and inserted; frame N+1 as the update left them.
	/// </summary>
	[TestMethod]
	public void AFrameHandedOverRunsListsAsTheyWereEnabled()
	{
		ThreadSafe.MarkMainThread();
		var overlapping = RenderSync.Overlapping;
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			var disabled = new CommandList( "disabled after" );
			var enabled = new CommandList( "enabled after" ) { Enabled = false };
			var inserted = new CommandList( "inserted, disabled after" );
			var parent = new CommandList( "parent" );
			parent.InsertList( inserted );
			camera.AddCommandList( disabled, Stage.AfterOpaque );
			camera.AddCommandList( enabled, Stage.AfterOpaque );
			camera.AddCommandList( parent, Stage.AfterOpaque );
			camera.InitializeRendering();
			var view = camera.SceneCamera;

			// Frame N handed over; update N+1 toggles them both ways
			RenderSync.Overlapping = true;
			RenderSync.HandOver();
			RenderSync.RenderThreadDrawing = true;
			disabled.Enabled = false;
			enabled.Enabled = true;
			inserted.Enabled = false;
			Assert.IsFalse( disabled.Enabled, "the update sees its own change" );

			RenderSync.MarkRenderThread( true );
			try
			{
				view.OnRenderStageHook( Stage.AfterOpaque, view );
			}
			finally
			{
				RenderSync.MarkRenderThread( false );
			}

			Assert.AreEqual( 1, disabled.Replays, "frame N runs the list disabled after it was handed over" );
			Assert.AreEqual( 0, enabled.Replays, "not the one enabled after" );
			Assert.AreEqual( 1, inserted.Replays, "and the inserted list as it was enabled" );

			// Frame N drawn; frame N+1
			RenderSync.RenderThreadDrawing = false;
			RenderSync.Overlapping = false;
			camera.InitializeRendering();
			view.OnRenderStageHook( Stage.AfterOpaque, view );
			Assert.AreEqual( 1, disabled.Replays, "frame N+1 doesn't run the disabled list" );
			Assert.AreEqual( 1, enabled.Replays, "it runs the enabled one" );
			Assert.AreEqual( 1, inserted.Replays, "and not the disabled inserted one" );
		}
		finally
		{
			RenderSync.RenderThreadDrawing = false;
			RenderSync.Overlapping = overlapping;
			RenderSync.MarkRenderThread( false );
			scene.Destroy();
		}
	}

	/// <summary>
	/// A stage going from one list to none in update N+1: frame N plans and runs it (the early UI switch included, which the
	/// renderer skips the stage by), frame N+1 skips it.
	/// </summary>
	[TestMethod]
	public void AStageEmptiedAfterTheHandOverStillRunsInThatFrame()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			var early = new CommandList( "early ui" );
			camera.AddCommandList( early, Stage.EarlyUI );
			camera.InitializeRendering();
			var view = camera.SceneCamera;
			Assert.IsTrue( view.Attributes.GetBool( "enableEarlyUI" ) );

			RenderSync.RenderThreadDrawing = true;
			camera.RemoveCommandList( early );
			camera.InitializeRendering();
			Assert.IsTrue( view.MayDrawAt( Stage.EarlyUI ), "frame N plans the stage" );
			Assert.IsTrue( view.Attributes.GetBool( "enableEarlyUI" ), "and keeps its early UI stage" );
			view.OnRenderStageHook( Stage.EarlyUI, view );
			Assert.AreEqual( 1, early.Replays, "frame N runs the list" );

			RenderSync.RenderThreadDrawing = false;
			camera.InitializeRendering();
			Assert.IsFalse( view.MayDrawAt( Stage.EarlyUI ), "frame N+1 skips the stage" );
			Assert.IsFalse( view.Attributes.GetBool( "enableEarlyUI" ), "and its early UI stage" );
		}
		finally
		{
			RenderSync.RenderThreadDrawing = false;
			scene.Destroy();
		}
	}

	/// <summary>
	/// Two views prepared from one camera component with a list added between them: each runs the registrations it was
	/// prepared with, whichever draws first.
	/// </summary>
	[TestMethod]
	public void EachPreparedViewRunsItsOwnRegistrations()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			var first = new CommandList( "first" );
			camera.AddCommandList( first, Stage.AfterOpaque );
			camera.InitializeRendering();
			var a = camera.SceneCamera;

			var added = new CommandList( "added" );
			camera.AddCommandList( added, Stage.AfterOpaque );
			using var b = new SceneCamera( "second view" );
			camera.UpdateSceneCamera( b );

			// Drawn in the other order
			b.OnRenderStageHook( Stage.AfterOpaque, b );
			a.OnRenderStageHook( Stage.AfterOpaque, a );
			Assert.AreEqual( 2, first.Replays, "both views run the list both were prepared with" );
			Assert.AreEqual( 1, added.Replays, "only the view prepared after runs the list added between" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>A null command list is refused where it's added, and the camera still prepares.</summary>
	[TestMethod]
	public void ANullCommandListIsRefused()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			Assert.ThrowsException<System.ArgumentNullException>( () => camera.AddCommandList( null, Stage.AfterOpaque ) );
			camera.InitializeRendering();
			Assert.IsFalse( camera.SceneCamera.HasCommandLists( Stage.AfterOpaque ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// What a view's stage plan reads (<see cref="IStageContents.InputsAt"/>) comes from the registrations the view was
	/// prepared with, as what it runs does: a colour-only list removed and a geometry list added in update N+1 while frame N
	/// draws change frame N+1's inputs, not frame N's.
	/// </summary>
	[TestMethod]
	public void AFrameHandedOverPlansTheInputsItWasPreparedWith()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.EnablePostProcessing = false;

			var grab = new CommandList( "colour only" );
			grab.Attributes.GrabFrameTexture( "ColorBuffer" );
			var geometry = new CommandList( "geometry" );
			geometry.InsertList( new CommandList( "inserted" ) );
			camera.AddCommandList( grab, Stage.AfterTransparent );

			camera.InitializeRendering();
			var view = camera.SceneCamera;
			IStageContents contents = view;
			Assert.AreEqual( StageInputs.Color, contents.InputsAt( Stage.AfterTransparent, null ) );

			RenderSync.RenderThreadDrawing = true;
			camera.RemoveCommandList( grab );
			camera.AddCommandList( geometry, Stage.AfterTransparent );
			camera.InitializeRendering();
			Assert.AreEqual( StageInputs.Color, contents.InputsAt( Stage.AfterTransparent, null ), "frame N plans the list it was prepared with" );

			RenderSync.RenderThreadDrawing = false;
			camera.InitializeRendering();
			Assert.AreEqual( StageInputs.Unknown, contents.InputsAt( Stage.AfterTransparent, null ), "frame N+1 plans the list the update added" );
		}
		finally
		{
			RenderSync.RenderThreadDrawing = false;
			scene.Destroy();
		}
	}
}
