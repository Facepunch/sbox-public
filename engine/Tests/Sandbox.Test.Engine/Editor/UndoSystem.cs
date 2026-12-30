using Editor;
using Sandbox.Helpers;
using System;
using System.Collections.Generic;

namespace EditorTests;

[TestClass]
public class UndoSystemTest
{
	/// <summary>
	/// A direct authored edit must stop a bake save even when the bake has already marked the scene dirty.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void BakeSaveDetectsDirectEditOnDirtyScene()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var scope = scene.Push();
		var session = new GameEditorSession( null, scene );
		try
		{
			var revision = session.UndoSystem.DocumentRevision;
			scene.Editor.MarkBakeReferencesChanged();
			Assert.IsTrue( session.HasUnsavedChanges );
			Assert.AreEqual( revision, session.UndoSystem.DocumentRevision );

			session.HasUnsavedChanges = true;
			Assert.ThrowsException<InvalidOperationException>( () => session.SaveBakeReferences( revision ) );
			Assert.IsTrue( session.HasUnsavedChanges );
		}
		finally
		{
			session.Destroy();
		}
	}

	/// <summary>Editor session without a dock, standing in for an open scene or prefab tab.</summary>
	private sealed class PlayTestSession( Scene scene ) : GameEditorSession( null, scene )
	{
		public override bool IsPlaying => false;
	}

	/// <summary>
	/// Press play in game mode with a game scene already loaded, then put the global play state back.
	/// </summary>
	private static void PlayGameMode( Scene gameScene, Action verify, params SceneEditorSession[] sessions ) => Play( true, gameScene, verify, sessions );

	/// <summary>
	/// Press play, then put the global play state back.
	/// </summary>
	private static void Play( bool playMode, Scene gameScene, Action verify, SceneEditorSession[] sessions, SceneEditorSession requestedSession = null )
	{
		var previousLoading = LoadingScreen.IsVisible;
		var previousTitle = LoadingScreen.Title;
		var previousScene = Game.ActiveScene;
		var previousPlaying = Game.IsPlaying;
		var previousInstance = IGameInstance.Current;
		try
		{
			// The editor creates the mixer when it bootstraps, and play stores its state
			if ( Sandbox.Audio.Mixer.Master is null )
				Sandbox.Audio.Mixer.ResetToDefault();

			// Without a game instance to load the startup scene, play uses the active scene
			IGameInstance.Current = null;
			Game.ActiveScene = gameScene;

			EditorScene.Play( playMode, requestedSession );
			verify();
		}
		finally
		{
			// Sessions stop the game when they're destroyed while playing
			Game.IsPlaying = false;
			foreach ( var session in sessions )
				session?.Destroy();
			if ( gameScene.IsValid() )
				gameScene.Destroy();

			Game.ActiveScene = previousScene;
			Game.IsPlaying = previousPlaying;
			IGameInstance.Current = previousInstance;
			LoadingScreen.IsVisible = previousLoading;
			LoadingScreen.Title = previousTitle;
		}
	}

	/// <summary>
	/// Run frames until the played scene has loaded, and return the object its selection carried over to.
	/// </summary>
	private static GameObject FinishLoading( SceneEditorSession gameSession, Sandbox.Tasks.ExpirableSynchronizationContext mainThread )
	{
		// Carrying the selection over is the last thing the load does
		LoadingScreen.SkipIntro();
		for ( var frame = 0; frame < 1000 && !gameSession.Selection.Any(); frame++ )
		{
			gameSession.Scene.GameTick();
			mainThread.ProcessQueue();
			System.Threading.Thread.Sleep( 1 );
		}

		var played = gameSession.Selection.OfType<GameObject>().SingleOrDefault();
		Assert.IsNotNull( played, "The scene must finish loading with its selection carried over." );
		return played;
	}

	/// <summary>
	/// Close the last used scene, which leaves nothing recent to play in.
	/// </summary>
	private static void ForgetRecentScene()
	{
		var closedSession = new PlayTestSession( Scene.CreateEditorScene() );
		closedSession.MakeActive();
		EditorScene.SceneEditorTick();
		closedSession.Destroy();
	}

	/// <summary>
	/// Game-mode play while a prefab tab is active must start in the last used scene tab, leaving the prefab untouched (sbox-public #377).
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void GameModePlayFromPrefabTabPlaysInRecentScene()
	{
		ThreadSafe.MarkMainThread();
		var recentSession = new PlayTestSession( Scene.CreateEditorScene() );
		// Sits next to the prefab, so picking the neighbour instead of the last used scene fails
		var neighbourSession = new PlayTestSession( Scene.CreateEditorScene() );
		var prefabSession = new PlayTestSession( PrefabScene.CreateForEditing() );
		var gameScene = new Scene();

		recentSession.MakeActive();
		EditorScene.SceneEditorTick();
		prefabSession.MakeActive();

		PlayGameMode( gameScene, () =>
		{
			Assert.IsNull( prefabSession.GameSession, "The prefab tab must not be played in." );
			Assert.IsNull( neighbourSession.GameSession );
			Assert.IsNotNull( recentSession.GameSession, "The last used scene tab must be played in." );
			Assert.AreSame( gameScene, recentSession.GameSession.Scene );
			Assert.AreSame( recentSession, recentSession.GameSession.Parent );
			Assert.AreSame( recentSession.GameSession, SceneEditorSession.Active );
		}, prefabSession, neighbourSession, recentSession );
	}

	/// <summary>
	/// With no recently used scene, playing from a prefab tab must fall back to the neighbouring scene tab (sbox-public #377).
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void PlayFromPrefabTabFallsBackToNeighbouringScene()
	{
		ThreadSafe.MarkMainThread();
		ForgetRecentScene();

		var sceneSession = new PlayTestSession( Scene.CreateEditorScene() );
		var prefabSession = new PlayTestSession( PrefabScene.CreateForEditing() );
		var gameScene = new Scene();
		prefabSession.MakeActive();

		PlayGameMode( gameScene, () =>
		{
			Assert.IsNull( prefabSession.GameSession, "The prefab tab must not be played in." );
			Assert.IsNotNull( sceneSession.GameSession, "The neighbouring scene tab must be played in." );
			Assert.AreSame( gameScene, sceneSession.GameSession.Scene );
			Assert.AreSame( sceneSession.GameSession, SceneEditorSession.Active );
		}, prefabSession, sceneSession );
	}

	/// <summary>
	/// The fallback is the closest scene tab on either side of the prefab, not the first one to the left. The left one wins a tie.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	[DataRow( true )]
	[DataRow( false )]
	public void PlayFromPrefabTabFallsBackToClosestScene( bool prefabBetween )
	{
		ThreadSafe.MarkMainThread();
		ForgetRecentScene();

		// Scene, (prefab,) active prefab, scene
		var leftSession = new PlayTestSession( Scene.CreateEditorScene() );
		var betweenSession = prefabBetween ? new PlayTestSession( PrefabScene.CreateForEditing() ) : null;
		var prefabSession = new PlayTestSession( PrefabScene.CreateForEditing() );
		var rightSession = new PlayTestSession( Scene.CreateEditorScene() );
		var gameScene = new Scene();
		prefabSession.MakeActive();

		var (closest, other) = prefabBetween ? (rightSession, leftSession) : (leftSession, rightSession);

		PlayGameMode( gameScene, () =>
		{
			Assert.IsNull( prefabSession.GameSession, "The prefab tab must not be played in." );
			Assert.IsNull( betweenSession?.GameSession );
			Assert.IsNull( other.GameSession, "A closer scene tab must be preferred." );
			Assert.IsNotNull( closest.GameSession, "The closest scene tab must be played in." );
			Assert.AreSame( gameScene, closest.GameSession.Scene );
			Assert.AreSame( closest.GameSession, SceneEditorSession.Active );
		}, prefabSession, betweenSession, leftSession, rightSession );
	}

	/// <summary>
	/// Playing the scene itself from a prefab tab must load the last used scene into its own tab, and carry its selection over
	/// once it has loaded (sbox-public #377).
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void ScenePlayFromPrefabTabLoadsRecentScene()
	{
		ThreadSafe.MarkMainThread();
		var recentSession = new PlayTestSession( Scene.CreateEditorScene() );
		var neighbourSession = new PlayTestSession( Scene.CreateEditorScene() );
		var prefabSession = new PlayTestSession( PrefabScene.CreateForEditing() );

		var selected = recentSession.Scene.CreateObject();
		selected.Name = "Recent Scene Object";
		recentSession.Selection.Add( selected );

		recentSession.MakeActive();
		EditorScene.SceneEditorTick();
		prefabSession.MakeActive();

		// The load continues over the next frames, on the main thread
		var mainThread = new Sandbox.Tasks.ExpirableSynchronizationContext( false );
		using var contextScope = Sandbox.Tasks.SyncContext.Scope( mainThread );

		Play( false, null, () =>
		{
			Assert.IsNull( prefabSession.GameSession, "The prefab tab must not be played in." );
			Assert.IsNull( neighbourSession.GameSession );
			Assert.IsNotNull( recentSession.GameSession, "The last used scene tab must be played in." );

			var gameSession = recentSession.GameSession;
			var gameScene = gameSession.Scene;
			Assert.AreSame( Game.ActiveScene, gameScene );
			Assert.AreSame( gameSession, SceneEditorSession.Active );

			var played = FinishLoading( gameSession, mainThread );
			Assert.AreEqual( selected.Id, played.Id );
			Assert.AreEqual( selected.Name, played.Name );
			Assert.AreSame( gameScene, played.Scene );

			Assert.IsTrue( Game.IsPlaying );
			Assert.AreSame( gameSession, recentSession.GameSession );
			Assert.IsNull( prefabSession.GameSession );
			Assert.IsFalse( LoadingScreen.IsVisible );
		}, [prefabSession, neighbourSession, recentSession] );
	}

	/// <summary>
	/// Asking to play a prefab session explicitly must play in the scene tab instead, in both play modes and whichever of
	/// the two tabs is active (sbox-public #377).
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	[DataRow( true, true )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( false, false )]
	public void PlayExplicitPrefabSessionPlaysInScene( bool playMode, bool prefabActive )
	{
		ThreadSafe.MarkMainThread();
		var recentSession = new PlayTestSession( Scene.CreateEditorScene() );
		// Sits next to the prefab, so picking the neighbour instead of the last used scene fails
		var neighbourSession = new PlayTestSession( Scene.CreateEditorScene() );
		var prefabSession = new PlayTestSession( PrefabScene.CreateForEditing() );

		var selected = recentSession.Scene.CreateObject();
		selected.Name = "Recent Scene Object";
		recentSession.Selection.Add( selected );

		recentSession.MakeActive();
		EditorScene.SceneEditorTick();
		if ( prefabActive )
			prefabSession.MakeActive();

		// Playing the scene loads it over the next frames, on the main thread
		var mainThread = new Sandbox.Tasks.ExpirableSynchronizationContext( false );
		using var contextScope = Sandbox.Tasks.SyncContext.Scope( mainThread );

		// Game mode plays the scene the game has already loaded, scene mode makes its own
		var loadedScene = playMode ? new Scene() : null;

		Play( playMode, loadedScene, () =>
		{
			Assert.IsNull( prefabSession.GameSession, "The prefab tab must not be played in." );
			Assert.IsNull( neighbourSession.GameSession );
			Assert.IsNotNull( recentSession.GameSession, "The last used scene tab must be played in." );
			Assert.AreSame( Game.ActiveScene, recentSession.GameSession.Scene );
			Assert.AreSame( recentSession.GameSession, SceneEditorSession.Active );

			if ( playMode )
			{
				Assert.AreSame( loadedScene, recentSession.GameSession.Scene );
				return;
			}

			// The scene's contents must be loaded, not the prefab's
			var played = FinishLoading( recentSession.GameSession, mainThread );
			Assert.AreEqual( selected.Id, played.Id );
			Assert.AreEqual( selected.Name, played.Name );
		}, [prefabSession, neighbourSession, recentSession], prefabSession );
	}

	/// <summary>
	/// Asking to play a scene session explicitly must play in that one, not in the active tab or the last used scene.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	[DataRow( true, true )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( false, false )]
	public void PlayExplicitSceneSessionPlaysInRequestedScene( bool playMode, bool prefabActive )
	{
		ThreadSafe.MarkMainThread();
		var requestedSession = new PlayTestSession( Scene.CreateEditorScene() );
		var recentSession = new PlayTestSession( Scene.CreateEditorScene() );
		var prefabSession = new PlayTestSession( PrefabScene.CreateForEditing() );

		var selected = requestedSession.Scene.CreateObject();
		selected.Name = "Requested Scene Object";
		requestedSession.Selection.Add( selected );

		recentSession.MakeActive();
		EditorScene.SceneEditorTick();
		if ( prefabActive )
			prefabSession.MakeActive();

		// Playing the scene loads it over the next frames, on the main thread
		var mainThread = new Sandbox.Tasks.ExpirableSynchronizationContext( false );
		using var contextScope = Sandbox.Tasks.SyncContext.Scope( mainThread );

		// Game mode plays the scene the game has already loaded, scene mode makes its own
		var loadedScene = playMode ? new Scene() : null;

		Play( playMode, loadedScene, () =>
		{
			Assert.IsNull( prefabSession.GameSession, "The prefab tab must not be played in." );
			Assert.IsNull( recentSession.GameSession, "The last used scene must not replace the requested one." );
			Assert.IsNotNull( requestedSession.GameSession, "The requested scene tab must be played in." );
			Assert.AreSame( Game.ActiveScene, requestedSession.GameSession.Scene );
			Assert.AreSame( requestedSession.GameSession, SceneEditorSession.Active );

			if ( playMode )
			{
				Assert.AreSame( loadedScene, requestedSession.GameSession.Scene );
				return;
			}

			// The requested scene's contents must be loaded
			var played = FinishLoading( requestedSession.GameSession, mainThread );
			Assert.AreEqual( selected.Id, played.Id );
			Assert.AreEqual( selected.Name, played.Name );
		}, [prefabSession, recentSession, requestedSession], requestedSession );
	}

	/// <summary>
	/// Undo and redo on a brand new system should fail gracefully.
	/// </summary>
	[TestMethod]
	public void EmptySystemReturnsFalse()
	{
		var undo = new UndoSystem();

		Assert.IsFalse( undo.Undo() );
		Assert.IsFalse( undo.Redo() );
		Assert.AreEqual( 0, undo.Back.Count );
		Assert.AreEqual( 0, undo.Forward.Count );
	}

	/// <summary>
	/// Inserting an entry should push it onto the back stack and fill in the metadata.
	/// </summary>
	[TestMethod]
	public void InsertPushesOntoBackStack()
	{
		var undo = new UndoSystem();

		var entry = undo.Insert( "My Change", () => { } );

		Assert.IsNotNull( entry );
		Assert.AreEqual( "My Change", entry.Name );
		Assert.AreEqual( 1, undo.Back.Count );
		Assert.AreEqual( 0, undo.Forward.Count );
		Assert.AreSame( entry, undo.Back.Peek() );
	}

	/// <summary>
	/// Undo should invoke the undo action, move the entry to the forward stack and
	/// raise <see cref="UndoSystem.OnUndo"/>.
	/// </summary>
	[TestMethod]
	public void UndoInvokesActionAndMovesEntryForward()
	{
		var undo = new UndoSystem();
		var value = 1;

		UndoSystem.Entry undoneEntry = null;
		undo.OnUndo = e => undoneEntry = e;

		var entry = undo.Insert( "Set Value", () => value = 0, () => value = 1 );

		Assert.IsTrue( undo.Undo() );
		Assert.AreEqual( 0, value );
		Assert.AreEqual( 0, undo.Back.Count );
		Assert.AreEqual( 1, undo.Forward.Count );
		Assert.AreSame( entry, undoneEntry );
	}

	/// <summary>
	/// Redo should invoke the redo action, move the entry back onto the back stack and
	/// raise <see cref="UndoSystem.OnRedo"/>.
	/// </summary>
	[TestMethod]
	public void RedoInvokesActionAndMovesEntryBack()
	{
		var undo = new UndoSystem();
		var value = 1;

		UndoSystem.Entry redoneEntry = null;
		undo.OnRedo = e => redoneEntry = e;

		var entry = undo.Insert( "Set Value", () => value = 0, () => value = 1 );

		Assert.IsTrue( undo.Undo() );
		Assert.IsTrue( undo.Redo() );

		Assert.AreEqual( 1, value );
		Assert.AreEqual( 1, undo.Back.Count );
		Assert.AreEqual( 0, undo.Forward.Count );
		Assert.AreSame( entry, redoneEntry );
	}

	/// <summary>
	/// Entries should undo in reverse insertion order and redo in insertion order.
	/// </summary>
	[TestMethod]
	public void UndoRedoRoundTripRunsInOrder()
	{
		var undo = new UndoSystem();
		var order = new List<string>();

		undo.Insert( "First", () => order.Add( "undo first" ), () => order.Add( "redo first" ) );
		undo.Insert( "Second", () => order.Add( "undo second" ), () => order.Add( "redo second" ) );

		Assert.IsTrue( undo.Undo() );
		Assert.IsTrue( undo.Undo() );
		Assert.IsFalse( undo.Undo() );

		Assert.IsTrue( undo.Redo() );
		Assert.IsTrue( undo.Redo() );
		Assert.IsFalse( undo.Redo() );

		CollectionAssert.AreEqual( new[] { "undo second", "undo first", "redo first", "redo second" }, order );
	}

	/// <summary>
	/// Inserting a new entry should wipe the forward stack, so you can't redo into a
	/// state that no longer makes sense.
	/// </summary>
	[TestMethod]
	public void InsertClearsForwardStack()
	{
		var undo = new UndoSystem();

		undo.Insert( "First", () => { } );
		Assert.IsTrue( undo.Undo() );
		Assert.AreEqual( 1, undo.Forward.Count );

		undo.Insert( "Second", () => { } );

		Assert.AreEqual( 0, undo.Forward.Count );
		Assert.IsFalse( undo.Redo() );
	}

	/// <summary>
	/// An undo action that throws shouldn't propagate - the entry still moves to the
	/// forward stack and the undo counts as handled.
	/// </summary>
	[TestMethod]
	public void UndoSwallowsExceptionFromAction()
	{
		var undo = new UndoSystem();

		undo.Insert( "Broken", () => throw new InvalidOperationException( "boom" ) );

		Assert.IsTrue( undo.Undo() );
		Assert.AreEqual( 0, undo.Back.Count );
		Assert.AreEqual( 1, undo.Forward.Count );
	}

	/// <summary>
	/// A locked entry acts as a barrier - undoing it reports failure, doesn't raise
	/// <see cref="UndoSystem.OnUndo"/> and the entry stays on the back stack. Note the
	/// undo action itself still runs each attempt.
	/// </summary>
	[TestMethod]
	public void LockedEntryStaysOnBackStack()
	{
		var undo = new UndoSystem();
		var invoked = 0;
		var undoEvents = 0;

		undo.OnUndo = _ => undoEvents++;

		var entry = undo.Insert( "Barrier", () => invoked++ );
		entry.Locked = true;

		Assert.IsFalse( undo.Undo() );
		Assert.IsFalse( undo.Undo() );

		Assert.AreEqual( 2, invoked );
		Assert.AreEqual( 0, undoEvents );
		Assert.AreEqual( 1, undo.Back.Count );
		Assert.AreEqual( 0, undo.Forward.Count );
	}

	/// <summary>
	/// Entries with null actions should still flow between the stacks without throwing.
	/// </summary>
	[TestMethod]
	public void NullActionsAreTolerated()
	{
		var undo = new UndoSystem();

		undo.Insert( "No Actions", null, null );

		Assert.IsTrue( undo.Undo() );
		Assert.IsTrue( undo.Redo() );
	}

	/// <summary>
	/// <see cref="UndoSystem.Initialize"/> should clear all history.
	/// </summary>
	[TestMethod]
	public void InitializeClearsHistory()
	{
		var undo = new UndoSystem();

		undo.Insert( "First", () => { } );
		undo.Insert( "Second", () => { } );
		Assert.IsTrue( undo.Undo() );

		undo.Initialize();

		Assert.AreEqual( 0, undo.Back.Count );
		Assert.AreEqual( 0, undo.Forward.Count );
		Assert.IsFalse( undo.Undo() );
		Assert.IsFalse( undo.Redo() );
	}
}
