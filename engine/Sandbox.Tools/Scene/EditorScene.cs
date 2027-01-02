using Sandbox.Engine;
using Sandbox.Modals;
using System;
using System.Text.Json.Nodes;

namespace Editor;

public static class EditorScene
{
	/// <summary>
	/// Should the game start in play mode when hitting play, instead of playing the active scene.
	/// </summary>
	public static bool PlayMode
	{
		get => ProjectCookie?.Get( "editor.playmode", false ) ?? false;
		set => ProjectCookie?.Set( "editor.playmode", value );
	}

	public static Gizmo.SceneSettings GizmoSettings { get; private set; } = new Gizmo.SceneSettings();
	static CookieContainer _settingsCookie;

	public static SelectionSystem Selection => SceneEditorSession.Active?.Selection;

	public static void RestoreState()
	{
		_settingsCookie = ProjectCookie;
		if ( ProjectCookie?.Get<Gizmo.SceneSettings>( $"gizmo.settings", null ) is Gizmo.SceneSettings savedSettings )
		{
			GizmoSettings = savedSettings;
		}
	}

	internal static void SaveState()
	{
		if ( ReferenceEquals( _settingsCookie, ProjectCookie ) )
			_settingsCookie.Set( "gizmo.settings", GizmoSettings );
	}

	[Shortcut( "editor.new", "CTRL+N" )]
	public static void NewScene()
	{
		var newSession = SceneEditorSession.CreateDefault();
		newSession.MakeActive();
	}

	[Shortcut( "editor.open", "CTRL+O" )]
	public static void Open()
	{
		var fd = new FileDialog( null )
		{
			Title = "Open",
			Directory = Project.Current.GetAssetsPath()
		};
		fd.SetNameFilter( "(*.scene; *.prefab)" );

		if ( !fd.Execute() ) return;

		var asset = AssetSystem.FindByPath( fd.SelectedFile );

		var session = SceneEditorSession.CreateFromPath( asset.RelativePath );

		if ( session is null )
		{
			Log.Error( $"Failed to open {fd.SelectedFile}" );
			return;
		}

		session.MakeActive();
	}

	/// <summary>
	/// Opens the given scene file for editing, if it's not already open.
	/// </summary>
	public static void OpenScene( SceneFile resource )
	{
		if ( SceneEditorSession.Resolve( resource ) is { } session )
		{
			session.MakeActive();
			return;
		}

		if ( string.IsNullOrWhiteSpace( resource.ResourcePath ) )
		{
			// Play mode has a copy of the scene file that shouldn't be edited.
			return;
		}

		session = SceneEditorSession.CreateFromPath( resource.ResourcePath );
		session?.MakeActive();
	}

	/// <summary>
	/// Opens the given prefab file for editing, if it's not already open.
	/// </summary>
	public static void OpenPrefab( PrefabFile resource )
	{
		if ( SceneEditorSession.Resolve( resource ) is PrefabEditorSession session )
		{
			session.MakeActive();
			return;
		}

		var prefabScene = PrefabScene.CreateForEditing();
		using ( prefabScene.Push() )
		{
			prefabScene.Load( resource );

			session = new PrefabEditorSession( prefabScene );
			session.MakeActive();
		}
	}

	[Shortcut( "editor.save", "CTRL+S" )]
	public static void SaveSession()
	{
		SceneEditorSession.Active?.Save( false );
	}

	[Shortcut( "editor.save-as", "CTRL+SHIFT+S" )]
	public static void SaveSessionAs()
	{
		SceneEditorSession.Active?.Save( true );
	}

	[Shortcut( "editor.save-all", "CTRL+ALT+SHIFT+S" )]
	public static void SaveAllSessions()
	{
		if ( !MaterialSession.SaveAll() && MaterialSession.Unsaved.FirstOrDefault() is { } failed )
		{
			EditorUtility.InspectorObject = failed.Asset;
			Log.Warning( $"Couldn't save {failed.Asset.RelativePath}: {failed.Error}" );
		}
		foreach ( var session in SceneEditorSession.All )
		{
			session.Save( false );
		}
	}

