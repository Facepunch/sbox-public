using System;
using Side = Editor.DockManager.Area;

namespace Editor;

public partial class DockManager
{
	static readonly Vector2 DefaultFloatingSize = new( 400, 300 );

	/// <summary>
	/// Put a dock in a window of its own. It has the place it was asked to have on screen, or with none is as big as
	/// what's in it wants to be, in the middle.
	/// </summary>
	internal DockFloatingWindow Float( DockWidget dock, Rect? at )
	{
		Leave( dock );
		return Float( _main.CreateArea( dock ), at, dock.QuerySizeHint() );
	}

	/// <summary>
	/// Put an area's docks in a window of their own.
	/// </summary>
	internal DockFloatingWindow Float( DockAreaWidget area, Rect? at )
	{
		if ( area.Pinned is { } pinned ) return Float( pinned.Dock, at );

		area.Container.RemoveArea( area );
		return Float( area, at, area.QuerySizeHint() );
	}

	DockFloatingWindow Float( Widget node, Rect? at, Vector2 wanted )
	{
		var window = new DockFloatingWindow( this );
		window.Container.AddToEdge( node, Side.CenterDockWidgetArea );
		_floating.Add( window );

		if ( at is not { Width: > 0, Height: > 0 } rect )
		{
			var size = new Vector2( wanted.x > 0 ? wanted.x : DefaultFloatingSize.x, wanted.y > 0 ? wanted.y : DefaultFloatingSize.y );
			rect = new Rect( GetWindow().ScreenRect.Center - size * 0.5f, size );
		}

		window.PlaceContents( rect );
		Refresh();
		return window;
	}

	/// <summary>
	/// Show the windows that should be up. They belong to this one's window, so it has to be there first.
	/// </summary>
	void ShowFloating()
	{
		if ( _restoring || !Visible || Appearing ) return;
		foreach ( var window in _floating.ToArray() ) window.OnDocksChanged();
	}

	/// <summary>
	/// Whether windows can be shown yet.
	/// </summary>
	internal bool CanShowFloating => Visible && !Appearing && !_restoring;

	protected override void OnVisibilityChanged( bool visible )
	{
		base.OnVisibilityChanged( visible );

		// Once our window's there
		if ( visible && _floating.Count > 0 ) RequestLayout();
	}

	/// <summary>
	/// This one's in front of the others now.
	/// </summary>
	internal void OnFloatingActivated( DockFloatingWindow window )
	{
		if ( _floating.Remove( window ) ) _floating.Add( window );
	}

	/// <summary>
	/// The docks in front at a position on screen, not counting a window that's being dragged.
	/// </summary>
	internal DockContainer ContainerAt( Vector2 screenPosition, DockFloatingWindow except )
	{
		for ( var i = _floating.Count - 1; i >= 0; i-- )
		{
			var window = _floating[i];
			if ( window == except || !window.Visible || window.IsMinimized ) continue;
			if ( window.ScreenRect.IsInside( screenPosition ) ) return window.Container;
		}

		return _main.Visible && !GetWindow().IsMinimized && _main.ScreenRect.IsInside( screenPosition ) ? _main : null;
	}

	//
	// Dropping
	//

	/// <summary>
	/// Move a dock to where it was dropped.
	/// </summary>
	internal void Drop( DockWidget dock, in DockPlace target )
	{
		var length = PinnedLength( dock, target.Side );

		if ( target.Side == Side.CenterDockWidgetArea && target.Area is { } area )
		{
			var index = target.TabIndex < 0 ? area.Docks.Count : target.TabIndex;

			if ( dock.Area == area )
			{
				area.Move( dock, index );
			}
			else
			{
				Leave( dock );
				area.Insert( index, dock );
			}

			area.Current = dock;
			Refresh();
			return;
		}

		Leave( dock );

		if ( target.Side.IsPinned() ) target.Container.AddPinned( dock, target.Side, length );
		else DropNode( target.Container.CreateArea( dock ), target );

		Refresh();
	}

	/// <summary>
	/// Move all of an area's docks to where they were dropped.
	/// </summary>
	internal void Drop( DockAreaWidget area, in DockPlace target )
	{
		if ( area.Pinned is { } pinned )
		{
			Drop( pinned.Dock, target );
			return;
		}

		if ( target.Side.IsPinned() || (target.Side == Side.CenterDockWidgetArea && target.Area is not null) )
		{
			DropEach( area.Docks, area.Current, target );
			return;
		}

		area.Container.RemoveArea( area );
		DropNode( area, target );
		Refresh();
	}

	/// <summary>
	/// Move everything in a floating window to where it was dropped. The window goes away.
	/// </summary>
	internal void Drop( DockFloatingWindow window, in DockPlace target )
	{
		var source = window.Container;

		foreach ( var pinned in source.Pinned.ToArray() )
		{
			var dock = pinned.Dock;
			Leave( dock );
			target.Container.AddPinned( dock, pinned.Side, pinned.Length );
		}

		if ( target.Side.IsPinned() || (target.Side == Side.CenterDockWidgetArea && target.Area is not null) )
		{
			DropEach( source.Docks, source.OnlyArea?.Current ?? source.OpenAreas.FirstOrDefault()?.Current, target );
			return;
		}

		if ( source.TakeAreas() is { } node ) DropNode( node, target );
		Refresh();
	}

