using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>One panel workspace for all open graphs. Only the selected tab renders its scene.</summary>
[EditorApp( "ShaderGraph", "account_tree", "Create surface and sky shaders, post-processing effects and reusable shader functions." )]
public sealed partial class ShaderGraphWindow : Panel, AssetSystem.IEventListener
{
	private static ShaderGraphWindow instance;
	private readonly PanelWindow window;
	private readonly UI.MenuBar menu;
	private readonly UI.Toolbar bar, controls;
	private readonly DocumentTabs tabs;
	private readonly UI.Button tabList;
	private DockHost docks;
	private PanelDockWindows desktop;
	private readonly SurfacePreview.Viewport viewport;
	private readonly UI.StatusBar status;
	private readonly UI.Label hint;
	private readonly Panel workspace, canvas, properties;
	private readonly Blackboard blackboard;
	private readonly Dictionary<UI.Tab, GraphPage> documents = new();
	private readonly Dictionary<string, Task<GraphPage>> loading = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, Task<GraphDocument.Signature>> readingSignatures = new( StringComparer.OrdinalIgnoreCase );
	private long selectionRequest, functionRevision;
	private bool closing;
	private GraphPage Current { get; set; }
	// Listen for dependency changes during the frame between preparing the first tab and showing it.
	private GraphPage preparing;
	private const string LayoutKey = "ShaderGraph.PanelLayout";

	public static void Open()
	{
		var workspace = Workspace();
		workspace.window.Focus();
		workspace.ShowStartIfEmpty();
	}

	private void ShowStartIfEmpty()
	{
		if ( !closing && documents.Count == 0 && loading.Count == 0 )
			start ??= ShowStart();
	}

	[EditorForAssetType( "shdrgrph" )]
	[EditorForAssetType( "shdrfunc" )]
	public static void OpenAsset( Asset asset )
	{
		var workspace = Workspace();
		workspace.window.Focus();
		_ = workspace.OpenGraph( asset.AbsolutePath );
	}

	private static ShaderGraphWindow Workspace()
	{
		if ( instance is { IsValid: true, closing: false } ) return instance;
		var host = new PanelWindow( "ShaderGraph", EditorCookie.Get( "ShaderGraph.PanelSize", new Vector2( 1400, 900 ) ), null, borderless: true )
		{
			MinSize = new( 800, 500 )
		};
		host.MoveToCenter();
		return instance = new ShaderGraphWindow( host ) { Parent = host.Root };
	}

	private ShaderGraphWindow( PanelWindow host )
	{
		window = host;
		AddEventListener( "ondrop", DropGraphs );
		StyleSheet.Load( "/styles/editor.scss" );
		AddClass( "editor-window" );
		Style.FlexDirection = FlexDirection.Column;
		AcceptsFocus = true;
		menu = AddChild( new PanelWindowTitleBar( host ) { Icon = "account_tree" } ).MenuBar;
		bar = AddChild<UI.Toolbar>();
		var editor = Column();
		var strip = editor.Add.Panel( "document-strip" );
		tabs = strip.AddChild( new DocumentTabs { AllowReorder = true, AutoHideText = false } );
		tabs.AddClass( "graph-tabs" );
		tabList = strip.AddChild( new UI.Button( null, "expand_more", "iconbutton", FindTab ) );
		tabList.Tooltip = "Find an open tab (Ctrl+P). Cycle tabs with Ctrl+Tab or Ctrl+Shift+Tab.";
		// Reserve the same canvas bounds on the start screen. The first graph uses
		// these dimensions for its content transform before the first layout pass.
		tabList.Style.Display = DisplayMode.None;
		strip.StyleSheet.AddInline( """
			.document-strip { min-height: 34px; flex-shrink: 0; align-items: center; }
			.document-strip > .iconbutton { margin: 4px 4px 0; }
			.tabbar.graph-tabs { flex-shrink: 1; gap: 0; padding: 4px 0 0; }
			.tabbar.graph-tabs > .tab { flex-shrink: 1; max-width: 224px; padding: 0 8px; gap: 4px; }
			.tabbar.graph-tabs > .tab > .tab-icon { width: 16px; height: 16px; }
			.tabbar.graph-tabs > .tab > .tab-title { flex-grow: 1; flex-shrink: 1; min-width: 0; text-overflow: ellipsis; overflow: hidden; }
			""", "shadergraph-tabs" );
		tabs.SelectionChanged += Activate;
		tabs.CanCloseTab = CanClose;
		tabs.TabRemoved += Remove;
		canvas = editor.AddChild( Column() );
		var preview = Column();
		controls = preview.AddChild<UI.Toolbar>();
		viewport = preview.AddChild<SurfacePreview.Viewport>();
		viewport.AddEventListener( "ondrop", DropPreviewModel );
		properties = Column();
		blackboard = new( this );
		workspace = AddChild( Column() );
		BuildWorkspace( editor, preview );
		status = AddChild<UI.StatusBar>();
		status.Style.Height = 30;
		hint = status.AddLeft( new UI.Label(), 1 );
		BuildMenus();
		Activate( null );
		host.OnCloseRequested = CanCloseWindow;
		EditorEvent.Register( this );
	}

