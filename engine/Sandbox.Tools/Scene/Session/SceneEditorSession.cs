using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using System;
using System.IO;

namespace Editor;

/// <summary>
/// A SceneEditorSession holds a Scene that is open in the editor.
/// It creates a widget, has a selection and undo system.
/// </summary>
public partial class SceneEditorSession : Scene.ISceneEditorSession, AssetSystem.IEventListener
{
	/// <summary>
	/// All open editor sessions
	/// </summary>
	public static List<SceneEditorSession> All { get; } = new();

	internal static SceneEditorSession Playing => All.FirstOrDefault( x => x.GameSession is not null );

	/// <summary>
	/// The editor session that is currently active
	/// </summary>
	public static SceneEditorSession Active
	{
		get;
		private set
		{
			if ( field == value ) return;

			field = value;
			field?.UpdateEditorTitle();
		}
	}

	// scenes that have been edited, but waiting for a set interval to react
	// just to debounce changes.
	private static HashSet<SceneEditorSession> editedScenes = new();

	/// <summary>
	/// Returns true if this session is editing a prefab
	/// </summary>
	public bool IsPrefabSession => this is PrefabEditorSession;

	public Scene Scene { get; private set; }

	internal Widget SceneDock { get; set; }

	/// <summary>
	/// Should we call <see cref="Scene.EditorTick"/> while this session is visible?
	/// </summary>
	public bool ShouldUpdate { get; set; } = true;

	protected SceneEditorSession( Scene scene )
	{
		ArgumentNullException.ThrowIfNull( scene );

		Scene = scene;
		Scene.Editor = this;

		All.Add( this );

		InitUndo();
		timeSinceSavedState = 0;
		_reloadHash = scene.ReloadHash;

		if ( this is not GameEditorSession )
		{
			// create dock - but not for game sessions, those are built into the parent session widget
			CreateSceneDock();
		}

		EditorEvent.Register( this );
	}

	/// <summary>
	/// Create the scene view widget and open it as a tab in the central scene area
	/// </summary>
	void CreateSceneDock()
	{
		SceneDock = EditorTypeLibrary.Create<Widget>( "SceneDock", new object[] { this } );
		SceneDock.Name = $"SceneDock:{(Scene.Source?.ResourcePath ?? "untitled")}";

		EditorWindow.SceneTabs.Open( this );

		UpdateEditorTitle();
	}

	bool _destroyed;

	public virtual void Destroy()
	{
		if ( _destroyed )
			return;

		_destroyed = true;

		if ( GameSession is not null && Game.IsPlaying )
			EditorScene.Stop();

		// If this is the active scene
		// switch away to a sibling
		if ( this == Active )
		{
			Active = null;

			var index = All.IndexOf( this );
			if ( index >= 0 && All.Count > 1 )
			{
				if ( index > 0 ) index--;
				else index++;

				Active = All[index];
			}
		}

		All.Remove( this );
		editedScenes.Remove( this );
		EditorEvent.Unregister( this );

		// remove the tab before destroying its scene view
		EditorWindow?.SceneTabs?.Remove( this );

		Scene?.Destroy();
		Scene = null;

		GameSession?.Destroy();
		GameSession = null;

		SceneDock?.Destroy();
		SceneDock = default;
	}

	/// <summary>
	/// Makes this scene active and brings it to the front
	/// </summary>
	public void MakeActive( bool bringToFront = true )
	{
		Active = this;

		if ( bringToFront && EditorWindow is not null )
		{
			BringToFront();
		}
	}

	/// <summary>
	/// Bring this scene tab to the front
	/// </summary>
	public void BringToFront()
	{
		EditorWindow?.SceneTabs?.MakeCurrent( this );

		UpdateEditorTitle();
	}

	RealTimeSince timeSinceSavedState;
	int _reloadHash;