	void DropEach( IEnumerable<DockWidget> dropped, DockWidget current, in DockPlace target )
	{
		var index = target.Area is null || target.TabIndex < 0 ? target.Area?.Docks.Count ?? 0 : target.TabIndex;

		foreach ( var dock in dropped.ToArray() )
		{
			var length = PinnedLength( dock, target.Side );
			Leave( dock );

			if ( target.Side.IsPinned() ) target.Container.AddPinned( dock, target.Side, length );
			else target.Area.Insert( index++, dock );
		}

		if ( target.Area is not null && current is { IsClosed: false } ) target.Area.Current = current;
		Refresh();
	}

	static void DropNode( Widget node, in DockPlace target )
	{
		if ( target.Area is null ) target.Container.AddToEdge( node, target.Side, DockDropOverlay.EdgeFraction );
		else target.Container.AddBeside( node, target.Side, target.Area, half: true );
	}

	//
	// Pinned docks
	//

	/// <summary>
	/// How long the mouse has to stay on a pinned dock's tab for the dock to come out, or off it for the dock to go back.
	/// </summary>
	internal const float HoverDelay = 0.5f;

	const int DefaultPinnedLength = 250;

	DockPinned _hovered;
	bool _hoverOpens;
	internal RealTimeSince SinceHovered;

	// Opened by hovering just now, so a click that was on its way then doesn't close it
	RealTimeSince _sinceHoverOpened = float.MaxValue;

	/// <summary>
	/// How far a dock comes out if it's pinned: as big as it is now, with room for the edge that's dragged.
	/// </summary>
	static int PinnedLength( DockWidget dock, Side side )
	{
		if ( dock.Area is not { } area ) return DefaultPinnedLength;
		if ( area.Pinned is { } pinned && pinned.Side.IsSideways() == side.IsSideways() ) return pinned.Length;
		if ( !area.Visible || area.Pinned is not null ) return DefaultPinnedLength;

		return (int)(side.IsSideways() ? area.Width : area.Height) + 16;
	}

	/// <summary>
	/// Pin a dock to a side of the window it's in.
	/// </summary>
	internal void Pin( DockWidget dock, Side side )
	{
		if ( dock.Area?.Pinned?.Side == side ) return;

		var container = dock.Area?.Container ?? _main;
		var length = PinnedLength( dock, side );

		Leave( dock );
		container.AddPinned( dock, side, length );
		Refresh();
	}

	/// <summary>
	/// Put a pinned dock back in with the others, along the edge it was pinned to.
	/// </summary>
	internal void Unpin( DockPinned pinned )
	{
		var container = pinned.Area.Container;
		var dock = pinned.Dock;

		Leave( dock );
		container.AddToEdge( container.CreateArea( dock ), pinned.Side.ToUnpinned() );
		Refresh();
	}

	/// <summary>
	/// The mouse is on a pinned dock's tab, or left that or the dock.
	/// </summary>
	internal void HoverPinned( DockPinned pinned, bool over )
	{
		if ( DockDrag.Current is not null ) return;

		var expanded = pinned.Area.Container.Expanded == pinned;
		_hovered = over != expanded ? pinned : null;
		_hoverOpens = over;
		SinceHovered = 0;
	}

	/// <summary>
	/// The mouse is on the dock, which stays out until it leaves or something else is clicked.
	/// </summary>
	internal void KeepPinned() => _hovered = null;

	/// <summary>
	/// Slide a dock pinned to the bottom out, or put it away.
	/// </summary>
	/// <returns>False if there isn't one with that name.</returns>
	internal bool ToggleDrawer( string name )
	{
		if ( FindDockWidget( name ) is not { IsClosed: false } dock || dock.Area?.Pinned is not { } pinned ) return false;

		ClickPinned( pinned );
		return true;
	}

	/// <summary>
	/// How far a pinned dock comes out.
	/// </summary>
	internal static void SetPinnedLength( DockWidget dock, int length )
	{
		if ( dock?.Area?.Pinned is not { } pinned ) return;

		pinned.Length = length;
		pinned.Area.Container.ArrangePinned();
	}

	internal void ClickPinned( DockPinned pinned )
	{
		_hovered = null;
		var container = pinned.Area.Container;

		if ( container.Expanded != pinned ) container.Expand( pinned );
		else if ( _sinceHoverOpened > HoverDelay ) container.Expand( null );
	}

	[EditorEvent.Frame]
	internal void Frame()
	{
		if ( _hovered is null || SinceHovered < HoverDelay ) return;

		var pinned = _hovered;
		_hovered = null;
		if ( !pinned.IsValid ) return;

		var container = pinned.Area.Container;
		if ( _hoverOpens ) _sinceHoverOpened = 0;

		if ( _hoverOpens ) container.Expand( pinned );
		else if ( container.Expanded == pinned ) container.Expand( null );
	}
}
