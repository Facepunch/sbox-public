namespace Editor;

/// <summary>
/// Which tool is being used, and a menu to change it.
/// </summary>
internal class ToolsModeButton : Button
{
	private IGrouping<string, (TypeDescription Type, EditorToolAttribute Attribute)>[] _toolGroups;

	/// <summary>
	/// Only the tool's icon, for where there's little room.
	/// </summary>
	public bool IsCompact
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			FixedWidth = value ? 42 : 136;
			UpdateToolTip();
			Update();
		}
	}

	void UpdateToolTip() => ToolTip = IsCompact ? Text : null;

	public ToolsModeButton() : base( null )
	{
		FixedWidth = 136;
		FixedHeight = Theme.ControlHeight;

		InitializeToolGroups();
		UpdateButtonText();

		Clicked = Click;
	}

	private void InitializeToolGroups()
	{
		_toolGroups = EditorTypeLibrary.GetTypesWithAttribute<EditorToolAttribute>()
			.GroupBy( x => string.IsNullOrEmpty( x.Type.Group ) ? "Tools" : x.Type.Group )
			.OrderByDescending( x => x.Key )
			.ToArray();
	}

	private string _buttonModeName;

	private void UpdateButtonText()
	{
		// Called every frame, only look the tool up again when the mode changes
		if ( _buttonModeName == EditorToolManager.CurrentModeName )
			return;

		_buttonModeName = EditorToolManager.CurrentModeName;

		foreach ( var group in _toolGroups )
		{
			foreach ( var type in group.OrderBy( x => x.Type.Name ) )
			{
				if ( EditorToolManager.CurrentModeName != type.Type.Name )
					continue;

				Text = type.Type.Title;
				Icon = type.Type.Icon;
				UpdateToolTip();
				return;
			}
		}
	}

	private void Click()
	{
		var menu = new ContextMenu();

		for ( int i = 0; i < _toolGroups.Length; i++ )
		{
			var group = _toolGroups[i];

			// No visible tools in this group - skip
			if ( !group.Any( x => !x.Type.GetAttribute<EditorToolAttribute>().Hidden ) )
				continue;

			menu.AddHeading( group.Key );

			foreach ( var type in group.OrderBy( x => x.Type.Order ) )
			{
				var attr = type.Type.GetAttribute<EditorToolAttribute>();
				if ( attr.Hidden )
					continue;

				var option = new Option();
				option.Text = type.Type.Title;
				option.ShortcutName = attr.Shortcut;
				option.Icon = type.Type.Icon;
				option.Triggered = () =>
				{
					EditorToolManager.CurrentModeName = type.Type.Name;
					UpdateButtonText();
				};

				menu.AddOption( option );
			}
		}

		menu.OpenAt( ScreenRect.BottomLeft, false );
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		UpdateButtonText();
	}

	protected override void OnPaint()
	{
		Theme.DrawHover( LocalRect );

		Paint.SetDefaultFont();
		var color = Color.Lerp( Theme.TextControl, Theme.TextSelected, Paint.HoverAmount );
		Paint.SetPen( Theme.Blue );
		Paint.DrawIcon( LocalRect.Shrink( 6, 0, 0, 0 ), Icon, 15, TextFlag.LeftCenter );
		Paint.SetPen( color );
		if ( !IsCompact ) Paint.DrawText( LocalRect.Shrink( 27, 0, 18, 0 ), Text, TextFlag.LeftCenter | TextFlag.SingleLine );
		Paint.DrawIcon( LocalRect.Shrink( 4, 0 ), "arrow_drop_down", 16, TextFlag.RightCenter );
	}
}
