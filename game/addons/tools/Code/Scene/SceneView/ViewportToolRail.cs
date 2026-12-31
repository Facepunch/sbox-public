namespace Editor;

/// <summary>
/// The tool's modes down the left of the first viewport, such as moving, rotating and scaling what's selected.
/// </summary>
sealed class ViewportToolRail : Widget
{
	const float ButtonSize = 30;
	const float Step = ButtonSize + 2;

	readonly SceneViewportWidget _viewport;

	EditorTool _tool;
	int _rows;

	public ViewportToolRail( SceneViewportWidget viewport ) : base( null )
	{
		_viewport = viewport;
		Rebuild();
	}

	/// <summary>
	/// How much height there is for it. It isn't shown without any, and has more columns if there's only a little.
	/// </summary>
	public float Room
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Refresh();
		}
	}

	EditorTool CurrentTool
	{
		get
		{
			// There's one tool for all the viewports, so it's only in the first
			if ( _viewport.Id != 0 ) return null;

			var tool = _viewport.SceneView.Tools?.CurrentTool;
			return tool?.Tools is not null && tool.Tools.Any() ? tool : null;
		}
	}

	[EditorEvent.Frame]
	void Refresh()
	{
		var tool = Room > 0 ? CurrentTool : null;
		var modes = tool?.Tools.Count() ?? 0;
		var rows = Math.Clamp( (int)((Room - 2) / Step), 1, Math.Max( modes, 1 ) );

		if ( _tool == tool && _rows == rows ) return;

		_tool = tool;
		_rows = rows;
		Rebuild();
	}

	static float HeightOf( int buttons ) => buttons * Step + 2;

	void Rebuild()
	{
		// Not while updates are suspended, as that puts back whether it's shown
		Visible = _tool is not null;

		using var x = SuspendUpdates.For( this );
		Layout?.Clear( true );

		if ( _tool is null ) return;

		var grid = Layout.Grid();
		Layout = grid;
		grid.Spacing = 2;
		grid.Margin = 2;

		var tool = _tool;
		var count = 0;
		foreach ( var part in tool.Tools )
		{
			var type = EditorTypeLibrary.GetType( part.GetType() );
			var button = CreateButton( type, type.GetAttribute<AliasAttribute>()?.Value.FirstOrDefault(), () => tool.CurrentTool == part, () => tool.CurrentTool = tool.CurrentTool == part ? null : part );
			grid.AddCell( count / _rows, count % _rows, button );
			count++;
		}

		var columns = (count + _rows - 1) / _rows;
		FixedSize = new Vector2( HeightOf( columns ), HeightOf( Math.Min( count, _rows ) ) );
	}

	protected override void OnPaint() => ViewportBar.PaintBackground( LocalRect );

	internal static EditorToolButton CreateButton( TypeDescription type, string shortcut, Func<bool> isActive, Action action )
	{
		var title = ViewportTools.WithKeys( type.Title, shortcut );

		return new EditorToolButton
		{
			GetIcon = () => type.Icon,
			// Images have space round them that symbols don't
			IconSize = type.Icon?.Contains( '.' ) ?? false ? 22 : 18,
			FixedSize = ButtonSize,
			ToolTip = string.IsNullOrEmpty( type.Description ) ? title : $"<b>{title}</b><br>{type.Description}",
			IsActive = isActive,
			Action = action
		};
	}
}
