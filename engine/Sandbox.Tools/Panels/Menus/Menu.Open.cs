using System;

namespace Editor;

//
// Opening and closing, and what the mouse and keyboard do while menus are open. Menus open from each other in a chain,
// and the mouse can be over any of them, so it's followed by where it is on the screen rather than by what it's over.
//
partial class Menu
{
	/// <summary>
	/// How long the mouse is on an item before its menu opens, in seconds.
	/// </summary>
	internal static float SubmenuDelay { get; set; } = 0.2f;

	/// <summary>
	/// How long the mouse can take to cross other items on its way to an open submenu, in seconds.
	/// </summary>
	const float CrossingTime = 0.4f;

	// The display it was opened on
	ScreenInfo _screen;

	Option _current;

	Menu _openSubmenu;
	Menu _openedFrom;
	MenuBar _openedFromBar;

	// Nothing happens until the mouse moves, as it may well open right under it
	static Vector2 _lastPointer;

	// The button that opened the menu hasn't come up yet: if it does over an option, that's chosen
	static bool _dragging;

	RealTimeUntil _submenuOpens;
	bool _submenuPending;

	RealTimeUntil _crossingEnds;
	bool _crossing;

	/// <summary>
	/// The press that closed it, so that it isn't also what opens it again.
	/// </summary>
	internal int ClosedByPress { get; private set; } = -1;

	/// <summary>
	/// Open this menu at a position on the screen.
	/// </summary>
	/// <param name="position">Where its top left corner goes, or as near as keeps it on the screen.</param>
	/// <param name="modal">Don't return until it has closed. The rest of the editor's windows carry on meanwhile.</param>
	public void OpenAt( Vector2 position, bool modal = true )
	{
		if ( !IsValid ) return;

		Popup( position );
		if ( modal ) NestedLoop.RunWhile( () => Visible );
	}

	/// <summary>
	/// Open this menu at the mouse cursor position
	/// </summary>
	public void OpenAtCursor( bool modal = false )
	{
		OpenAt( Application.CursorPosition, modal );
	}

	/// <summary>
	/// Open it for a menu bar, under one of its items.
	/// </summary>
	internal void OpenFrom( MenuBar bar, Rect item, bool pressed )
	{
		Popup( item.BottomLeft, item );
		if ( !Visible ) return;

		_openedFromBar = bar;
		_dragging = pressed;
	}

	/// <summary>
	/// Open it. If there's no room under what it's for, it goes on the other side of that.
	/// </summary>
	void Popup( Vector2 position, Rect? under = null )
	{
		Prepare( position );
		if ( !IsValid ) return;

		if ( under is { } rect && position.y + Height > _screen.WorkArea.Bottom && rect.Top - Height >= _screen.WorkArea.Top )
			position.y = rect.Top - Height;

		Appear( position );
	}

	void Prepare( Vector2 position )
	{
		Guard.Run( this, static x => x.OnAboutToShow() );
		if ( !IsValid ) return;

		_screen = ScreenUnits.ScreenContaining( position ) ?? ScreenUnits.Screens[0];
		_measured = false;
		_current = null;
		_lastPointer = WidgetInput.ScreenPosition;
		Polish();
		AdjustSize();
	}

	// Going along a menu bar, or from one submenu to the next, only the first one fades in
	static RealTimeSince _sinceClosed = 10;

	void Appear( Vector2 position )
	{
		FadesIn = _sinceClosed > 0.1f;
		Position = KeepOnScreen( position );
		Visible = true;
	}

	Vector2 KeepOnScreen( Vector2 position )
	{
		var area = (_screen ?? ScreenUnits.ScreenAt( this )).WorkArea;

		return new Vector2(
			MathF.Max( area.Left, MathF.Min( position.x, area.Right - Width ) ),
			MathF.Max( area.Top, MathF.Min( position.y, area.Bottom - Height ) ) );
	}

