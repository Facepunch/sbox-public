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
