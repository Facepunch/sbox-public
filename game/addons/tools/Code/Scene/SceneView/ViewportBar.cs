namespace Editor;

/// <summary>
/// The buttons along the top of a viewport, over what it shows. They're in groups with gaps between.
/// </summary>
abstract class ViewportBar : Widget
{
	protected SceneViewportWidget Viewport { get; }
	protected SceneViewWidget View => Viewport.SceneView;
	protected SceneViewportWidget.ViewportState State => Viewport.State;

	/// <summary>
	/// There's one tool, one workplane and one thing to snap to for all the viewports, so they're only in the first.
	/// </summary>
	protected bool IsFirst => Viewport.Id == 0;

	/// <summary>
	/// The viewport is narrow, so buttons that can do without their text do.
	/// </summary>
	protected bool IsCompact => _width < 620;

	readonly List<Group> _groups = new();
	float _width;

	protected ViewportBar( SceneViewportWidget viewport ) : base( null )
	{
		Viewport = viewport;
		FixedHeight = Theme.ControlHeight + 4;
		Layout = Layout.Row();
		Layout.Spacing = 6;
		Layout.Margin = 0;
	}

	/// <summary>
	/// Hide the groups there isn't room for. All they do is in the view's menu as well.
	/// </summary>
	public virtual void Fit( float width )
	{
		_width = width;

		foreach ( var group in _groups )
		{
			var fits = width >= group.NeededWidth && !group.IsEmpty;
			if ( group.Hidden == fits ) group.Visible = fits;
		}
	}

	/// <param name="neededWidth">How wide the viewport has to be for the group to fit.</param>
	protected Group AddGroup( float neededWidth = 0 )
	{
		var group = Layout.Add( new Group { NeededWidth = neededWidth, FixedHeight = FixedHeight } );
		_groups.Add( group );
		return group;
	}

	/// <summary>
	/// Show or hide a group that isn't always of use.
	/// </summary>
	protected void SetInUse( Group group, bool used )
	{
		if ( group.IsEmpty != used ) return;

		group.IsEmpty = !used;
		Fit( _width );
	}

	protected void OpenSavedCameras()
	{
		View.LastSelectedViewportWidget = Viewport;
		View.OpenSavedCameras();
	}

	protected sealed class Group : Widget
	{
		public float NeededWidth { get; init; }
		public bool IsEmpty { get; set; }

		public Group() : base( null )
		{
			Layout = Layout.Row();
			Layout.Spacing = 2;
			Layout.Margin = 2;
		}

		protected override void OnPaint() => PaintBackground( LocalRect );
	}

	/// <summary>
	/// What's behind buttons that are over the viewport.
	/// </summary>
	public static void PaintBackground( Rect rect )
	{
		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( Theme.WindowBackground.WithAlpha( 0.85f ) );
		Paint.DrawRect( rect, Theme.ControlRadius + 2 );
	}

	/// <summary>
	/// A button that opens a menu under itself.
	/// </summary>
	protected static EditorToolButton AddMenu( Group group, string tooltip, string icon, Func<string> text, Action<Menu> build )
	{
		EditorToolButton button = null;
		button = new EditorToolButton
		{
			GetIcon = icon is null ? null : () => icon,
			GetText = text,
			HasMenu = icon is null || text is not null,
			ToolTip = tooltip,
			Action = () =>
			{
				var menu = new ContextMenu( button );
				build( menu );
				menu.OpenAt( button.ScreenRect.BottomLeft + new Vector2( 0, 4 ), false );
			}
		};

		return group.Layout.Add( button );
	}

	protected static EditorToolButton AddToggle( Group group, string tooltip, string icon, Func<bool> get, Action<bool> set )
	{
		return group.Layout.Add( new EditorToolButton
		{
			GetIcon = () => icon,
			ToolTip = tooltip,
			IsActive = get,
			Action = () => set( !get() )
		} );
	}

	protected static void AddCheck( Menu menu, string title, string icon, bool value, Action<bool> set, string shortcut = null )
	{
		var option = shortcut is null ? menu.AddOption( title, icon, () => set( !value ) ) : menu.AddOption( title, icon, () => set( !value ), shortcut );
		option.Checkable = true;
		option.Checked = value;
	}