	protected override void OnVisibilityChanged( bool visible )
	{
		base.OnVisibilityChanged( visible );
		if ( visible ) return;

		_sinceClosed = 0;
		CloseSubmenu();
		SetCurrent( null );

		ClosedByPress = WidgetInput.PressCount;
		_submenuPending = _crossing = _dragging = false;

		if ( _openedFrom is { } menu && menu._openSubmenu == this ) menu._openSubmenu = null;
		_openedFrom = null;

		var bar = _openedFromBar;
		_openedFromBar = null;
		bar?.OnMenuClosed( this );

		Guard.Run( this, static x => x.OnAboutToHide() );
	}

	//
	// Submenus
	//

	void OpenSubmenu( Option item, bool selectFirst )
	{
		_submenuPending = false;
		if ( item?.Submenu is not { IsValid: true } menu || !item.Enabled ) return;

		if ( _openSubmenu != menu )
		{
			CloseSubmenu();

			var rect = RectOf( item );
			var right = ToScreen( new Vector2( Width, rect.Top ) );

			menu.Prepare( right );
			if ( !menu.IsValid || !Visible ) return;

			// It's this menu's screen, however near the edge that is
			menu._screen = _screen;

			// Its first item is beside the one it's for
			var position = right - new Vector2( 0, menu.Edges().TopLeft.y );
			if ( _screen is not null && position.x + menu.Width > _screen.WorkArea.Right ) position.x = MathF.Max( ScreenRect.Left - menu.Width, _screen.WorkArea.Left );

			_openSubmenu = menu;
			menu._openedFrom = this;
			menu.Appear( position );
		}

		if ( selectFirst ) menu.SelectNext( null, 1 );
	}

	void CloseSubmenu()
	{
		_crossing = false;

		if ( _openSubmenu is not { } menu ) return;
		_openSubmenu = null;
		menu.Visible = false;
	}

	/// <summary>
	/// The menu the rest of the open ones were opened from.
	/// </summary>
	Menu FirstOpen => _openedFrom?.FirstOpen ?? this;

	/// <summary>
	/// Close every open menu this one is part of, the last one first.
	/// </summary>
	void CloseAll()
	{
		var first = FirstOpen;
		first.CloseSubmenu();
		first.Dismiss();
	}

	/// <summary>
	/// One that's beside a text box while you type is only hidden, as the text box shows the same one again.
	/// </summary>
	void Dismiss()
	{
		if ( IsTooltip ) Visible = false;
		else Close();
	}

	/// <summary>
	/// Whether a press there is on the item this was opened from, which leaves it open.
	/// </summary>
	internal bool IsOpenedFrom( Vector2 screenPosition )
		=> _openedFrom is { } menu && menu.RectOf( _item ).IsInside( menu.FromScreen( screenPosition ) );

	//
	// Choosing
	//

	void SetCurrent( Option item )
	{
		if ( _current == item ) return;

		var hadTip = _current is { IsValid: true, StatusTip.Length: > 0 };
		_current = item;
		DrawnBy?.RestartTooltip();

		if ( item is { StatusTip.Length: > 0 } ) ShowStatusTip( item.StatusTip );
		else if ( hadTip ) ShowStatusTip( "" );

		Update();
	}

	void SelectNext( Option from, int direction )
	{
		var start = from is null ? (direction > 0 ? -1 : _items.Count) : _items.IndexOf( from );

		for ( var i = 1; i <= _items.Count; i++ )
		{
			var index = (start + i * direction) % _items.Count;
			if ( index < 0 ) index += _items.Count;

			var item = _items[index];
			if ( item.IsSeparator || item.Hosted is not null || !item.Enabled ) continue;

			SetCurrent( item );
			return;
		}
	}

	internal void SelectFirst() => SelectNext( null, 1 );

	/// <summary>
	/// Choose an item: it opens its menu, or the menus close and it's triggered.
	/// </summary>
	void Choose( Option item )
	{
		if ( item is null || !item.Enabled ) return;

		if ( item.Submenu is not null )
		{
			OpenSubmenu( item, false );
			return;
		}

		using var _ = PostedEvents.Dispatch();
		CloseAll();
		item.Trigger();
	}

