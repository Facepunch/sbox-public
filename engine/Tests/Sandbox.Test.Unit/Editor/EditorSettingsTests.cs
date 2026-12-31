using Editor;
using static Sandbox.Internal.GlobalToolsNamespace;

namespace EditorTests;

[TestClass, DoNotParallelize]
public class EditorSettingsTests
{
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void ShutdownSavesSettingsOnlyAfterProjectRestore( bool restored )
	{
		var originalProject = ProjectCookie;
		var originalEditor = EditorCookie;
		var settings = EditorScene.GizmoSettings;
		var originalGrid = settings.GridSpacing;
		var originalSnap = settings.SnapToGrid;
		var originalAngle = settings.AngleSpacing;
		var originalAngleSnap = settings.SnapToAngles;
		var fs = new MemoryFileSystem();
		var project = new CookieContainer( "project", true, fs );
		var editor = new CookieContainer( "tools", true, fs );
		project.StopTimer();
		editor.StopTimer();

		try
		{
			ProjectCookie = project;
			EditorCookie = editor;
			if ( restored ) EditorScene.RestoreState();
			settings.GridSpacing = 0.5f;
			settings.SnapToGrid = true;
			settings.AngleSpacing = 22.5f;
			settings.SnapToAngles = false;

			new ToolsDll().Exiting();

			var saved = new CookieContainer( "project", true, fs );
			saved.StopTimer();
			Assert.AreEqual( restored, saved.TryGet<Gizmo.SceneSettings>( "gizmo.settings", out var value ) );
			if ( restored )
			{
				Assert.AreEqual( 0.5f, value.GridSpacing );
				Assert.IsTrue( value.SnapToGrid );
				Assert.AreEqual( 22.5f, value.AngleSpacing );
				Assert.IsFalse( value.SnapToAngles );
			}
		}
		finally
		{
			settings.GridSpacing = originalGrid;
			settings.SnapToGrid = originalSnap;
			settings.AngleSpacing = originalAngle;
			settings.SnapToAngles = originalAngleSnap;
			ProjectCookie = originalProject;
			EditorCookie = originalEditor;
			EditorScene.RestoreState();
			fs.Dispose();
		}
	}

	/// <summary>
	/// Nothing ticks a game scene in the editor outside play mode; the editor's frame still resumes Task.Frame() waits,
	/// one frame per editor tick, and leaves them to the game's frame while playing.
	/// </summary>
	[TestMethod]
	public void EditorTickResumesTaskFrameOutsidePlayMode()
	{
		var wasPlaying = Game.IsPlaying;
		var previousContext = System.Threading.SynchronizationContext.Current;
		using var cancellation = new System.Threading.CancellationTokenSource();
		var task = TaskSource.Create( cancellation.Token );
		var tools = new ToolsDll();
		const int frames = 3;
		int advanced = 0;

		async System.Threading.Tasks.Task CountFrames()
		{
			for ( int i = 0; i < frames; i++ )
			{
				await task.Frame();
				advanced++;
			}
		}

		try
		{
			// Resume continuations inline, as the editor's main thread would within the tick
			System.Threading.SynchronizationContext.SetSynchronizationContext( null );
			Game.IsPlaying = false;

			var loop = CountFrames();
			Assert.AreEqual( 0, advanced, "a frame wait finished before the next frame" );

			for ( int tick = 1; tick <= frames; tick++ )
			{
				tools.Tick();
				Assert.AreEqual( tick, advanced, $"editor tick {tick} didn't advance exactly one Task.Frame()" );
			}

			Assert.IsTrue( loop.IsCompletedSuccessfully, "the Task.Frame() loop didn't finish in the editor" );

			// While playing the game scene starts frames, so the tools tick must leave the wait alone
			Game.IsPlaying = true;
			var pending = task.Frame();
			tools.Tick();
			Assert.IsFalse( pending.IsCompleted, "a tools tick in play mode resumed Task.Frame()" );

			// It's still queued for the next frame rather than dropped
			Game.IsPlaying = false;
			tools.Tick();
			Assert.IsTrue( pending.IsCompletedSuccessfully, "the wait left in play mode was lost" );
		}
		finally
		{
			Game.IsPlaying = wasPlaying;
			System.Threading.SynchronizationContext.SetSynchronizationContext( previousContext );
			cancellation.Cancel();
			Sandbox.Tasks.SyncContext.FrameStage.ReleaseCancelled();
		}
	}
}
