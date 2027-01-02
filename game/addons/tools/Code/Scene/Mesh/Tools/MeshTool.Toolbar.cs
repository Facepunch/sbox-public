namespace Editor.MeshEditor;

partial class MeshTool
{
	public bool VertexSnappingEnabled { get; set; } = false;
	public bool OverlaySelection { get; set; } = true;
	public bool LassoPartialSelection { get; set; } = true;
	public bool SelectionThrough { get; set; } = true;

	internal static bool BackEdgeSelection { get; private set; }

	internal bool AutoConvertSelection
	{
		get => EditorCookie.Get( "MeshTool.AutoConvertSelection", false );
		set => EditorCookie.Set( "MeshTool.AutoConvertSelection", value );
	}

	public bool TextureLock { get; set; } = true;
	public bool TextureLockScale { get; set; } = false;
	public bool TextureLockComponent { get; set; } = false;

	/// <summary>
	/// How the selection is moved, if there's one to move, and what goes for all the modes under that.
	/// </summary>
	public override Widget CreateToolbarWidget()
	{
		var widget = new Widget { Layout = Layout.Column() };
		widget.Layout.Spacing = 6;

		if ( UsesMoveModes )
		{
			var moves = widget.Layout.AddRow();
			moves.Spacing = 4;

			foreach ( var type in MoveMode.Types )
				moves.Add( ViewportToolRail.CreateButton( type, MoveModeShortcuts.For( type ), () => MoveMode?.GetType() == type.TargetType, () => SetMoveMode( type ) ) );

			moves.AddStretchCell();
		}

		var options = widget.Layout.AddRow();
		options.Spacing = 2;

		options.Add( new EditorToolButton
		{
			GetIcon = () => "trip_origin",
			GetText = () => "Vertex Snap",
			ToolTip = "Snap to vertices when moving things",
			IsActive = () => VertexSnappingEnabled,
			Action = ToggleVertexSnapping
		} );
		options.Add( new EditorToolButton
		{
			GetIcon = () => "lock",
			ToolTip = "Texture Lock",
			HasMenu = true,
			IsActive = () => TextureLock,
			Action = ShowTextureLockMenu
		} );
		options.Add( new EditorToolButton
		{
			GetIcon = () => "rule",
			ToolTip = "Selection Options",
			HasMenu = true,
			Action = ShowSelectionOptionsMenu
		} );
		options.AddStretchCell();

		return widget;
	}