	// When tabs overflow, fit a whole number across the canvas. The native bar
	// still handles scrolling, selection and reordering.
	private sealed class DocumentTabs : UI.TabBar
	{
		internal void FitTabs()
		{
			const float minimum = 108;
			var width = Box.Rect.Width * ScaleFromScreen;
			int fit = Math.Max( 1, (int)(width / minimum) );
			var size = ChildrenCount > fit ? width / fit : minimum;
			for ( int i = 0; i < ChildrenCount; ++i )
				GetChild( i ).Style.MinWidth = size;
		}

		public override void FinalLayout( Vector2 offset )
		{
			var width = Box.Rect.Width;
			var overflow = ScrollSize.x;
			base.FinalLayout( offset );
			if ( width != Box.Rect.Width ) FitTabs();
			else if ( overflow == ScrollSize.x ) return;
			if ( SelectedTab is { IsVisible: true } tab ) ScrollIntoView( tab.Box.Rect );
		}
	}

	// Documents have their own tabs. Only auxiliary panels belong to the docking layout.
	private void BuildWorkspace( Panel editor, Panel preview )
	{
		var split = workspace.AddChild<UI.SplitContainer>();
		split.Style.MinHeight = 0;
		split.Left.Style.MinWidth = 0;
		split.Right.Style.MinWidth = 300;
		split.UpdateSplitFraction( 0.7f );
		split.FractionCookie = "ShaderGraph.Sidebar";
		split.Left.AddChild( editor );
		docks = split.Right.AddChild<DockHost>();
		docks.AddClass( "editor-dock-workspace" );
		docks.Style.FlexGrow = 1;
		desktop = new( docks ) { ConfigureWindow = root =>
		{
			root.StyleSheet.Load( "/styles/editor.scss" );
			root.AddClass( "editor-window" );
		} };
		docks.Register( "preview", "Preview", preview, icon: "visibility" );
		docks.Register( "properties", "Properties", properties, icon: "edit" );
		docks.Register( "blackboard", "Blackboard", blackboard, icon: "tune" );
		DefaultLayout();
		if ( EditorCookie.Get( LayoutKey, "" ) is { Length: > 0 } layout && !desktop.RestoreState( layout ) ) DefaultLayout();
		docks.LayoutChanged += UpdateSidebar;
		UpdateSidebar();

		void UpdateSidebar()
		{
			var open = docks.IsOpen( "preview" ) || docks.IsOpen( "properties" ) || docks.IsOpen( "blackboard" );
			split.Right.Style.Display = split.Splitter.Style.Display = open ? DisplayMode.Flex : DisplayMode.None;
		}
	}

	private static Panel Column()
	{
		var panel = new Panel();
		panel.Style.FlexDirection = FlexDirection.Column;
		panel.Style.FlexGrow = 1;
		panel.Style.MinHeight = 0;
		return panel;
	}

	private void DefaultLayout()
	{
		docks.Dock( "preview" );
		docks.Dock( "properties", "preview", DockPosition.Bottom, 0.42f );
	}

	private RealTimeUntil nextCheckpoint;

