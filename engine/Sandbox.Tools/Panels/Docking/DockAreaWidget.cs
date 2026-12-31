using System;
using Feature = Editor.DockManager.DockWidgetFeature;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// Docks that share a place, with a tab for each. The tab's dock that's on top is the only one that can be seen.
/// </summary>
internal sealed class DockAreaWidget : Widget
{
	readonly List<DockWidget> _docks = new();

	public DockAreaWidget( DockManager manager, DockPinned pinned = null ) : base( pinned )
	{
		Manager = manager;
		Pinned = pinned;
		ArrangesItself = true;
		TitleBar = new DockTitleBar( this );
	}

	public DockManager Manager { get; }
	public DockContainer Container { get; set; }

	/// <summary>
	/// What slides it out from the side, if it's a pinned dock's.
	/// </summary>
	public DockPinned Pinned { get; }

	public DockTitleBar TitleBar { get; }

	/// <summary>
	/// Every dock here, open or closed, in the order of their tabs.
	/// </summary>
	public IReadOnlyList<DockWidget> Docks => _docks;

	public bool HasOpenDocks => _docks.Exists( static x => !x.IsClosed );
	public int OpenCount => _docks.Count( static x => !x.IsClosed );

	public DockSplitter Splitter => Parent as DockSplitter;

	/// <summary>
	/// The dock on top. If they're all closed, the one that was.
	/// </summary>
	public DockWidget Current
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			TitleBar.OnCurrentChanged();
		}
	}

	/// <summary>
	/// The only area in its container.
	/// </summary>
	public bool IsOnlyArea => Pinned is null && Container.OnlyArea == this;

	/// <summary>
	/// Whether everything here that's open can do something.
	/// </summary>
	public bool Has( Feature feature ) => _docks.TrueForAll( x => x.IsClosed || x.Has( feature ) );

	/// <summary>
	/// Add a dock as a tab. It leaves wherever it was first.
	/// </summary>
	public void Insert( int index, DockWidget dock )
	{
		_docks.Insert( Math.Clamp( index, 0, _docks.Count ), dock );
		dock.Area = this;
		dock.Parent = this;
		dock.Visible = false;

		TitleBar.OnTabsChanged();
		if ( Current is null || (Current.IsClosed && !dock.IsClosed) ) Current = dock;
	}

	/// <summary>
	/// Take a dock out, which leaves it without a parent.
	/// </summary>
	public void Remove( DockWidget dock )
	{
		if ( Current == dock ) Current = NextOpen( dock ) ?? _docks.Find( x => x != dock );

		_docks.Remove( dock );
		dock.Area = null;
		if ( dock.IsValid ) dock.Parent = null;
		TitleBar.OnTabsChanged();
	}

	/// <summary>
	/// Move a tab. The index is where it ends up.
	/// </summary>
	public void Move( DockWidget dock, int index )
	{
		_docks.Remove( dock );
		_docks.Insert( Math.Clamp( index, 0, _docks.Count ), dock );
		TitleBar.OnTabsChanged();
	}

	/// <summary>
	/// The dock that takes over when one's closed: the next one along, or the one before if it's the last.
	/// </summary>
	public DockWidget NextOpen( DockWidget dock )
	{
		var index = _docks.IndexOf( dock );
		return _docks.Find( x => !x.IsClosed && _docks.IndexOf( x ) > index ) ?? _docks.FindLast( x => !x.IsClosed && x != dock );
	}

	/// <summary>
	/// Show the dock on top and hide the others.
	/// </summary>
	public void RefreshDocks()
	{
		if ( Current is null or { IsClosed: true } && _docks.Find( static x => !x.IsClosed ) is { } open ) Current = open;

		foreach ( var dock in _docks )
		{
			if ( dock != Current || dock.IsClosed ) dock.Visible = false;
		}

		ArrangeParts( false );
		if ( Current is { IsClosed: false, Hidden: true } current ) current.Visible = true;

		// A window with one dock in it has its own title, and what's in the middle doesn't need one
		var titled = Pinned is not null || !((Container.Floating is not null && Container.OnlyDock is not null) || (Current?.Has( Feature.NoTab ) == true && OpenCount == 1));
		if ( TitleBar.Hidden == titled )
		{
			TitleBar.Visible = titled;
			ArrangeParts( true );
		}

		TitleBar.RefreshBeside();
	}

	public void CloseDocks()
	{
		if ( Has( Feature.Closable ) ) Manager.Close( _docks );
	}

	public void CloseOtherAreas()
	{
		foreach ( var area in Container.OpenAreas.ToArray() )
		{
			if ( area != this ) area.CloseDocks();
		}
	}

	public void Float()
	{
		if ( Has( Feature.Floatable ) && !(Container.Floating is not null && IsOnlyArea) ) Manager.Float( this, ScreenRect );
	}

	/// <summary>
	/// Pin every open dock that can be.
	/// </summary>
	public void PinDocks( Side side )
	{
		foreach ( var dock in _docks.Where( static x => !x.IsClosed ).ToArray() ) dock.Pin( side );
	}

	/// <summary>
	/// The side to pin to when nobody said: the edge it's at.
	/// </summary>
	public Side NearestSide
	{
		get
		{
			const float near = 16;

			var all = Container.Root.ScreenRect;
			var rect = ScreenRect;

			var left = rect.Left - all.Left < near;
			var right = all.Right - rect.Right < near;
			var top = rect.Top - all.Top < near;
			var bottom = all.Bottom - rect.Bottom < near;

			// Along the whole of one edge, or in a corner, or neither: whichever way it's longer
			if ( left && right && top != bottom ) return top ? Side.TopAutoHideArea : Side.BottomAutoHideArea;
			if ( top && bottom && left != right ) return left ? Side.LeftAutoHideArea : Side.RightAutoHideArea;

			var wide = rect.Width > rect.Height;
			if ( wide && bottom ) return Side.BottomAutoHideArea;
			if ( wide && top ) return Side.TopAutoHideArea;
			if ( left ) return Side.LeftAutoHideArea;
			if ( right ) return Side.RightAutoHideArea;
			return top ? Side.TopAutoHideArea : Side.BottomAutoHideArea;
		}
	}

	//
	// Laying out
	//

	int TitleHeight => TitleBar.Hidden ? 0 : DockTitleBar.TitleHeight;

	private protected override void ArrangeParts( bool contentsChanged )
	{
		var title = TitleHeight;
		if ( title > 0 ) TitleBar.SetGeometry( new LayoutRect( 0, 0, Geometry.Width, title ) );

		Current?.SetGeometry( new LayoutRect( 0, title, Geometry.Width, Math.Max( Geometry.Height - title, 0 ) ) );
		if ( contentsChanged ) UpdateGeometry();
	}

	private protected override LayoutSize BaseSizeHint()
	{
		var hint = Current?.QuerySizeHint() ?? default;
		return hint with { Height = hint.Height + TitleHeight };
	}

	private protected override LayoutSize BaseMinimumSizeHint()
	{
		var least = new LayoutSize();
		foreach ( var dock in _docks ) least = least.AtLeast( WidgetItem.LeastSize( dock ) );
		return least with { Height = least.Height + TitleHeight };
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.WidgetBackground );
		Paint.DrawRect( LocalRect );
	}
}
