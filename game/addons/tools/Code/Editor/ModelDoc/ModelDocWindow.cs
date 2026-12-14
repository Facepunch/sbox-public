using Sandbox.ModelDoc.Compile;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Schema;
using Sandbox.UI.Construct;
using System.IO;
using PanelLabel = Sandbox.UI.Label;
using PanelMenu = Sandbox.UI.Menu;
using PanelOption = Sandbox.UI.Option;

namespace Editor.ModelDoc;

[EditorApp( "Model Editor", "view_in_ar", "For editing models" )]
public sealed partial class ModelDocWindow : Panel, IAssetEditor, AssetSystem.IEventListener
{
	private const string LayoutCookie = "ModelDoc.PanelLayout";
	private const string StyleSheetPath = "/styles/modeldoc.scss";

	// A property, not a field: hot reload keeps a static field's old value
	private static (string Id, string Title, string Icon, bool Bottom, Func<ModelDocWindow, Panel> Panel)[] s_docks =>
	[
		("nodes", "Nodes", "account_tree", false, x => x._outliner),
		("preview", "Preview", "view_in_ar", false, x => x._preview),
		("node-editor", "Node Editor", "table_view", false, x => x._nodeEditor),
		("morph-explorer", "Morph Explorer", "accessibility", true, x => x._morphExplorer),
		("compiled-preview", "Compiled Preview", "account_tree", true, x => x._compiledPreview),
		("bone-merge-tool", "Bone Merge Tool", "group_work", true, x => x._boneMergeTool),
		("skeleton-map", "Skeleton Map", "share", true, x => x._skeletonMap),
	];

	// Most recently focused model first, including focus in its floating docks.
	private static readonly List<ModelDocWindow> s_modelWindows = new();

	private readonly PanelWindow _window;
	private readonly ModelDocPresenter _presenter = new();
	private readonly ModelDocPrefabs _prefabs = new();
	private readonly List<RootPanel> _floatingRoots = new();
	private Asset _asset;
	private string _editorKey;
	private DockHost _docks;
	private PanelDockWindows _dockWindows;
	private string _defaultLayout;
	private Sandbox.UI.MenuBar _menuBar;
	private PanelMenu _undoMenuOption;
	private PanelMenu _redoMenuOption;
	private ModelDocOutliner _outliner;
	private ModelDocNodeEditor _nodeEditor;
	private ModelDocNode _prefabNode;
	private ModelDocPresenter _prefabOwner;
	private ModelDocPreview _preview;
	private IReadOnlyList<ModelDocDiagnostic> _problems = [];
	private Panel _problemsButton;
	private PanelLabel _problemsCount;
	private ModelDocMorphExplorer _morphExplorer;
	private ModelDocCompiledPreview _compiledPreview;
	private ModelDocBoneMergeTool _boneMergeTool;
	private ModelDocSkeletonMap _skeletonMap;
	private bool _refreshing;
	private Sandbox.UI.StatusBar _statusBar;
	private PanelLabel _selectionLabel;
	private PanelLabel _boundsLabel;

	public bool CanOpenMultipleAssets => false;

	// EditorApp opens panel apps through this by reflection
	public static void Open()
	{
		var editor = Create();
		editor._presenter.Initialize( ModelDocDocument.CreateEmpty() );
	}

	[EditorForAssetType( "vmdl" )]
	[EditorForAssetType( "vmdl_prefab" )]
	[EditorForAssetType( "vmodel_template" )]
	public static void OpenAsset( Asset asset )
	{
		var editor = Create();
		editor.AssetOpen( asset );

		editor._editorKey = asset.AbsolutePath ?? asset.Name;
		IAssetEditor.OpenSingleEditors[editor._editorKey] = editor;
	}

	private static ModelDocWindow Create()
	{
		var window = new PanelWindow( "ModelDoc", new Vector2( 1400, 900 ), null, borderless: true ) { MinSize = new Vector2( 800, 500 ) };
		var editor = new ModelDocWindow( window ) { Parent = window.Root };
		window.MoveToCenter();
		window.Focus();
		return editor;
	}

	private ModelDocWindow( PanelWindow window )
	{
		_window = window;
		StyleSheet.Load( StyleSheetPath );
		AddClass( "editor-window modeldoc" );
		AddClass( ModelDocDialog.HostClass );
		AcceptsFocus = true;

		_presenter.Changed += RefreshUi;
		_presenter.PreviewChanged += QueueLivePreview;
		_presenter.StatusChanged += message => SetStatus( message );

		_menuBar = AddChild( new PanelWindowTitleBar( window ) { Icon = "view_in_ar" } ).MenuBar;
		BuildMenus();
		CreateDocks();
		CreateStatusBar();

		TrackWindow( window );
		_window.OnCloseRequested = CanClose;
		EditorEvent.Register( this );
	}

	private void TrackWindow( PanelWindow window )
	{
		window.OnActivated += ActivateModel;
		window.OnDeactivated += _preview.CancelViewInput;
	}

	private void ActivateModel()
	{
		if ( _asset?.AssetType != AssetType.Model )
			return;

		s_modelWindows.Remove( this );
		s_modelWindows.Insert( 0, this );
		Editor.ModelEditor.ModelDoc.ModelAsset = _asset;
	}

	protected override void OnDrop( PanelEvent e )
	{
		if ( e is not DropEvent drop || drop.Files.FirstOrDefault( IsSupportedModelDocDrop ) is not { } droppedPath )
			return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();

		if ( !drop.IsDrop )
			return;

		var path = Path.IsPathFullyQualified( droppedPath ) ? droppedPath : FileSystem.Content?.GetFullPath( droppedPath );
		if ( string.IsNullOrWhiteSpace( path ) )
			return;

		if ( ModelDocPresenter.IsSourceFile( path ) )
			OpenFile( path );
		else
			CreateModelFromMesh( path );
	}

	internal static void OpenFile( string path )
	{
		var asset = AssetSystem.FindByPath( path );
		if ( asset is null && EditorUtility.GetModelDocSourcePath( path ) is not null )
			asset = AssetSystem.RegisterFile( path );

		if ( asset is not null && IAssetEditor.OpenInEditor( asset, out _ ) )
			return;

		Create().OpenSourceFile( path );
	}

