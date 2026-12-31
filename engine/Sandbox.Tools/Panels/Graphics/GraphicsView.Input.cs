using Sandbox.UI;
using System;

namespace Editor;

public partial class GraphicsView
{
	// How far the mouse goes before a drag over nothing selects
	const float DragDistance = 10;

	// Has the mouse from a press on it until every button is up
	GraphicsItem _grabber;

	GraphicsItem _focusItem;

	// The one the mouse is over that wants to know, after what it's in
	readonly List<GraphicsItem> _hovered = new();

	// Everything under the mouse from front to back, as of when it last moved
	readonly List<GraphicsItem> _underMouse = new();

	// Where the items that are being dragged were
	readonly List<(GraphicsItem Item, Vector2 Position)> _dragged = new();
	readonly List<(GraphicsItem Item, Vector2 Position)> _moving = new();

	Vector2 _mouse;
	PointerState _pointer;
	Vector2 _pressedAt;
	Vector2 _leftPressedAt;
	bool _rubberBanding;
	bool _rubberBandAdds;
	Rect? _rubberBand;
	bool _handScrolling;
	bool _handScrolled;

	/// <summary>
	/// What dragging with the mouse does where no item takes it.
	/// </summary>
	public enum DragTypes
	{
		/// <summary>
		/// Nothing.
		/// </summary>
		None,

		/// <summary>
		/// Scroll the view.
		/// </summary>
		Scroll,

		/// <summary>
		/// Select the items in a rectangle.
		/// </summary>
		SelectionRect
	}

	/// <summary>
	/// What happens when the user drags the mouse. You generally want to toggle this in
	/// OnMouseDown to switch what happens with different mouse buttons.
	/// </summary>
	public DragTypes DragType { get; set; } = DragTypes.None;

	ScenePointer PointerInScene( MouseButtons button = MouseButtons.None ) => new( this, MapToScene( _mouse ), _pointer.ScreenPosition, button, _pointer.Buttons, _pointer.Modifiers );

	void SetPointer( in PointerState pointer, Vector2 position )
	{
		_pointer = pointer;
		_mouse = position;
	}

	/// <summary>
	/// An item is leaving the view.
	/// </summary>
	internal void Forget( GraphicsItem item )
	{
		if ( _grabber == item ) _grabber = null;
		if ( _focusItem == item ) _focusItem = null;
		if ( _hovered.Remove( item ) ) item.Hovered = false;
		_underMouse.Remove( item );
		_dragged.RemoveAll( x => x.Item == item );
	}

	//
	// Mouse
	//

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		SetPointer( pointer, position );

		var item = PressItems( button );
		if ( item || !IsValid ) return true;

		if ( DragType == DragTypes.SelectionRect && !_rubberBanding )
		{
			_rubberBanding = true;
			_rubberBandAdds = pointer.Modifiers.Contains( KeyboardModifiers.Ctrl );
			return true;
		}

		if ( DragType == DragTypes.Scroll && button == MouseButtons.Left )
		{
			_handScrolling = true;
			_handScrolled = false;
			return true;
		}

