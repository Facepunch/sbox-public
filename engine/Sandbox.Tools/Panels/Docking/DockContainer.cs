using System;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// A window's worth of docks: areas in splitters, and the docks pinned to the sides.
/// </summary>
internal sealed class DockContainer : Widget
{
	readonly List<DockAreaWidget> _areas = new();
	readonly List<DockPinned> _pinned = new();
	readonly DockSideBar[] _sideBars = new DockSideBar[DockSides.Pinned.Length];

	// The area each side's docks were last put in. The next one for that side joins them.
	readonly Dictionary<Side, DockAreaWidget> _lastAdded = new();

	public DockContainer( DockManager manager, DockFloatingWindow floating ) : base( floating is null ? manager : floating )
	{
		Manager = manager;
		Floating = floating;
		ArrangesItself = true;
		SetSizeMode( SizeMode.Flexible, SizeMode.Flexible );

		Root = new DockSplitter( true ) { Parent = this };
		for ( var i = 0; i < _sideBars.Length; i++ ) _sideBars[i] = new DockSideBar( this, DockSides.Pinned[i] );
		Overlay = new DockDropOverlay( this );
	}

	public DockManager Manager { get; }

	/// <summary>
	/// The window it fills, or null for the main one.
	/// </summary>
	public DockFloatingWindow Floating { get; }

	public DockSplitter Root { get; private set; }
	public DockDropOverlay Overlay { get; }

	public IReadOnlyList<DockAreaWidget> Areas => _areas;
	public IReadOnlyList<DockPinned> Pinned => _pinned;
	public IEnumerable<DockAreaWidget> OpenAreas => _areas.Where( static x => x.HasOpenDocks );

	public DockSideBar SideBar( Side side ) => _sideBars[Array.IndexOf( DockSides.Pinned, side )];

	/// <summary>
	/// Every dock here, open or closed.
	/// </summary>
	public IEnumerable<DockWidget> Docks => _areas.SelectMany( static x => x.Docks ).Concat( _pinned.Select( static x => x.Dock ) );

	public bool HasDocks => _pinned.Count > 0 || _areas.Exists( static x => x.Docks.Count > 0 );
	public bool HasOpenDocks => _pinned.Exists( static x => !x.Dock.IsClosed ) || _areas.Exists( static x => x.HasOpenDocks );

	/// <summary>
	/// The open area, if there's just one.
	/// </summary>
	public DockAreaWidget OnlyArea
	{
		get
		{
			DockAreaWidget only = null;
			foreach ( var area in _areas )
			{
				if ( !area.HasOpenDocks ) continue;
				if ( only is not null ) return null;
				only = area;
			}

			return only;
		}
	}

	/// <summary>
	/// The open dock, if there's just one.
	/// </summary>
	public DockWidget OnlyDock
	{
		get
		{
			if ( _pinned.Exists( static x => !x.Dock.IsClosed ) || OnlyArea is not { OpenCount: 1 } area ) return null;
			return area.Docks.First( static x => !x.IsClosed );
		}
	}

	/// <summary>
	/// The area the last dock for a side went to, if it's still there.
	/// </summary>
	public DockAreaWidget LastAdded( Side side ) => _lastAdded.GetValueOrDefault( side );

	/// <summary>
	/// The open area at a position on screen, not counting pinned docks.
	/// </summary>
	public DockAreaWidget AreaAt( Vector2 screenPosition ) => _areas.Find( x => x.Visible && x.ScreenRect.IsInside( screenPosition ) );

	//
	// Changing what's where. The manager refreshes everything once it's done.
	//

	/// <summary>
	/// Make an area for one dock.
	/// </summary>
	public DockAreaWidget CreateArea( DockWidget dock )
	{
		var area = new DockAreaWidget( Manager );
		area.Insert( 0, dock );
		return area;
	}

	/// <summary>
	/// Put an area, or a splitter with some in it, along an edge.
	/// </summary>
	/// <param name="node">The area or splitter.</param>
	/// <param name="side">The edge.</param>
	/// <param name="fraction">How much of the container it gets. 0 is as much as it wants.</param>
	public void AddToEdge( Widget node, Side side, float fraction = 0 )
	{
		var sideways = side.IsSideways();
		var room = sideways ? Root.Width : Root.Height;
		var sizes = fraction > 0 && Root.Visible && Root.Count > 0 ? new List<int>() : null;

		if ( Root.Count <= 1 )
		{
			Root.Orient( sideways );
		}
		else if ( Root.IsHorizontal != sideways )
		{
			var outer = new DockSplitter( sideways );
			var inner = Root;
			SetRoot( outer );
			outer.InsertWidget( 0, inner );
		}

		// Everything that's there gives some up
		if ( Root.Count == 1 ) sizes?.Add( (int)(room * (1 - fraction)) );
		else sizes?.AddRange( Root.Sizes().Select( x => (int)(x * (1 - fraction)) ) );

		Insert( Root, side.IsAfter() ? Root.Count : 0, node, sizes, (int)(room * fraction) );
		Adopt( node );
		if ( node is DockAreaWidget area ) _lastAdded[side] = area;
	}

