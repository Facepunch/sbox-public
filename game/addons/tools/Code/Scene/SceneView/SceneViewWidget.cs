
namespace Editor;

public partial class SceneViewWidget : Widget
{
	public enum ViewportLayoutMode
	{
		[Title( "One" ), Icon( "check_box_outline_blank" )]
		One,
		[Title( "Two (Horizontal)" ), Icon( "view_column" )]
		TwoHorizontal,
		[Title( "Two (Vertical)" ), Icon( "view_agenda" )]
		TwoVertical,
		[Title( "Three (Left)" ), Icon( "space_dashboard" )]
		ThreeLeft,
		[Title( "Three (Right)" ), Icon( "space_dashboard" )]
		ThreeRight,
		[Title( "Three (Top)" ), Icon( "space_dashboard" )]
		ThreeTop,
		[Title( "Three (Bottom)" ), Icon( "space_dashboard" )]
		ThreeBottom,
		[Title( "Four" ), Icon( "grid_view" )]
		Four
	}

	private ViewportLayoutMode _viewportLayout;

	public ViewportLayoutMode ViewportLayout
	{
		get => _viewportLayout;
		set => SetLayout( value );
	}

	public static SceneViewWidget Current { get; private set; }

	public SceneViewportWidget LastSelectedViewportWidget { get; set; }

	public EditorToolManager Tools { get; private set; }

	/// <summary>
	/// The currently active session for this scene view. The game session if playing, otherwise the editor session.
	/// </summary>
	public SceneEditorSession Session => _editorSession.GameSession ?? _editorSession;
	private SceneEditorSession _editorSession;

	private List<LinkableSplitter> _splitters;
	public Dictionary<int, SceneViewportWidget> _viewports;

	ViewportTools _viewportTools;
	internal ViewportTools ViewportTools => _viewportTools;

	public SceneViewWidget( SceneEditorSession session, Widget parent ) : base( parent )
	{
		_editorSession = session;
		Tools = new EditorToolManager();

		Layout = Layout.Column();

		_splitters = new List<LinkableSplitter>();
		_viewports = new();

		FocusMode = FocusMode.None;

		RestoreState();
	}