	public void Tick()
	{
		//
		// If this is an editor scene, tick it to flush deleted objects etc
		//
		Scene.ProcessDeletes();

		// Reload the scene if settings that affect world setup have changed
		var hash = Scene.ReloadHash;
		if ( hash != _reloadHash )
		{
			_reloadHash = hash;
			Scene.Reload();
		}

		// Save camera state to disk
		if ( timeSinceSavedState > 1.0f )
		{
			timeSinceSavedState = 0;
			EditorEvent.Run( "scene.session.save" );
		}
	}

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset is null || asset.Guid == Guid.Empty )
			return;

		foreach ( var session in All )
		{
			if ( session.IsMounted || session.Scene?.Source is not SceneFile source || source.Guid != asset.Guid )
				continue;

			SceneSource.FindAsset( source );
		}
	}

	internal void UpdateEditorTitle()
	{
		if ( !SceneDock.IsValid() )
			return;

		var name = Scene.Name.Trim();
		if ( Scene.Editor?.HasUnsavedChanges ?? false ) name += "*";

		EditorWindow?.UpdateEditorTitle( name );

		if ( SceneDock is not null )
		{
			SceneDock.Name = $"SceneDock:{(Scene.Source?.ResourcePath ?? "untitled")}";

			if ( IsPrefabSession )
			{
				SceneDock.SetWindowIcon( "home_repair_service" );
				SceneDock.WindowTitle = $"Prefab: {name}";
			}
			else
			{
				SceneDock.SetWindowIcon( "grid_4x4" );
				SceneDock.WindowTitle = name;
			}

			EditorWindow?.SceneTabs?.UpdateTitle( this );
		}
	}

	protected virtual void OnEdited()
	{

	}

	static RealTimeSince timeSinceLastUpdatePrefabs;
	internal static void ProcessSceneEdits()
	{
		if ( timeSinceLastUpdatePrefabs < 0.1 ) return;
		timeSinceLastUpdatePrefabs = 0;

		foreach ( var session in editedScenes.ToArray() )
		{
			session.OnEdited();
		}

		editedScenes.Clear();
	}

	/// <summary>
	/// Pushes the active scene to the current scope
	/// </summary>
	public static IDisposable Scope()
	{
		return Active.Scene.Push();
	}

	[Obsolete]
	void Scene.ISceneEditorSession.AddSelectionUndo()
	{
		PushUndoSelection();
	}

	public Action<BBox> OnFrameTo { get; set; }

	/// <summary>
	/// Zoom the scene to view this bbox
	/// </summary>
	public virtual void FrameTo( in BBox box )
	{
		BringToFront();
		OnFrameTo?.Invoke( box );
	}

	bool unsavedChanges;

	/// <summary>
	/// True if this session is editing a scene opened from a mount. Mounted scenes live at a
	/// read-only mount:// path, so they can't be saved and never report unsaved changes.
	/// </summary>
	public bool IsMounted => Sandbox.Mounting.MountUtility.IsMountPath( Scene?.Source?.ResourcePath );

	/// <summary>
	/// Marks the scene as edited. Each dirty notification counts as an edit even if a bake has already marked it dirty.
	/// </summary>
	public bool HasUnsavedChanges
	{
		get => unsavedChanges && !IsMounted;
		set
		{
			if ( value ) UndoSystem.MarkDocumentChanged();
			SetUnsavedChanges( value );
		}
	}

	void Scene.ISceneEditorSession.MarkBakeReferencesChanged() => SetUnsavedChanges( true );

	void SetUnsavedChanges( bool value )
	{
		editedScenes.Add( this );
		if ( unsavedChanges == value )
			return;

		unsavedChanges = value;
		UpdateEditorTitle();
	}

	BaseFileSystem Scene.ISceneEditorSession.TransientFilesystem => FileSystem.Transient;

	public void Reload()
	{
		if ( Scene.Source is null )
			return;

		var source = Scene.Source;
		SceneFile editFile = null;
		if ( source is SceneFile sceneFile && SceneSource.FindAsset( sceneFile ) is Asset asset && File.Exists( asset.GetSourceFile( true ) ) )
		{
			var file = SceneSource.LoadForEditing( asset );
			SceneSource.TrackSource( file );
			source = editFile = file;
		}

		InitUndo();
		Scene.Load( source );
		if ( editFile is not null ) SceneSource.ReleaseBlobData( editFile );

		Selection.Clear();
	}

	/// <summary>
	/// Saves the active scene or prefab and starts the scene's navigation bake when enabled.
	/// </summary>
	public void Save( bool saveAs ) => Save( saveAs, bakeNavMesh: true );

	internal void SaveBakeReferences( long revision )
	{
		if ( UndoSystem.DocumentRevision != revision || IsUndoScopeOpen )
			throw new InvalidOperationException( "The scene changed during compilation. Save and compile again." );

		if ( SavesAsCopy )
			throw new InvalidOperationException( "This scene isn't the project's. Save it into the project and compile again." );

		Save( saveAs: false, bakeNavMesh: false );
	}

	/// <summary>
	/// The scene is a cloud download or the target game's, so saving it makes a copy in the project.
	/// </summary>
	public bool SavesAsCopy => Scene.Source is not null && AssetSystem.FindByPath( Scene.Source.ResourcePath ) is Asset asset && !CanSaveInPlace( asset );

	/// <summary>
	/// Cloud downloads and the target game's files aren't the project's, so they save as a new file in it.
	/// </summary>
	static bool CanSaveInPlace( Asset asset )
	{
		if ( asset.IsCloud ) return false;

		var game = Project.FindByIdent( Project.Current?.Config.GetMetaOrDefault<string>( "ParentPackage", null ) );
		if ( game is null || game == Project.Current ) return true;

		var gameRoot = game.GetRootPath().NormalizeFilename( false, false );
		return asset.AbsolutePath?.StartsWith( gameRoot + "/", StringComparison.OrdinalIgnoreCase ) != true;
	}

	void Save( bool saveAs, bool bakeNavMesh )
	{
		// Mounted scenes live at a read-only mount:// path - they can't be saved or saved as.
		if ( IsMounted )
			return;

		if ( Scene.Source is SceneFile source )
			SceneSource.FindAsset( source );

		// Nothing to copy until it's been edited
		if ( !saveAs && !HasUnsavedChanges && SavesAsCopy )
			return;

		bool isPrefab = Scene is PrefabScene;
		string extension = isPrefab ? "prefab" : "scene";
		string fileType = isPrefab ? "Prefab" : "Scene";

		var saveLocation = string.Empty;
		if ( !saveAs && Scene.Source is not null && AssetSystem.FindByPath( Scene.Source.ResourcePath ) is Asset sourceAsset && CanSaveInPlace( sourceAsset ) )
		{
			saveLocation = sourceAsset.AbsolutePath;
		}
		else
		{
			saveLocation = ProjectCookie.GetString( $"LastSaveLocation.{extension}", string.Empty );
			if ( !Directory.Exists( saveLocation ) )
			{
				saveLocation = Project.Current.GetAssetsPath();
			}

			saveLocation = EditorUtility.SaveFileDialog( $"Save {fileType} As..", extension,
				Path.Combine( saveLocation, $"untitled.{extension}" ) );
			if ( saveLocation is null )
				return;

			if ( !saveLocation.NormalizeFilename( false ).StartsWith( Project.Current.GetAssetsPath().NormalizeFilename( false ) ) )
			{
				// enforce saving inside Assets/ - if it's outside, complain and let them retry
				EditorUtility.DisplayDialog( $"Save Failed: Invalid location",
					$"{fileType}s must be saved inside the Assets folder of your project", "Cancel", "Retry",
					() => Save( true ) );
				return;
			}

			ProjectCookie.SetString( $"LastSaveLocation.{extension}", Path.GetDirectoryName( saveLocation ) );
		}

		EditorEvent.Run( "scene.beforesave", Active.Scene );

		if ( !isPrefab && !saveAs && !HasUnsavedChanges && Scene.Source is not null && File.Exists( saveLocation ) )
		{
			EditorEvent.Run( "scene.saved", Scene );
			return;
		}

		var asset = AssetSystem.CreateResource( extension, saveLocation );
		Assert.NotNull( asset, $"Failed to CreateResource for {fileType} at {saveLocation}" );

		// The saved scene refers to its navmesh bake, which is written once the navmesh is built from the scene as saved
		if ( !isPrefab && bakeNavMesh )
			_ = Scene.NavMesh.BakeInEditor( Scene.PhysicsWorld, Scene.NavMesh.IsEnabled ? SceneFolderOf( asset ) : null, () => !HasUnsavedChanges, regenerate: true );

		GameResource resource = Scene is PrefabScene prefabScene ? prefabScene.ToPrefabFile() : Scene.CreateSceneFile();
		var saved = resource is SceneFile sceneFile ? SceneSource.Save( asset, sceneFile ) : asset.SaveToDisk( resource );
		if ( !saved )
		{
			Log.Error( $"Could not save {asset.Path}." );
			return;
		}

		// Update this scene's path
		Scene.Source = resource;
		Scene.Name = System.IO.Path.GetFileNameWithoutExtension( saveLocation );

		HasUnsavedChanges = false;
		EditorEvent.Run( "scene.saved", Scene );

		UpdateEditorTitle();
	}

	/// <summary>
	/// Resolve a scene to an editor session. If it's a game scene, resolves the parent editor session.
	/// </summary>
	public static SceneEditorSession Resolve( Scene scene )
	{
		if ( scene.Editor is SceneEditorSession session )
		{
			if ( session is GameEditorSession gs )
				return gs.Parent; // we want the editor session, not the game session

			return session;
		}

		return All.FirstOrDefault( x => x.Scene == scene );
	}

	/// <summary>
	/// Resolve a Component to an editor session.
	/// </summary>
	public static Scene.ISceneEditorSession Resolve( Component component ) => Resolve( component?.GameObject );

	/// <summary>
	/// Resolve a GameObject to an editor session.
	/// </summary>
	public static Scene.ISceneEditorSession Resolve( GameObject go )
	{
		if ( !go.IsValid() ) return null;

		var session = go.Scene.Editor;
		if ( session is null )
		{
			Log.Error( $"Failed to resolve session for GameObject: {go}" );
		}

		return session;
	}

	/// <summary>
	/// Resolve a scene file to an editor session.
	/// </summary>
	public static SceneEditorSession Resolve( SceneFile sceneFile )
	{
		return All.FirstOrDefault( x => x is not null && !x.IsPrefabSession && x is not GameEditorSession
			&& string.Equals( sceneFile.ResourcePath, x.Scene.Source?.ResourcePath, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>
	/// Resolve a prefab file to an editor session.
	/// </summary>
	public static SceneEditorSession Resolve( PrefabFile prefabFile )
	{
		return All.FirstOrDefault( x => x is not null && x.IsPrefabSession && x is not GameEditorSession
			&& string.Equals( prefabFile.ResourcePath, x.Scene.Source?.ResourcePath, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>
	/// Resolve an action graph source location to an editor session.
	/// </summary>
	public static SceneEditorSession Resolve( ISourceLocation sourceLocation )
	{
		return sourceLocation switch
		{
			GameResourceSourceLocation { Resource: SceneFile sceneFile } => Resolve( sceneFile ),
			GameResourceSourceLocation { Resource: PrefabFile prefabFile } => Resolve( prefabFile ),
			_ => null
		};
	}

	[Obsolete]
	public void RecordChange( SerializedProperty property )
	{
	}

	/// <summary>
	/// Persist the list of open scenes so they can be reopened next session.
	/// </summary>
	internal static void SaveOpenSessions()
	{
		foreach ( var session in All )
		{
			if ( !session.IsMounted && session.Scene?.Source is SceneFile source )
				SceneSource.FindAsset( source );
		}

		var open = All
			.Where( x => x is not GameEditorSession )
			.Select( x => x.Scene.Source?.ResourcePath )
			.Where( x => !string.IsNullOrEmpty( x ) )
			.Distinct()
			.ToArray();

		ProjectCookie?.Set( "editor.openscenes", open );
		ProjectCookie?.Set( "editor.activescene", Active?.Scene.Source?.ResourcePath );
	}

	/// <summary>
	/// Reopen the scenes that were open last session. Falls back to the project's
	/// startup scene (or a blank scene) if there's nothing to restore.
	/// </summary>
	internal static void RestoreOpenSessions()
	{
		foreach ( var path in ProjectCookie?.Get( "editor.openscenes", Array.Empty<string>() ) ?? [] )
		{
			CreateFromPath( path );
		}

		if ( All.Count == 0 )
		{
			var startupScene = Project.Current?.Config.GetMetaOrDefault<string>( "StartupScene", null );
			var session = string.IsNullOrWhiteSpace( startupScene ) ? null : CreateFromPath( startupScene );
			session ??= CreateDefault();
			session.MakeActive();
			return;
		}

		var activePath = ProjectCookie?.Get<string>( "editor.activescene", null );
		var active = All.FirstOrDefault( x => x.Scene.Source?.ResourcePath == activePath ) ?? All[0];
		active.MakeActive();
	}

	/// <summary>
	/// Make a new SceneEditorSession with a default scene
	/// </summary>
	public static SceneEditorSession CreateDefault()
	{
		var scene = Scene.CreateEditorScene();
		using var _ = scene.Push();

		scene.Name = "Untitled Scene";

		DefaultScene.Populate( scene );

		return new SceneEditorSession( scene );
	}

	/// <summary>
	/// Create a scene asset that starts with the same objects as <see cref="CreateDefault"/>.
	/// </summary>
	/// <returns>The new asset, the existing one if there's already a scene there, or null if it couldn't be created.</returns>
	public static Asset CreateDefaultAsset( string absoluteFilename )
	{
		var exists = File.Exists( absoluteFilename );
		var asset = AssetSystem.CreateResource( "scene", absoluteFilename );

		if ( asset is not null && !exists )
			SceneSource.Save( asset, DefaultScene.CreateFile() );

		return asset;
	}

	/// <summary>
	/// Opens an editor session from an existing scene or prefab
	/// </summary>
	public static SceneEditorSession CreateFromPath( string path )
	{
		Resource resource = null;

		if ( AssetSystem.FindByPath( path ) is Asset asset && asset.AssetType.FileExtension == "scene" && File.Exists( asset.GetSourceFile( true ) ) )
		{
			resource = SceneSource.LoadForEditing( asset );
		}

		resource ??= ResourceLibrary.Get<Resource>( path );

		// Not loaded yet? It might be a mounted scene/prefab.
		resource ??= SceneFile.Load( path );
		resource ??= PrefabFile.Load( path );

		if ( resource is SceneFile sceneFile )
		{
			if ( SceneEditorSession.Resolve( sceneFile ) is SceneEditorSession existingSession )
			{
				existingSession.MakeActive();
				return existingSession;
			}

			var openingScene = Scene.CreateEditorScene();
			using var _ = openingScene.Push();

			openingScene.Load( sceneFile );
			SceneSource.ReleaseBlobData( sceneFile );
			SceneSource.TrackSource( sceneFile );

			var session = new SceneEditorSession( openingScene );
			return session;
		}

		if ( resource is PrefabFile prefabFile )
		{
			if ( PrefabEditorSession.Resolve( prefabFile ) is PrefabEditorSession existingSession )
			{
				existingSession.MakeActive();
				return existingSession;
			}

			var openingScene = PrefabScene.CreateForEditing();
			using var _ = openingScene.Push();

			openingScene.Load( prefabFile );

			var session = new PrefabEditorSession( openingScene );
			return session;
		}

		return null;
	}

	public IEnumerable<object> GetSelection()
	{
		foreach ( var obj in Selection )
		{
			yield return obj;
		}
	}

	public Editor.SceneFolder GetSceneFolder()
	{
		if ( Scene?.Source?.ResourcePath is not { } path || AssetSystem.FindByPath( path ) is not { } sourceAsset )
			return default;

		return SceneFolderOf( sourceAsset );
	}

	static Editor.SceneFolder SceneFolderOf( Asset asset )
	{
		var relativePath = asset.GetSourceFile( false );
		var assetPath = asset.GetSourceFile( true );
		if ( string.IsNullOrEmpty( relativePath ) || string.IsNullOrEmpty( assetPath ) )
			return default;

		return new AssetFolderInstance( relativePath, assetPath );
	}
}

file class AssetFolderInstance : SceneFolder
{
	string _folder;
	string _relativeFolder;
	BaseFileSystem _fs;

	public AssetFolderInstance( string relativePath, string assetPath )
	{
		var extension = System.IO.Path.GetExtension( assetPath ).Replace( ".", "_" );
		_folder = System.IO.Path.ChangeExtension( assetPath, null );
		_folder = $"{_folder}{extension}_data";

		_relativeFolder = System.IO.Path.ChangeExtension( relativePath, null );
		_relativeFolder = $"{_relativeFolder}{extension}_data".NormalizeFilename( false );

		System.IO.Directory.CreateDirectory( _folder );

		_fs = new LocalFileSystem( _folder );
	}

	~AssetFolderInstance()
	{
		MainThread.Queue( () => _fs?.Dispose() );
	}

	public override string WriteFile( string filename, byte[] data )
	{
		_fs.WriteAllBytes( filename, data );

		// A baker can reload its output immediately, before the file watcher sees it.
		if ( filename.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) && AssetSystem.RegisterFile( _fs.GetFullPath( filename ) ) is null )
			throw new InvalidOperationException( $"Could not register compiled scene resource '{filename}'." );

		if ( filename.StartsWith( '/' ) ) filename = filename[1..];

		return System.IO.Path.Combine( _relativeFolder, filename ).NormalizeFilename( false );
	}
}
