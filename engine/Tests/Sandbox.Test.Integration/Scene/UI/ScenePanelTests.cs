using Sandbox;
using Sandbox.UI;

namespace SceneTests.UI;

[TestClass]
public class ScenePanelTest
{
	/// <summary>
	/// Deleting a preview during its scene tick releases the scene and ends the panel's render work.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void DeleteDuringTickReleasesPreview( bool duringFrameStart )
	{
		var root = new RootPanel { PanelBounds = new Rect( 0, 0, 100, 100 ) };
		var panel = root.AddChild<ScenePanel>();
		panel.Style.Set( "width: 100px; height: 100px;" );
		var scene = panel.RenderScene;
		var frameStart = Sandbox.Tasks.SyncContext.FrameStage.Update;

		void DeletePreview() => panel.Delete( true );

		try
		{
			root.Layout();
			scene.UpdateTime( 0.1 );

			if ( duringFrameStart )
			{
				frameStart.Enqueue( DeletePreview );
			}
			else
			{
				scene.AddHook( GameObjectSystem.Stage.PhysicsStep, 0, DeletePreview, nameof( ScenePanelTest ), nameof( DeletePreview ) );
			}

			panel.Tick();

			Assert.IsFalse( scene.IsValid );
			Assert.IsNull( panel.RenderScene );
			Assert.IsNull( panel.RenderTexture );
		}
		finally
		{
			frameStart.Remove( DeletePreview );
			root.Delete( true );
		}
	}

	/// <summary>
	/// A panel window without its OS window and swap chain: a frame simulates its UI, as <see cref="SurfaceWindow"/>'s does
	/// before it draws.
	/// </summary>
	sealed class UndrawnWindow : SurfaceWindow, IPanelWindow
	{
		bool IPanelWindow.Frame()
		{
			Surface.Simulate();
			return true;
		}
	}

