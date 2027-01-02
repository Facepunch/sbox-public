namespace Editor.Preferences;

internal sealed class PageKeybinds : Widget
{
	readonly LineEdit search;
	readonly SegmentedControl filter;
	readonly ScrollArea scroll;
	readonly Button reset;
	readonly Label count;
	readonly Label empty;
	readonly List<Group> groups = [];
	IEnumerable<Binding> Rows => groups.SelectMany( g => g.Rows );

	public PageKeybinds( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Margin = 32;
		Layout.Spacing = 12;

		var header = Layout.AddRow();
		header.Spacing = 10;
		header.Add( new Label.Subtitle( "Editor Keybinds" ) );
		count = header.Add( new Label { Color = Theme.TextLight } );
		header.AddStretchCell();
		reset = header.Add( new Button( "Reset All", "restore" ) );
		reset.Clicked = ConfirmReset;

		var toolbar = Layout.AddRow();
		toolbar.Spacing = 8;
		search = toolbar.Add( new LineEdit { PlaceholderText = "Search actions, groups or shortcuts", ClearButtonEnabled = true }, 1 );
		filter = toolbar.Add( new SegmentedControl { FixedWidth = 344 } );
		filter.AddOption( "All" );
		filter.AddOption( "Modified" );
		filter.AddOption( "Unbound" );
		filter.AddOption( "Shared" );

		scroll = Layout.Add( new ScrollArea( this ), 1 );
		empty = Layout.Add( new Label { Alignment = TextFlag.Center, Color = Theme.TextLight }, 1 );
		empty.Hide();

		search.TextChanged += _ => Filter();
		filter.OnSelectedChanged = _ => Filter();
		search.ReturnPressed += () => Rows.FirstOrDefault( r => r.Visible && r.Parent.Visible )?.Focus();
	}

	protected override void OnVisibilityChanged( bool visible )
	{
		base.OnVisibilityChanged( visible );
		if ( visible && scroll.Canvas is null ) Rebuild();
	}

	[EditorEvent.Hotload]
	void Rebuild()
	{
		groups.Clear();
		scroll.Canvas = null;
		if ( !Visible ) return;

		var canvas = scroll.Canvas = new Widget();
		canvas.HorizontalSizeMode = SizeMode.Flexible;
		canvas.Layout = Layout.Column();
		canvas.Layout.Spacing = 4;
		canvas.ContentMargins = new Sandbox.UI.Margin( 0, 0, 12, 0 );

		var entries = EditorShortcuts.Entries.DistinctBy( e => e.Identifier ).OrderBy( e => e.Name );
		foreach ( var entriesInGroup in entries.GroupBy( e => e.Group ).OrderBy( g => g.Key ) )
		{
			var group = new Group( entriesInGroup.Key );
			groups.Add( group );
			canvas.Layout.Add( group );
			canvas.Layout.Add( group.Content );
			foreach ( var entry in entriesInGroup )
			{
				var row = new Binding( entry, this );
				group.Rows.Add( row );
				group.Content.Layout.Add( row );
			}
		}

		canvas.Layout.AddStretchCell();
		canvas.Show();
		RefreshBindings();
	}

	[Event( "keybinds.update" )]
	void RefreshBindings()
	{
		var rows = Rows.ToArray();
		foreach ( var row in rows ) row.RefreshKeys();
		var byKey = rows.Where( r => r.Value.Length > 0 ).ToLookup( r => r.Value );
		foreach ( var row in rows ) row.SetShared( byKey[row.Value] );
		reset.Enabled = rows.Any( r => r.Modified );
		Filter( false );
	}

	void Filter( bool scrollToTop = true )
	{
		var query = search.Text.Trim().Replace( " +", "+" ).Replace( "+ ", "+" );
		var mode = filter.Selected;
		int matches = 0;
		using var updates = SuspendUpdates.For( this );
		foreach ( var group in groups )
		{
			int found = 0;
			foreach ( var row in group.Rows )
			{
				var match = row.Matches( query, mode );
				row.Visible = match;
				if ( match ) found++;
			}

			group.ShowMatches( found, query.Length > 0 || mode != "All", scrollToTop );
			matches += found;
		}

		if ( scrollToTop ) scroll.VerticalScrollbar.Value = 0;
		count.Text = matches == 1 ? "1 action" : $"{matches} actions";
		scroll.Visible = matches > 0;
		empty.Visible = matches == 0;
		empty.Text = query.Length > 0 ? "No matching shortcuts" : $"No {mode.ToLowerInvariant()} shortcuts";
	}