	//
	// Mouse
	//

	/// <summary>
	/// The mouse moved, over a menu or anywhere else.
	/// </summary>
	internal static void PointerMoved( Vector2 screenPosition )
	{
		if ( WidgetInput.ActivePopup is not Menu active || screenPosition == _lastPointer ) return;

		var from = _lastPointer;
		_lastPointer = screenPosition;

		if ( active.OpenMenuAt( screenPosition ) is { } menu )
		{
			menu.PointAt( menu.ItemAt( menu.FromScreen( screenPosition ) ), from, screenPosition );

			// What leads to the menu it's in is what's selected in the others
			for ( ; menu._openedFrom is { } parent; menu = parent )
			{
				parent.SetCurrent( menu._item );
				parent._crossing = parent._submenuPending = false;
			}

			return;
		}

		if ( active._openSubmenu is null ) active.SetCurrent( null );
		active.FirstOpen._openedFromBar?.PointAt( screenPosition );
	}

	/// <summary>
	/// The open menu that covers a position, of this one and those it was opened from.
	/// </summary>
	Menu OpenMenuAt( Vector2 screenPosition )
	{
		for ( var menu = this; menu is not null; menu = menu._openedFrom )
		{
			if ( menu.ScreenRect.IsInside( screenPosition ) ) return menu;
		}

		return null;
	}

	void PointAt( Option item, Vector2 from, Vector2 to )
	{
		if ( _openSubmenu is { } open )
		{
			if ( item?.Submenu == open )
			{
				_crossing = false;
				return;
			}

			// The way to a submenu often goes over other items, and it shouldn't close for that
			if ( IsHeadedFor( open.ScreenRect, from, to ) )
			{
				if ( !_crossing ) _crossingEnds = CrossingTime;
				_crossing = true;
				return;
			}

			CloseSubmenu();
		}

		if ( _current == item ) return;

		SetCurrent( item );
		_submenuPending = item?.Submenu is not null;
		_submenuOpens = SubmenuDelay;
	}

	/// <summary>
	/// Whether going on from one position through another gets to the near side of a rectangle.
	/// </summary>
	static bool IsHeadedFor( Rect rect, Vector2 from, Vector2 to )
	{
		var side = rect.Left >= to.x ? rect.Left : rect.Right;
		var step = to - from;

		if ( MathF.Abs( step.x ) < 0.01f || MathF.Sign( step.x ) != MathF.Sign( side - to.x ) ) return false;

		var y = to.y + step.y / step.x * (side - to.x);
		return y >= rect.Top - 20 && y <= rect.Bottom + 20;
	}

	protected override void OnMousePress( MouseEvent e )
	{
		base.OnMousePress( e );
		if ( HasOwnLayout ) return;

		_dragging = false;
		var item = ItemAt( e.LocalPosition );
		if ( item is { Hosted: null, Submenu: not null } )
		{
			SetCurrent( item );
			OpenSubmenu( item, false );
		}

		e.Accepted = true;
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		base.OnMouseReleased( e );
		if ( HasOwnLayout || e.Accepted ) return;

		e.Accepted = true;
		ReleasedAt( e.ScreenPosition );
	}

	/// <summary>
	/// A button came up that wasn't pressed on any widget that's still waiting for it.
	/// </summary>
	internal static void PointerReleased( Vector2 screenPosition )
	{
		if ( !_dragging ) return;
		_dragging = false;

		if ( WidgetInput.ActivePopup is Menu menu ) menu.ReleasedAt( screenPosition );
	}

	void ReleasedAt( Vector2 screenPosition )
	{
		if ( OpenMenuAt( screenPosition ) is not { } menu ) return;
		menu.Choose( menu.ItemAt( menu.FromScreen( screenPosition ) ) );
	}

