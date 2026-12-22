namespace Editor;

/// <summary>A search box above a grouped list of rows. Lives in a <see cref="PickerPopup"/> or a menu.</summary>
internal class PickerPanel : Widget
{
	public enum RowState { None, Included, Excluded }

	readonly SearchEdit search;
	readonly Layout list;
	readonly List<Row> rows = new();
	readonly List<Header> headers = new();

	public PickerPanel( string placeholder, float width = 280, float height = 380 ) : base( null )
	{
		MinimumSize = new Vector2( width, height );
		MaximumWidth = width;

		Layout = Layout.Column();
		Layout.Margin = 4;
		Layout.Spacing = 4;

		search = Layout.Add( new SearchEdit() );
		search.FixedHeight = 26;
		search.PlaceholderText = placeholder;
		search.TextChanged += _ => ApplySearch();
		search.ReturnPressed += () => rows.FirstOrDefault( x => x.Visible )?.Activate();

		var scroller = Layout.Add( new ScrollArea( this ), 1 );
		scroller.Canvas = new Widget( scroller );
		scroller.NoSystemBackground = true;
		scroller.Canvas.NoSystemBackground = true;
		scroller.OnPaintOverride = PaintBackground;
		scroller.Canvas.OnPaintOverride = PaintBackground;
		scroller.Canvas.Layout = Layout.Column();
		list = scroller.Canvas.Layout;
		list.Spacing = 0;
		list.Margin = new Sandbox.UI.Margin( 0, 0, 6, 0 );
		scroller.HorizontalScrollbarMode = ScrollbarMode.Off;
	}

	/// <summary>Groups items for display, folding single-item groups into a trailing "Other".</summary>
	public static IEnumerable<(string Name, List<T> Items)> Group<T>( IEnumerable<T> items, Func<T, string> groupOf )
	{
		const string other = "Other";

		var groups = items
			.GroupBy( x => groupOf( x ) is { Length: > 0 } g ? g : other, StringComparer.OrdinalIgnoreCase )
			.ToList();

		var merged = groups.Where( x => x.Count() > 1 && !x.Key.Equals( other, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( x => x.Key, StringComparer.OrdinalIgnoreCase )
			.Select( x => (x.Key, x.ToList()) )
			.ToList();

		var rest = groups.Where( x => x.Count() == 1 || x.Key.Equals( other, StringComparison.OrdinalIgnoreCase ) )
			.SelectMany( x => x )
			.ToList();

		if ( rest.Count > 0 )
			merged.Add( (other, rest) );

		return merged;
	}

	/// <summary>Menus close on any unaccepted click, so the panel swallows the ones that miss a row.</summary>
	protected override void OnMouseReleased( MouseEvent e ) => e.Accepted = true;

	public void AddHeader( string title )
	{
		var header = new Header( title );
		headers.Add( header );
		list.Add( header );
	}

	public Row AddRow( string title, Action clicked )
	{
		var row = new Row( title, headers.LastOrDefault(), clicked );
		rows.Add( row );
		list.Add( row );
		return row;
	}

	bool finished;

	public void Finish()
	{
		if ( finished ) return;
		finished = true;
		list.AddStretchCell();
	}

	public void Clear()
	{
		finished = false;
		list.Clear( true );
		rows.Clear();
		headers.Clear();
	}

	public void Refilter() => ApplySearch();

	static bool PaintBackground()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.WidgetBackground );
		Paint.DrawRect( Paint.LocalRect );
		return true;
	}

	public void FocusSearch() => search.Focus();

	void ApplySearch()
	{
		var text = search.Text?.Trim() ?? "";

		foreach ( var row in rows )
			row.Visible = text.Length == 0 || row.Title.Contains( text, StringComparison.OrdinalIgnoreCase ) || (row.Keywords?.Contains( text, StringComparison.OrdinalIgnoreCase ) ?? false);

		foreach ( var header in headers )
			header.Visible = rows.Any( x => x.Header == header && x.Visible );
	}

	class SearchEdit : LineEdit
	{
		protected override void OnMouseReleased( MouseEvent e )
		{
			base.OnMouseReleased( e );
			e.Accepted = true;
		}
	}

	internal class Header : Widget
	{
		public string Title { get; }

		public Header( string title ) : base( null )
		{
			Title = title;
			FixedHeight = 26;
		}

		protected override void OnPaint()
		{
			Paint.SetDefaultFont( 7, 600 );
			Paint.SetPen( Theme.Text.WithAlpha( 0.5f ) );
			Paint.DrawText( LocalRect.Shrink( 8, 0 ), Title, TextFlag.LeftCenter );
		}
	}

