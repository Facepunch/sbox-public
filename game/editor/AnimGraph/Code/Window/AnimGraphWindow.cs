using Editor.Graphs;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;
using Path = System.IO.Path;

namespace Editor.AnimGraph;

/// <summary>One desktop workspace with an independent editing session per graph.</summary>
[EditorApp( "AnimGraph Editor", "account_tree", "Edit animation graphs" )]
[StyleSheet.Inline( "animgraph-workspace", """
	.animgraph-workspace { flex-direction: column; flex-grow: 1; min-width: 0; }
	.animgraph-workspace .documents { align-items: center; flex-shrink: 0; }
	.documents > .iconbutton { margin: 4px 4px 0; }
	.documents > .iconbutton.compact .icon { font-size: 18px; }
	.documents > .tabbar { width: auto; flex-shrink: 1; gap: 0; padding: 4px 0 0; }
	.documents > .tabbar > .tab { max-width: 220px; padding: 0 8px; gap: 4px; }
	.documents > .tabbar > .tab > .tab-title { min-width: 0; text-overflow: ellipsis; overflow: hidden; }
	.animgraph-workspace .dockhost .tabbar > .tab { padding: 0 6px; gap: 4px; }
	.graph-node.anim-reroute { min-width: 44px; border-radius: 12px; }
	.graph-node.anim-reroute > .heading { height: 20px; padding: 0; margin: 0 -9px; gap: 5px; justify-content: space-between; }
	.graph-node.anim-reroute > .heading .iconpanel { color: #abb3bf; }
	.graph-navigation > .button { width: 28px; padding: 0; }
	.graph-document { flex-direction: column; flex-grow: 1; min-height: 0; }
	.graph-notice { padding: 6px 10px; align-items: center; gap: 8px; background-color: #604725; flex-shrink: 0; }
	.graph-notice > .label { flex-grow: 1; }
	""" )]
public sealed class AnimGraphWindow : AnimationWindow
{
	private static AnimGraphWindow instance;
	private static GraphMinimapSettings minimap;
	internal static GraphMinimapSettings Minimap => minimap ??= new( "Editor/animgraph.json" );

	[Event( "editor.preferences" )]
	private static void AddPreferences( NavigationView preferences )
		=> Minimap.AddPreferences( preferences, "AnimGraph" );

	private readonly UI.TabBar tabs;
	private readonly UI.Button compile, variation, undo, redo;
	private readonly Dictionary<UI.Tab, Window> documents = new();
	private Window current;
	private bool closing;

	public static void Open()
	{
		var editor = Workspace();
		if ( editor.current == null )
		{
			var path = EditorCookie.Get( "animgraph.lastgraph", "" );
			if ( !string.IsNullOrEmpty( path ) && AssetSystem.FindByPath( path ) is { HasSourceFile: true } asset )
				editor.LoadGraph( asset );
			if ( editor.current == null ) editor.NewGraph();
		}
	}

	[EditorForAssetType( "ag" )]
	public static void OpenAsset( Asset asset )
	{
		if ( asset is { HasSourceFile: true } ) Workspace().LoadGraph( asset );
	}

	private static AnimGraphWindow Workspace()
	{
		if ( instance is not { IsValid: true, closing: false } )
			instance = new AnimGraphWindow();
		instance.Host.Focus();
		return instance;
	}