	protected static void AddSheet( Menu menu, Action<ControlSheet> build )
	{
		var sheet = new ControlSheet();
		build( sheet );
		menu.AddWidget( new MenuPanel( menu ) { Layout = sheet, MaximumWidth = 320, MinimumWidth = 260 } );
	}

	/// <summary>
	/// Hosts controls inside the menu. Mouse releases that a child control doesn't consume (text inputs, step buttons) would
	/// otherwise reach the menu and close it.
	/// </summary>
	sealed class MenuPanel : Widget
	{
		public MenuPanel( Widget parent ) : base( parent ) { }

		protected override void OnMouseReleased( MouseEvent e )
		{
			base.OnMouseReleased( e );
			e.Accepted = true;
		}
	}
}

/// <summary>
/// Which tool is being used and how a viewport shows the scene, at its top left.
/// </summary>
sealed class ViewportViewBar : ViewportBar
{
	readonly ToolsModeButton _tool;

	public ViewportViewBar( SceneViewportWidget viewport ) : base( viewport )
	{
		if ( IsFirst ) _tool = AddGroup( 200 ).Layout.Add( new ToolsModeButton() );

		AddMenu( AddGroup(), "How the viewport shows the scene", null, () => $"{Viewport.ViewTitle} · {TitleOf( State )}", BuildOptions );
	}

	public override void Fit( float width )
	{
		base.Fit( width );
		if ( _tool is not null ) _tool.IsCompact = IsCompact;
	}

	static string TitleOf( SceneViewportWidget.ViewportState state )
	{
		if ( state.WireframeMode ) return "Wireframe";
		return EditorTypeLibrary.GetEnumDescription( typeof( SceneCameraDebugMode ) ).GetEntry( state.RenderMode ).Title;
	}

	void BuildOptions( Menu menu )
	{
		BuildViews( menu.AddMenu( "View", "videocam" ) );
		BuildModes( menu.AddMenu( "View Mode", "image" ) );
		BuildShow( menu.AddMenu( "Show", "visibility" ) );
		ViewportToolsBar.BuildLayouts( menu.AddMenu( "Layout", "grid_view" ), View );
		menu.AddOption( "Saved Cameras...", "bookmarks", OpenSavedCameras );

		menu.AddSeparator();
		AddSheet( menu, sheet =>
		{
			sheet.AddProperty( () => EditorPreferences.CameraSpeed );
			sheet.AddProperty( () => EditorPreferences.CameraFieldOfView );
		} );

		menu.AddSeparator();
		ViewportToolsBar.BuildSnapping( menu.AddMenu( "Snapping", "grid_on" ) );
		View.LastSelectedViewportWidget = Viewport;
		View.ViewportTools.BuildWorkPlaneMenu( menu.AddMenu( "Workplane", "colorize" ) );

		menu.AddSeparator();
		ViewportTools.BuildQualityMenu( menu.AddMenu( "Quality", "speed" ) );
		menu.AddOption( "Fullscreen", "crop_free", ViewportTools.ToggleFullscreen, "editor.toggle-fullscreen" );
	}

	void BuildViews( Menu menu )
	{
		foreach ( var entry in EditorTypeLibrary.GetEnumDescription( typeof( SceneViewportWidget.ViewMode ) ) )
		{
			var mode = (SceneViewportWidget.ViewMode)entry.ObjectValue;
			AddCheck( menu, entry.Title, entry.Icon, State.View == mode, _ => Viewport.SetViewMode( mode ) );
		}
	}

	void BuildModes( Menu menu )
	{
		foreach ( var entry in EditorTypeLibrary.GetEnumDescription( typeof( SceneCameraDebugMode ) ) )
		{
			var mode = (SceneCameraDebugMode)entry.ObjectValue;
			AddCheck( menu, entry.Title, entry.Icon, State.RenderMode == mode && !State.WireframeMode, _ =>
			{
				State.RenderMode = mode;
				State.WireframeMode = false;
			} );

			if ( mode == SceneCameraDebugMode.Normal )
				AddCheck( menu, "Wireframe", "polyline", State.WireframeMode, x => State.WireframeMode = x );
		}
	}

