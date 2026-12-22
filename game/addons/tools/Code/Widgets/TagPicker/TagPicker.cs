namespace Editor;

/// <summary>
/// Offers a popup menu with a number of "tags" when you can then select
/// </summary>
public partial class TagPicker : Widget
{
	public Layout TagsLayout { get; set; }

	/// <summary>
	/// Can we select multiple tags?
	/// </summary>
	public bool MultiSelect { get; set; } = true;

	public Action OnValueChanged { get; set; }

	public HashSet<string> ActiveTags { get; set; } = new HashSet<string>();
	public HashSet<string> ExcludedTags { get; set; } = new HashSet<string>();

	public string Icon
	{
		get => ToolButton.Icon;
		set => ToolButton.Icon = value;
	}

	public ToolButton ToolButton { get; protected set; }

	public TagPicker( Widget parent = null ) : base( parent )
	{
		MinimumHeight = Theme.RowHeight;
		MinimumWidth = Theme.RowHeight;

		Layout = Layout.Row();

		TagsLayout = Layout.AddRow();
		TagsLayout.Spacing = 0;
		TagsLayout.Margin = 0;

		Layout.Margin = 0;

		ToolButton = Layout.Add( new ToolButton( "Open Filters", "people", this ) );
		ToolButton.MouseLeftPress = () => OpenPopup();
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.ControlBackground );
		Paint.DrawRect( LocalRect, Theme.ControlRadius );

		Paint.SetPen( Theme.TextControl.WithAlpha( Paint.HasMouseOver ? 1.0f : 0.7f ) );

		base.OnPaint();
	}

	HashSet<string> pinned;

	/// <summary>
	/// When set, pinned options are remembered between sessions under this <see cref="EditorCookie"/> key.
	/// </summary>
	public string PinCookieKey { get; set; }

	HashSet<string> Pinned => pinned ??= new HashSet<string>( PinCookieKey is null ? Array.Empty<string>() : EditorCookie.Get( PinCookieKey, Array.Empty<string>() ) );

	void TogglePinned( string tag )
	{
		if ( !Pinned.Remove( tag ) ) Pinned.Add( tag );
		if ( PinCookieKey is not null ) EditorCookie.Set( PinCookieKey, Pinned.ToArray() );
	}

	void OpenPopup()
	{
		var popup = new PickerPopup( this, "Filter types and tags" );
		var panel = popup.Panel;
		var rows = new List<(PickerPanel.Row Row, Option Option)>();

		void UpdateState( PickerPanel.Row row, Option option )
		{
			row.State = ActiveTags.Contains( option.Tag ) ? PickerPanel.RowState.Included
					: ExcludedTags.Contains( option.Tag ) ? PickerPanel.RowState.Excluded
					: PickerPanel.RowState.None;
			row.Update();
		}

		void Refresh()
		{
			foreach ( var (row, option) in rows )
				UpdateState( row, option );

			OnValueChanged?.Invoke();
		}

		void AddOptions( IEnumerable<Option> items )
		{
			foreach ( var option in items.OrderBy( x => x.Title ) )
			{
				var row = panel.AddRow( option.Title, null );
				row.ShowCheckbox = true;
				row.Keywords = option.Tag;
				row.ToolTip = string.IsNullOrEmpty( option.Subtitle ) ? "Shift-click to pin" : $"{option.Subtitle}\n\nShift-click to pin";
				row.Count = option.Count?.Invoke() ?? 0;
				row.Color = option.Color;
				row.Pixmap = option.PixmapIcon;
				row.Icon = option.Icon;

				row.Clicked = () =>
				{
					var select = !ActiveTags.Contains( option.Tag );

					if ( !MultiSelect && select )
						ActiveTags.Clear();

					Set( option.Tag, select );
					Refresh();
				};

				row.RightClicked = () =>
				{
					SetExcluded( option.Tag, !ExcludedTags.Contains( option.Tag ) );
					Refresh();
				};

				row.ShiftClicked = () =>
				{
					TogglePinned( option.Tag );
					Populate();
				};

				UpdateState( row, option );
				rows.Add( (row, option) );
			}
		}

		void Populate()
		{
			panel.Clear();
			rows.Clear();

			var pins = Options.Where( x => Pinned.Contains( x.Tag ) ).ToList();

			if ( pins.Count > 0 )
			{
				panel.AddHeader( "Pinned" );
				AddOptions( pins );
			}

			foreach ( var column in Options.Where( x => !Pinned.Contains( x.Tag ) ).GroupBy( x => x.Column ).OrderBy( x => x.Key ) )
				foreach ( var (name, items) in PickerPanel.Group( column, x => x.Group ) )
				{
					panel.AddHeader( name );
					AddOptions( items );
				}

			panel.Finish();
			panel.Refilter();
		}

		Populate();
		popup.Open( this );
	}

	public struct Option
	{
		public string Tag;
		public string Group;
		public string Icon;
		public Pixmap PixmapIcon;
		public string Title;
		public string Subtitle;
		public Color Color;
		public Func<int> Count;
		public int Column;

		public Option( string tag ) : this()
		{
			Tag = tag;
			Title = tag;
		}
	}



	public List<Option> Options { get; } = new List<Option>();

	public void Toggle( string incomingTag )
	{
		Set( incomingTag, !ActiveTags.Contains( incomingTag ) );
	}

	public void ToggleExcluded( string incomingTag )
	{
		SetExcluded( incomingTag, !ExcludedTags.Contains( incomingTag ) );
	}

	public void Set( string incomingTag, bool b )
	{
		if ( !b )
		{
			ActiveTags.Remove( incomingTag );
		}
		else
		{
			SetExcluded( incomingTag, false );
			ActiveTags.Add( incomingTag );
		}

		Rebuild();
	}

	public void SetExcluded( string incomingTag, bool b )
	{
		if ( !b )
		{
			ExcludedTags.Remove( incomingTag );
		}
		else
		{
			Set( incomingTag, false );
			ExcludedTags.Add( incomingTag );
		}

		Rebuild();
	}

	public void Rebuild()
	{
		TagsLayout.Clear( true );

		foreach ( var tag in ActiveTags )
		{
			var o = Options.FirstOrDefault( x => x.Tag == tag );
			if ( o.Tag != tag ) o = new Option( tag );

			var t = TagsLayout.Add( new TagEntry( this, o ) );
			t.MouseLeftPress = () =>
			{
				Toggle( o.Tag );
				OnValueChanged?.Invoke();
			};
		}

		foreach ( var tag in ExcludedTags )
		{
			var o = Options.FirstOrDefault( x => x.Tag == tag );
			if ( o.Tag != tag ) o = new Option( tag );

			var t = TagsLayout.Add( new TagEntry( this, o, true ) );
			t.MouseLeftPress = () =>
			{
				ToggleExcluded( o.Tag );
				OnValueChanged?.Invoke();
			};
		}
	}
}