	private void ShowSelectionOptionsMenu()
	{
		var menu = new Menu();
		menu.ContentMargins = 0;

		var header = new Widget
		{
			FixedWidth = 250f,
			FixedHeight = Theme.RowHeight,
			Layout = Layout.Row()
		};
		header.Layout.Spacing = 4;
		header.Layout.Margin = new Sandbox.UI.Margin( 8, 0 );
		header.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.WidgetBackground );
			Paint.DrawRect( header.LocalRect );
			return true;
		};

		var label = header.Layout.Add( new Label( "Selection Options" ) );
		label.SetStyles( "font-weight: bold;" );

		menu.AddWidget( header );
		menu.AddSeparator();

		AddCheckboxOption( menu, "Selection Overlay", "blur_on", "Highlight selected elements with an overlay",
			OverlaySelection, ( v ) => { OverlaySelection = v; SaveOverlaySelection(); } );

		AddCheckboxOption( menu, "Auto Convert Selection", "swap_horiz", "Select connected elements when switching to vertex, edge or face mode, as if holding Shift",
			AutoConvertSelection, v => AutoConvertSelection = v );

		AddCheckboxOption( menu, "Lasso Partial Selection", "photo_size_select_small", "Allow lasso to select elements that are partially contained",
			LassoPartialSelection, ( v ) => { LassoPartialSelection = v; SaveLassoPartialSelection(); } );

		AddCheckboxOption( menu, "Selection Through Geometry", "select_all", "Allow selection of elements behind other geometry",
			SelectionThrough, ( v ) => { SelectionThrough = v; SaveSelectionThrough(); } );

		AddCheckboxOption( menu, "Backface Selection", "flip_to_back", "Allow picking faces and vertices from behind",
			EditorPreferences.BackfaceSelection, v => EditorPreferences.BackfaceSelection = v );

		AddCheckboxOption( menu, "Back Edge Selection", "flip_to_back", "Allow picking edges from behind",
			BackEdgeSelection, v =>
			{
				BackEdgeSelection = v;
				EditorCookie.Set( "MeshTool.BackEdgeSelection", v );
			} );

		menu.AddSeparator();
		menu.AddOption( "Overlay Appearance...", "palette", () =>
			Preferences.EditorPreferencesWindow.OpenEditorPreferences().SwitchPage<Preferences.PageHammer>() );
		menu.OpenAtCursor();
	}

	private void ShowTextureLockMenu()
	{
		var menu = new Menu();
		menu.ContentMargins = 0;

		var header = new Widget
		{
			FixedWidth = 250f,
			FixedHeight = Theme.RowHeight,
			Layout = Layout.Row()
		};
		header.Layout.Spacing = 4;
		header.Layout.Margin = new Sandbox.UI.Margin( 8, 0 );
		header.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.WidgetBackground );
			Paint.DrawRect( header.LocalRect );
			return true;
		};

		var label = header.Layout.Add( new Label( "Texture Lock" ) );
		label.SetStyles( "font-weight: bold;" );

		menu.AddWidget( header );
		menu.AddSeparator();

		AddCheckboxOption( menu, "Texture Lock", "lock", "Lock textures to the geometry when transforming a selection",
			TextureLock, ( v ) => { TextureLock = v; SaveTextureLock(); } );

		AddCheckboxOption( menu, "Lock Scale", "aspect_ratio", "Scale texture coordinates with the selection when scaling",
			TextureLockScale, ( v ) => { TextureLockScale = v; SaveTextureLockScale(); } );

		AddCheckboxOption( menu, "Lock Component", "open_with", "Lock textures when moving vertices, edges and faces",
			TextureLockComponent, ( v ) => { TextureLockComponent = v; SaveTextureLockComponent(); } );

		menu.OpenAtCursor();
	}

	private void AddCheckboxOption( Menu menu, string title, string icon, string tooltip, bool currentValue, Action<bool> onChanged )
	{
		var row = new Widget
		{
			FixedWidth = 250f,
			FixedHeight = Theme.RowHeight,
			Layout = Layout.Row()
		};
		row.Layout.Spacing = 4;
		row.Layout.Margin = new Sandbox.UI.Margin( 8, 0 );

		row.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Paint.HasMouseOver ? Theme.ControlBackground : Theme.WidgetBackground );
			Paint.DrawRect( row.LocalRect );
			return true;
		};

		var iconWidget = row.Layout.Add( new IconLabel( icon )
		{
			FixedSize = 16
		} );

		row.Layout.Add( new Label( title ) { ToolTip = tooltip } );
		row.Layout.AddStretchCell();

		var checkbox = row.Layout.Add( new Checkbox { Value = currentValue } );
		checkbox.Toggled = () => onChanged( checkbox.Value );
		row.MouseClick = () => checkbox.Value = !checkbox.Value;

		menu.AddWidget( row );
	}

	private void ToggleVertexSnapping()
	{
		VertexSnappingEnabled = !VertexSnappingEnabled;
		SaveVertexSnapping();
	}

	private void SaveVertexSnapping()
	{
		EditorCookie.Set( "MeshTool.VertexSnapping", VertexSnappingEnabled );
	}

	private void SaveOverlaySelection()
	{
		EditorCookie.Set( "MeshTool.OverlaySelection", OverlaySelection );
	}

	private void SaveLassoPartialSelection()
	{
		EditorCookie.Set( "MeshTool.LassoPartialSelection", LassoPartialSelection );
	}

	private void SaveSelectionThrough()
	{
		EditorCookie.Set( "MeshTool.SelectionThrough", SelectionThrough );
	}

	private void SaveTextureLock()
	{
		EditorCookie.Set( "MeshTool.TextureLock", TextureLock );
	}

	private void SaveTextureLockScale()
	{
		EditorCookie.Set( "MeshTool.TextureLockScale", TextureLockScale );
	}

	private void SaveTextureLockComponent()
	{
		EditorCookie.Set( "MeshTool.TextureLockComponent", TextureLockComponent );
	}

	private void LoadToolbarCookies()
	{
		if ( !EditorCookie.TryGet( "MeshTool.BackEdgeSelection", out bool backEdges ) )
		{
			backEdges = EditorPreferences.BackfaceSelection;
			EditorCookie.Set( "MeshTool.BackEdgeSelection", backEdges );
		}

		BackEdgeSelection = backEdges;
		OverlaySelection = EditorCookie.Get( "MeshTool.OverlaySelection", true );
		VertexSnappingEnabled = EditorCookie.Get( "MeshTool.VertexSnapping", false );
		LassoPartialSelection = EditorCookie.Get( "MeshTool.LassoPartialSelection", true );
		SelectionThrough = EditorCookie.Get( "MeshTool.SelectionThrough", true );
		TextureLock = EditorCookie.Get( "MeshTool.TextureLock", true );
		TextureLockScale = EditorCookie.Get( "MeshTool.TextureLockScale", false );
		TextureLockComponent = EditorCookie.Get( "MeshTool.TextureLockComponent", false );
	}
}