	void BuildShow( Menu menu )
	{
		AddCheck( menu, "Grid", "grid_on", State.ShowGrid, x => State.ShowGrid = x );
		AddCheck( menu, "Gizmos", "touch_app", EditorScene.GizmoSettings.GizmosEnabled, x => EditorScene.GizmoSettings.GizmosEnabled = x, "scene.toggle-gizmos" );
		AddCheck( menu, "Post Processing", "auto_awesome", State.EnablePostProcessing, x => State.EnablePostProcessing = x );

		if ( State.Is2D )
			AddCheck( menu, "Sky", "cloud", State.ShowSkyIn2D, x => State.ShowSkyIn2D = x );

		if ( View.Session.Scene is PrefabScene )
			AddCheck( menu, "Prefab Lighting", "light_mode", State.EnablePrefabLighting, x => State.EnablePrefabLighting = x );

		menu.AddSeparator();
		menu.AddOption( "Gizmo Types...", "category", ViewportTools.OpenGizmosMenu );
		menu.AddSeparator();

		AddSheet( menu, sheet =>
		{
			var state = State.GetSerialized();
			sheet.AddRow( state.GetProperty( nameof( SceneViewportWidget.ViewportState.GridOpacity ) ) );
			if ( State.Is2D ) sheet.AddRow( state.GetProperty( nameof( SceneViewportWidget.ViewportState.Shading ) ) );
			else sheet.AddRow( state.GetProperty( nameof( SceneViewportWidget.ViewportState.GridAxis ) ) );
		} );
	}
}

/// <summary>
/// What moving things snaps to, at a viewport's top right.
/// </summary>
sealed class ViewportToolsBar : ViewportBar
{
	static Gizmo.SceneSettings Settings => EditorScene.GizmoSettings;

	readonly Group _workPlane;

	public ViewportToolsBar( SceneViewportWidget viewport ) : base( viewport )
	{
		if ( !IsFirst ) return;

		// Only while there's one, as everything moves by it
		_workPlane = AddGroup( 400 );
		_workPlane.IsEmpty = true;
		_workPlane.Visible = false;

		var workPlane = AddMenu( _workPlane, "What moving things follows, rather than the world", "colorize", () => IsCompact ? null : "Workplane", menu =>
		{
			View.LastSelectedViewportWidget = Viewport;
			View.ViewportTools.BuildWorkPlaneMenu( menu );
		} );
		workPlane.IsActive = () => View.Tools?.WorkPlane.IsActive ?? false;
		_workPlane.Layout.Add( new EditorToolButton
		{
			GetIcon = () => "close",
			ToolTip = ViewportTools.WithKeys( "Reset Workplane", "scene.workplane-reset" ),
			Action = () => View.ViewportTools.ResetWorkPlane()
		} );

		var snapping = AddGroup( 340 );
		AddToggle( snapping, ViewportTools.WithKeys( "Global Space", "scene.toggle-global-space" ), "public", () => Settings.GlobalSpace, x => Settings.GlobalSpace = x );
		snapping.Layout.AddSpacingCell( 4 );
		AddToggle( snapping, ViewportTools.WithKeys( "Grid Snap", "grid.toggle-grid-snap" ), "grid_on", () => Settings.SnapToGrid, x => Settings.SnapToGrid = x );
		AddMenu( snapping, "Grid Step", null, () => $"{Settings.GridSpacing:0.###}", menu => BuildSteps( menu, GridSteps, "", nameof( Settings.GridSpacing ), () => Settings.GridSpacing, x => Settings.GridSpacing = x ) );
		snapping.Layout.AddSpacingCell( 4 );
		AddToggle( snapping, "Angle Snap", "rotate_90_degrees_cw", () => Settings.SnapToAngles, x => Settings.SnapToAngles = x );
		AddMenu( snapping, "Angle Step", null, () => $"{Settings.AngleSpacing:0.##}°", menu => BuildSteps( menu, AngleSteps, "°", nameof( Settings.AngleSpacing ), () => Settings.AngleSpacing, x => Settings.AngleSpacing = x ) );
	}

	[EditorEvent.Frame]
	void UpdateWorkPlane()
	{
		if ( _workPlane is null || View.Session is not { } session ) return;
		SetInUse( _workPlane, session.WorkPlane != Transform.Zero || (View.Tools?.WorkPlane.IsActive ?? false) );
	}