	public void AssetOpen( Asset asset )
	{
		if ( asset is null )
			return;

		_asset = asset;
		var isModel = asset.AssetType == AssetType.Model;
		ActivateModel();

		var sourcePath = asset.GetSourceFile( true );
		_preview.SetModel( isModel ? asset.LoadResource<Model>() : null );

		if ( string.IsNullOrWhiteSpace( sourcePath ) || !File.Exists( sourcePath ) )
		{
			RefreshUi();
			_statusBar?.ShowMessage( "The source VMDL is unavailable, so this model cannot be edited.", 0 );
			Log.Warning( $"ModelDoc: Opened '{asset.Path}' read-only because its source VMDL is unavailable." );
			return;
		}

		var savedSelection = GetSavedSelection();
		var result = LoadSource( sourcePath );
		_presenter.Select( savedSelection );
		RefreshUi();

		if ( !result.Succeeded )
		{
			_statusBar?.ShowMessage( "This VMDL is not a supported ModelDoc document and is open read-only.", 0 );
			Log.Warning( $"ModelDoc: Opened '{asset.Path}' read-only because loading failed: {result.ErrorMessage}" );
		}
	}

	public void OpenSourceFile( string sourcePath )
	{
		_asset = null;
		_preview.SetModel( null );
		_window.Title = Path.GetFileName( sourcePath );
		var result = LoadSource( sourcePath );
		RefreshUi();

		if ( !result.Succeeded )
			SetStatus( $"Could not open '{sourcePath}': {result.ErrorMessage}" );
		else
			SetStatus( $"Opened '{sourcePath}' without a compiled preview." );
	}

	private ModelDocLoadResult LoadSource( string sourcePath )
	{
		CancelLivePreview();
		_prefabOwner = null;
		_prefabNode = null;
		_preview.InspectedNode = null;
		_prefabs.Clear();
		return _presenter.Load( sourcePath );
	}

