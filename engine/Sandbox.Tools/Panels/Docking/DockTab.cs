using System;
using Feature = Editor.DockManager.DockWidgetFeature;

namespace Editor;

/// <summary>
/// A dock's tab. Dragged along the others it changes places with them; dragged away from them it takes its dock with it.
/// </summary>
internal sealed class DockTab : Widget
{
	const int IconSize = 16;
	const int CloseSize = 8;

	// Around what's in it, from the left: the space before the icon, after it, before the button and after that
	const int Start = 10;
	const int AfterIcon = 5;
	const int BeforeClose = 7;
	const int End = 8;

	/// <summary>
	/// The heading font has more space under its letters than over them, so they're only in the middle this much further down.
	/// </summary>
	public const int TextDrop = 1;

	readonly DockTitleBar _bar;
	readonly DockButton _close;

	Vector2? _pressed;
	Vector2 _pressedScreen;

	public DockTab( DockWidget dock, DockTitleBar bar, Widget parent ) : base( parent )
	{
		Dock = dock;
		_bar = bar;
		ArrangesItself = true;
		_close = new DockButton( "close_button", CloseSize, Close, "close_button_dim" ) { Parent = this, ToolTip = "Close Tab" };
	}

	public DockWidget Dock { get; }
	DockAreaWidget Area => _bar.Area;

	/// <summary>
	/// Its dock is the one on top.
	/// </summary>
	public bool IsCurrent => Area.Current == Dock;

	/// <summary>
	/// It's being dragged along the others.
	/// </summary>
	public bool IsMoving { get; private set; }

	/// <summary>
	/// Where it goes when it isn't being dragged.
	/// </summary>
	public int Place { get; set; }

	/// <summary>
	/// How wide it is, to fit all its text.
	/// </summary>
	public int WantedWidth { get; private set; }

	static void SetFont() => Paint.SetHeadingFont( 11, 500, sizeInPixels: true );

	bool HasIcon => !string.IsNullOrEmpty( Dock.Icon );

	public void OnDockChanged()
	{
		SetFont();
		var text = (int)MathF.Ceiling( Paint.MeasureText( Dock.WindowTitle ).x );
		var closable = Dock.Has( Feature.Closable );

		WantedWidth = Start + (HasIcon ? IconSize + AfterIcon : 0) + text + (closable ? BeforeClose + CloseSize : 0) + End;
		ToolTip = Dock.TabTooltip ?? "";
		_close.Visible = closable;
		Update();
	}

	private protected override void ArrangeParts( bool contentsChanged )
	{
		// The button's easier to hit than its picture is
		const int spare = 3;
		var size = CloseSize + spare * 2;
		_close.SetGeometry( new LayoutRect( Geometry.Width - End - CloseSize - spare, (Geometry.Height - size) / 2 + 1, size, size ) );
	}

	public override void Close()
	{
		if ( Dock.Has( Feature.Closable ) ) Dock.CloseDockWidget();
	}

	//
	// Mouse
	//

	protected override void OnMouseEnter()
	{
		base.OnMouseEnter();
		Update();
	}

	protected override void OnMouseLeave()
	{
		base.OnMouseLeave();
		Update();
	}

	protected override void OnMousePress( MouseEvent e )
	{
		e.Accepted = true;
		if ( !e.LeftMouseButton ) return;

		_pressed = e.LocalPosition;
		_pressedScreen = e.ScreenPosition;
		Dock.SetAsCurrentTab();
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		if ( _pressed is not { } pressed ) return;

		if ( DockDrag.Current is { } drag )
		{
			drag.Move( e.ScreenPosition );
			return;
		}

		var moved = e.ScreenPosition - _pressedScreen;
		var tabs = _bar.TabsRect;

		var left = MathF.Abs( moved.y ) >= DockDrag.StartDistance
			|| (moved.Length >= DockDrag.StartDistance && (e.ScreenPosition.x < tabs.Left || e.ScreenPosition.x > tabs.Right));

		if ( left && CanLeave )
		{
			StopMoving();
			DockDrag.Start( Dock, pressed );
			DockDrag.Current?.Move( e.ScreenPosition );
			return;
		}

		if ( !IsMoving && (MathF.Abs( moved.x ) < DockDrag.StartDistance || Area.OpenCount < 2 || !Dock.Has( Feature.Movable )) ) return;

		if ( !IsMoving )
		{
			IsMoving = true;
			Raise();
		}

		var x = Parent.FromScreen( e.ScreenPosition ).x - pressed.x;
		Position = new Vector2( Math.Clamp( x, 0, MathF.Max( Parent.Width - Width, 0 ) ), 0 );
	}

	/// <summary>
	/// Dragging away the only dock in a window would do nothing but make another one just like it.
	/// </summary>
	bool CanLeave => (Dock.Has( Feature.Floatable ) || Dock.Has( Feature.Movable )) && !Dock.IsFloating;

