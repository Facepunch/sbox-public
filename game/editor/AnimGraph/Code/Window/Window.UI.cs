using Editor.Graphs;
using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

public partial class Window
{
	private readonly HashSet<string> _searchActiveTypes = new();
	private readonly HashSet<string> _searchExcludedTypes = new();
	private readonly List<Panel> _auxiliaryPanels = new();
	private UI.Button _back, _forward, _up, _home;
	private bool _active;

	private void BuildUI()
	{
		_editor.Attach( "Graph", this );
		BuildNavigation();
		_workspace = AddChild( new Workspace( this ) );
		_pageHost = _workspace.Primary;
		_graphView = _pageHost.AddChild( new View( this ) );

		_properties = new Properties( this );
		_properties.PropertyUpdated += OnPropertyUpdated;
		_properties.TargetChanged += () =>
		{
			_parameterList?.UpdateSelection();
			_variationEditor?.UpdateSelection();
		};
		_clipList = new ClipList( _graph ) { OnClipSelected = OnClipSelected };
		_clipList.ClipsDropped = (clips, screen) => GraphAt( screen )?.PlaceClips( clips, screen );
		_parameterList = new ParameterList( this );
		_variationEditor = new VariationEditor( this );
		_preview = new Preview( this );
		_compileLog = new CompileLog( this );
		Attach( "Preview", _preview );
		Attach( "Parameters", _parameterList );
		Attach( "Properties", _properties );
		Attach( "Animation Clips", _clipList );
		Attach( "Variations", _variationEditor );
		Attach( "History", new History( this ) );
		Attach( "Compile Log", _compileLog );

		void Attach( string name, Panel panel )
		{
			_auxiliaryPanels.Add( panel );
			_editor.Attach( name, panel );
		}
	}

	internal View GraphAt( Vector2 screen )
	{
		if ( _workspace.SecondaryView is { IsVisible: true, Graph: not null } secondary && secondary.Box.Rect.IsInside( screen ) )
			return secondary;
		if ( (_pageCanvas as INodePage)?.EmbeddedGraphView is { IsVisible: true } embedded && embedded.Box.Rect.IsInside( screen ) )
			return embedded;
		return _graphView.IsVisible && _graphView.Box.Rect.IsInside( screen ) ? _graphView : null;
	}

	internal void SetActive( bool active )
	{
		_active = active;
		var display = active ? DisplayMode.Flex : DisplayMode.None;
		Style.Display = display;
		foreach ( var panel in _auxiliaryPanels ) panel.Style.Display = display;
		_preview.ActiveDocument = active;
		if ( active ) Focus();
	}

	[EditorEvent.Hotload]
	public void OnHotload()
	{
		_graphView.PrepareForRebuild();
		_workspace.SecondaryView.PrepareForRebuild();
		(_pageCanvas as INodePage)?.EmbeddedGraphView?.PrepareForRebuild();
		CommitChange( _pendingUndoName, _pendingChangeScope );

		Data.InvalidateSerializationCache();
		Node.InvalidateMetadataCache();
		InvalidatePreviewCompile();
		_debugSampler.Clear();
		_preview.ClearRecording();
		_previewVariationResults.Clear();
		_previewCompileStale = true;
		foreach ( var node in _graph.AllNodes ) node.RefreshMetadata();

		_graphView.RebuildFromGraph();
		_breadcrumbShown = null;
		ShowPage();
		_preview.SetAnimationGraph( _previewGraph );
		ApplyPreviewParameters();
		if ( _autoCompilePreviewEnabled ) CompilePreview();
	}

	private void BuildNavigation()
	{
		var nav = AddChild<UI.Toolbar>( "graph-navigation" );
		_back = nav.AddButton( "", "arrow_back", GoBack );
		_back.Tooltip = "Back (Alt+Left)";
		_forward = nav.AddButton( "", "arrow_forward", GoForward );
		_forward.Tooltip = "Forward (Alt+Right)";
		_up = nav.AddButton( "", "arrow_upward", GoUp );
		_up.Tooltip = "Parent graph (Alt+Up)";
		_home = nav.AddButton( "", "home", GoHome );
		_home.Tooltip = "Root graph";
		nav.AddSeparator();
		_crumbs = nav.AddChild<BreadcrumbBar>();
		nav.AddButton( "", "search", OpenSearch ).Tooltip = "Find in graph (Ctrl+F)";
		nav.AddButton( "", "fit_screen", FitCurrentView ).Tooltip = "Fit all nodes";
	}