		return false;
	}

	private protected override bool DoubleClickBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		SetPointer( pointer, position );
		return PressItems( button );
	}

	/// <summary>
	/// Give a press to the item in front, and what's under it until one takes it. That one has the mouse from then on.
	/// </summary>
	bool PressItems( MouseButtons button )
	{
		var pointer = PointerInScene( button );
		_pressedAt = pointer.ScenePosition;
		if ( button == MouseButtons.Left ) _leftPressedAt = pointer.ScenePosition;

		// A menu can take the mouse from us, and then nobody says it was released
		if ( _pointer.Buttons == button ) _grabber = null;

		if ( _grabber is not null )
		{
			_grabber.SendPress( pointer );
			return true;
		}

		_dragged.Clear();
		UpdateHover( moved: true );

		using var under = ItemList.Get();
		under.Items.AddRange( _underMouse );

		SetItemFocus( under.Items.Find( static x => x.IsValid && x.Focusable ) );

		foreach ( var item in under.Items )
		{
			if ( !item.IsValid || item.Scene != Scene ) continue;

			_grabber = item;
			if ( item.SendPress( pointer ) )
			{
				Update();
				return true;
			}

			if ( _grabber == item ) _grabber = null;
		}

		// Nothing there. Scrolling keeps the selection, unless it turns out to be a click.
		if ( DragType != DragTypes.Scroll && !pointer.Modifiers.Contains( KeyboardModifiers.Ctrl ) ) Scene.ClearSelection();
		return false;
	}

	private protected override void MoveBase( in PointerState pointer, Vector2 position )
	{
		if ( !IsValid ) return;

		var before = _mouse;
		SetPointer( pointer, position );

		if ( _handScrolling )
		{
			var delta = position - before;
			_bars.Horizontal.Value -= (int)MathF.Round( delta.x );
			_bars.Vertical.Value -= (int)MathF.Round( delta.y );
			_handScrolled |= delta != Vector2.Zero;
			return;
		}

		UpdateRubberBand();

		if ( pointer.Buttons == MouseButtons.None ) _grabber = null;

		if ( _grabber is not null ) _grabber.SendMove( PointerInScene() );
		else if ( pointer.Buttons == MouseButtons.None ) UpdateHover( moved: true );
	}

	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		SetPointer( pointer, position );

		if ( _rubberBanding && pointer.Buttons == MouseButtons.None )
		{
			_rubberBanding = false;
			_rubberBand = null;
			Update();
		}

		if ( _handScrolling && button == MouseButtons.Left )
		{
			_handScrolling = false;
			if ( !_handScrolled ) Scene.ClearSelection();
		}

		if ( _grabber is not { } item ) return false;

		var release = PointerInScene( button );
		item.SendRelease( release, moved: release.ScenePosition != _leftPressedAt );

		if ( pointer.Buttons == MouseButtons.None )
		{
			_grabber = null;
			_dragged.Clear();
			if ( IsValid )
			{
				UpdateHover( moved: true );
				Update();
			}
		}

		return true;
	}

	private protected override bool WheelBase( Vector2 delta, in PointerState pointer, Vector2 position )
	{
		var sideways = delta.y == 0 || pointer.Modifiers.Contains( KeyboardModifiers.Alt );
		return sideways ? _bars.Horizontal.Scroll( delta.y == 0 ? delta.x : delta.y ) : _bars.Vertical.Scroll( delta.y );
	}

	private protected override void LeaveBase()
	{
		_underMouse.Clear();
		SetHovered( null, moved: false );
	}

	/// <summary>
	/// Move the selected items as far as the mouse has gone since the press on one of them.
	/// </summary>
	internal void DragItems( GraphicsItem grabbed, Vector2 mouse )
	{
		if ( _dragged.Count == 0 )
		{
			foreach ( var item in Scene.SelectedItems )
			{
				if ( item != grabbed ) _dragged.Add( (item, item.Position) );
			}

			_dragged.Add( (grabbed, grabbed.Position) );
		}

		_moving.Clear();
		_moving.AddRange( _dragged );

		for ( var i = 0; i < _moving.Count; i++ )
		{
			var (item, start) = _moving[i];

			// Moving another one can have destroyed it, or taken it out of the view
			if ( !item.IsValid || item.Scene != Scene ) continue;
			if ( !item.Movable || HasSelectedMovableParent( item ) ) continue;
			if ( item != grabbed && !item.Selected ) continue;

			var moved = item.Parent is { } parent ? parent.FromScene( mouse ) - parent.FromScene( _leftPressedAt ) : mouse - _leftPressedAt;
			item.Position = start + moved;
			item.SendMoved();
			item.Selected = true;
		}
	}

	static bool HasSelectedMovableParent( GraphicsItem item )
	{
		for ( var parent = item.Parent; parent is not null; parent = parent.Parent )
		{
			if ( parent.Movable && parent.Selected ) return true;
		}

		return false;
	}

	//
	// Hover
	//

	/// <summary>
	/// Something may have moved under the mouse while that was still.
	/// </summary>
	void RefreshHover()
	{
		if ( WidgetInput.Hovered != this || WidgetInput.Buttons != MouseButtons.None || _grabber is not null ) return;
		UpdateHover( moved: false );
	}

	void UpdateHover( bool moved )
	{
		_underMouse.Clear();
		Scene.ItemsAt( MapToScene( _mouse ), _underMouse );
		SetHovered( _underMouse.Find( static x => x.HoverEvents ), moved );
	}

	/// <summary>
	/// The mouse is over an item, and what that's in. Tell the ones it left, from the inside out, then the ones it came to,
	/// from the outside in.
	/// </summary>
	void SetHovered( GraphicsItem item, bool moved )
	{
		var pointer = PointerInScene();

		while ( _hovered.Count > 0 && !IsInOrSame( item, _hovered[^1] ) )
		{
			var old = _hovered[^1];
			_hovered.RemoveAt( _hovered.Count - 1 );
			Update();
			if ( old.HoverEvents || old.Hovered ) old.SendHoverLeave( pointer );
		}

		if ( item is null || !item.IsValid ) return;

		if ( !_hovered.Contains( item ) )
		{
			using var entered = ItemList.Get();
			for ( var x = item; x is not null && !_hovered.Contains( x ); x = x.Parent ) entered.Items.Add( x );

			for ( var i = entered.Items.Count - 1; i >= 0; i-- )
			{
				var next = entered.Items[i];
				if ( !next.IsValid || next.Scene != Scene ) break;

				_hovered.Add( next );
				Update();
				if ( next.HoverEvents ) next.SendHoverEnter( pointer );
			}

			// It's new to where the mouse is, even if the mouse was here first
			moved = true;
		}

		if ( moved && item.IsValid && _hovered.Count > 0 && _hovered[^1] == item ) item.SendHoverMove( pointer );
	}

	static bool IsInOrSame( GraphicsItem item, GraphicsItem ancestor )
	{
		for ( ; item is not null; item = item.Parent )
		{
			if ( item == ancestor ) return true;
		}

		return false;
	}

	private protected override CursorShape OwnCursor
	{
		get
		{
			if ( _handScrolling ) return CursorShape.ClosedHand;

			foreach ( var item in _underMouse )
			{
				if ( item.Cursor != CursorShape.None ) return item.Cursor;
			}

			return DragType == DragTypes.Scroll ? CursorShape.OpenHand : base.OwnCursor;
		}
	}

	GraphicsItem ToolTipItem => _underMouse.Find( static x => !string.IsNullOrEmpty( x.ToolTip ) );

	internal override string ShownToolTip => ToolTipItem?.ToolTip ?? base.ShownToolTip;

	private protected override WidgetPanel CreatePanel() => new ViewPanel( this );

	/// <summary>
	/// Shows the tooltip of the item under the mouse, or the view's own.
	/// </summary>
	sealed class ViewPanel( GraphicsView view ) : WidgetPanel( view )
	{
		GraphicsItem _shownFor;

		public override bool HasTooltip
		{
			get
			{
				// No tooltip for a moment, so it goes away and waits again as it does between widgets
				if ( _shownFor != view.ToolTipItem )
				{
					_shownFor = view.ToolTipItem;
					return false;
				}

				return base.HasTooltip;
			}
		}
	}

	//
	// Selecting with a rubber band
	//

	void UpdateRubberBand()
	{
		if ( !_rubberBanding ) return;

		if ( _pointer.Buttons == MouseButtons.None || DragType != DragTypes.SelectionRect )
		{
			_rubberBanding = false;
			_rubberBand = null;
			Update();
			return;
		}

		// It starts where it did in the scene, wherever that has scrolled to
		var start = FromScene( _pressedAt );
		var delta = _mouse - start;
		if ( _rubberBand is null && MathF.Abs( delta.x ) + MathF.Abs( delta.y ) < DragDistance ) return;

		var rect = Rect.FromPoints( start, _mouse );
		_rubberBand = rect;
		SelectInView( rect, _rubberBandAdds );
		Update();
	}

	void PaintRubberBand()
	{
		if ( _rubberBand is not { } rect ) return;

		Paint.SetPen( Theme.Primary, 1 );
		Paint.SetBrush( Theme.Primary.WithAlpha( 0.15f ) );
		Paint.DrawRect( rect );
	}

	//
	// Keyboard
	//

	void SetItemFocus( GraphicsItem item )
	{
		if ( _focusItem == item ) return;
		_focusItem = item;
		Update();
	}

	internal void ClearItemFocus( GraphicsItem item )
	{
		if ( _focusItem == item ) SetItemFocus( null );
	}

	private protected override bool KeyBase( in KeyPress press, bool down )
	{
		for ( var item = _focusItem; item is not null; item = item.Parent )
		{
			if ( item.SendKey( press, down ) ) return true;
		}

		if ( !down || !IsValid ) return false;

		switch ( press.Key )
		{
			case KeyCode.Left: _bars.Horizontal.Value -= _bars.Horizontal.SingleStep; return true;
			case KeyCode.Right: _bars.Horizontal.Value += _bars.Horizontal.SingleStep; return true;
			case KeyCode.Up: _bars.Vertical.Value -= _bars.Vertical.SingleStep; return true;
			case KeyCode.Down: _bars.Vertical.Value += _bars.Vertical.SingleStep; return true;
			case KeyCode.PageUp: _bars.Vertical.Value -= _bars.Vertical.PageStep; return true;
			case KeyCode.PageDown: _bars.Vertical.Value += _bars.Vertical.PageStep; return true;
		}

		return false;
	}
}