	private AnimGraphWindow() : base( "AnimGraph", "AnimGraph.Panels", "account_tree" )
	{
		AddClass( "animgraph-workspace" );
		var menu = Menus;
		var file = menu.AddMenu( "File" );
		file.AddOption( "New Graph", "add", NewGraph ).Shortcut = "Ctrl+N";
		file.AddOption( "New Graph from Model...", "view_in_ar", () => new CreateGraphDialog( LastDirectory() ).Show() );
		file.AddOption( "Open...", "folder_open", PickGraph ).Shortcut = "Ctrl+O";
		file.AddMenu( "Recent Files", "history" ).AboutToShow += PopulateRecentFiles;
		file.AddSeparator();
		file.AddOption( "Save", "save", () => Save() ).Shortcut = "Ctrl+S";
		file.AddOption( "Save As...", "save_as", () => Save( true ) ).Shortcut = "Ctrl+Shift+S";
		file.AddOption( "Save All", "save", SaveAll );
		file.AddOption( "Show in Explorer", "folder", () => current?.ShowInExplorer() );
		file.AddSeparator();
		file.AddOption( "Close Tab", "close", CloseTab ).Shortcut = "Ctrl+W";
		file.AddOption( "Close Window", "close", () => Host.RequestClose() );
		menu.AddMenu( "Edit" ).AboutToShow += m => current?.PopulateEditMenu( m );
		menu.AddMenu( "Graph" ).AboutToShow += m => current?.PopulateGraphMenu( m );

		var bar = AddChild<UI.Toolbar>();
		bar.AddButton( "", "add", NewGraph ).Tooltip = "New graph (Ctrl+N)";
		bar.AddButton( "", "folder_open", PickGraph ).Tooltip = "Open (Ctrl+O)";
		bar.AddButton( "", "save", () => Save() ).Tooltip = "Save (Ctrl+S)";
		bar.AddSeparator();
		undo = bar.AddButton( "", "undo", () => current?.Undo() );
		undo.Tooltip = "Undo (Ctrl+Z)";
		redo = bar.AddButton( "", "redo", () => current?.Redo() );
		redo.Tooltip = "Redo (Ctrl+Y)";
		bar.AddSeparator();
		compile = bar.AddButton( "Compile", "refresh", () => current?.CompilePreview() );
		compile.Style.MinWidth = 104;
		compile.Tooltip = "Compile preview";
		var variations = new UI.Menu();
		variations.AboutToShow += m => { m.Clear(); current?.BuildVariationMenu( m ); };
		variation = bar.AddMenu( "", "call_split", variations );
		variation.Tooltip = "Choose the model and node overrides to preview";

		bar.AddSpacer();
		Minimap.AddButton( bar, ( anchor, width ) => new AnimationPopup( anchor, width, UI.Popup.PositionMode.BelowRight ) );

		var strip = Add.Panel( "documents" );
		tabs = strip.AddChild( new UI.TabBar { AllowReorder = true, AutoHideText = false } );
		tabs.SelectionChanged += Activate;
		tabs.CanCloseTab = tab => ConfirmClose( tab, false );
		tabs.TabRemoved += RemoveDocument;
		strip.AddChild( new UI.Button( "", "add", "iconbutton compact", NewGraph ) ).Tooltip = "New graph (Ctrl+N)";
		BuildDocks();
	}

	protected override void PopulateViewMenu( UI.Menu menu )
	{
		base.PopulateViewMenu( menu );
		menu.AddSeparator();
		Minimap.AddMenuItems( menu );
	}

	protected override void RegisterDocks()
	{
		Register( "Graph", "account_tree", false );
		Register( "Preview", "visibility" );
		Register( "Parameters", "tune" );
		Register( "Properties", "edit" );
		Register( "Animation Clips", "movie" );
		Register( "Variations", "call_split" );
		Register( "History", "history" );
		Register( "Compile Log", "rule" );
	}

	protected override void ArrangeDocks()
	{
		Docks.Dock( "Graph" );
		Docks.Dock( "Preview", position: DockPosition.Left, fraction: 0.34f );
		Docks.Dock( "Parameters", "Preview", DockPosition.Bottom, 0.42f );
		Docks.Dock( "Properties", position: DockPosition.Right, fraction: 0.25f );
		Docks.Dock( "Animation Clips", "Properties", DockPosition.Bottom, 0.38f );
		Docks.Dock( "Variations", "Animation Clips" );
		Docks.Dock( "Compile Log", "Graph", DockPosition.Bottom, 0.16f );
		Docks.Dock( "History", "Compile Log" );
		Docks.Activate( "Compile Log" );
		Docks.Activate( "Animation Clips" );
	}