	/// <summary>
	/// Once a frame: open and close submenus the mouse has been waiting on.
	/// </summary>
	internal static void Tick( Menu active )
	{
		for ( var menu = active; menu is not null; menu = menu._openedFrom )
		{
			if ( menu._submenuPending && menu._submenuOpens )
			{
				menu.OpenSubmenu( menu._current, false );
				return;
			}

			if ( !menu._crossing || !menu._crossingEnds ) continue;

			// It stopped on the way
			menu.CloseSubmenu();
			menu.PointAt( menu.ItemAt( menu.FromScreen( _lastPointer ) ), _lastPointer, _lastPointer );
			return;
		}
	}

	//
	// Keyboard
	//

	/// <summary>
	/// Whether a key is for the open menu, rather than a shortcut. Those have Ctrl or Alt, or are function keys. One with
	/// its own layout can have a text box in it, which edits with Ctrl too.
	/// </summary>
	internal bool Uses( in KeyPress press )
	{
		if ( press.Key is >= KeyCode.F1 and <= KeyCode.F24 ) return false;
		return HasOwnLayout || (press.Modifiers & (KeyboardModifiers.Ctrl | KeyboardModifiers.Alt)) == 0;
	}

	/// <summary>
	/// Close the menus that are open, for something that happens without them.
	/// </summary>
	internal static void CloseOpen()
	{
		if ( WidgetInput.ActivePopup is Menu menu ) menu.CloseAll();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		if ( HasOwnLayout )
		{
			base.OnKeyPress( e );
			return;
		}

		e.Accepted = true;

		switch ( e.Key )
		{
			case KeyCode.Up:
			case KeyCode.Backtab:
				SelectNext( _current, -1 );
				return;

			case KeyCode.Down:
			case KeyCode.Tab:
				SelectNext( _current, 1 );
				return;

			case KeyCode.Home:
			case KeyCode.PageUp:
				SelectNext( null, 1 );
				return;

			case KeyCode.End:
			case KeyCode.PageDown:
				SelectNext( null, -1 );
				return;

			case KeyCode.Left:
				if ( _openedFrom is not null ) Visible = false;
				else _openedFromBar?.OpenNext( -1 );
				return;

			case KeyCode.Right:
				if ( _current is { Submenu: not null, Enabled: true } ) OpenSubmenu( _current, true );
				else FirstOpen._openedFromBar?.OpenNext( 1 );
				return;

			case KeyCode.Escape:
				Dismiss();
				return;

			case KeyCode.Return:
			case KeyCode.Enter:
			case KeyCode.Space:
				if ( _current?.Submenu is not null ) OpenSubmenu( _current, true );
				else Choose( _current );
				return;
		}

		if ( e.Text.Length != 1 || !char.IsLetterOrDigit( e.Text[0] ) )
		{
			e.Accepted = false;
			base.OnKeyPress( e );
			return;
		}

		ChooseLetter( char.ToUpperInvariant( e.Text[0] ) );
	}

	/// <summary>
	/// A letter chooses what has it for a mnemonic. Without one it goes to the next item that starts with it.
	/// </summary>
	void ChooseLetter( char letter )
	{
		foreach ( var item in _items )
		{
			if ( item.Mnemonic != letter || !item.Enabled ) continue;

			SetCurrent( item );
			if ( item.Submenu is not null ) OpenSubmenu( item, true );
			else Choose( item );
			return;
		}

		var start = _current is null ? -1 : _items.IndexOf( _current );

		for ( var i = 1; i <= _items.Count; i++ )
		{
			var item = _items[(start + i) % _items.Count];
			if ( !item.Enabled || item.Hosted is not null || item.Label.Length == 0 || char.ToUpperInvariant( item.Label[0] ) != letter ) continue;

			SetCurrent( item );
			return;
		}
	}

	//
	// Tooltips
	//

	internal override string ShownToolTip
	{
		get
		{
			if ( HasOwnLayout || _items.Count == 0 ) return ToolTip;
			return ToolTipsVisible && _current is { IsSeparator: false, Hosted: null } item ? item.DescribeWithKeys( item.ToolTip ) : null;
		}
	}
}