	/// <summary>
	/// A frame of the panel windows ticks the scene panels in them, and an animation event there can close its own panel. That
	/// destroys the scene while native is still dispatching from the model's animation instance, so the instance has to last
	/// until the dispatch is done, through every event left in it. The frame is <see cref="PanelWindows.FrameAll"/>, as client
	/// output and the panel apps run it: client output itself also sets the process's shader time, which can't be put back.
	/// </summary>
	[TestMethod]
	public void WindowFrameKeepsTheInstanceOfAPanelItsAnimationEventCloses()
	{
		using var skeleton = Sandbox.Animation.Skeleton.Builder.AddBone( "root", Transform.Zero ).Create();
		var clipBuilder = Sandbox.Animation.Clip.Builder;
		clipBuilder.Skeleton = skeleton;
		clipBuilder.AddFrame( [Transform.Zero], Transform.Zero );
		clipBuilder.AddFrame( [Transform.Zero], Transform.Zero );
		using var clip = clipBuilder.Create();

		// The clip raises its tag from the first update
		var builder = Sandbox.Animation.Graph.Builder.WithSkeleton( skeleton );
		using var graph = builder.Create( builder.Clip( clip, new Sandbox.Animation.GraphBuilder.ClipSettings { GraphEvents = ["close"] } ) );

		using var surface = new UISurface { Size = new Vector2( 100, 100 ) };
		using var window = new UndrawnWindow();
		window.Attach( surface );
		var panel = window.Root.AddChild<ScenePanel>();
		var scene = panel.RenderScene;

		var renderer = scene.CreateObject().Components.Create<SkinnedModelRenderer>();
		renderer.Model = Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create();
		renderer.Animation.Graph = graph;

		SceneModel model = null;
		bool sceneLeft = true;
		bool hadInstance = false;
		renderer.OnAnimTagEvent = _ =>
		{
			if ( model is not null ) return;

			model = renderer.SceneModel;
			panel.Delete( true );
			sceneLeft = scene.IsValid;
			hadInstance = model.animNative.HasInstance;
		};

		for ( int frame = 0; frame < 5 && model is null; frame++ ) PanelWindows.FrameAll();

		Assert.IsNotNull( model, "the windows' frame ticks the panel's scene, which raises the clip's tag" );
		Assert.IsFalse( sceneLeft, "the handler's close destroys the scene" );
		Assert.IsTrue( hadInstance, "the instance is kept while native dispatches from it" );
		Assert.IsFalse( model.animNative.HasInstance, "the instance is destroyed once the dispatch is done" );

		// Native reads a sequence's events from the instance between handlers and clears them on it after the last, so a panel
		// closed on the first has it read again. This comes second: native doesn't touch the instance after the tag's handler,
		// so one destroyed too early fails an assert above and isn't read here once freed.
		var jumpPanel = window.Root.AddChild<ScenePanel>();
		var jumpScene = jumpPanel.RenderScene;
		SkinnedModelRenderer jumpRenderer;
		using ( jumpScene.Push() )
		{
			jumpRenderer = jumpScene.CreateObject().Components.Create<SkinnedModelRenderer>();
			jumpRenderer.Model = Model.Load( "models/citizen_human/human.vmdl" );
			jumpRenderer.UseAnimGraph = false;
			jumpRenderer.Sequence.Name = "Jump_Standing";
			jumpRenderer.Sequence.Looping = true;
		}

		// Both of the jump's footsteps wait on the instance for the frame that dispatches them, as after a long frame
		var jumper = jumpRenderer.SceneModel;
		for ( int i = 0; i < 60 && jumper.animNative.PendingAnimationEvents() < 2; i++ ) jumper.Update( 1f / 30 );
		var pending = jumper.animNative.PendingAnimationEvents();
		Assert.IsTrue( pending >= 2, "the jump's two footsteps wait to be run together" );

		int footsteps = 0;
		int withInstance = 0;
		jumpRenderer.OnFootstepEvent = _ =>
		{
			if ( footsteps++ == 0 ) jumpPanel.Delete( true );
			if ( jumper.animNative.HasInstance ) withInstance++;
		};

		// The scene logs what its animation update throws
		string failure = null;
		void OnMessage( LogEvent e )
		{
			if ( e.Message?.Contains( "UpdateAnimation" ) == true ) failure ??= e.Message;
		}

		Sandbox.Diagnostics.Logging.OnMessage += OnMessage;
		try
		{
			for ( int frame = 0; frame < 5 && footsteps == 0; frame++ ) PanelWindows.FrameAll();
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnMessage -= OnMessage;
		}

		// The frame's own update can add another footstep to the ones that waited
		Assert.IsFalse( jumpScene.IsValid, "the first footstep's close destroys the scene" );
		Assert.IsTrue( footsteps >= pending, $"native reads the rest of the events after the close: {footsteps} of {pending}" );
		Assert.AreEqual( footsteps, withInstance, "the instance is kept for every event" );
		Assert.IsFalse( jumper.animNative.HasInstance, "the instance is destroyed once its events have run" );
		Assert.IsNull( failure, "the renderer the close destroyed isn't dispatched from again" );
	}

	/// <summary>
	/// A resize replaces the panel's target; the old one is disposed at the frame's end, not while the frame (on the render
	/// thread too) may still draw the panel with it, and so is the last one when the panel's deleted. Resized again and again,
	/// each old one goes at its frame's end while the new one renders.
	/// </summary>
	[TestMethod]
	public void ReplacedTargetsLastUntilTheFramesEnd()
	{
		var root = new RootPanel { PanelBounds = new Rect( 0, 0, 200, 200 ) };
		var panel = root.AddChild<ScenePanel>();
		try
		{
			panel.Style.Set( "width: 100px; height: 100px;" );
			root.Layout();
			panel.Tick();
			var old = panel.RenderTexture;
			Assert.IsNotNull( old );

			for ( int i = 0; i < 4; i++ )
			{
				panel.Style.Set( $"width: {60 + i * 20}px; height: 100px;" );
				root.Layout();
				panel.Tick();
				var current = panel.RenderTexture;
				Assert.AreNotSame( old, current, $"resize {i}: a new target" );
				Assert.IsTrue( old.IsValid, $"resize {i}: the old target lasts the frame" );

				EngineLoop.DrainFrameEndDisposables();
				Assert.IsFalse( old.IsValid, $"resize {i}: gone at the frame's end" );
				Assert.IsTrue( current.IsValid, $"resize {i}: the new one renders" );
				old = current;
			}

			panel.Delete( true );
			Assert.IsTrue( old.IsValid, "deleted: its target lasts the frame too" );
			EngineLoop.DrainFrameEndDisposables();
			Assert.IsFalse( old.IsValid, "and goes at its end" );
		}
		finally
		{
			root.Delete( true );
			EngineLoop.DrainFrameEndDisposables();
		}
	}