	internal static void BuildSnapping( Menu menu )
	{
		AddCheck( menu, "Global Space", "public", Settings.GlobalSpace, x => Settings.GlobalSpace = x, "scene.toggle-global-space" );
		AddCheck( menu, "Grid Snap", "grid_on", Settings.SnapToGrid, x => Settings.SnapToGrid = x, "grid.toggle-grid-snap" );
		AddCheck( menu, "Angle Snap", "rotate_90_degrees_cw", Settings.SnapToAngles, x => Settings.SnapToAngles = x );
		menu.AddSeparator();
		AddSheet( menu, sheet =>
		{
			sheet.AddProperty( Settings, x => x.GridSpacing );
			sheet.AddProperty( Settings, x => x.AngleSpacing );
		} );
	}

	static readonly float[] GridSteps = [0.125f, 0.25f, 0.5f, 1, 2, 4, 8, 16, 32, 64, 128];
	static readonly float[] AngleSteps = [0.25f, 0.5f, 1, 5, 15, 30, 45, 90, 180];

	/// <summary>
	/// The steps to choose from, and a box to type any other.
	/// </summary>
	static void BuildSteps( Menu menu, float[] steps, string unit, string property, Func<float> get, Action<float> set )
	{
		foreach ( var step in steps )
			AddCheck( menu, $"{step:0.###}{unit}", null, get() == step, _ => set( step ) );

		menu.AddSeparator();
		AddSheet( menu, sheet => sheet.AddRow( Settings.GetSerialized().GetProperty( property ) ) );
	}

	private static readonly Pixmap LayoutOne = Pixmap.FromFile( "toolimages:qcontrols/split_single.png" );
	private static readonly Pixmap LayoutTwoH = Pixmap.FromFile( "toolimages:qcontrols/split_two_horizontal.png" );
	private static readonly Pixmap LayoutTwoV = Pixmap.FromFile( "toolimages:qcontrols/split_two_vertical.png" );
	private static readonly Pixmap LayoutThreeLeft = Pixmap.FromFile( "toolimages:qcontrols/split_two_right_one_left.png" );
	private static readonly Pixmap LayoutThreeRight = Pixmap.FromFile( "toolimages:qcontrols/split_two_left_one_right.png" );
	private static readonly Pixmap LayoutThreeTop = Pixmap.FromFile( "toolimages:qcontrols/split_two_bottom_one_top.png" );
	private static readonly Pixmap LayoutThreeBottom = Pixmap.FromFile( "toolimages:qcontrols/split_two_top_one_bottom.png" );
	private static readonly Pixmap LayoutFour = Pixmap.FromFile( "toolimages:qcontrols/split_four_way.png" );

	internal static void BuildLayouts( Menu menu, SceneViewWidget view )
	{
		foreach ( var entry in EditorTypeLibrary.GetEnumDescription( typeof( SceneViewWidget.ViewportLayoutMode ) ) )
		{
			var layout = (SceneViewWidget.ViewportLayoutMode)entry.ObjectValue;
			var icon = layout switch
			{
				SceneViewWidget.ViewportLayoutMode.One => LayoutOne,
				SceneViewWidget.ViewportLayoutMode.TwoHorizontal => LayoutTwoH,
				SceneViewWidget.ViewportLayoutMode.TwoVertical => LayoutTwoV,
				SceneViewWidget.ViewportLayoutMode.ThreeLeft => LayoutThreeLeft,
				SceneViewWidget.ViewportLayoutMode.ThreeRight => LayoutThreeRight,
				SceneViewWidget.ViewportLayoutMode.ThreeTop => LayoutThreeTop,
				SceneViewWidget.ViewportLayoutMode.ThreeBottom => LayoutThreeBottom,
				SceneViewWidget.ViewportLayoutMode.Four => LayoutFour,
				_ => null
			};

			var o = menu.AddOption( entry.Title, null, () => view.ViewportLayout = layout );
			o.SetIcon( icon );
			o.Checkable = true;
			o.Checked = view.ViewportLayout == layout;
			o.Enabled = !view.Session.IsPlaying; // Not great, but this stuff needs straightening out overall
		}
	}
}