	public static void Discard()
	{
		if ( !SceneEditorSession.Active?.HasUnsavedChanges ?? false )
			return;

		var popup = new PopupDialogWidget( "🔄️" );
		popup.FixedWidth = 500;
		popup.WindowTitle = "Scene";
		popup.MessageLabel.Text = $"Are you sure you want to do this, you'll lose all your progress...";

		popup.ButtonLayout.Spacing = 4;
		popup.ButtonLayout.AddStretchCell();

		popup.ButtonLayout.Add( new Button.Primary( "Yes" )
		{
			Clicked = () =>
			{
				// Load from source
				var scene = SceneEditorSession.Active?.Scene;
				if ( scene is not null )
					scene.Load( scene.Source );

				popup.Destroy();
			}
		} );

		popup.ButtonLayout.Add( new Button( "No, nevermind" )
		{
			Clicked = popup.Destroy
		} );

		popup.SetModal( true, true );
		popup.Hide();
		popup.Show();
	}

	static SceneEditorSession recentlyActivePlayableScene;

	static SceneEditorSession FindPlayableSession()
	{
		// Current scene is good
		if ( SceneEditorSession.Active?.Scene is not PrefabScene )
			return SceneEditorSession.Active;

		// Last viewed scene is good
		if ( SceneEditorSession.All.Contains( recentlyActivePlayableScene ) )
			return recentlyActivePlayableScene;

		var sessions = SceneEditorSession.All;
		var idx = sessions.IndexOf( SceneEditorSession.Active );
		if ( idx < 0 )
			return null;

		// Find closest scene (left wins a tie, it comes first) - we don't want to play prefab scenes or game sessions
		return sessions.Where( x => x.Scene is not PrefabScene && !x.IsPlaying )
			.MinBy( x => Math.Abs( sessions.IndexOf( x ) - idx ) );
	}

	/// <summary>
	/// Toggles play mode.
	/// </summary>
	[Shortcut( "editor.toggle-play", "F5", ShortcutType.Window )]
	public static void TogglePlay()
	{
		EditorShortcuts.ReleaseAll();

		if ( !Game.IsPlaying )
			Play();
		else
			Stop();
	}

	static JsonObject _mixerStore;

	/// <summary>
	/// Store stuff before playing
	/// </summary>
	static void OnPlayStore()
	{
		_mixerStore = Sandbox.Audio.Mixer.Master.Serialize();
	}

	/// <summary>
	/// Restore stuff before playing
	/// </summary>
	static void OnPlayRestore()
	{
		if ( _mixerStore is not null )
		{
			Sandbox.Audio.Mixer.ResetToDefault();
			Sandbox.Audio.Mixer.Master.Deserialize( _mixerStore, TypeLibrary );
		}

	}

	public static void PlayMap( Asset asset )
	{
		Stop();

		if ( asset is null )
		{
			Log.Error( "Cannot play map: map unknown." );
			return;
		}

		LaunchArguments.Map = asset.RelativePath;
		Play( true );
	}

	public static void Play( SceneEditorSession session = null ) => Play( PlayMode, session );

	static Transform? _playFromHere;
	public static void PlayFromHere( Transform spawn, SceneEditorSession session = null )
	{
		if ( Game.IsPlaying )
			Stop();

		_playFromHere = spawn;

		try
		{
			Play( false, session );
		}
		finally
		{
			_playFromHere = null;
		}
	}