	/// <summary>
	/// A panel's scene ticks in the game's frame. That isn't the game scene's next frame, so it leaves its waits alone.
	/// </summary>
	[TestMethod]
	public void TickingAPreviewLeavesTheGamesWaits()
	{
		var game = new Scene();
		var panel = new ScenePanel();

		try
		{
			using var scope = game.Push();
			var gameObject = game.CreateObject();
			var previewObject = panel.RenderScene.CreateObject();
			game.GameTick();
			panel.Tick();

			var frame = gameObject.Task.Frame();
			var previewFrame = previewObject.Task.Frame();

			panel.Tick();
			Assert.IsFalse( frame.IsCompleted, "The preview's tick ended the game's wait" );
			Assert.IsTrue( previewFrame.IsCompleted );

			game.GameTick();
			Assert.IsTrue( frame.IsCompletedSuccessfully );
		}
		finally
		{
			panel.Delete( true );
			game.Destroy();
		}
	}

	[TestMethod]
	public void OwnedSceneIsNotInAll()
	{
		var preview = new ScenePanel();
		var assigned = new Scene();
		var other = new ScenePanel { RenderScene = assigned };

		try
		{
			Assert.IsFalse( Scene.All.Contains( preview.RenderScene ), "A preview scene, like the menu's, was visible to game code" );
			Assert.IsTrue( Scene.All.Contains( assigned ), "A scene given to a ScenePanel lost its visibility" );
		}
		finally
		{
			preview.Delete();
			other.Delete();
			assigned.Destroy();
		}
	}

	[TestMethod]
	public void Delete_DestroysOwnedScene()
	{
		var panel = new ScenePanel();
		var ownedScene = panel.RenderScene;

		Assert.IsTrue( ownedScene.IsValid() );

		panel.Delete();

		Assert.IsFalse( ownedScene.IsValid() );
	}

	[TestMethod]
	public void DeleteParent_DestroysOwnedScene()
	{
		var parent = new Panel();
		var panel = parent.AddChild<ScenePanel>();
		var ownedScene = panel.RenderScene;

		Assert.IsTrue( ownedScene.IsValid() );

		// Deleting the parent tears down its children without calling their Delete
		parent.Delete( true );

		Assert.IsFalse( ownedScene.IsValid() );
		Assert.IsNull( panel.RenderScene );
	}

	[TestMethod]
	public void DeleteParent_DoesNotDestroyExternalScene()
	{
		var parent = new Panel();
		var panel = parent.AddChild<ScenePanel>();
		var externalScene = new Scene();

		panel.RenderScene = externalScene;
		parent.Delete( true );

		Assert.IsTrue( externalScene.IsValid() );

		externalScene.Destroy();
	}

	[TestMethod]
	public void Delete_DoesNotDestroyExternalScene()
	{
		var panel = new ScenePanel();
		var externalScene = new Scene();

		panel.RenderScene = externalScene;
		panel.Delete();

		Assert.IsTrue( externalScene.IsValid() );

		externalScene.Destroy();
	}

	[TestMethod]
	public void SetRenderScene_DestroysOwnedSceneWhenReplaced()
	{
		var panel = new ScenePanel();
		var ownedScene = panel.RenderScene;

		Assert.IsTrue( ownedScene.IsValid() );

		var externalScene = new Scene();
		panel.RenderScene = externalScene;

		Assert.IsFalse( ownedScene.IsValid() );
		Assert.IsTrue( externalScene.IsValid() );
		Assert.AreSame( externalScene, panel.RenderScene );

		panel.Delete();
		externalScene.Destroy();
	}

	[TestMethod]
	public void SetRenderScene_SameInstancePreservesOwnership()
	{
		var panel = new ScenePanel();
		var ownedScene = panel.RenderScene;

		// Re-assign the same scene (usually happens on hotload)
		panel.RenderScene = ownedScene;

		// Ownership should be preserved (so Delete() should destroy it here)
		panel.Delete();

		Assert.IsFalse( ownedScene.IsValid() );
	}
}