	void ConfirmReset()
	{
		new PopupWindow( "Reset All Keybinds", "Restore the default shortcuts for all editor actions?", "Cancel",
			new Dictionary<string, Action> { ["Reset All"] = ResetAll } ).Show();
	}

	void ResetAll()
	{
		var overrides = EditorPreferences.ShortcutOverrides;
		foreach ( var row in Rows )
			overrides.Remove( row.Identifier );

		Save( overrides );
	}

	static void Save( Dictionary<string, string> overrides )
	{
		EditorPreferences.ShortcutOverrides = overrides;
		EditorEvent.Run( "keybinds.update" );
	}

	sealed class Group : InspectorHeader
	{
		public readonly Widget Content = new() { Layout = Layout.Column() };
		public readonly List<Binding> Rows = [];
		readonly string cookie;
		bool filtered;

		public Group( string title )
		{
			Title = title;
			Icon = "keyboard";
			Color = Theme.TextLight;
			cookie = $"keybinds.category.{title}";
			IsExpanded = EditorCookie.Get( cookie, true );
			BuildUI();
		}

		protected override void BuildRightIcons( Layout layout ) { }

		protected override void OnExpandChanged()
		{
			Content.Visible = IsExpanded;
			if ( !filtered ) EditorCookie.Set( cookie, IsExpanded );
		}

		public void ShowMatches( int found, bool filtering, bool changed )
		{
			if ( filtering != filtered || changed && filtering )
			{
				IsExpanded = filtering || EditorCookie.Get( cookie, true );
				Update();
			}

			filtered = filtering;
			Visible = found > 0;
			Content.Visible = found > 0 && IsExpanded;
		}
	}

	sealed class Binding : KeyBind
	{
		readonly PageKeybinds page;
		public string Identifier { get; }
		public bool Modified => Value != defaultKeys;

		readonly string name;
		readonly string defaultKeys;
		readonly string searchText;
		readonly string actionName;
		bool isShared;
		KeyCode? activationKey;
		readonly IconButton shared;
		readonly IconButton reset;
		readonly IconButton clear;
		string[] caps = [];
		string displayKeys;
		const int KeyWidth = 224;

		public Binding( EditorShortcuts.Entry entry, PageKeybinds page )
		{
			this.page = page;
			Identifier = entry.Identifier;
			name = entry.Name;
			defaultKeys = entry.Attribute.Keys.Trim().ToUpperInvariant();
			actionName = $"{entry.Group} / {name}";
			searchText = $"{entry.Group} {name} {Identifier}";
			FixedHeight = Theme.RowHeight + 9;
			FocusMode = FocusMode.TabOrClick;
			ToolTip = $"Click to change the shortcut for {name}";
			Layout = Layout.Row();
			Layout.Margin = new Sandbox.UI.Margin( 10, 0, 6, 0 );
			Layout.Spacing = 4;
			Layout.AddStretchCell();
			shared = Layout.Add( new IconButton( "link", ShowShared ) { Background = Color.Transparent, IconSize = 16 } );
			Layout.AddSpacingCell( KeyWidth );
			clear = Layout.Add( new IconButton( "close", () => SetValue( "" ) ) { ToolTip = "Clear shortcut", Background = Color.Transparent, IconSize = 15 } );
			reset = Layout.Add( new IconButton( "restore", () => SetValue( defaultKeys ) ) { Background = Color.Transparent, IconSize = 15 } );
			reset.ToolTip = defaultKeys.Length > 0 ? $"Restore default ({entry.Attribute.Keys})" : "Restore unbound default";
		}

		static string KeyLabel( string key ) => key switch
		{
			"MWHEELUP" => "Wheel Up",
			"MWHEELDOWN" => "Wheel Down",
			_ => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase( key.Replace( "KP_", "Num " ).ToLowerInvariant() )
		};