	public override void Tick()
	{
		base.Tick();
		if ( nextCheckpoint )
		{
			nextCheckpoint = 5;
			foreach ( var page in documents.Values ) page.Checkpoint();
		}
		foreach ( var page in documents.Values ) page.UpdateCallers();
		Current?.FrameIfReady();
		resetRotationButton.Disabled = Current?.Preview.HasModelRotation != true;
	}

	// On app exit, save the views before project cookies are flushed and preview scenes are destroyed.
	[Event( "app.exit" )]
	private void CloseDocuments()
	{
		closing = true;
		foreach ( var page in documents.Values ) page.Dispose();
		documents.Clear();
		Current = null;
	}

	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		if ( instance == this )
		{
			Minimap.DetachControls();
			instance = null;
		}
		CloseDocuments();
		PreviewPrimitive.ReleaseGeometry();
		desktop.Dispose();
		base.OnDeleted();
	}

	internal static GraphPage FindOpenGraph( string path )
	{
		if ( instance is not { closing: false } ) return null;
		foreach ( var page in instance.documents.Values )
			if ( page.IsOpen && string.Equals( page.FilePath, path, StringComparison.OrdinalIgnoreCase ) ) return page;
		return null;
	}

	// Join a pending open without selecting its tab. Cancelling its load would drop
	// the document's undo history if the worker had already taken ownership.
	internal static async ValueTask<GraphPage> FindEditTarget( string path )
	{
		if ( instance is { closing: false } window && window.loading.ContainsKey( path ) )
			await window.OpenDocument( path, null, false, request: null );
		return FindOpenGraph( path );
	}

	internal static GraphDocument FindFunctionDraft( string path ) => FindOpenGraph( path ) is { Dirty: true } page ? page.Document : null;

	internal static IEnumerable<GraphPage> OpenFunctionDrafts() =>
		instance?.documents.Values.Where( page => page.IsFunction && page.Dirty ) ?? [];

	private bool HasCaller( string path ) =>
		preparing?.Document.HasFunctionSignature( path ) == true || documents.Values.Any( page => page.Document.HasFunctionSignature( path ) );

	internal static void FunctionDraftChanged( string path, bool ports, bool shader, List<GraphPage.FunctionValue> values = null )
	{
		if ( instance is not { closing: false } owner ) return;
		if ( ports ) _ = owner.RefreshFunctionSignature( path, shader, values );
		else owner.RefreshCallers( path, null, shader, values );
	}

	private void RefreshCallers( string path, GraphDocument.Signature? signature, bool shader, List<GraphPage.FunctionValue> values = null )
	{
		preparing?.RefreshFunction( path, signature, shader, values );
		foreach ( var page in documents.Values ) page.RefreshFunction( path, signature, shader, values );
	}


	private Task<List<NodeDefinition>> functions;

	internal Task<List<NodeDefinition>> FunctionMenu()
	{
		var root = Project.Current.GetAssetsPath();
		return functions ??= System.Threading.Tasks.Task.Run( () => GraphAssets.FindFunctions( root ) );
	}

	void AssetSystem.IEventListener.OnAssetSystemChanges()
	{
		functions = null;
		foreach ( var page in documents.Values ) page.RefreshFunctionPaths();
	}

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( GraphAssets.IsFunctionFile( asset.AbsolutePath ) )
		{
			functions = null;
			++functionRevision;
			var path = Path.GetFullPath( asset.AbsolutePath );
			_ = RefreshFunctionSignature( path, shader: true, fileChanged: true );
		}
		else
		{
			preparing?.ImageChanged( asset.RelativePath );
			foreach ( var page in documents.Values ) page.ImageChanged( asset.RelativePath );
		}
	}

	// Undo already restored the saved interface in memory. Only reload a clean function
	// from disk if its file changed while open or the document has closed.
	private async Task RefreshFunctionSignature( string path, bool shader, List<GraphPage.FunctionValue> values = null, bool fileChanged = false )
	{
		if ( readingSignatures.Remove( path ) )
		{
			shader = true;
			values = null;
		}
		// The edit list is reused next frame. Consume it synchronously for live drafts only.
		var page = FindOpenGraph( path );
		var published = fileChanged && page is { FunctionFileChanged: false, Dirty: false } ? page.PublishedRevision : null;
		if ( fileChanged && page != null ) page.FunctionFileChanged = true;
		var draft = page != null && (page.Dirty || !page.FunctionFileChanged) ? page.Document : null;
		if ( !HasCaller( path ) )
		{
			RefreshCallers( path, null, shader, draft == null ? null : values );
			return;
		}
		if ( draft != null )
		{
			var current = GraphDocument.ReadSignature( path, draft );
			RefreshCallers( path, current, shader, current.Error == null ? values : null );
			return;
		}

		// Asset registration and our own saves also send file notifications.
		// Compare the same bytes we read for the signature, off the UI thread.
		string fileRevision = null;
		IShaderGraph ReadFile( string file )
		{
			var source = GraphAssets.ReadAsset( file );
			if ( page is not null ) fileRevision = GraphAssets.AssetRevision( source );
			return GraphDocument.Parse( source, prepareLayout: false );
		}

		var read = System.Threading.Tasks.Task.Run( () => GraphDocument.ReadSignature( path, open: ReadFile ) );
		readingSignatures[path] = read;
		var signature = await read;
		// A newer file notification or live interface edit supersedes this snapshot.
		if ( !IsValid || closing || readingSignatures.GetValueOrDefault( path ) != read ) return;
		readingSignatures.Remove( path );
		if ( fileRevision != null && page is { IsOpen: true } && page.CurrentRevision == fileRevision )
		{
			page.FunctionFileChanged = false;
			if ( published == fileRevision ) return; // Callers already received the draft.
		}
		if ( FindFunctionDraft( path ) is {} live ) signature = GraphDocument.ReadSignature( path, live );
		RefreshCallers( path, signature, shader );
	}

	internal static void InvalidateLoad( string path ) => instance?.loading.Remove( path );

	public Task OpenGraph( string path ) => OpenDocument( path, null, false, ++selectionRequest );

	private async Task<GraphPage> LoadPage( string path, long? request )
	{
		var revision = functionRevision;
		bool selected = request == selectionRequest;
		var page = await GraphPage.LoadAsync( path, viewport, selected && viewport.IsVisible, selected && properties.IsVisible );
		if ( !IsValid || closing ) return page;

		try
		{
			var start = Stopwatch.GetTimestamp();
			page.FunctionFileChanged = revision != functionRevision;
			page.Initialize( canvas, this );
			var functions = page.Document.TakeOpeningFunctions();

			if ( preparing != null || request != selectionRequest ) return page;

			if ( viewport.IsVisible ) page.Preview.Prepare( functions );
			if ( Current != null ) return page;
			page.PrepareCanvas();
			if ( properties.IsVisible ) page.Inspector.PopulateSelection();

			// As in the resource loader, give expensive setup 8 ms before yielding.
			// Task.Yield can resume in the same frame. Wait for the frame counter to advance.
			if ( Stopwatch.GetElapsedTime( start ).TotalMilliseconds >= 8 )
			{
				preparing = page;
				var frame = Sandbox.Application.FrameCount;
				while ( !closing && frame == Sandbox.Application.FrameCount ) await Task.Delay( 1 );
			}
			return page;
		}
		catch
		{
			page.Dispose();
			throw;
		}
		finally
		{
			if ( preparing == page ) preparing = null;
		}
	}

	private async Task OpenDocument( string path, GraphDiagnostic diagnostic, bool projectOnly, long? request )
	{
		try
		{
			path = GraphAssets.Resolve( path, projectOnly );
			while ( IsValid && !closing )
			{
				if ( ActivateOpenDocument( path, request == selectionRequest, diagnostic ) != null ) return;
				if ( GraphAssets.PendingWrite( path ) is {} pending )
				{
					await pending;
					continue;
				}

				if ( !loading.TryGetValue( path, out var load ) )
					loading.Add( path, load = LoadPage( path, request ) );
				GraphPage page;
				try { page = await load; }
				catch ( Exception ) when ( loading.GetValueOrDefault( path ) != load ) { continue; }
				catch
				{
					loading.Remove( path );
					throw;
				}

				if ( !IsValid || closing || loading.GetValueOrDefault( path ) != load )
				{
					// Another waiter may already have attached this shared page.
					if ( !documents.ContainsValue( page ) ) page.Dispose();
					continue;
				}
				loading.Remove( path );
				var select = request == selectionRequest;
				AddDocument( page, select );
				if ( select && diagnostic?.Node != null ) page.FocusIssue( diagnostic );
				return;
			}
		}
		catch ( Exception e )
		{
			Report( e );
			ShowStartIfEmpty();
		}
	}

	private GraphPage ActivateOpenDocument( string path, bool select, GraphDiagnostic diagnostic )
	{
		var page = FindOpenGraph( path );
		if ( select && page != null )
		{
			tabs.SelectTab( documents.First( x => x.Value == page ).Key );
			if ( diagnostic?.Node != null ) page.FocusIssue( diagnostic );
		}
		return page;
	}

	private void UpdateTabs()
	{
		tabList.Style.Display = documents.Count > 1 ? DisplayMode.Flex : DisplayMode.None;
		tabs.FitTabs();
	}

	private void AddDocument( GraphPage page, bool select )
	{
		var path = page.FilePath;
		var dirty = page.Dirty;
		var tab = tabs.AddTab( dirty ? "*" + page.Title : page.Title, page.IsFunction ? "functions" : "account_tree", canClose: true );
		tab.Tooltip = path;
		documents.Add( tab, page );
		UpdateTabs();
		page.Changed += () =>
		{
			if ( dirty != page.Dirty || tab.Tooltip != page.FilePath )
			{
				dirty = page.Dirty;
				tab.Tooltip = page.FilePath;
				tab.Text = dirty ? "*" + page.Title : page.Title;
			}
			if ( page == Current ) UpdateHistory();
			if ( !page.Dirty ) page.Recovery?.Clear();
		};
		page.StatusChanged += () => { if ( page == Current ) UpdateStatus(); };
		if ( tabs.SelectedTab == tab ) Activate( tab );
		else if ( select ) tabs.SelectTab( tab );
		if ( !GraphRecovery.IsCopy( path ) ) RememberFile( path );
	}

	private void Activate( UI.Tab tab )
	{
		Current?.Deactivate();
		Current = tab == null ? null : documents.GetValueOrDefault( tab );
		blackboard.ChangeDocument();
		if ( Current == null ) viewport.ShowPreview( null );
		else
		{
			start?.Delete( true );
			start = null;
			Current.Activate( properties );
		}
		UpdateToolbar();
		ShowGroupPath();
		ShowTarget( Current?.Preview.TargetLabel );
		UpdateWindowTitle();
	}

	private void UpdateWindowTitle() =>
		window.Title = Current == null ? "ShaderGraph" : $"{Current.Title}{Path.GetExtension( Current.FilePath )} - ShaderGraph";

	private void Remove( UI.Tab tab )
	{
		if ( !documents.Remove( tab, out var page ) ) return;
		UpdateTabs();
		ShowStartIfEmpty();
		page.Recovery?.Clear();
		page.Dispose();
		if ( page.IsFunction && page.Dirty ) FunctionDraftChanged( page.FilePath, true, true );
	}

	internal void Report( Exception error )
	{
		if ( IsValid && !closing ) status.ShowMessage( error.Message, 8 );
	}

	private void UpdateStatus()
	{
		var page = Current;
		var issue = page?.Diagnostic;
		hint.Text = hint.Tooltip = page == null ? "Drop graphs or functions here to open them in tabs." :
			issue?.Summary ?? issue?.Message ?? page.ModelError ?? page.Message ?? page.SelectionHint();
		statistics.Style.Display = problems.Style.Display = page == null ? DisplayMode.None : DisplayMode.Flex;
		problems.Text = issue?.Severity ?? "Check graph";
		problems.Icon = issue == null ? "fact_check" : GraphProblems.IssueIcon( issue );
		problems.Style.FontColor = issue == null ? (Color?)null : GraphProblems.Tint( issue );
		problems.Tooltip = issue?.Message ?? "Check this graph and its functions for errors and warnings (Ctrl+Shift+M).";
	}
}