	public static void Play( bool playMode, SceneEditorSession playableSession = null )
	{
		// Prefabs can't be played, even when asked for explicitly
		if ( playableSession?.Scene is PrefabScene ) playableSession = null;
		playableSession ??= FindPlayableSession();
		if ( playableSession is null ) return;

		OnPlayStore();
		ExceptionThrottle.Clear();

		Game.IsPlaying = true;

		IModalSystem.Current?.CloseAll( true );

		EditorEvent.Run( "scene.startplay" );

		if ( playMode )
		{
			if ( IGameInstance.Current is not null )
			{
				LoadingScreen.IsVisible = true;
				LoadingScreen.Title = "Loading Game..";
				if ( !IGameInstanceDll.Current.EditorPlay() )
				{
					Game.IsPlaying = false;
					LoadingScreen.IsVisible = false;
					OnPlayRestore();
					return;
				}
			}
		}
		else
		{
			LoadingScreen.IsVisible = true;
			LoadingScreen.Title = "Loading Scene";

			if ( Game.ActiveScene is not null && !Game.ActiveScene.IsEditor )
			{
				Game.ActiveScene?.Destroy();
				Game.ActiveScene = null;
			}

			var scene = new Scene()
			{
				Name = playableSession.Scene.Name,
			};
			Game.ActiveScene = scene;

			GameObject pieSpawn = null;
			if ( _playFromHere is { } spawn )
			{
				using var scope = Game.ActiveScene.Push();

				pieSpawn = new GameObject( "Play From Here" );
				pieSpawn.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked | GameObjectFlags.DontDestroyOnLoad;
				pieSpawn.WorldTransform = spawn.WithScale( 1 );

				var spawnPoint = pieSpawn.Components.Create<SpawnPoint>();
				spawnPoint.Priority = int.MaxValue;
			}

			// Play straight away - the load brings the loading screen up and runs the ISceneStartup events
			// Play inside the scene we resolved, not whatever tab is active (could be a prefab)
			playableSession.MakeActive();
			playableSession.SetPlaying( scene );
			EditorEvent.Run( "scene.play" );

			PlaySceneAsync( playableSession, scene, pieSpawn );
			return;
		}

		if ( Game.ActiveScene is null )
		{
			Log.Warning( "Tried to play, but there was no scene." );
			return;
		}

		// Play inside the scene we resolved, not whatever tab is active (could be a prefab)
		playableSession.MakeActive();
		playableSession.SetPlaying( Game.ActiveScene );
		EditorEvent.Run( "scene.play" );
	}

	/// <summary>
	/// Starts the scene once loading is complete when using Connect command in the editor.
	/// </summary>
	public static void PlayAsClient()
	{
		SceneEditorSession.Playing?.StopPlaying();

		var scene = Game.ActiveScene;
		if ( scene is null || !scene.IsValid() )
			return;

		var session = FindPlayableSession();
		if ( session is null )
			return;

		if ( session.IsPlaying )
			return;

		session.SetPlaying( scene );
		EditorEvent.Run( "scene.play" );
	}

	/// <summary>
	/// Load the scene being played. Stops playing if it can't be loaded.
	/// </summary>
	static async void PlaySceneAsync( SceneEditorSession session, Scene scene, GameObject pieSpawn )
	{
		// Let the play session and loading screen show before anything slow
		await scene.Task.Frame();

		// Stopped already
		if ( Game.ActiveScene != scene )
			return;

		bool loaded;
		try
		{
			// The editor scene as it is now, or its compiled file - this can serialize or compile the scene
			var current = SceneSource.LoadForPlay( session );

			var options = new SceneLoadOptions();
			loaded = current is not null && options.SetScene( current ) && await scene.LoadAsync( options );
		}
		catch ( OperationCanceledException )
		{
			// stopped, or another load took over
			loaded = false;
		}
		catch ( Exception e )
		{
			Log.Error( e );
			loaded = false;
		}

		// Stopped while it loaded
		if ( Game.ActiveScene != scene )
			return;

		if ( !loaded )
		{
			LoadingScreen.IsVisible = false;
			Stop();
			return;
		}

		// The spawn point only had to last the load - it goes with the next scene like anything else
		if ( pieSpawn.IsValid() )
			pieSpawn.Flags &= ~GameObjectFlags.DontDestroyOnLoad;

		// The objects are there now, so carry the selection over to them
		session.GameSession?.DeserializeSelection( session.SerializeSelection() );
	}