	/// <summary>
	/// Put an area, or a splitter with some in it, beside an area that's here.
	/// </summary>
	/// <param name="node">The area or splitter.</param>
	/// <param name="side">Which side of the area.</param>
	/// <param name="target">The area.</param>
	/// <param name="half">Give it half of the area's space, rather than what it wants.</param>
	public void AddBeside( Widget node, Side side, DockAreaWidget target, bool half )
	{
		var sideways = side.IsSideways();
		var after = side.IsAfter() ? 1 : 0;

		var splitter = target.Splitter;
		if ( splitter.Count <= 1 ) splitter.Orient( sideways );

		half &= target.Visible;
		var length = Math.Max( ((int)(sideways ? target.Width : target.Height) - splitter.HandleWidth) / 2, 0 );

		if ( splitter.IsHorizontal == sideways )
		{
			var index = splitter.IndexOf( target );
			var sizes = half ? splitter.Sizes().ToList() : null;
			if ( half ) sizes[index] = length;

			Insert( splitter, index + after, node, sizes, length );
		}
		else
		{
			var inner = new DockSplitter( sideways );
			splitter.Replace( target, inner );
			inner.InsertWidget( 0, target );
			Insert( inner, after, node, half ? [length] : null, length );
		}

		Adopt( node );
	}

	/// <summary>
	/// Insert something in a splitter. The areas of a splitter going the same way go straight in.
	/// </summary>
	static void Insert( DockSplitter splitter, int index, Widget node, List<int> sizes, int length )
	{
		if ( node is DockSplitter other && other.IsHorizontal == splitter.IsHorizontal )
		{
			var lengths = other.Sizes();
			var total = Math.Max( lengths.Sum(), 1 );

			for ( var i = 0; i < lengths.Length; i++ )
			{
				splitter.InsertWidget( index + i, other.WidgetAt( 0 ) );
				sizes?.Insert( index + i, (int)((long)length * lengths[i] / total) );
			}

			other.Destroy();
		}
		else
		{
			splitter.InsertWidget( index, node );
			sizes?.Insert( index, length );
		}

		if ( sizes is not null ) splitter.SetSizes( sizes.ToArray() );
	}

	/// <summary>
	/// The areas in something that was put here are this container's now.
	/// </summary>
	public void Adopt( Widget node )
	{
		foreach ( var area in node.GetDescendants<DockAreaWidget>() )
		{
			area.Container = this;
			if ( !_areas.Contains( area ) ) _areas.Add( area );
		}
	}

	void SetRoot( DockSplitter splitter )
	{
		Root.Parent = null;
		Root = splitter;
		splitter.Parent = this;
		splitter.Visible = true;
		splitter.Lower();
		RequestLayout();
	}

	/// <summary>
	/// Use a whole tree of splitters in place of the one here, as a saved layout has it.
	/// </summary>
	public void ReplaceRoot( DockSplitter splitter )
	{
		var old = Root;
		SetRoot( splitter );
		old.Destroy();
		Adopt( splitter );
	}

	/// <summary>
	/// Take an area out, with its docks still in it, and splitters that aren't needed without it.
	/// </summary>
	public void RemoveArea( DockAreaWidget area )
	{
		Forget( area );

		var splitter = area.Splitter;
		area.Parent = null;
		Simplify( splitter );
	}

	void Forget( DockAreaWidget area )
	{
		_areas.Remove( area );
		foreach ( var (side, last) in _lastAdded )
		{
			if ( last == area ) _lastAdded.Remove( side );
		}
	}

	/// <summary>
	/// Take everything that isn't pinned out in one piece: an area, or a splitter. Null if there's nothing.
	/// </summary>
	public Widget TakeAreas()
	{
		if ( Root.Count == 0 ) return null;

		var node = Root.Count == 1 ? Root.WidgetAt( 0 ) : Root;
		foreach ( var area in _areas.ToArray() ) Forget( area );

		if ( node == Root ) SetRoot( new DockSplitter( true ) );
		else node.Parent = null;
		return node;
	}

	/// <summary>
	/// A splitter with nothing in it goes, and so does one with only one thing in it.
	/// </summary>
	void Simplify( DockSplitter splitter )
	{
		while ( splitter != Root && splitter.Count == 0 )
		{
			var parent = (DockSplitter)splitter.Parent;
			splitter.Destroy();
			splitter = parent;
		}

		if ( splitter.Count != 1 ) return;

		if ( splitter != Root )
		{
			var parent = (DockSplitter)splitter.Parent;
			parent.Replace( splitter, splitter.WidgetAt( 0 ) );
			splitter.Destroy();
			return;
		}

		if ( splitter.WidgetAt( 0 ) is DockSplitter only )
		{
			only.Parent = null;
			SetRoot( only );
			splitter.Destroy();
		}
	}

