using System;
using Feature = Editor.DockManager.DockWidgetFeature;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// Along the top of a dock area: a tab for each open dock. Dragging the part with no tabs moves them all.
/// A pinned dock has its name there instead.
/// </summary>
internal sealed class DockTitleBar : Widget
{
	public const int TitleHeight = 28;

	const int ButtonSize = 20;
	const int ButtonSpacing = 2;

	readonly DockAreaWidget _area;
	readonly TabStrip _strip;
	readonly DockButton _list;
	readonly DockButton _unpin;
	readonly DockButton _minimize;

	Vector2? _pressed;

	// What the dock on top has here, and who to give it back to
	Widget _beside;
	IDockContent _besideOwner;

	public DockTitleBar( DockAreaWidget area ) : base( area )
	{
		_area = area;
		ArrangesItself = true;

		_strip = new TabStrip( this );
		_list = new DockButton( "tabs_menu_button", 10, OpenList ) { Parent = this, ToolTip = "List All Tabs", Visible = false };

		if ( area.Pinned is null ) return;

		_strip.Visible = false;
		_unpin = new DockButton( "maximize_button", 10, Unpin ) { Parent = this, ToolTip = "Unpin (Dock)" };
		_minimize = new DockButton( "minimize_button", 10, Minimize ) { Parent = this, ToolTip = "Minimize" };
	}

	public DockAreaWidget Area => _area;

	public IReadOnlyList<DockTab> Tabs => _strip.Tabs;

	/// <summary>
	/// Where the tabs are, on screen.
	/// </summary>
	public Rect TabsRect => _strip.ScreenRect;

	/// <summary>
	/// Docks came, went, opened, closed or changed names.
	/// </summary>
	public void OnTabsChanged()
	{
		_strip.OnTabsChanged();
		RefreshBeside();
		RequestLayout();
		Update();
	}

	public void OnCurrentChanged()
	{
		_strip.OnCurrentChanged();
		RefreshBeside();
		Update();
	}

	/// <summary>
	/// Have what the dock on top puts beside the tabs, if it does.
	/// </summary>
	public void RefreshBeside()
	{
		var owner = !Hidden && _area.Current is { IsClosed: false } current ? current.Widget as IDockContent : null;
		var wanted = owner?.TabRowWidget;
		if ( wanted is not { IsValid: true } ) wanted = null;
		if ( _beside == wanted && (wanted is null || wanted.Parent == this) ) return;

		// It may have gone to another row already
		var old = _beside is { IsValid: true } && _beside.Parent == this && _besideOwner is Widget { IsValid: true } ? _besideOwner : null;

		_beside = wanted;
		_besideOwner = owner;
		old?.TakeTabRowWidget();

		if ( wanted is not null )
		{
			wanted.Parent = this;
			wanted.Visible = true;
		}

		RequestLayout();
	}

	/// <summary>
	/// Which place in <see cref="DockAreaWidget.Docks"/> a tab dropped here goes in.
	/// </summary>
	public int IndexAt( Vector2 screenPosition )
	{
		var x = _strip.FromScreen( screenPosition ).x;

		foreach ( var tab in _strip.Tabs )
		{
			if ( !tab.Dock.IsClosed && x < tab.Position.x + tab.Width ) return IndexOf( tab.Dock );
		}

		return _area.Docks.Count;
	}

	int IndexOf( DockWidget dock )
	{
		for ( var i = 0; i < _area.Docks.Count; i++ )
		{
			if ( _area.Docks[i] == dock ) return i;
		}

		return -1;
	}

	void OpenList()
	{
		var menu = new DockMenu();
		foreach ( var dock in _area.Docks )
		{
			if ( !dock.IsClosed ) menu.Add( dock.WindowTitle, dock.SetAsCurrentTab );
		}

		menu.Open( this, _list.ToScreen( new Vector2( 0, _list.Height ) ) );
	}

	void Unpin() => _area.Manager.Unpin( _area.Pinned );
	void Minimize() => _area.Container.Expand( null );

	private protected override void ArrangeParts( bool contentsChanged )
	{
		var right = Geometry.Width - ButtonSpacing;
		if ( _minimize is not null ) Place( _minimize, ref right );
		if ( _unpin is not null ) Place( _unpin, ref right );

		if ( _beside is { IsValid: true } beside && beside.Parent == this )
		{
			var size = WidgetItem.LeastSize( beside ).AtLeast( beside.QuerySizeHint() );
			right -= size.Width;
			beside.SetGeometry( new LayoutRect( right, (Geometry.Height - size.Height) / 2, size.Width, size.Height ) );
		}

		var width = _strip.TabsWidth;
		var room = _beside is null ? Geometry.Width : Math.Max( right, 0 );
		var overflows = !_strip.Hidden && width > room;
		if ( _list.Hidden == overflows ) _list.Visible = overflows;
		if ( overflows ) Place( _list, ref right );

		_strip.SetGeometry( new LayoutRect( 0, 0, Math.Min( width, overflows ? Math.Max( right, 0 ) : room ), Geometry.Height ) );
	}

	void Place( Widget button, ref int right )
	{
		right -= ButtonSize;
		button.SetGeometry( new LayoutRect( right, (Geometry.Height - ButtonSize) / 2, ButtonSize, ButtonSize ) );
		right -= ButtonSpacing;
	}

	//
	// The mouse, where there are no tabs
	//