	public static void Stop()
	{
		// Close any open overlay modals so they don't persist in the next play session
		IModalSystem.Current?.CloseAll( true );

		Game.IsClosing = true;

		SceneEditorSession.Playing?.StopPlaying();

		Game.IsPlaying = false;
		Game.IsPaused = false;

		Sandbox.Application.Map = null;

		// Immediately stop active recordings so we don't get any black frames
		ScreenRecorder.StopRecording();

		// Let's use a disconnect scope here to prevent network destroy messages being sent. This lets clients
		// already connected to our editor session keep playing. Orphaned actions will take care of any objects
		// owned by us.
		using ( Networking.DisconnectScope() )
		{
			Game.ActiveScene?.Destroy();
			Game.ActiveScene = null;
		}

		Game.IsClosing = false;

		Sound.StopAll( 0.5f );

		SceneEditorTick();

		EditorEvent.Run( "scene.stop" );

		Mouse.Visibility = MouseVisibility.Auto;

		OnPlayRestore();
	}

	/// <summary>
	/// Called once a frame to keep the game camera in sync with the main camera in the editor scene
	/// </summary>
	[EditorEvent.Frame]
	public static void SceneEditorTick()
	{
		if ( SceneEditorSession.Active is null ) return;

		if ( SceneEditorSession.Active.Scene is not PrefabScene )
			recentlyActivePlayableScene = SceneEditorSession.Active;

		SceneEditorSession.ProcessSceneEdits();
	}

	[EditorForAssetType( "scene" )]
	[EditorForAssetType( "prefab" )]
	public static void LoadFromResource( GameResource resource )
	{
		Assert.NotNull( resource, "resource should not be null" );

		var session = SceneEditorSession.CreateFromPath( resource.ResourcePath );
		session?.MakeActive();
	}

	internal static void UpdatePrefabInstancesInScene( Scene scene, PrefabFile prefab )
	{
		using ( scene.Push() )
		{
			// Copy, because this collection can be modified during prefab updating ( e.g. refreshing/deserializing prefab spawns GOs or components)
			var prefabInstancesRequiringUpdate = scene.GetAllObjects( false )
				.Where( x => x.IsPrefabInstanceRoot && x.PrefabInstance.PrefabSource.Guid == prefab.Guid )
				.Select( x => x.OutermostPrefabInstanceRoot ) // We always need to update the outermostprefab instance
				.ToHashSet();
			foreach ( var obj in prefabInstancesRequiringUpdate )
			{
				if ( obj.IsValid() )
				{
					obj.UpdateFromPrefab();
					scene.Editor.HasUnsavedChanges = true;
				}
			}
		}
	}

	/// <summary>
	/// Update any/all instances of a prefab in any open sessions.
	/// Two passes are needed so that changes propagate through prefab dependency
	/// chains regardless of iteration order (e.g. PrefabA → PrefabC → PrefabB).
	/// </summary>
	public static void UpdatePrefabInstances( PrefabFile prefab )
	{
		ArgumentNullException.ThrowIfNull( prefab );

		var allSessions = SceneEditorSession.All;

		// First pass: update other open prefab sessions that may contain instances
		// of this prefab, then write their changes so dependent prefabs stay current
		foreach ( var session in allSessions )
		{
			if ( session is not PrefabEditorSession prefabSession ) continue;

			// The source prefab already has the latest changes via OnEdited
			if ( prefabSession.Scene.Source == prefab ) continue;

			UpdatePrefabInstancesInScene( prefabSession.Scene, prefab );
			prefabSession.Scene.ToPrefabFile();
		}

		// Second pass: re-process all sessions (except the source) so that
		// multi-level prefab dependencies resolve even if pass 1 hit them
		// in the wrong order
		foreach ( var session in allSessions )
		{
			if ( session is PrefabEditorSession prefabSession && prefabSession.Scene.Source == prefab ) continue;

			UpdatePrefabInstancesInScene( session.Scene, prefab );
		}
	}