	public override void OnDestroyed()
	{
		SaveState();

		if ( Current == this )
			Current = null;

		_externalChangesDialog?.Destroy();
		_externalChangesDialog = null;

		Tools.DisposeAll();

		base.OnDestroyed();
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.TabBackground );
		Paint.DrawRect( LocalRect, Theme.ControlRadius );
	}

	static int selectionHash = 0;

	[EditorEvent.Frame]
	public void Frame()
	{
		var session = Session;
		if ( session is null ) return;
		if ( !session.Scene.IsValid() ) return;

		using var scope = session.Scene.Push();

		bool isActive = session == SceneEditorSession.Active;

		// Update inspector with current selection, if changed
		if ( isActive && selectionHash != session.Selection.GetHashCode() )
		{
			// todo - multiselect
			EditorUtility.InspectorObject = session.Selection.ToArray();
			selectionHash = session.Selection.GetHashCode();
		}

		if ( isActive )
		{
			Current = this;
		}

		// All this shit below is scene specific
		if ( CurrentView != ViewMode.Game )
		{
			//
			// Ticks the deferred undo buffer, periodically saves camera state
			//
			session.Tick();

			bool shouldUpdate = Visible && session.ShouldUpdate; // Update if the scene window is visible

			if ( !shouldUpdate )
				return;

			session.Scene.EditorTick( RealTime.Now, RealTime.Delta );
		}

		if ( lastView != CurrentView )
		{
			_viewportTools.Update();
			lastView = CurrentView;
		}
	}

	public bool TryGetViewport( int id, out SceneViewportWidget viewport )
	{
		return _viewports.TryGetValue( id, out viewport );
	}

	private SceneViewportWidget CreateViewport( int id = -1 )
	{
		SceneViewportWidget widget = new SceneViewportWidget( this, id == -1 ? _viewports.Count : id );
		_viewports.Add( widget.Id, widget );
		return widget;
	}

	public void SetLayout( ViewportLayoutMode Preset )
	{
		bool isRefresh = _viewportLayout == Preset;
		_viewportLayout = Preset;

		RebuildLayout();
		if ( isRefresh )
		{
			RestoreSplitterState();
		}

		SaveState();
	}

	/// <summary>
	/// Side panel widget to hide when in game view.
	/// </summary>
	Widget _sidePanel;

	public void RebuildLayout()
	{
		Layout.Clear( true );

		_viewportTools = Layout.Add( new ViewportTools( this ) );
		BuildPrefabBar();

		var sideLayout = Layout.AddRow( 1 );
		_sidePanel = sideLayout.Add( new ViewportToolBar( this ) );

		var viewportLayout = sideLayout.AddRow( 1 );

		_splitters.Clear();
		_viewports.Clear();

		switch ( ViewportLayout )
		{
			case ViewportLayoutMode.TwoHorizontal:
				{
					var horizontal = new LinkableSplitter( Orientation.Horizontal, this );
					horizontal.AddWidget( CreateViewport() );
					horizontal.AddWidget( CreateViewport() );
					_splitters.Add( horizontal );
					viewportLayout.Add( horizontal );
					break;
				}
			case ViewportLayoutMode.TwoVertical:
				{
					var vertical = new LinkableSplitter( Orientation.Vertical, this );
					vertical.IsVertical = true;
					vertical.AddWidget( CreateViewport() );
					vertical.AddWidget( CreateViewport() );
					_splitters.Add( vertical );
					viewportLayout.Add( vertical );
					break;
				}
			case ViewportLayoutMode.ThreeLeft:
				{
					var vertical = new LinkableSplitter( Orientation.Vertical, this );
					vertical.IsVertical = true;
					vertical.AddWidget( CreateViewport( 1 ) );
					vertical.AddWidget( CreateViewport( 2 ) );
					_splitters.Add( vertical );

					var horizontal = new LinkableSplitter( Orientation.Horizontal, this );
					horizontal.AddWidget( CreateViewport( 0 ) );
					horizontal.AddWidget( vertical );
					_splitters.Add( horizontal );
					viewportLayout.Add( horizontal );
					break;
				}
			case ViewportLayoutMode.ThreeRight:
				{
					var vertical = new LinkableSplitter( Orientation.Vertical, this );
					vertical.IsVertical = true;
					vertical.AddWidget( CreateViewport( 1 ) );
					vertical.AddWidget( CreateViewport( 2 ) );
					_splitters.Add( vertical );

					var horizontal = new LinkableSplitter( Orientation.Horizontal, this );
					horizontal.AddWidget( vertical );
					horizontal.AddWidget( CreateViewport( 0 ) );
					_splitters.Add( horizontal );
					viewportLayout.Add( horizontal );
					break;
				}
			case ViewportLayoutMode.ThreeTop:
				{
					var vertical = new LinkableSplitter( Orientation.Vertical, this );
					vertical.IsVertical = true;
					vertical.AddWidget( CreateViewport() );
					_splitters.Add( vertical );

					var horizontal = new LinkableSplitter( Orientation.Horizontal, this );
					horizontal.AddWidget( CreateViewport() );
					horizontal.AddWidget( CreateViewport() );
					vertical.AddWidget( horizontal );
					_splitters.Add( horizontal );
					viewportLayout.Add( vertical );
					break;
				}
			case ViewportLayoutMode.ThreeBottom:
				{
					var horizontal = new LinkableSplitter( Orientation.Horizontal, this );
					horizontal.AddWidget( CreateViewport( 1 ) );
					horizontal.AddWidget( CreateViewport( 2 ) );
					_splitters.Add( horizontal );

					var vertical = new LinkableSplitter( Orientation.Vertical, this );
					vertical.IsVertical = true;
					vertical.AddWidget( horizontal );
					vertical.AddWidget( CreateViewport( 0 ) );
					_splitters.Add( vertical );
					viewportLayout.Add( vertical );
					break;
				}
			case ViewportLayoutMode.Four:
				{
					var quad = viewportLayout.Add( new Widget( this ) { Layout = Layout.Column() } );
					var columns = new LinkableSplitter( Orientation.Horizontal, quad );
					quad.Layout.Add( columns );

					var left = new LinkableSplitter( Orientation.Vertical, this );
					left.AddWidget( CreateViewport() );
					var bottomLeft = CreateViewport();
					left.AddWidget( bottomLeft );

					var right = new LinkableSplitter( Orientation.Vertical, this );
					right.AddWidget( CreateViewport() );
					right.AddWidget( CreateViewport() );

					columns.AddWidget( left );
					columns.AddWidget( right );
					left.LinkWith( right );
					_splitters.AddRange( [left, right, columns] );
					_ = new QuadViewHandle( columns, left, right, bottomLeft );

					break;
				}
			default:
			case ViewportLayoutMode.One:
				Layout.AddStretchCell();
				viewportLayout.Add( CreateViewport() );
				Layout.AddStretchCell();
				break;
		}
	}
}