	internal class Row : Widget
	{
		public string Title { get; }
		public string Keywords { get; set; }
		public Header Header { get; }
		public Color Color { get; set; }
		public Pixmap Pixmap { get; set; }
		public string Icon { get; set; }
		public int Count { get; set; }
		public bool ShowCheckbox { get; set; }
		public RowState State { get; set; }

		public Action Clicked { get; set; }
		public Action RightClicked { get; set; }

		/// <summary>Invoked instead of <see cref="Clicked"/> when left clicked while holding shift.</summary>
		public Action ShiftClicked { get; set; }

		public Row( string title, Header header, Action clicked ) : base( null )
		{
			Title = title;
			Header = header;
			Clicked = clicked;
			FixedHeight = 22;
			Cursor = CursorShape.Finger;
		}

		public void Activate() => Clicked?.Invoke();

		protected override void OnMousePress( MouseEvent e )
		{
			e.Accepted = true;

			// The handler may rebuild the list, disposing this row.
			if ( e.LeftMouseButton && e.HasShift && ShiftClicked is not null )
			{
				ShiftClicked();
				return;
			}

			if ( e.RightMouseButton && RightClicked is not null ) RightClicked();
			else if ( e.LeftMouseButton ) Clicked?.Invoke();

			Update();
		}

		protected override void OnPaint()
		{
			var r = LocalRect.Shrink( 2, 0 );

			if ( Paint.HasMouseOver )
			{
				Paint.ClearPen();
				Paint.SetBrush( Theme.Text.WithAlpha( 0.06f ) );
				Paint.DrawRect( r, 3 );
			}

			r = r.Shrink( 6, 0 );

			if ( ShowCheckbox )
			{
				var box = r.Align( 14, TextFlag.LeftCenter );
				var active = State != RowState.None;
				Paint.Antialiasing = true;
				Paint.SetPen( active ? Color.Transparent : Theme.Text.WithAlpha( 0.4f ), 1 );
				Paint.SetBrush( State == RowState.Included ? Theme.Primary : State == RowState.Excluded ? Theme.Red : Theme.ControlBackground );
				Paint.DrawRect( box, 3 );

				if ( active )
				{
					Paint.SetPen( State == RowState.Included ? Theme.TextDark : Color.White );
					Paint.DrawIcon( box, State == RowState.Included ? "check" : "close", 12 );
				}

				r.Left += 14 + 8;
			}

			if ( Pixmap is not null )
			{
				Paint.Draw( r.Align( 14, TextFlag.LeftCenter ), Pixmap );
				r.Left += 14 + 8;
			}
			else if ( Icon is not null )
			{
				Paint.SetPen( Theme.Text.WithAlpha( 0.7f ) );
				Paint.DrawIcon( r.Align( 14, TextFlag.LeftCenter ), Icon, 14 );
				r.Left += 14 + 8;
			}
			else if ( Color.a > 0 )
			{
				Paint.ClearPen();
				Paint.SetBrush( Color );
				Paint.DrawRect( r.Align( 10, TextFlag.LeftCenter ), 2 );
				r.Left += 10 + 8;
			}

			if ( Count > 0 )
			{
				Paint.SetDefaultFont( 7 );
				Paint.SetPen( Theme.Text.WithAlpha( 0.45f ) );
				var counted = Paint.DrawText( r, $"{Count:n0}", TextFlag.RightCenter );
				r.Right = counted.Left - 8;
			}

			var excluded = State == RowState.Excluded;
			Paint.SetDefaultFont( 8 );
			Paint.SetPen( Theme.Text.WithAlpha( excluded ? 0.5f : 1f ) );
			var text = Paint.DrawText( r, Title, TextFlag.LeftCenter );

			if ( excluded )
			{
				Paint.SetPen( Theme.Text.WithAlpha( 0.5f ), 1 );
				Paint.DrawLine( new Vector2( text.Left, text.Center.y ), new Vector2( text.Right, text.Center.y ) );
			}
		}
	}
}

/// <summary>A <see cref="PickerPanel"/> in a popup window.</summary>
internal class PickerPopup : PopupWidget
{
	public PickerPanel Panel { get; }

	public PickerPopup( Widget parent, string placeholder ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Margin = 2;
		Panel = Layout.Add( new PickerPanel( placeholder ), 1 );
	}

	/// <summary>Opens below the anchor, or at the cursor without one.</summary>
	public void Open( Widget anchor = null )
	{
		Panel.Finish();
		OpenAt( anchor is null ? Application.CursorPosition : anchor.ScreenRect.BottomLeft + new Vector2( 0, 2 ), false );
		Panel.FocusSearch();
	}
}