	[Event( "model.reload" )]
	internal static void OnModelReload( Model model )
	{
		ArgumentNullException.ThrowIfNull( model );

		foreach ( var session in SceneEditorSession.All )
		{
			var scene = session.Scene;
			using var scope = scene.Push();

			var components = scene.GetAllComponents<IHasModel>();
			foreach ( var c in components )
			{
				if ( c.Model != model )
					continue;

				c.OnModelReloaded();
			}
		}
	}

	/// <summary>
	/// Copy the selected, serializable GameObjects and remove them from their scene.
	/// </summary>
	[Shortcut( "editor.cut", "CTRL+X" )]
	public static void Cut()
	{
		var selection = CopyableSelection();
		if ( selection.Length == 0 ) return;

		var session = SceneEditorSession.Resolve( selection[0] );
		if ( session is null )
			return;

		CutSelection( session, selection, EditorUtility.Clipboard.Copy );
	}

	/// <summary>
	/// Writes the selection to the clipboard, then removes it from its scene as one undo step.
	/// If writing to the clipboard fails, nothing is removed.
	/// </summary>
	internal static void CutSelection( Scene.ISceneEditorSession session, GameObject[] selection, Action<string> writeClipboard )
	{
		using var scene = session.Scene.Push();

		writeClipboard( WriteClipboard( session.Scene, selection ) );

		using ( session.UndoScope( "Cut" ).WithGameObjectDestructions( selection ).Push() )
		{
			session.Selection.Clear();
			// Delete all objects in selection
			foreach ( var go in selection )
			{
				go.Destroy();
			}
		}
	}

	[Shortcut( "editor.select-all", "CTRL+A" )]
	public static void SelectAll()
	{
		using ( SceneEditorSession.Active.UndoScope( "Select All" ).Push() )
		{
			Selection.Clear();
			foreach ( var child in SceneEditorSession.Active.Scene.Children.Where( x => x.ShouldShowInHierarchy() ) )
			{
				Selection.Add( child );
			}
		}
	}

	[Shortcut( "editor.copy", "CTRL+C" )]
	public static void Copy()
	{
		var selection = CopyableSelection();
		if ( !selection.Any() ) return;

		EditorUtility.Clipboard.Copy( WriteClipboard( SceneEditorSession.Active.Scene, selection ) );
	}

	/// <summary>
	/// Builds the clipboard text for Copy and Cut, keeping each object's world transform.
	/// </summary>
	internal static string WriteClipboard( Scene scene, GameObject[] selection )
	{
		var serialized = selection.Select( SerializeForCopy ).ToArray();
		return SceneInstanceClipboard.Write( scene, selection, serialized );
	}

	/// <summary>
	/// Serializes a GameObject for the clipboard, keeping its world transform.
	/// </summary>
	internal static JsonObject SerializeForCopy( GameObject x )
	{
		using var blobs = BlobDataSerializer.Capture();

		var s = SceneInstanceClipboard.Serialize( x );
		// When we copy we keep the world transform.
		s["Position"] = JsonValue.Create( x.WorldPosition );
		s["Rotation"] = JsonValue.Create( x.WorldRotation );
		s["Scale"] = JsonValue.Create( x.WorldScale );

		blobs.SaveTo( s );
		return s;
	}

	/// <summary>
	/// The selected GameObjects that can go on the clipboard. NotSaved ones don't serialize.
	/// </summary>
	static GameObject[] CopyableSelection()
	{
		var selection = SelectedGameObjects();
		var copyable = selection.Where( x => !x.Flags.Contains( GameObjectFlags.NotSaved ) ).ToArray();

		if ( copyable.Length < selection.Length )
			Log.Warning( "GameObjects marked NotSaved can't be copied" );

		return copyable;
	}

	static GameObject[] SelectedGameObjects() => Selection?.OfType<GameObject>().Where( x => x.IsValid() ).ToArray() ?? [];

	[Shortcut( "editor.paste", "CTRL+V" )]
	public static void Paste()
	{
		PasteInternal();
	}