	protected override void OnMouseReleased( MouseEvent e )
	{
		e.Accepted = true;

		if ( e.MiddleMouseButton )
		{
			if ( LocalRect.IsInside( e.LocalPosition ) ) Close();
			return;
		}

		if ( !e.LeftMouseButton || _pressed is null ) return;
		_pressed = null;

		if ( DockDrag.Current is { } drag )
		{
			drag.Drop( e.ScreenPosition );
			return;
		}

		if ( !IsMoving ) return;

		var index = MovedTo( Parent.FromScreen( e.ScreenPosition ).x );
		StopMoving();
		Area.Move( Dock, index );
	}

	/// <summary>
	/// The place among the docks of the tab that's at a position, not counting this one.
	/// </summary>
	int MovedTo( float x )
	{
		var index = 0;

		for ( var i = 0; i < _bar.Tabs.Count; i++ )
		{
			var tab = _bar.Tabs[i];
			if ( !tab.Dock.IsClosed && x >= tab.PlaceOnBar ) index = i;
		}

		return index;
	}

	/// <summary>
	/// Its place on the bar as it's scrolled now.
	/// </summary>
	float PlaceOnBar
	{
		get
		{
			foreach ( var tab in _bar.Tabs )
			{
				if ( !tab.IsMoving && !tab.Dock.IsClosed ) return Place + tab.Position.x - tab.Place;
			}

			return Place;
		}
	}

	void StopMoving()
	{
		if ( !IsMoving ) return;
		IsMoving = false;
		_bar.OnTabsChanged();
	}

	internal override void OnMouseLost()
	{
		_pressed = null;
		StopMoving();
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

		if ( !Dock.IsFloating )
		{
			var pinnable = Dock.Has( Feature.Pinnable );
			menu.Add( "Detach", Dock.Float, Dock.Has( Feature.Floatable ) );
			menu.Add( "Pin", () => Dock.Pin( Area.NearestSide ), pinnable );
			menu.Add( "Pin To...", DockTitleBar.PinMenu( Dock.Pin ), pinnable );
			menu.AddSeparator();
		}

		menu.Add( "Close", Close, Dock.Has( Feature.Closable ) );

		var docks = Area.Docks;
		var index = docks.TakeWhile( x => x != Dock ).Count();

		if ( Area.OpenCount > 1 ) menu.Add( "Close Others", () => Area.Manager.Close( docks.Where( x => x != Dock ) ) );
		AddClose( menu, "Close Tabs to the Left", docks.Take( index ) );
		AddClose( menu, "Close Tabs to the Right", docks.Skip( index + 1 ) );
		return menu;
	}

	/// <summary>
	/// Only offer to close tabs when there's one that can be.
	/// </summary>
	void AddClose( DockMenu menu, string name, IEnumerable<DockWidget> docks )
	{
		var closable = docks.Where( static x => !x.IsClosed && x.Has( Feature.Closable ) ).ToArray();
		if ( closable.Length > 0 ) menu.Add( name, () => Area.Manager.Close( closable ) );
	}

	//
	// Painting
	//

	protected override void OnPaint()
	{
		var current = IsCurrent;
		var hover = Paint.HoverAmount;
		var radius = Theme.ControlRadius;

		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( current ? Theme.TabBackground : Color.Lerp( Theme.TabInactiveBackground, Theme.SurfaceBackground, hover ) );
		Paint.DrawRect( LocalRect, radius );
		Paint.DrawRect( LocalRect.Shrink( 0, radius, 0, 0 ) );

		var color = current ? Theme.Text : Color.Lerp( Theme.TextLight, Theme.Text, hover );

		// The icon of the one being used lights up
		var inUse = Paint.Fade( Paint.FadeSlot.Active, current && Dock == DockWidget.InUse );
		DrawTitle( LocalRect, Dock, color, Color.Lerp( color, Theme.Blue, inUse ), TextFlag.DontClip );
	}

	/// <summary>
	/// Draw a dock's icon and name where they go in a tab. A pinned dock's title bar has them in the same place.
	/// </summary>
	public static void DrawTitle( Rect rect, DockWidget dock, Color color, Color iconColor, TextFlag flags = default )
	{
		rect.Left += Start;

		if ( !string.IsNullOrEmpty( dock.Icon ) )
		{
			Paint.SetPen( iconColor );
			Paint.DrawIcon( rect with { Width = IconSize }, dock.Icon, IconSize );
			rect.Left += IconSize + AfterIcon;
		}

		SetFont();
		rect.Position += new Vector2( 0, TextDrop );
		Paint.SetPen( color );
		Paint.DrawText( rect, dock.WindowTitle, TextFlag.LeftCenter | TextFlag.SingleLine | flags );
	}
}
