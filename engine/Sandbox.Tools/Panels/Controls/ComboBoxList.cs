using System;

namespace Editor;

/// <summary>
/// The items of a <see cref="ComboBox"/>, dropped down from it until one is picked.
/// </summary>
internal sealed class ComboBoxList : Widget
{
	readonly ComboBox _box;
	readonly ScrollBarPair _bars;
	readonly ComboBox.ItemSearch _search = new();

	int _selected;

	// A button that was already down when it opened doesn't pick anything
	bool _pressed;

	public ComboBoxList( ComboBox box ) : base( box )
	{
		_box = box;
		_selected = box.CurrentIndex;

		IsPopup = true;
		DeleteOnClose = true;
		MouseTracking = true;

		_bars = new ScrollBarPair( this, () => _bars?.Arrange() );
		_bars.Vertical.Maximum = _bars.Horizontal.Maximum = 0;
		_bars.Vertical.ValueChanged = Update;
	}

	WidgetStyle ItemStyle( bool selected ) => PartStyle( "item", selected ? StyleState.Selected | StyleState.Enabled : StyleState.Enabled );

	int RowHeight => Math.Max( TextFont.Of( _box.ComputedStyle ).LineHeight, ComboBox.IconSize ) + LayoutSize.ToUnit( ItemStyle( false ).BoxSize.y );

	/// <summary>
	/// Show it under the combo box, or over it if there's no room there.
	/// </summary>
	public void Open()
	{
		var rowHeight = RowHeight;
		var rows = Math.Clamp( _box.MaxVisibleItems, 1, _box.Count );
		var area = ScreenUnits.ScreenAt( _box ).WorkArea;
		var from = _box.ScreenRect;

		var below = area.Bottom - from.Bottom;
		var above = from.Top - area.Top;
		var under = rows * rowHeight <= below || below >= above;
		rows = Math.Clamp( rows, 1, Math.Max( (int)((under ? below : above) / rowHeight), 1 ) );

		var font = TextFont.Of( _box.ComputedStyle );
		var width = 0;
		foreach ( var item in _box.Items )
			width = Math.Max( width, font.WidthOf( item.Text ) + (item.HasIcon ? ComboBox.IconSize + ComboBox.IconSpacing : 0) );

		width += LayoutSize.ToUnit( ItemStyle( false ).BoxSize.x );
		if ( rows < _box.Count ) width += _bars.Vertical.Thickness;

		var size = new Vector2( Math.Clamp( width, from.Width, area.Width ), rows * rowHeight );
		Size = size;
		Position = new Vector2( Math.Clamp( from.Left, area.Left, area.Right - size.x ), under ? from.Bottom : from.Top - size.y );

		_bars.Vertical.SingleStep = rowHeight;
		_bars.Vertical.PageStep = rows * rowHeight;
		_bars.Vertical.Maximum = (_box.Count - rows) * rowHeight;

		Visible = true;
		ShowSelected();
	}

	private protected override void ArrangeParts( bool contentsChanged ) => _bars.Arrange();

	protected override void OnClosed()
	{
		base.OnClosed();
		_box.OnListClosed();
	}

	void Select( int index )
	{
		if ( _selected == index ) return;
		_selected = index;
		Update();
	}

	void ShowSelected()
	{
		if ( _selected < 0 ) return;

		var bar = _bars.Vertical;
		var top = _selected * RowHeight;
		bar.Value = Math.Clamp( bar.Value, top + RowHeight - bar.PageStep, top );
	}

	void Pick( int index )
	{
		if ( index < 0 || index >= _box.Count || !_box.Items[index].Enabled ) return;

		Close();
		if ( _box.IsValid ) _box.SetIndex( index );
	}

	/// <summary>
	/// The item at a position, or -1.
	/// </summary>
	int ItemAt( Vector2 position )
	{
		var area = _bars.Area;
		if ( !new Rect( 0, 0, area.Width, area.Height ).IsInside( position ) ) return -1;

		var index = (int)(position.y + _bars.Vertical.Value) / RowHeight;
		return index < _box.Count ? index : -1;
	}

	protected override void OnMousePress( MouseEvent e )
	{
		e.Accepted = true;
		_pressed = e.LeftMouseButton;
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		var index = ItemAt( e.LocalPosition );
		if ( index < 0 ) return;

		ToolTip = _box.Items[index].Description;
		if ( _box.Items[index].Enabled ) Select( index );
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		e.Accepted = true;
		if ( _pressed && e.LeftMouseButton ) Pick( ItemAt( e.LocalPosition ) );
		_pressed = false;
	}

	protected override void OnMouseWheel( WheelEvent e )
	{
		_bars.Vertical.Scroll( e.AngleDelta.y );
		e.Accept();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		var page = Math.Max( _bars.Vertical.PageStep / RowHeight - 1, 1 );
		int? to = null;

		switch ( e.Key )
		{
			case KeyCode.Return or KeyCode.Enter or KeyCode.Space:
				e.Accepted = true;
				Pick( _selected );
				return;

			case KeyCode.F4:
			case KeyCode.Up or KeyCode.Down when e.HasAlt:
				e.Accepted = true;
				Close();
				return;

			case KeyCode.Up: to = _box.NextEnabled( _selected, -1 ); break;
			case KeyCode.Down: to = _box.NextEnabled( _selected, 1 ); break;
			case KeyCode.PageUp: to = _box.NextEnabled( Math.Max( _selected - page, 0 ) - 1, 1 ); break;
			case KeyCode.PageDown: to = _box.NextEnabled( Math.Min( _selected + page, _box.Count - 1 ) + 1, -1 ); break;
			case KeyCode.Home: to = _box.NextEnabled( -1, 1 ); break;
			case KeyCode.End: to = _box.NextEnabled( _box.Count, -1 ); break;
			default: to = _search.Find( _box.Items, _selected, e.Text ); break;
		}

		if ( to is null ) return;

		e.Accepted = true;
		Select( to.Value );
		ShowSelected();
	}

	protected override void OnPaint()
	{
		var font = TextFont.Of( _box.ComputedStyle );
		var area = _bars.Area;
		var rowHeight = RowHeight;
		var scroll = _bars.Vertical.Value;

		for ( var i = scroll / rowHeight; i < _box.Count; i++ )
		{
			var row = new Rect( 0, i * rowHeight - scroll, area.Width, rowHeight );
			if ( row.Top >= area.Height ) break;

			var item = _box.Items[i];
			var style = ItemStyle( i == _selected );

			if ( i == _selected )
			{
				Paint.ClearPen();
				Paint.SetBrush( style.BackgroundColor ?? Theme.SurfaceBackground );
				Paint.DrawRect( row );
			}

			var color = style.Color ?? Theme.Text;
			ComboBox.PaintItem( item, style.ContentRect( row ), font, item.Enabled ? color : color.WithAlphaMultiplied( 0.4f ) );
		}
	}
}