	public static void PasteAt( SceneTraceResult tr )
	{
		PasteInternal( tr );
	}

	/// <summary>
	/// Ignore detached objects without changing the paste mode of the remaining selection.
	/// A scene or a non-GameObject in first place still means paste as child.
	/// </summary>
	internal static GameObject PasteSibling( SelectionSystem selection )
	{
		var first = selection?.FirstOrDefault( x => x is not GameObject go || go.IsValid() );
		return first is Scene ? null : first as GameObject;
	}

	static void PasteInternal( SceneTraceResult? tr = default )
	{
		var selected = PasteSibling( Selection );
		if ( selected is null )
		{
			PasteAsChildAt( tr );
			return;
		}

		ExecutableUndoablePaste( selected, false, tr );
	}

	static void PasteAsChildAt( SceneTraceResult? tr = default )
	{
		if ( SceneEditorSession.Active?.Scene is not { IsValid: true } root )
			return;

		var selected = SelectedGameObjects();
		if ( selected.Length == 0 )
			selected = [root];

		ExecutableUndoablePaste( selected, true, tr );
	}

	[Shortcut( "editor.paste-as-child", "CTRL+SHIFT+V" )]
	public static void PasteAsChild()
	{
		PasteAsChildAt();
	}

	[Shortcut( "editor.paste-special", "CTRL+ALT+V" )]
	public static void PasteSpecial()
	{
		var dialog = new ScenePasteSpecialDialog( ScenePasteSpecialDialog.Execute );
		dialog.Show();
	}

	private static void ExecutableUndoablePaste( GameObject target, bool asChild, SceneTraceResult? tr )
	{
		ExecutableUndoablePaste( [target], asChild, tr );
	}

	private static void ExecutableUndoablePaste( IEnumerable<GameObject> targets, bool asChild, SceneTraceResult? tr )
	{
		var session = SceneEditorSession.Resolve( targets.FirstOrDefault() );
		if ( session is null )
			return;

		using var scene = session.Scene.Push();
		var text = EditorUtility.Clipboard.Paste();

		// Deserialize can fail if the clipboards contents area ambigous / partally invalid
		try
		{
			var (serializedObjects, instances) = SceneInstanceClipboard.Read( session.Scene, text );
			var objCount = serializedObjects.Length;
			if ( objCount == 0 ) return;

			using ( session.UndoScope( $"Paste {objCount} Objects" ).WithGameObjectCreations().Push() )
			{
				Selection.Clear();

				foreach ( var target in targets )
				{
					foreach ( var jso in serializedObjects )
					{
						var go = SceneInstanceClipboard.Paste( session.Scene, jso, instances );

						if ( target.IsValid() )
						{
							if ( asChild )
							{
								go.SetParent( target );
							}
							else
							{
								target.AddSibling( go, false );
							}
						}

						go.MakeNameUnique();

						Selection.Add( go );
					}
				}

				if ( tr is { } trace )
				{
					PlaceBoundsOnSurface( Selection.OfType<GameObject>(), trace.HitPosition, trace.Normal );
				}
			}
		}
		catch
		{
			Log.Warning( "Failed to paste, invalid JSON." );
		}
	}

	/// <summary>
	/// Helper function to offset gameobjects to surface bounds.
	/// </summary>
	public static void PlaceBoundsOnSurface( IEnumerable<GameObject> gos, Vector3 position, Vector3 normal )
	{
		var selectionBounds = BBox.FromBoxes( gos.Select( x => x.GetBounds() ) );
		var selectionCenter = selectionBounds.Center;
		var maxDot = float.NegativeInfinity;

		foreach ( var corner in selectionBounds.Corners )
		{
			var d = Vector3.Dot( corner - selectionCenter, normal );
			if ( d > maxDot ) maxDot = d;
		}

		var pastePos = position + normal * maxDot;
		var offset = pastePos - selectionCenter;

		foreach ( var o in gos )
		{
			o.WorldPosition += offset;
		}
	}
}
