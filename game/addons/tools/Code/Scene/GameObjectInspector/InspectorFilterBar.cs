namespace Editor;

/// <summary>
/// An icon for each of an object's components, a button to add another, and a box to search their properties. Picking icons
/// shows only those components.
/// </summary>
sealed class InspectorFilterBar : Widget
{
	const float Edge = 6;
	const float Gap = 2;
	const float SmallestSearch = 120;

	readonly LineEdit _search;
	readonly ToolButton _clear;
	readonly List<ComponentIcon> _icons = new();

	/// <summary>
	/// The button that adds a component.
	/// </summary>
	public Widget AddButton { get; }

	/// <summary>
	/// The ones that have been picked. None means they all show.
	/// </summary>
	readonly HashSet<ComponentSheet> _picked = new();

	/// <summary>
	/// What's been typed.
	/// </summary>
	public string Search => _search.Text?.Trim() ?? "";

	/// <summary>
	/// Called when what to show has changed.
	/// </summary>
	public Action OnChanged;

	public InspectorFilterBar() : base( null )
	{
		_search = new LineEdit( this );
		_search.PlaceholderText = "⌕  Search Properties";
		_search.Layout = Layout.Row();
		_search.Layout.AddStretchCell( 1 );
		_search.TextChanged += _ =>
		{
			_clear.Visible = Search.Length > 0;

			// Searching is through them all
			if ( Search.Length > 0 ) _picked.Clear();
			Changed();
		};

		_clear = _search.Layout.Add( new ToolButton( "Clear", "clear", this ) );
		_clear.MouseLeftPress = () => _search.Text = "";
		_clear.Visible = false;

		AddButton = new AddComponentButton( this );

		Arrange();
	}

	/// <summary>
	/// Whether a component is one of those picked, if any are.
	/// </summary>
	public bool Shows( ComponentSheet sheet ) => _picked.Count == 0 || _picked.Contains( sheet );

	/// <summary>
	/// Have an icon for each of these, keeping the ones that are picked.
	/// </summary>
	public void SetComponents( IEnumerable<ComponentSheet> sheets )
	{
		foreach ( var icon in _icons ) icon.Destroy();
		_icons.Clear();

		foreach ( var sheet in sheets )
		{
			_icons.Add( new ComponentIcon( this, sheet ) { Visible = true } );
		}

		_picked.RemoveWhere( x => !_icons.Exists( icon => icon.Sheet == x ) );
		Arrange();
	}

	/// <summary>
	/// Show only one of them.
	/// </summary>
	public void Pick( ComponentSheet sheet )
	{
		_picked.Clear();
		_picked.Add( sheet );
		_search.Text = "";
		Changed();
	}

	/// <summary>
	/// An icon was pressed. With Ctrl it's added to what's picked or taken away, otherwise it's the only one, or none are if it
	/// already was.
	/// </summary>
	void Press( ComponentSheet sheet, bool ctrl )
	{
		var only = _picked.Count == 1 && _picked.Contains( sheet );

		if ( ctrl )
		{
			if ( !_picked.Remove( sheet ) ) _picked.Add( sheet );
		}
		else
		{
			_picked.Clear();
			if ( !only ) _picked.Add( sheet );
		}

		if ( _picked.Count > 0 ) _search.Text = "";
		Changed();
	}

	void Changed()
	{
		foreach ( var icon in _icons ) icon.Update();
		OnChanged?.Invoke();
	}

	protected override void OnResize()
	{
		base.OnResize();
		Arrange();
	}

	/// <summary>
	/// The search box goes after the icons if there's room, and otherwise above them.
	/// </summary>
	void Arrange()
	{
		var size = Theme.ControlHeight;
		var icons = (_icons.Count + 1) * (size + Gap);
		var inside = Width - Edge * 2;
		var together = icons + Edge + SmallestSearch <= inside;

		var position = new Vector2( Edge, Edge );

		if ( !together )
		{
			_search.Position = position;
			_search.Size = new Vector2( MathF.Max( inside, 0 ), size );
			position.y += size + Edge;
		}

		foreach ( var icon in _icons.Append( AddButton ) )
		{
			if ( position.x > Edge && position.x + size > Width - Edge ) position = new Vector2( Edge, position.y + size + Gap );

			icon.Position = position;
			icon.Size = size;
			position.x += size + Gap;
		}

		if ( together )
		{
			var left = position.x + Edge - Gap;
			_search.Position = new Vector2( left, Edge );
			_search.Size = new Vector2( Width - Edge - left, size );
		}

		FixedHeight = position.y + size + Edge;
	}

	sealed class AddComponentButton : Widget
	{
		public AddComponentButton( Widget parent ) : base( parent )
		{
			ToolTip = "Add a component";
			Cursor = CursorShape.Finger;
		}

		protected override void OnPaint()
		{
			Theme.DrawHover( LocalRect );
			Paint.SetPen( Theme.Green );
			Paint.DrawIcon( LocalRect, "add", 18 );
		}
	}

	sealed class ComponentIcon : Widget
	{
		readonly InspectorFilterBar _bar;

		public ComponentSheet Sheet { get; }

		public ComponentIcon( InspectorFilterBar bar, ComponentSheet sheet ) : base( bar )
		{
			_bar = bar;
			Sheet = sheet;
			ToolTip = sheet.Header.Title;
		}

		protected override void OnMousePress( MouseEvent e )
		{
			if ( !e.LeftMouseButton ) return;
			_bar.Press( Sheet, e.HasCtrl );
			e.Accepted = true;
		}

		protected override void OnContextMenu( ContextMenuEvent e )
		{
			e.Accepted = Sheet.IsValid() && Sheet.Header.ShowContextMenu( e.ScreenPosition );
		}

		protected override void OnPaint()
		{
			if ( !Sheet.IsValid() ) return;

			var picked = _bar._picked.Contains( Sheet );
			var header = Sheet.Header;

			if ( picked ) Theme.DrawButtonBox( LocalRect, Theme.Active );
			else Theme.DrawButtonBox( LocalRect, Theme.HeaderBackground );

			var color = picked ? Theme.TextSelected : header.Color;
			if ( !Sheet.IsEnabled ) color = color.WithAlpha( 0.35f );

			Paint.SetPen( color );
			Paint.DrawIcon( LocalRect, string.IsNullOrEmpty( header.Icon ) ? "category" : header.Icon, 15 );
		}

		[EditorEvent.Frame]
		void Frame()
		{
			if ( Sheet.IsValid() ) SetContentHash( Sheet.IsEnabled ? 1 : 0, 0.2f );
		}
	}
}