file class ViewportToolBar : Widget
{
	const int SidebarWidth = 240;

	readonly ScrollArea _sidebar;
	Layout _footer;
	readonly SceneViewWidget _sceneViewWidget;

	public ViewportToolBar( SceneViewWidget parent ) : base( parent )
	{
		_sceneViewWidget = parent;

		Layout = Layout.Column();
		Layout.Margin = 0;
		Layout.Spacing = 0;

		_sidebar = Layout.AddColumn( 1 ).Add( new ScrollArea( this )
		{
			FixedWidth = SidebarWidth,
			FocusMode = FocusMode.None,
			HorizontalSizeMode = SizeMode.Flexible,
			VerticalSizeMode = SizeMode.Flexible,
			HorizontalScrollbarMode = ScrollbarMode.Off,
			Canvas = new Widget { Layout = Layout.Column() },
			Visible = false
		} );
		_footer = Layout.AddRow();
	}

	void OnToolChanged()
	{
		// Prevent flicker when changing tools
		using var x = SuspendUpdates.For( this );

		var rootTool = _sceneViewWidget?.Tools?.CurrentTool;
		var subTool = _sceneViewWidget?.Tools?.CurrentSubTool;

		_sidebar.Canvas.Layout.Clear( true );
		_footer?.Clear( true );

		// Update sidebar. The buttons for the tool's modes are in the viewport (ViewportToolRail).
		var toolWidget = subTool?.CreateToolSidebar() ?? rootTool?.CreateToolSidebar();

		// The tool's own options are above what its mode has
		var options = new ToolSidebarWidget { FixedWidth = SidebarWidth, VerticalSizeMode = SizeMode.CanShrink };
		options.Layout.Margin = new Sandbox.UI.Margin( 8, 8, 8, 0 );
		if ( rootTool?.CreateToolbarWidget() is { } forTool ) options.Layout.Add( forTool );
		if ( subTool?.CreateToolbarWidget() is { } forMode ) options.Layout.Add( forMode );

		var hasOptions = options.Children.Any( x => x.IsValid() );
		if ( hasOptions )
		{
			options.Layout.AddSpacingCell( 6 );
			options.Layout.AddSeparator( true );
			_sidebar.Canvas.Layout.Add( options );
		}
		else
		{
			options.Destroy();
		}

		_sidebar.Visible = hasOptions || toolWidget.IsValid();
		if ( toolWidget.IsValid() )
		{
			toolWidget.FixedWidth = SidebarWidth;
			_sidebar.Canvas.Layout.Add( toolWidget );
		}

		// Update footer
		var footerWidget = subTool?.CreateToolFooter() ?? rootTool?.CreateToolFooter();
		if ( footerWidget.IsValid() )
		{
			footerWidget.FixedWidth = SidebarWidth;
			_footer.Add( footerWidget );
		}

		if ( rootTool?.CreateShortcutsWidget() is { } rootShortcutWidget ) _footer.Add( rootShortcutWidget );
		if ( subTool?.CreateShortcutsWidget() is { } subShortcutWidget ) _footer.Add( subShortcutWidget );
	}

	EditorTool _activeTool;
	int _selectionHash;

	[EditorEvent.Frame]
	public void Frame()
	{
		var tool = _sceneViewWidget?.Tools?.CurrentSubTool ?? _sceneViewWidget?.Tools?.CurrentTool;
		var selectionHash = tool?.Selection?.GetHashCode() ?? 0;

		if ( _activeTool != tool || (selectionHash != _selectionHash && (tool?.RebuildSidebarOnSelectionChange ?? false)) )
		{
			if ( _activeTool != tool )
				_sidebar.VerticalScrollbar.Value = 0;

			_activeTool = tool;
			_selectionHash = selectionHash;
			OnToolChanged();
		}
	}
}