	internal void PopulateEditMenu( UI.Menu menu )
	{
		menu.Clear();
		var undo = menu.AddOption( "Undo", "undo", () => Undo() );
		undo.Shortcut = "Ctrl+Z";
		undo.Enabled = _undoSystem.Back.Count > 0;
		var redo = menu.AddOption( "Redo", "redo", () => Redo() );
		redo.Shortcut = "Ctrl+Y";
		redo.Enabled = _undoSystem.Forward.Count > 0;
		menu.AddSeparator();
		var view = FocusedGraphView;
		var page = FocusedNodePage;
		var selected = view?.Selection.Count > 0;
		var cut = menu.AddOption( "Cut", "content_cut", CutSelection );
		cut.Shortcut = "Ctrl+X";
		cut.Enabled = selected || page?.CanCutSelection == true;
		var copy = menu.AddOption( "Copy", "content_copy", CopySelection );
		copy.Shortcut = "Ctrl+C";
		copy.Enabled = selected || page?.CanCopySelection == true;
		var paste = menu.AddOption( "Paste", "content_paste", PasteSelection );
		paste.Shortcut = "Ctrl+V";
		paste.Enabled = page?.CanPasteSelection == true || view?.CanPasteSelection() == true;
		menu.AddOption( "Duplicate", "file_copy", DuplicateSelection ).Shortcut = "Ctrl+D";
		menu.AddOption( "Select All", "select_all", SelectAll ).Shortcut = "Ctrl+A";
		menu.AddSeparator();
		menu.AddOption( "Find in Graph", "search", OpenSearch ).Shortcut = "Ctrl+F";
	}

	internal void PopulateGraphMenu( UI.Menu menu )
	{
		menu.Clear();
		menu.AddOption( "Compile Preview", "refresh", () => CompilePreview() ).Enabled = !_previewCompiling;
		menu.AddOption( "Auto Compile Preview", SetAutoCompilePreviewEnabled ).Checked = _autoCompilePreviewEnabled;
		BuildVariationMenu( menu.AddMenu( "Variation", "call_split" ) );
		menu.AddSeparator();
		menu.AddOption( "Grid-Aligned Wires", value => View.EnableGridAlignedWires = value ).Checked = View.EnableGridAlignedWires;
		menu.AddOption( "Dot Grid", value => GraphCanvas.DotGrid = value ).Checked = GraphCanvas.DotGrid;
		menu.AddOption( "Simplify Nodes When Zoomed Out", value => GraphCanvas.SimplifyNodes = value ).Checked = GraphCanvas.SimplifyNodes;
		menu.AddOption( "Frame Selection", "center_focus_strong", CenterOnSelection ).Shortcut = "F";
		menu.AddOption( "Fit All", "fit_screen", FitCurrentView );
	}

	internal bool HandleShortcut( ButtonEvent e )
	{
		if ( e.HasCtrl )
		{
			switch ( e.Button )
			{
				case "z" when !e.HasShift: Undo(); break;
				case "z": case "y": Redo(); break;
				case "x": CutSelection(); break;
				case "c": CopySelection(); break;
				case "v": PasteSelection(); break;
				case "a": SelectAll(); break;
				case "d": DuplicateSelection(); break;
				case "f": OpenSearch(); break;
				default: return false;
			}
		}
		else if ( e.HasAlt && e.Button == "left" ) GoBack();
		else if ( e.HasAlt && e.Button == "right" ) GoForward();
		else if ( e.HasAlt && e.Button == "up" ) GoUp();
		else if ( e.Button == "escape" ) ClearSelection();
		else if ( e.Button == "f" ) CenterOnSelection();
		else return false;
		return true;
	}

	private void OpenSearch() => new SearchPopup( this, _searchActiveTypes, _searchExcludedTypes ).Open( _crumbs );
}