	internal void NewGraph() => AddDocument( Session.Create() );

	internal void PickGraph()
	{
		// Editing requires the source document. Compiled graphs have no editor data.
		var picker = new AssetPickers.GenericPicker( null, [AssetType.AnimationGraph], new() { EnableCloud = false, EnableMounts = false } );
		picker.Title = "Open Animation Graph";
		picker.OnAssetPicked = assets =>
		{
			if ( closing || assets is not [{ HasSourceFile: true } asset] ) return;
			RememberDirectory( asset.GetSourceFile( true ) );
			LoadGraph( asset );
		};
		picker.ShowFor( this );
		picker.AssetBrowser.NavigateTo( LastDirectory() );
	}

	internal bool IsOpenGraph( string path ) => FindTab( path ) != null;

	private UI.Tab FindTab( string path ) => documents.FirstOrDefault( pair =>
		string.Equals( pair.Value.FilePath, path, StringComparison.OrdinalIgnoreCase ) ).Key;

	private void LoadGraph( Asset asset )
	{
		if ( FindTab( asset.GetSourceFile( true ) ) is {} tab )
		{
			tabs.SelectTab( tab );
			return;
		}

		try
		{
			if ( !Session.TryLoad( asset, out var session ) )
				Log.Warning( $"AnimGraph: {asset.Path} has no editor document, starting empty" );
			AddDocument( session );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"AnimGraph: failed to open {asset.Path}" );
		}
	}

	private void AddDocument( Session session )
	{
		var document = new Window( this, session );
		var tab = tabs.AddTab( document.Caption, "account_tree", canClose: true );
		documents.Add( tab, document );
		document.TitleChanged = () =>
		{
			tab.Text = document.Caption;
			tab.Tooltip = document.FilePath;
			if ( current == document ) UpdateTitle();
		};
		document.TitleChanged();
		if ( tabs.SelectedTab == tab ) Activate( tab );
		else tabs.SelectTab( tab );
	}

	private void Activate( UI.Tab tab )
	{
		if ( tab == null || !documents.TryGetValue( tab, out var next ) || current == next ) return;
		current?.SetActive( false );
		current = next;
		current.SetActive( true );
		UpdateTitle();
	}

	internal void UpdateToolbar( Window document )
	{
		if ( document != current ) return;
		undo.Disabled = document.UndoSystem.Back.Count == 0;
		redo.Disabled = document.UndoSystem.Forward.Count == 0;
		compile.Disabled = document.IsPreviewCompiling;
		compile.Text = document.IsPreviewCompiling ? "Compiling…" : "Compile";
		compile.Icon = document.IsPreviewCompiling ? "schedule" : "refresh";
		variation.Text = document.SelectedVariationID;
	}

	private void UpdateTitle()
	{
		UpdateToolbar( current );
		Host.Title = $"{current.Caption} - AnimGraph";
		if ( current.GraphPath is {} path ) EditorCookie.Set( "animgraph.lastgraph", path );
	}

	private void RemoveDocument( UI.Tab tab )
	{
		if ( !documents.Remove( tab, out var document ) ) return;
		if ( current == document ) current = null;
		document.Delete( true );
		if ( !closing && documents.Count == 0 ) Host.RequestClose();
	}

	private void CloseTab()
	{
		if ( tabs.SelectedTab is {} tab ) tabs.CloseTab( tab );
	}

	protected override bool CanCloseWindow()
	{
		foreach ( var (tab, document) in documents )
		{
			if ( !document.Dirty && !document.Saving ) continue;
			tabs.SelectTab( tab );
			return ConfirmClose( tab, true );
		}
		closing = true;
		return true;
	}

	private bool ConfirmClose( UI.Tab tab, bool closeWindow )
	{
		var document = documents[tab];
		if ( document.Saving ) return false;
		if ( !document.Dirty ) return true;
		return AskSave( tab, document.DocumentName, async () => await SaveDocument( document ) && !document.Dirty, () =>
		{
			if ( document.Saving || !document.IsValid || closing ) return;
			tabs.RemoveTab( tab );
			if ( closeWindow && !closing && documents.Count > 0 ) Host.RequestClose();
		} );
	}

	internal void Save( bool saveAs = false )
	{
		if ( current != null ) _ = SaveDocument( current, saveAs );
	}

	private async void SaveAll()
	{
		foreach ( var document in documents.Values.ToArray() )
			if ( document.IsValid && document.Dirty && !await SaveDocument( document ) ) break;
	}

	private async Task<bool> SaveDocument( Window document, bool saveAs = false )
	{
		if ( document.Saving ) return false;
		document.Saving = true;
		try
		{
			var path = document.FilePath;
			if ( saveAs || string.IsNullOrEmpty( path ) )
			{
				path = await Host.PickSaveFile( path ?? LastDirectory(), "Animation graph|ag" );
				if ( !document.IsValid || string.IsNullOrEmpty( path ) ) return false;
				if ( !Path.HasExtension( path ) ) path += ".ag";
				path = Path.GetFullPath( path );
				if ( FindTab( path ) is {} tab && documents[tab] != document )
				{
					Log.Warning( "Close the other tab before overwriting its graph." );
					return false;
				}
				RememberDirectory( path );
			}
			return document.Save( path );
		}
		catch ( Exception e )
		{
			Log.Error( e, $"Could not save {document.Caption}" );
			return false;
		}
		finally { document.Saving = false; }
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( current?.HandleShortcut( e ) == true ) { e.StopPropagation = true; return; }
		if ( !e.HasCtrl ) { base.OnButtonTyped( e ); return; }
		switch ( e.Button )
		{
			case "s": Save( e.HasShift ); break;
			case "n": NewGraph(); break;
			case "o": PickGraph(); break;
			case "w": CloseTab(); break;
			case "tab" when tabs.SelectedTab is {} tab:
				var ordered = tabs.Tabs;
				tabs.SelectTab( ordered[(tab.SiblingIndex + (e.HasShift ? -1 : 1) + ordered.Count) % ordered.Count] );
				break;
			default: base.OnButtonTyped( e ); return;
		}
		e.StopPropagation = true;
	}

	public override void OnDeleted()
	{
		closing = true;
		if ( instance == this )
		{
			Minimap.DetachControls();
			instance = null;
		}
		documents.Clear();
		current = null;
		base.OnDeleted();
	}

	private static string LastDirectory()
	{
		var dir = ProjectCookie.GetString( "LastSaveLocation.ag", "" );
		return System.IO.Directory.Exists( dir ) ? dir : Project.Current.GetAssetsPath();
	}

	private static void RememberDirectory( string file )
	{
		if ( Path.GetDirectoryName( file ) is { Length: > 0 } dir )
			ProjectCookie.SetString( "LastSaveLocation.ag", dir );
	}

	private void PopulateRecentFiles( UI.Menu menu )
	{
		menu.Clear();
		var recent = EditorCookie.Get<List<string>>( Window.RecentFilesCookie, [] ) ?? [];
		foreach ( var path in recent )
		{
			if ( AssetSystem.FindByPath( path ) is { HasSourceFile: true } asset )
				menu.AddOption( path, "animation", () => LoadGraph( asset ) );
		}
		if ( !menu.HasOptions ) menu.AddOption( "No recent files" ).Enabled = false;
		else
		{
			menu.AddSeparator();
			menu.AddOption( "Clear Recent Files", "delete_sweep", () => EditorCookie.Set( Window.RecentFilesCookie, new List<string>() ) );
		}
	}
}