		public void RefreshKeys()
		{
			Value = EditorPreferences.ShortcutOverrides.GetValueOrDefault( Identifier, defaultKeys ).ToUpperInvariant();
			caps = Value.Split( '+', StringSplitOptions.RemoveEmptyEntries ).Select( KeyLabel ).ToArray();
			if ( Value.EndsWith( '+' ) ) caps = [.. caps, "+"];
			displayKeys = string.Join( "+", caps );
			reset.Enabled = Modified;
			reset.Foreground = Modified ? Theme.TextButton : Color.Transparent;
			clear.Enabled = Value.Length > 0;
			clear.Foreground = clear.Enabled ? Theme.TextButton : Color.Transparent;
			Update();
		}

		public void SetShared( IEnumerable<Binding> matches )
		{
			var others = string.Join( "\n", matches.Where( r => r != this ).Select( r => r.actionName ) );
			shared.Visible = isShared = others.Length > 0;
			shared.ToolTip = isShared ? $"Show actions that share this shortcut\n{others}" : null;
		}

		void ShowShared()
		{
			page.filter.SelectedIndex = 0;
			page.search.Text = $"\"{Value}\"";
		}

		public bool Matches( string query, string mode )
		{
			if ( mode == "Modified" && !Modified || mode == "Unbound" && Value.Length > 0 || mode == "Shared" && !isShared )
				return false;

			if ( query.Length >= 2 && query[0] == '"' && query[^1] == '"' )
				return Value.Equals( query[1..^1], StringComparison.OrdinalIgnoreCase );

			return searchText.Contains( query, StringComparison.OrdinalIgnoreCase )
				|| Value.Contains( query, StringComparison.OrdinalIgnoreCase )
				|| displayKeys.Contains( query, StringComparison.OrdinalIgnoreCase );
		}

		protected override void OnBlur( FocusChangeReason reason )
		{
			base.OnBlur( reason );
			activationKey = null;
			IsTrapping = false;
			Update();
		}

		protected override void OnKeyPress( KeyEvent e )
		{
			if ( !IsTrapping && e.Key is KeyCode.Enter or KeyCode.Return )
			{
				// Enter in search moves focus here before its release.
				if ( !e.IsAutoRepeat ) activationKey = e.Key;
				e.Accepted = true;
				return;
			}

			base.OnKeyPress( e );
		}

		protected override void OnKeyRelease( KeyEvent e )
		{
			if ( e.Key == activationKey )
			{
				activationKey = null;
				IsTrapping = true;
				Update();
				e.Accepted = true;
				return;
			}

			base.OnKeyRelease( e );
		}

		protected override string GetKeyName( KeyEvent e ) => e.Name.ToUpperInvariant();

		protected override void OnValueChanged( string keys )
		{
			var overrides = EditorPreferences.ShortcutOverrides;
			if ( keys == defaultKeys ) overrides.Remove( Identifier );
			else overrides[Identifier] = keys;
			Save( overrides );
		}

		protected override void OnPaint()
		{
			Paint.Antialiasing = true;
			Paint.ClearPen();
			Paint.SetBrush( Paint.HasMouseOver || IsFocused ? Theme.HeaderBackground : Theme.WidgetBackground );
			Paint.DrawRect( LocalRect );

			var field = new Rect( clear.Position.x - 4 - KeyWidth, 5, KeyWidth, Height - 10 );
			Paint.SetDefaultFont();
			Paint.SetPen( Modified ? Theme.Blue.Lighten( 0.16f ) : Theme.TextControl );
			Paint.DrawText( LocalRect.Shrink( 12, 0 ), Paint.GetElidedText( name, field.Left - 50 ), TextFlag.LeftCenter );

			if ( IsTrapping || caps.Length == 0 )
			{
				Paint.SetPen( IsTrapping ? Theme.Blue.Lighten( 0.16f ) : Theme.TextLight );
				Paint.DrawText( field.Shrink( 12, 0 ), IsTrapping ? "Press a key  ·  Esc to cancel" : "Unbound", TextFlag.LeftCenter );
				return;
			}

			var x = field.Left + 12;
			foreach ( var key in caps )
			{
				var rect = new Rect( x, field.Top, Math.Max( 24, Paint.MeasureText( key ).x + 14 ), field.Height );
				Theme.DrawField( rect, IsFocused );
				Paint.SetPen( Theme.TextControl );
				Paint.DrawText( rect, key, TextFlag.Center );
				x = rect.Right + 4;
			}
		}
	}
}