	/// <summary>
	/// Get rid of everything. The docks have already been taken out.
	/// </summary>
	public void Clear()
	{
		foreach ( var area in _areas ) area.Destroy();
		_areas.Clear();
		_lastAdded.Clear();

		var old = Root;
		SetRoot( new DockSplitter( true ) );
		old.Destroy();
	}

	//
	// Pinned docks
	//

	/// <summary>
	/// The pinned dock that's out.
	/// </summary>
	public DockPinned Expanded { get; private set; }

	public DockPinned AddPinned( DockWidget dock, Side side, int length )
	{
		var pinned = new DockPinned( this, dock, side, length );
		_pinned.Add( pinned );
		SideBar( side ).OnPinnedChanged();
		return pinned;
	}

	public void RemovePinned( DockPinned pinned )
	{
		if ( Expanded == pinned ) Expand( null );

		_pinned.Remove( pinned );
		SideBar( pinned.Side ).OnPinnedChanged();
		pinned.Destroy();
	}

	/// <summary>
	/// Slide a pinned dock out, and the one that was out back in. Null is just that.
	/// </summary>
	public void Expand( DockPinned pinned )
	{
		if ( Expanded == pinned ) return;

		var old = Expanded;
		Expanded = pinned;
		if ( old is not null ) old.Visible = false;

		if ( pinned is not null )
		{
			pinned.Raise();
			pinned.StartSliding();
			ArrangePinned();
			pinned.Visible = true;
		}

		SideBarsChanged();
	}

	void SideBarsChanged()
	{
		foreach ( var bar in _sideBars ) bar.UpdateTree();
		if ( Floating is null ) Manager.Drawers?.UpdateTree();
	}

	//
	// Showing it
	//

	/// <summary>
	/// Bring what's on screen up to date with what docks are where, and which are open.
	/// </summary>
	public void Refresh()
	{
		Root.RefreshVisible( Manager.CentralArea );

		foreach ( var area in _areas )
		{
			if ( area.HasOpenDocks ) area.RefreshDocks();
		}

		foreach ( var pinned in _pinned ) pinned.Area.RefreshDocks();
		if ( Expanded is { Dock.IsClosed: true } ) Expand( null );

		foreach ( var bar in _sideBars ) bar.OnPinnedChanged();

		ArrangeParts( true );
		Floating?.OnDocksChanged();
	}

	/// <summary>
	/// What's left of the container by the side bars.
	/// </summary>
	public LayoutRect Inner { get; private set; }

	private protected override void ArrangeParts( bool contentsChanged )
	{
		var width = Geometry.Width;
		var height = Geometry.Height;

		var margins = SideBarMargins;
		Inner = new LayoutRect( 0, 0, width, height ).Shrink( margins );

		SideBar( Side.TopAutoHideArea ).SetGeometry( new LayoutRect( margins.Left, 0, Inner.Width, margins.Top ) );
		SideBar( Side.BottomAutoHideArea ).SetGeometry( new LayoutRect( margins.Left, height - margins.Bottom, Inner.Width, margins.Bottom ) );
		SideBar( Side.LeftAutoHideArea ).SetGeometry( new LayoutRect( 0, margins.Top, margins.Left, Inner.Height ) );
		SideBar( Side.RightAutoHideArea ).SetGeometry( new LayoutRect( width - margins.Right, margins.Top, margins.Right, Inner.Height ) );

		Root.SetGeometry( Inner.Shrink( new LayoutMargins( 0, 1, 0, 1 ) ) );
		ArrangePinned();
		Overlay.SetGeometry( new LayoutRect( 0, 0, width, height ) );

		if ( contentsChanged ) UpdateGeometry();
	}

	public void ArrangePinned()
	{
		Expanded?.Arrange( Inner );
	}

	LayoutMargins SideBarMargins
	{
		get
		{
			int Thickness( Side side ) => SideBar( side ).Hidden ? 0 : DockSideBar.Thickness;
			return new LayoutMargins( Thickness( Side.LeftAutoHideArea ), Thickness( Side.TopAutoHideArea ), Thickness( Side.RightAutoHideArea ), Thickness( Side.BottomAutoHideArea ) );
		}
	}

	private protected override LayoutSize BaseSizeHint() => Around( Root.QuerySizeHint() );
	private protected override LayoutSize BaseMinimumSizeHint() => Around( WidgetItem.LeastSize( Root ) );

	LayoutSize Around( LayoutSize size ) => size.AtLeast( default ) + SideBarMargins.Size + new LayoutSize( 0, 2 );

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.WindowBackground );
		Paint.DrawRect( LocalRect );
	}
}