	protected override void OnMousePress( MouseEvent e )
	{
		e.Accepted = true;
		if ( e.LeftMouseButton ) _pressed = e.ScreenPosition;
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		if ( _pressed is not { } pressed ) return;

		if ( DockDrag.Current is { } drag )
		{
			drag.Move( e.ScreenPosition );
			return;
		}

		if ( (e.ScreenPosition - pressed).Length < DockDrag.StartDistance ) return;
		if ( !_area.Has( Feature.Floatable ) && !_area.Has( Feature.Movable ) ) return;
		if ( _area.Container.Floating is not null && _area.IsOnlyArea ) return;

		DockDrag.Start( _area, pressed - ScreenPosition );
		DockDrag.Current?.Move( e.ScreenPosition );
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		e.Accepted = true;
		if ( !e.LeftMouseButton || _pressed is null ) return;

		_pressed = null;
		DockDrag.Current?.Drop( e.ScreenPosition );
	}

	internal override void OnMouseLost()
	{
		_pressed = null;
		DockDrag.Current?.Cancel();
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		e.Accepted = true;
		CreateMenu().Open( this, e.ScreenPosition );
	}

	public DockMenu CreateMenu()
	{
		var menu = new DockMenu();
		var closable = _area.Has( Feature.Closable );
		var pinnable = _area.Has( Feature.Pinnable );

		if ( _area.Pinned is { } pinned )
		{
			menu.Add( "Detach", _area.Float, _area.Has( Feature.Floatable ) );
			menu.Add( "Unpin (Dock)", Unpin, pinnable );
			menu.AddSeparator();
			menu.Add( "Minimize", Minimize );
			menu.Add( "Close", pinned.Dock.CloseDockWidget, closable );
			return menu;
		}

		var alone = _area.IsOnlyArea;
		if ( !alone )
		{
			menu.Add( "Detach Group", _area.Float, _area.Has( Feature.Floatable ) );
			menu.Add( "Pin Group", () => _area.PinDocks( _area.NearestSide ), pinnable );
			menu.Add( "Pin Group To...", PinMenu( _area.PinDocks ), pinnable );
			menu.AddSeparator();
		}

		menu.Add( "Close Group", _area.CloseDocks, closable );
		if ( !alone ) menu.Add( "Close Other Groups", _area.CloseOtherAreas );
		return menu;
	}

	public static DockMenu PinMenu( Action<Side> pin )
	{
		var menu = new DockMenu();
		menu.Add( "Top", () => pin( Side.TopAutoHideArea ) );
		menu.Add( "Left", () => pin( Side.LeftAutoHideArea ) );
		menu.Add( "Right", () => pin( Side.RightAutoHideArea ) );
		menu.Add( "Bottom", () => pin( Side.BottomAutoHideArea ) );
		return menu;
	}

	protected override void OnPaint()
	{
		var pinned = _area.Pinned;

		Paint.ClearPen();
		Paint.SetBrush( pinned is null ? Theme.WindowBackground : Theme.TabBarBackground );
		Paint.DrawRect( LocalRect );

		if ( pinned is null ) return;

		Paint.SetPen( Theme.Text );
		Paint.SetDefaultFont( weight: 500 );
		Paint.DrawText( LocalRect.Shrink( 4, 0, (ButtonSize + ButtonSpacing) * 2, 0 ), pinned.Dock.WindowTitle, TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	/// <summary>
	/// The tabs, side by side. What doesn't fit is scrolled to with the wheel.
	/// </summary>
	sealed class TabStrip : Widget
	{
		readonly DockTitleBar _bar;
		readonly List<DockTab> _tabs = new();
		int _scroll;
		bool _showCurrent;

		public TabStrip( DockTitleBar bar ) : base( bar )
		{
			_bar = bar;
			ArrangesItself = true;
		}

		public IReadOnlyList<DockTab> Tabs => _tabs;

		public int TabsWidth => _tabs.Sum( static x => x.Dock.IsClosed ? 0 : x.WantedWidth );

		public void OnTabsChanged()
		{
			var docks = _bar._area.Docks;

			for ( var i = _tabs.Count - 1; i >= 0; i-- )
			{
				if ( docks.Contains( _tabs[i].Dock ) ) continue;
				_tabs[i].Destroy();
				_tabs.RemoveAt( i );
			}

			for ( var i = 0; i < docks.Count; i++ )
			{
				var index = _tabs.FindIndex( x => x.Dock == docks[i] );
				var tab = index >= 0 ? _tabs[index] : new DockTab( docks[i], _bar, this );
				if ( index >= 0 ) _tabs.RemoveAt( index );
				_tabs.Insert( i, tab );
				tab.OnDockChanged();
			}

			ArrangeParts( true );
		}

		public void OnCurrentChanged()
		{
			_showCurrent = true;
			foreach ( var tab in _tabs ) tab.Update();
			ArrangeParts( false );
		}

		private protected override void ArrangeParts( bool contentsChanged )
		{
			var position = 0;
			var current = new LayoutRect();

			foreach ( var tab in _tabs )
			{
				var open = !tab.Dock.IsClosed;
				if ( tab.Hidden == open ) tab.Visible = open;
				if ( !open ) continue;

				var width = tab.WantedWidth;
				if ( tab.IsCurrent ) current = new LayoutRect( position, 0, width, 0 );
				tab.Place = position;
				position += width;
			}

			if ( _showCurrent && Geometry.Width > 0 )
			{
				_scroll = Math.Max( Math.Min( _scroll, current.X ), current.X + current.Width - Geometry.Width );
				_showCurrent = !Visible;
			}

			_scroll = Math.Clamp( _scroll, 0, Math.Max( position - Geometry.Width, 0 ) );

			foreach ( var tab in _tabs )
			{
				if ( !tab.IsMoving ) tab.SetGeometry( new LayoutRect( tab.Place - _scroll, 0, tab.WantedWidth, Geometry.Height ) );
			}
		}

		protected override void OnMouseWheel( WheelEvent e )
		{
			_scroll -= (int)(e.Delta / 120.0f * 40);
			ArrangeParts( false );
			e.Accept();
		}
	}
}