	void IAssetEditor.SelectMember( string memberName ) { }

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset != _asset )
		{
			if ( ModelDocPresenter.IsSourceFile( asset.Path ) )
				RefreshPrefab( asset.GetSourceFile( true ) );

			return;
		}

		if ( asset.AssetType == AssetType.Model && !_presenter.IsDirty )
		{
			CancelLivePreview();
			ApplyPreview( asset.LoadResource<Model>() );
		}

		try
		{
			if ( _presenter.Document?.SourceMatchesDisk() == true )
				return;
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
		{
			SetStatus( $"Could not check the source on disk: {exception.Message}" );
			return;
		}

		if ( _presenter.IsDirty )
		{
			_statusBar?.ShowMessage( "The asset changed on disk. Save or discard local edits before refreshing.", 0 );
			Log.Warning( $"ModelDoc: Ignored external change for dirty document '{asset.Path}'." );
			return;
		}

		var savedSelection = GetSavedSelection();
		var sourcePath = asset.GetSourceFile( true );
		if ( string.IsNullOrWhiteSpace( sourcePath ) || !File.Exists( sourcePath ) )
		{
			_statusBar?.ShowMessage( "The ModelDoc source is no longer available.", 0 );
			Log.Warning( $"ModelDoc: Could not refresh '{asset.Path}' because its source VMDL is unavailable." );
			return;
		}

		var result = LoadSource( sourcePath );
		_presenter.Select( savedSelection );
		RefreshUi();

		if ( !result.Succeeded )
			Log.Warning( $"ModelDoc: Could not reload '{asset.Path}': {result.ErrorMessage}" );
	}

	private void BuildDefaultLayout()
	{
		// Tree on the left, model in the middle, the selected node's editor on the right, like the scene editor
		_docks.Dock( "preview" );
		_docks.Dock( "nodes", position: DockPosition.Left, fraction: 0.22f );
		_docks.Dock( "node-editor", position: DockPosition.Right, fraction: 0.32f );

		// The secondary tools span the bottom row
		_docks.Dock( "morph-explorer", position: DockPosition.Bottom, fraction: 0.26f );
		_docks.Dock( "compiled-preview", "morph-explorer" );
		_docks.Dock( "bone-merge-tool", "morph-explorer" );
		_docks.Dock( "skeleton-map", "morph-explorer" );
		_docks.Activate( "morph-explorer" );
	}

	private bool CanClose()
	{
		if ( !_presenter.IsDirty )
			return true;

		ModelDocDialog.Confirm( this, "Save ModelDoc", "This ModelDoc has unsaved changes. Would you like to save them before closing?", "Cancel",
			("No", DiscardAndClose), ("Yes", SaveAndClose) );

		return false;
	}

	private void DiscardAndClose()
	{
		_presenter.DiscardChanges();
		_window.Dispose();
	}

	private async void SaveAndClose()
	{
		if ( await SaveDocument() )
			_window.Dispose();
	}

	private void Close()
	{
		if ( CanClose() )
			_window.Dispose();
	}

	[EditorEvent.Hotload]
	private void OnHotload()
	{
		_menuBar.DeleteChildren( true );
		BuildMenus();
		RefreshUi();
	}

	private void SetPrefabNode( ModelDocNode node )
	{
		_prefabNode = node;
		_prefabOwner = node is null ? null : _presenter.GetNodePresenter( node );
		_prefabOwner?.Select( node?.Path );

		// Prefab content is not the presenter's selection, so the viewport needs telling separately.
		if ( _preview is not null )
			_preview.InspectedNode = node;

		RefreshUi();
	}

	private void RefreshPrefab( string path, bool force = false )
	{
		try
		{
			if ( _prefabs.FindDocument( path ) is not { } document )
			{
				if ( force )
					SetStatus( "The prefab source is unavailable." );
				return;
			}

			if ( !force && document.SourceMatchesDisk() )
				return;

			var name = Path.GetFileName( path );
			if ( !document.HasUnsavedEdits )
			{
				ReloadPrefab( document );
				return;
			}

			if ( !force )
			{
				SetStatus( $"Prefab '{name}' changed on disk. Use Reload on the prefab to discard its local edits." );
				return;
			}

			ModelDocDialog.Confirm( this, "Reload Prefab", $"Discard the local edits to '{name}' and reload it from disk?", "Cancel",
				("Discard and Reload", () => ReloadPrefab( document )) );
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
		{
			SetStatus( $"Could not reload prefab: {exception.Message}" );
		}
	}

	private void ReloadPrefab( ModelDocDocument document )
	{
		if ( !_prefabs.Remove( document ) )
			return;

		_presenter.ForgetExternalDocument( document );
		QueueLivePreview();
		if ( _prefabOwner?.Document == document )
			SetPrefabNode( null );
		else
			RefreshUi();

		SetStatus( $"Reloaded prefab '{Path.GetFileName( document.SourcePath )}'." );
	}

	private void CreateDocks()
	{
		_presenter.SetArchetypes( ModelDocArchetypeCatalog.Parse(
			FileSystem.Mounted.ReadAllText( "tools/model_archetypes.txt" ) ) );

		_outliner = new ModelDocOutliner( _presenter )
		{
			AddNodeRequested = ShowAddNodeMenu,
			NodeContextMenuRequested = ShowNodeContextMenu,
			PrefabNodeSelected = SetPrefabNode
		};
		_nodeEditor = new ModelDocNodeEditor( _presenter )
		{
			MenuRequested = ShowNodeContextMenu,
			CollapsePrefab = node => _prefabs.Collapse( _presenter, node, SetStatus ),
			ReloadPrefab = node => RefreshPrefab( ModelDocPrefabs.ResolveTargetPath( ModelDocPrefabs.GetTarget( node ) ), force: true )
		};
		_preview = new ModelDocPreview( _presenter ) { BackgroundClicked = _outliner.SelectRoot };

		_presenter.ExternalSuggestions = _preview.NameSources.ForSubtype;
		_presenter.ResolveExternalDocument = _prefabs.FindDocument;
		_presenter.ResolvePrefabContents = _prefabs.GetContents;
		_presenter.SourceMeshStreams = () => _preview.NameSources.SourceMeshStreams( _presenter.Document );
		_presenter.PickRequested = _preview.BeginPick;
		_morphExplorer = new ModelDocMorphExplorer( _presenter, _preview );
		_compiledPreview = new ModelDocCompiledPreview( _presenter, _preview );
		_boneMergeTool = new ModelDocBoneMergeTool( _preview );
		_skeletonMap = new ModelDocSkeletonMap( _presenter, _preview ) { Status = SetStatus };

		_docks = AddChild( new DockHost() );
		_docks.AddClass( "editor-dock-workspace" );
		_dockWindows = new PanelDockWindows( _docks ) { ConfigureWindow = ConfigureFloatingWindow };

		foreach ( var dock in s_docks )
			_docks.Register( dock.Id, dock.Title, dock.Panel( this ), canClose: dock.Id != "preview", icon: dock.Icon );

		BuildDefaultLayout();
		_defaultLayout = _dockWindows.State;

		if ( EditorCookie.Get( LayoutCookie, "" ) is { Length: > 0 } saved && !_dockWindows.RestoreState( saved ) )
			_dockWindows.RestoreState( _defaultLayout );
	}

	private void ConfigureFloatingWindow( RootPanel root )
	{
		root.StyleSheet.Load( StyleSheetPath );
		root.AddClass( "editor-window modeldoc" );
		root.AddClass( ModelDocDialog.HostClass );
		_floatingRoots.Add( root );
		TrackWindow( PanelWindow.FromPanel( root ) );

		// A floated dock no longer bubbles keys through this window
		var host = root.Children.OfType<DockHost>().Single();
		var shortcuts = root.AddChild( new FloatingShortcuts( this ) );
		host.Parent = shortcuts;
	}

	private DockHost FindDockHost( string id )
	{
		if ( _docks.Find( id ) is not null )
			return _docks;

		_floatingRoots.RemoveAll( x => !x.IsValid );
		return _floatingRoots.SelectMany( x => x.Descendants.OfType<DockHost>() ).FirstOrDefault( x => x.Find( id ) is not null );
	}

	private bool IsDockOpen( string id ) => FindDockHost( id ) is { } host && host.IsOpen( id );

	private void SetDockState( string id, bool open )
	{
		if ( FindDockHost( id ) is not { } host )
			return;

		if ( !open )
		{
			host.Close( id );
			return;
		}

		if ( !host.IsOpen( id ) )
		{
			// Secondary tools join the bottom row while any of it is open
			var anchor = s_docks.Where( x => x.Bottom ).Select( x => x.Id ).FirstOrDefault( host.IsOpen );
			if ( anchor is not null )
				host.Dock( id, anchor );
			else
				host.Dock( id, position: DockPosition.Bottom, fraction: 0.26f );
		}

		host.Activate( id );
		PanelWindow.FromPanel( host )?.Focus();
	}

	private void ResetLayout()
	{
		_dockWindows.DockAll();
		_dockWindows.RestoreState( _defaultLayout );
	}

	private static PanelMenu Option( PanelMenu menu, string text, string icon, Action action, string shortcut = null )
	{
		var option = menu.AddOption( text, icon, action );
		option.Shortcut = shortcut;
		return option;
	}

	private void BuildMenus()
	{
		var file = _menuBar.AddMenu( "File" );
		Option( file, "Save", "save", Save, "Ctrl+S" );
		Option( file, "Save and Compile", "save_as", SaveAndCompile, "Ctrl+Shift+S" );
		file.AddSeparator();

		var import = file.AddMenu( "Import", "input" );
		Option( import, "Import Model to New Document...", "view_in_ar", ImportModel );

		Option( file, "Export As...", "output", ExportAs );
		file.AddSeparator();
		Option( file, "Open Asset Location", "folder", OpenAssetLocation );
		file.AddSeparator();
		Option( file, "Close", null, Close, "Ctrl+Q" );

		var edit = _menuBar.AddMenu( "Edit" );
		_undoMenuOption = Option( edit, "Undo", "undo", Undo, "Ctrl+Z" );
		_redoMenuOption = Option( edit, "Redo", "redo", Redo, "Ctrl+Y" );
		edit.AddSeparator();
		Option( edit, "Cut", "content_cut", CutSelected, "Ctrl+X" );
		Option( edit, "Copy", "content_copy", CopySelected, "Ctrl+C" );
		Option( edit, "Paste", "content_paste", PasteSelected, "Ctrl+V" );
		Option( edit, "Add Node", "add", ShowAddNodeMenu, "Ctrl+Shift+A" );
		Option( edit, "Duplicate Node", "content_copy", DuplicateSelected, "Ctrl+D" );
		Option( edit, "Delete Node", "delete", DeleteSelected, "Delete" );
		Option( edit, "Delete All Children", "delete_sweep", DeleteChildren );
		Option( edit, "Rename Node", "edit", RenameSelected, "F2" );
		Option( edit, "Group Node", "folder", GroupSelected );
		Option( edit, "Move Node To...", "drive_file_move", ShowReparentMenu );

		var asset = _menuBar.AddMenu( "Asset" );
		Option( asset, "Compile", "play_arrow", Compile, "Ctrl+Alt+S" );
		Option( asset, "Force Compile", "refresh", ForceCompile, "F9" );

		var tools = _menuBar.AddMenu( "Tools" );
		Option( tools, "Add Meshes...", "view_in_ar", AddMeshes );
		Option( tools, "Open Animation Graph", "account_tree", () => ModelDocAnimationGraph.Open( _presenter, SetStatus ) );
		Option( tools, "Create Animation Graph...", "account_tree", () => ModelDocAnimationGraph.CreateGraph( _presenter, _asset, this, SetStatus ) );
		Option( tools, "Create Animation Skeleton...", "accessibility", () => ModelDocAnimationGraph.CreateSkeleton( _presenter, _asset, this, SetStatus ) );
		Option( tools, "Convert Animations to Clips...", "movie", () => ModelDocAnimationGraph.ConvertToClips( _presenter, _asset, this, SetStatus ) );
		Option( tools, "Collapse Prefab", "unfold_more", () => _prefabs.Collapse( _presenter, _presenter.SelectedNode, SetStatus ) );
		Option( tools, "Collapse All Prefabs", "layers_clear", () => _prefabs.CollapseAll( _presenter, SetStatus ) );
		Option( tools, "Open Prefab Target", "open_in_new", () => ModelDocPrefabs.OpenTarget( _presenter.SelectedNode, SetStatus ) );
		tools.AddSeparator();
		Option( tools, "Create Hitboxes...", "crop_square", () => ModelDocWizards.CreateHitboxes( _presenter, _preview.PreviewModel, this, SetStatus ) );
		Option( tools, "Create Ragdoll Parts...", "sports_volleyball", () => ModelDocWizards.CreateRagdollParts( _presenter, _preview.PreviewModel, this, SetStatus ) );
		Option( tools, "Import Skeleton...", "accessibility_new", ImportSkeleton );
		Option( tools, "Add Meshes To Body Group...", "checklist", () => ModelDocWizards.AddMeshesToGroup( _presenter, true, this, SetStatus ) );
		Option( tools, "Add Meshes To LOD Group...", "layers", () => ModelDocWizards.AddMeshesToGroup( _presenter, false, this, SetStatus ) );
		Option( tools, "Group Simple Break Pieces", "join_full", () => ModelDocWizards.GroupBreakPieces( _presenter, SetStatus ) );
		Option( tools, "Add Break Pieces From Mesh...", "call_split", AddBreakPieces );
		Option( tools, "Add Combination Shapes", "join_inner", () => ModelDocWizards.AddMorphCombinationShapes( _presenter, _preview.PreviewModel, SetStatus ) );
		Option( tools, "Flag Used Bones To Keep", "pin", () => ModelDocWizards.KeepBones( _presenter, _preview.PreviewModel, false, SetStatus ) );
		Option( tools, "Flag All Bones To Keep", "push_pin", () => ModelDocWizards.KeepBones( _presenter, _preview.PreviewModel, true, SetStatus ) );
		Option( tools, "Flip Joint Maintaining Anchor", "swap_horiz", () => ModelDocWizards.FlipJoint( _presenter, _preview.PreviewModel, SetStatus ) );
		Option( tools, "Set Joint Anchor To Child", "adjust", () => ModelDocWizards.SetJointAnchorToChild( _presenter, _preview.PreviewModel, SetStatus ) );
		Option( tools, "Reparent Joint Maintaining Anchor...", "move_down", () => ModelDocWizards.ReparentJoint( _presenter, _preview.PreviewModel, this, SetStatus ) );
		Option( tools, "Align Revolute Joint +X", "straighten", () => ModelDocWizards.AlignRevoluteJoint( _presenter, _preview.PreviewModel, SetStatus ) );
		Option( tools, "Reparent Shape...", "drive_file_move", () => ModelDocWizards.ReparentShape( _presenter, _preview.PreviewModel, this, SetStatus ) );
		Option( tools, "Reparent Attachment...", "anchor", () => ModelDocWizards.ReparentAttachment( _presenter, _preview, this, SetStatus ) );
		tools.AddSeparator();
		Option( tools, "Pick Bone In Viewport", "ads_click", PickBoneInViewport, "B" );
		tools.AddSeparator();
		Option( tools, "Show Problems", "rule", ShowProblems );
		Option( tools, "Create Valid Children...", "playlist_add", CreateValidChildren );
		Option( tools, "Sort Selected Folder", "sort_by_alpha", SortSelectedFolder );
		EditorEvent.Run( "modeldoc.menu.tools", tools );

		var view = _menuBar.AddMenu( "View" );
		view.AboutToShow += BuildViewMenu;
	}

	private void CreateStatusBar()
	{
		_statusBar = AddChild( new Sandbox.UI.StatusBar() );
		_problemsButton = _statusBar.AddRight( new Panel() );
		_problemsButton.AddClass( "status-problems" );
		_problemsButton.Tooltip = "Problems";
		_problemsButton.AddEventListener( "onclick", ShowProblems );
		_problemsButton.Add.Icon( "warning" );
		_problemsCount = _problemsButton.Add.Label( "", "count" );
		SetProblems( _problems );
		_selectionLabel = _statusBar.AddRight( new PanelLabel( "" ) );
		_selectionLabel.AddClass( "status-field" );
		_boundsLabel = _statusBar.AddRight( new PanelLabel( "" ) );
		_boundsLabel.AddClass( "status-field" );
	}

	private void UpdateStatusBar()
	{
		if ( !_selectionLabel.IsValid() )
			return;

		var node = _presenter.SelectedNode;
		_selectionLabel.Text = node is null
			? "No selection"
			: $"{ModelDocPropertyAdapter.GetDisplayName( node.ClassName )}  ({node.Children.Count} children)";

		var model = _preview?.PreviewModel;
		_boundsLabel.Text = model is null || model.IsError
			? ""
			: $"Bounds {model.RenderBounds.Size.x:0.##} x {model.RenderBounds.Size.y:0.##} x {model.RenderBounds.Size.z:0.##}";
	}

	private async void ImportSkeleton()
	{
		if ( await PickSourceFiles( "Mesh Files|dmx;fbx", multiple: false ) is not { Count: > 0 } files )
			return;

		ModelDocWizards.ImportSkeleton( _presenter, files[0], SetStatus );
	}

	private async void AddBreakPieces()
	{
		if ( await PickSourceFiles( "Mesh Files|dmx;fbx", multiple: true ) is not { Count: > 0 } files )
			return;

		ModelDocWizards.AddBreakPiecesFromMesh( _presenter, files, SetStatus );
	}

	private void PickBoneInViewport()
	{
		if ( _presenter.SelectedNode is not { } node )
		{
			SetStatus( "Select a node with a bone reference first." );
			return;
		}

		var member = ModelDocSerializedProperty.BoneMembers.FirstOrDefault( x => node.TryGetMember( x, out _ ) );
		if ( member is null )
		{
			SetStatus( $"{node.ClassName} has no bone reference to pick." );
			return;
		}

		_preview.BeginPick( $"Pick a bone for {member}", bone =>
		{
			if ( string.IsNullOrWhiteSpace( bone ) )
				return;

			_presenter.SetNodeProperty( node, member, new Kv3StringValue( bone ) );
			_presenter.FinishContinuousEdit();
			SetStatus( $"Set {member} to '{bone}'." );
		} );
	}

	private static string ProjectRoot => Project.Current?.GetRootPath();

	private async void ImportModel()
	{
		if ( await _window.PickOpenFile( ProjectRoot, "Mesh Files|dmx;fbx;obj;vox" ) is not { } file )
			return;

		CreateModelFromMesh( file );
	}

	private async void CreateModelFromMesh( string sourcePath )
	{
		if ( string.IsNullOrWhiteSpace( sourcePath ) )
			return;

		var path = EditorUtility.GetModelDocSourcePath( sourcePath );
		if ( path is null )
		{
			SetStatus( "Choose a mesh inside a mounted Assets folder." );
			return;
		}

		var defaultPath = Path.Combine( Path.GetDirectoryName( sourcePath ) ?? ProjectRoot ?? "", Path.GetFileNameWithoutExtension( sourcePath ) + ".vmdl" );
		if ( await _window.PickSaveFile( defaultPath, "ModelDoc|vmdl" ) is not { } destination )
			return;

		var destinationPath = Path.GetFullPath( Path.HasExtension( destination ) ? destination : destination + ".vmdl" );
		if ( EditorUtility.GetModelDocSourcePath( destinationPath ) is null )
		{
			SetStatus( "Save the imported model inside a mounted Assets folder." );
			return;
		}

		try
		{
			var meshNames = EditorUtility.GetSourceMeshNames( path );
			var document = ModelDocDocument.CreateEmpty();
			ModelDocEditorOperations.InitFromMesh( document, path, meshNames );
			document.Save( destinationPath );

			OpenFile( destinationPath );
			SetStatus( $"Created '{destinationPath}' from '{path}' ({meshNames.Count} meshes)." );
		}
		catch ( Exception e )
		{
			SetStatus( $"Import failed: {e.Message}" );
		}
	}

	private async void ExportAs()
	{
		if ( _presenter.Document is not { } document )
			return;

		if ( await _window.PickSaveFile( ProjectRoot, "ModelDoc|vmdl;vmdl_prefab;vmodel_template" ) is not { } path )
			return;

		try
		{
			if ( !IsValid || document != _presenter.Document )
				return;

			_presenter.FinishContinuousEdit();
			if ( !_presenter.CanSave )
			{
				SetStatus( "Export is disabled while ModelDoc diagnostics contain errors." );
				return;
			}

			document.Export( path );
			SetStatus( $"Exported to '{path}'." );
		}
		catch ( Exception e )
		{
			SetStatus( $"Export failed: {e.Message}" );
		}
	}

	private async Task<List<string>> PickSourceFiles( string filters, bool multiple )
	{
		var files = multiple
			? await _window.PickOpenFiles( ProjectRoot, filters )
			: await _window.PickOpenFile( ProjectRoot, filters ) is { } file ? [file] : null;

		if ( files is not { Length: > 0 } )
			return null;

		return ResolveSourcePaths( files );
	}

	private List<string> ResolveSourcePaths( IEnumerable<string> files )
	{
		var paths = files.Select( EditorUtility.GetModelDocSourcePath ).ToList();
		if ( !paths.Contains( null ) )
			return paths;

		SetStatus( "Choose source files inside a mounted Assets folder." );
		return null;
	}

	private void SetStatus( string message ) => _statusBar?.ShowMessage( message );

	private void SetProblems( IReadOnlyList<ModelDocDiagnostic> diagnostics )
	{
		_problems = diagnostics;
		if ( !_problemsButton.IsValid() )
			return;

		var errors = diagnostics.Count( x => x.Severity == ModelDocDiagnosticSeverity.Error );
		var warnings = diagnostics.Count( x => x.Severity == ModelDocDiagnosticSeverity.Warning );
		_problemsButton.SetClass( "has-errors", errors > 0 );
		_problemsCount.Text = (errors + warnings).ToString();
		_problemsButton.Style.Display = errors + warnings > 0 ? DisplayMode.Flex : DisplayMode.None;
	}

	private void ShowProblems()
	{
		var fromButton = _problemsButton.IsValid() && _problemsButton.IsVisible;
		ModelDocDialog.ContextMenu( fromButton ? _problemsButton : this,
			menu => menu.AddWidget( new ModelDocDiagnostics( _presenter, _problems ) ),
			fromButton ? Popup.PositionMode.AboveRight : Popup.PositionMode.UnderMouse );
	}

	private void ShowNodeContextMenu( Panel source )
	{
		ModelDocDialog.ContextMenu( source ?? this, menu =>
		{
			if ( ModelDocPrefabs.IsPrefab( _presenter.SelectedNode ) )
			{
				menu.AddOption( "Open Prefab Target", "open_in_new", () => ModelDocPrefabs.OpenTarget( _presenter.SelectedNode, SetStatus ) );
				menu.AddOption( "Collapse Prefab", "unfold_more", () => _prefabs.Collapse( _presenter, _presenter.SelectedNode, SetStatus ) );
				menu.AddSeparator();
			}

			var presenter = ActivePresenter;
			foreach ( var child in presenter.GetCommonChildren() )
			{
				var title = ModelDocPropertyAdapter.GetDisplayName( child.SerializedName );
				menu.AddOption( $"Add {title}", "add", () => presenter.AddNode( child.SerializedName ) );
			}

			menu.AddOption( "Add Node...", "add", ShowAddNodeMenu );
			menu.AddSeparator();
			menu.AddOption( "Duplicate", "content_copy", DuplicateSelected );
			menu.AddSeparator();
			menu.AddOption( "Cut", "content_cut", CutSelected );
			menu.AddOption( "Copy", "content_copy", CopySelected );
			menu.AddOption( "Paste As Child", "content_paste", PasteSelected );
			menu.AddSeparator();
			menu.AddOption( "Rename", "edit", RenameSelected );
			menu.AddOption( "Group", "folder", GroupSelected );
			menu.AddOption( "Move To...", "drive_file_move", ShowReparentMenu );
			menu.AddOption( "Sort Children", "sort_by_alpha", SortSelectedFolder );
			menu.AddSeparator();
			menu.AddOption( "Delete All Children", "delete_sweep", DeleteChildren );
			menu.AddOption( "Delete", "delete", DeleteSelected );
		} );
	}

	private void BuildViewMenu( PanelMenu view )
	{
		view.Clear();
		view.AddOption( "Restore To Default", "settings_backup_restore", ResetLayout );
		view.AddSeparator();

		foreach ( var (id, title, icon, _, _) in s_docks )
		{
			var option = view.AddOption( title, enabled => SetDockState( id, enabled ) );
			option.Icon = icon;
			option.Checked = IsDockOpen( id );
		}
	}

	public override void OnButtonEvent( ButtonEvent e )
	{
		if ( e.Pressed && HandleShortcut( e ) )
		{
			e.StopPropagation = true;
			return;
		}

		base.OnButtonEvent( e );
	}

	private bool HandleShortcut( ButtonEvent e )
	{
		if ( e.HasCtrl && e.HasAlt )
		{
			if ( e.Button != "s" )
				return false;

			Compile();
			return true;
		}

		if ( e.HasCtrl && e.HasShift )
		{
			switch ( e.Button )
			{
				case "s": SaveAndCompile(); return true;
				case "z": Redo(); return true;
				case "a": ShowAddNodeMenu(); return true;
			}

			return false;
		}

		if ( e.HasCtrl )
		{
			switch ( e.Button )
			{
				case "s": Save(); return true;
				case "z": Undo(); return true;
				case "y": Redo(); return true;
				case "x": CutSelected(); return true;
				case "c": CopySelected(); return true;
				case "v": PasteSelected(); return true;
				case "d": DuplicateSelected(); return true;
				case "q": Close(); return true;
			}

			return false;
		}

		if ( e.HasShift || e.HasAlt )
			return false;

		switch ( e.Button )
		{
			case "delete": DeleteSelected(); return true;
			case "f2": RenameSelected(); return true;
			case "f9": ForceCompile(); return true;
			case "b": PickBoneInViewport(); return true;
		}

		return false;
	}

	private async System.Threading.Tasks.Task<bool> SaveDocument()
	{
		if ( _presenter.Document is not { SourcePath.Length: 0 } document )
			return _presenter.Save();

		var initialPath = Path.Combine( Project.Current?.GetAssetsPath() ?? ProjectRoot ?? "", "untitled.vmdl" );
		if ( await _window.PickSaveFile( initialPath, "ModelDoc|vmdl" ) is not { } path ||
			!IsValid || document != _presenter.Document || document.SourcePath.Length != 0 )
			return false;

		if ( !Path.HasExtension( path ) )
			path += ".vmdl";

		if ( !string.Equals( Path.GetExtension( path ), ".vmdl", StringComparison.OrdinalIgnoreCase ) ||
			EditorUtility.GetModelDocSourcePath( path ) is null )
		{
			SetStatus( "Save the model as a .vmdl inside a mounted Assets folder." );
			return false;
		}

		if ( !_presenter.Save( firstSavePath: path ) )
			return false;

		_asset = AssetSystem.FindByPath( path ) ?? AssetSystem.RegisterFile( path );
		if ( _asset is not null )
		{
			_editorKey = _asset.AbsolutePath ?? _asset.Name;
			IAssetEditor.OpenSingleEditors[_editorKey] = this;
			ActivateModel();
		}
		return true;
	}

	private async void Save()
	{
		if ( await SaveDocument() )
			RefreshUi();
	}

	private async void SaveAndCompile()
	{
		if ( await SaveDocument() )
			CompileAsset( false );
	}

	private void Compile() => CompileAsset( false );
	private void ForceCompile() => CompileAsset( true );

	private void CompileAsset( bool force )
	{
		if ( !_presenter.CanSave )
		{
			SetStatus( "Compile is disabled until ModelDoc load errors are resolved." );
			return;
		}

		var sourcePath = _presenter.Document.SourcePath;
		if ( !string.Equals( Path.GetExtension( sourcePath ), ".vmdl", StringComparison.OrdinalIgnoreCase ) ||
			(_asset?.Path ?? EditorUtility.GetModelDocSourcePath( sourcePath )) is not { } modelPath )
		{
			SetStatus( "Compile requires a .vmdl file inside a mounted Assets folder." );
			return;
		}

		if ( (_presenter.IsDirty || _presenter.Document.IsDirty) && !_presenter.Save( includeRoot: true ) )
			return;

		try
		{
			_presenter.Document.EnsureSourceUnchanged();
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
		{
			SetStatus( $"Compile failed: {exception.Message}" );
			return;
		}

		var result = ModelDocCompiler.Compile( _presenter.Document, sourcePath, new() { ForceRebuild = force } );
		SetProblems( result.Diagnostics );

		if ( result.Success )
		{
			SetStatus( force ? "Forced managed model compile completed." : "Managed model compile completed." );
			_asset ??= AssetSystem.FindByPath( sourcePath ) ?? AssetSystem.RegisterFile( sourcePath );
			ActivateModel();
			CancelLivePreview();
			ApplyPreview( _asset?.LoadResource<Model>() ?? Model.Load( modelPath ) );
		}
		else
		{
			SetStatus( result.Message );
		}
	}

	private void Undo()
	{
		if ( ActivePresenter.Undo() )
			RefreshUi();
	}

	private void Redo()
	{
		if ( ActivePresenter.Redo() )
			RefreshUi();
	}

	private ModelDocPresenter ActivePresenter => _prefabOwner ?? _presenter;

	private void DeleteSelected() => ActivePresenter.DeleteSelected();

	private void CutSelected()
	{
		CopySelected();
		ActivePresenter.DeleteSelected();
	}

	private void CopySelected() => _presenter.CopyNode( _prefabNode ?? _presenter.SelectedNode );

	private void PasteSelected() => _presenter.PasteAsChild( ActivePresenter );

	private void DeleteChildren() => _presenter.DeleteChildren();

	private void CreateValidChildren()
	{
		var count = _presenter.GetCreatableNodes().Count();
		if ( count == 0 )
		{
			_presenter.ReportStatus( "No valid child nodes are available under the selected node." );
			return;
		}

		ModelDocDialog.Confirm( this, "Create Valid Children",
			$"Create {count} valid child node{(count == 1 ? "" : "s")} under the selected node?", "Cancel",
			("Create", _presenter.CreateEveryValidChild) );
	}

	private void DuplicateSelected() => ActivePresenter.DuplicateSelected();

	private void RenameSelected()
	{
		if ( ActivePresenter.SelectedNode is not { } node )
			return;

		if ( _outliner?.BeginRename() == true )
			return;

		ModelDocDialog.AskString( this, "Rename ModelDoc Node", "Name", GetNodeName( node ), "Rename", ActivePresenter.RenameSelected );
	}

	private void GroupSelected()
	{
		if ( _presenter.TryGroupSelected( "New Folder" ) )
			_outliner.BeginRename();
	}

	private void ShowReparentMenu()
	{
		var targets = _presenter.GetReparentTargets().ToArray();
		if ( targets.Length == 0 )
		{
			_presenter.ReportStatus( "No valid parent nodes are available." );
			return;
		}

		var options = targets.Select( x => new PanelOption( GetNodeName( x ), x.Path ) { Subtitle = x.Path, Icon = "drive_file_move" } );
		_ = new SearchPicker( this, "Move Node To", options, option => _presenter.ReparentSelected( (string)option.Value ) );
	}

	private void ShowAddNodeMenu()
	{
		var presenter = ActivePresenter;
		if ( presenter.SelectedNode is not { } selected )
			return;

		var options = new List<PanelOption>();

		void AddOption( ModelDocNodeSchema schema, string group ) => options.Add( new PanelOption( ModelDocNodeLabels.TypeTitle( schema.SerializedName ), schema )
		{
			Subtitle = group,
			Tooltip = schema.Description,
			Icon = "category"
		} );

		var here = selected.Parent is null ? [] : presenter.GetCreatableNodes().ToArray();
		if ( here.Length > 0 )
		{
			var group = $"Add to {ModelDocNodeLabels.Title( selected )}";
			foreach ( var schema in here.OrderBy( x => ModelDocNodeLabels.TypeTitle( x.SerializedName ) ) )
				AddOption( schema, group );
		}

		var schemaSet = presenter.Document.Schema;
		string Category( ModelDocNodeSchema schema )
		{
			var parent = schemaSet.GetBaseChain( schema.ClassName ).SelectMany( x => x.ValidParents ?? [] ).FirstOrDefault();
			return parent switch
			{
				"RootNode" => "Model",
				null or "" when schema.SerializedName.Contains( "Config", StringComparison.Ordinal ) => "Configuration",
				null or "" => "Other",
				_ => ModelDocNodeLabels.TypeTitle( parent )
			};
		}

		foreach ( var group in presenter.GetSearchableNodes().Except( here ).GroupBy( Category )
			.OrderBy( x => x.Key == "Model" ? 0 : x.Key == "Other" ? 2 : 1 ).ThenBy( x => x.Key ) )
		{
			var category = group.Key;
			foreach ( var schema in group.OrderBy( x => ModelDocNodeLabels.TypeTitle( x.SerializedName ) ) )
				AddOption( schema, category );
		}

		var picker = new SearchPicker( this, "Add Node", options,
			option => presenter.AddNode( ((ModelDocNodeSchema)option.Value).SerializedName ),
			option => ModelDocOutliner.LoadIcon( ((ModelDocNodeSchema)option.Value).OutlinerIcon ) );
		picker.AddClass( "add-node-picker" );
		picker.AddEventListener( "onmousedown", e =>
		{
			if ( e.Target == picker )
			{
				e.StopPropagation();
				picker.Delete( true );
			}
		} );
	}

	private void OpenAssetLocation()
	{
		if ( !string.IsNullOrWhiteSpace( _asset?.AbsolutePath ) )
			EditorUtility.OpenFolder( _asset.AbsolutePath );
	}

	private async void AddMeshes()
	{
		if ( _presenter.Document is null || FindMeshList() is not { } target )
		{
			_presenter.ReportStatus( "This document has no RenderMeshList target." );
			return;
		}

		var paths = await PickSourceFiles( "Meshes|dmx;fbx;obj;vox", multiple: true );
		if ( paths is null || _presenter.Document is null )
			return;

		var created = ModelDocEditorOperations.AddMeshes( _presenter.Document, target, paths );

		if ( created.Count > 0 )
			_presenter.Select( created[^1].Path );
		_presenter.NotifyExternalEdit( $"Added {created.Count} meshes." );
	}

	private void SortSelectedFolder()
	{
		var selected = _presenter.SelectedNode;
		if ( selected is null || selected.Children.Count < 2 )
		{
			_presenter.ReportStatus( "Select a folder or list containing at least two nodes." );
			return;
		}

		ModelDocEditorOperations.SortChildrenByName( _presenter.Document, selected );
		_presenter.NotifyExternalEdit( "Sorted child nodes by name." );
	}

	// A folder inside the mesh list takes new meshes too
	private ModelDocNode FindMeshList()
	{
		if ( _presenter.SelectedNode is { } selected &&
			(selected.ClassName == "RenderMeshList" || selected.ClassName == "Folder" && IsInMeshList( selected )) )
			return selected;

		return _presenter.Document.RootNode.SelfAndDescendants().FirstOrDefault( x => x.ClassName == "RenderMeshList" );
	}

	private static bool IsInMeshList( ModelDocNode node )
	{
		for ( var parent = node.Parent; parent is not null; parent = parent.Parent )
		{
			if ( parent.ClassName == "RenderMeshList" )
				return true;
		}

		return false;
	}

	private static bool IsSupportedModelDocDrop( string path ) =>
		Path.GetExtension( path ).ToLowerInvariant() is ".dmx" or ".fbx" or ".obj" or ".vox" || ModelDocPresenter.IsSourceFile( path );

	private void RefreshUi()
	{
		if ( _refreshing )
			return;

		_refreshing = true;
		try
		{
			RefreshUiInternal();
		}
		finally
		{
			_refreshing = false;
		}
	}

	private void RefreshUiInternal()
	{
		var document = _presenter.Document;
		var name = _asset?.Name ??
			(document is null ? "ModelDoc" : document.SourcePath.Length == 0 ? "Untitled" : Path.GetFileName( document.SourcePath ));
		_window.Title = _presenter.IsDirty ? $"{name} *" : name;
		SaveSelection();

		_outliner?.SetDocument( document, _presenter.SelectedPath );

		if ( _prefabOwner is not null )
		{
			_prefabNode = _prefabOwner.FindNode( _prefabOwner.SelectedPath );
			_preview.InspectedNode = _prefabNode;
		}
		if ( _prefabNode is not null )
		{
			_nodeEditor?.SetPrefabNode( _prefabNode );
		}
		else
		{
			_nodeEditor?.SetNode( _presenter.SelectedNode );
		}

		_preview?.PreviewMaterialGroup( _prefabNode ?? _presenter.SelectedNode );

		SetProblems( [.. _presenter.Diagnostics, .. _presenter.AnalysisDiagnostics] );
		_morphExplorer?.Refresh();
		_compiledPreview?.Refresh();

		_boneMergeTool?.Refresh();
		_skeletonMap?.Refresh();
		UpdateStatusBar();

		var activeDocument = ActivePresenter.Document;
		var canUndo = activeDocument?.CanUndo == true;
		var canRedo = activeDocument?.CanRedo == true;
		if ( _undoMenuOption is not null ) _undoMenuOption.Enabled = canUndo;
		if ( _redoMenuOption is not null ) _redoMenuOption.Enabled = canRedo;
	}

	private string GetSavedSelection()
	{
		if ( _asset is null )
			return "";

		return EditorCookie.Get( GetSelectionCookie(), "" );
	}

	private void SaveSelection()
	{
		if ( _asset is not null && !string.IsNullOrWhiteSpace( _presenter.SelectedPath ) )
			EditorCookie.Set( GetSelectionCookie(), _presenter.SelectedPath );
	}

	private string GetSelectionCookie() => $"ModelDoc.Selection.{_asset.Path.FastHash()}";

	public override void OnDeleted()
	{
		CancelLivePreview();
		EditorEvent.Unregister( this );

		if ( _dockWindows is not null )
		{
			EditorCookie.Set( LayoutCookie, _dockWindows.State );
			_dockWindows.Dispose();
		}

		if ( _editorKey is not null && IAssetEditor.OpenSingleEditors.GetValueOrDefault( _editorKey ) == this )
			IAssetEditor.OpenSingleEditors.Remove( _editorKey );

		if ( s_modelWindows.Remove( this ) )
			Editor.ModelEditor.ModelDoc.ModelAsset = s_modelWindows.FirstOrDefault()?._asset;

		base.OnDeleted();
	}

	private static string GetNodeName( ModelDocNode node ) => node.Name is { Length: > 0 } name ? name : node.ClassName;

	private sealed class FloatingShortcuts : Panel
	{
		private readonly ModelDocWindow _editor;

		public FloatingShortcuts( ModelDocWindow editor )
		{
			_editor = editor;
			AddClass( "floating-shortcuts" );
		}

		public override void OnButtonEvent( ButtonEvent e )
		{
			if ( e.Pressed && _editor.IsValid && _editor.HandleShortcut( e ) )
			{
				e.StopPropagation = true;
				return;
			}

			base.OnButtonEvent( e );
		}
	}
}
