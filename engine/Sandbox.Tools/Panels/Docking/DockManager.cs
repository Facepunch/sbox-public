using System;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// Fills a window with docks that can be dragged around, tabbed, pinned to the sides and pulled out into windows of
/// their own.
/// </summary>
public partial class DockManager : Widget
{
	const string CentralName = "CentralWidget";

	readonly Dictionary<string, DockWidget> _widgets = new();
	readonly DockContainer _main;

	// Windows with docks in them, the last one used at the end
	readonly List<DockFloatingWindow> _floating = new();

	DockWidget _central;
	bool _restoring;

	public DockManager( Widget parent = null ) : base( parent )
	{
		ArrangesItself = true;
		_main = new DockContainer( this, null );
	}

	internal DockContainer Main => _main;

	/// <summary>
	/// Where the docks pinned to the bottom have their buttons, if they aren't tabs along the bottom.
	/// </summary>
	internal DockDrawerBar Drawers
	{
		get;
		set
		{
			field = value;
			Refresh();
		}
	}

	internal IReadOnlyList<DockFloatingWindow> Floating => _floating;

	/// <summary>
	/// The area that's always there, if there's a central widget.
	/// </summary>
	internal DockAreaWidget CentralArea => _central?.Area;

	IEnumerable<DockContainer> Containers => _floating.Select( static x => x.Container ).Prepend( _main );

	/// <summary>
	/// Find an existing dock widget by name. Returns null if not found.
	/// </summary>
	public DockWidget FindDockWidget( string name ) => name is null ? null : _widgets.GetValueOrDefault( name );

	/// <summary>
	/// Find the dock widget containing the given widget. Returns null if it isn't docked.
	/// </summary>
	public DockWidget FindDockWidget( Widget widget )
	{
		for ( var w = widget; w.IsValid(); w = w.Parent )
		{
			if ( w is DockWidget dock )
				return dock;
		}

		return null;
	}

	/// <summary>
	/// Creates a dock widget container for the given widget.
	/// </summary>
	public DockWidget CreateDockWidget( string name, string icon, Widget widget ) => new( this, name, icon ) { Widget = widget };

	/// <summary>
	/// Adds a <see cref="DockWidget"/> into the given area.
	/// </summary>
	public void AddDock( DockWidget widget, DockArea area )
	{
		ArgumentNullException.ThrowIfNull( widget );

		// dock it so it's registered for state save/restore, but start closed
		var side = area == DockArea.Hidden ? Side.CenterDockWidgetArea : (Side)area;

		if ( _main.LastAdded( side ) is { } last && last != widget.Area ) Place( widget, Side.CenterDockWidgetArea, last );
		else Place( widget, side, null );

		if ( area == DockArea.Hidden ) widget.ToggleView( false );
	}

	/// <summary>
	/// Adds a <see cref="DockWidget"/> as a floating window.
	/// </summary>
	public void AddDockFloating( DockWidget widget )
	{
		ArgumentNullException.ThrowIfNull( widget );

		Leave( widget );
		Register( widget );
		Float( widget, null );
	}

	/// <summary>
	/// Adds a <see cref="DockWidget"/> into an area relative to an existing dock, splitting its space.
	/// <see cref="DockArea.Center"/> docks it as a tab. Pass null to dock relative to the whole window.
	/// </summary>
	public void AddDock( DockWidget widget, DockArea area, DockWidget relativeTo )
	{
		ArgumentNullException.ThrowIfNull( widget );

		// Beside a pinned dock is no place to be
		var target = relativeTo?.Area is { Pinned: null } place ? place : null;
		Place( widget, (Side)area, target );
	}

	/// <summary>
	/// Adds a <see cref="DockWidget"/> as a tab alongside an existing dock.
	/// </summary>
	public void AddDock( DockWidget widget, DockWidget tabWith )
	{
		ArgumentNullException.ThrowIfNull( tabWith );

		AddDock( widget, DockArea.Center, tabWith );
	}

	/// <summary>
	/// Creates and docks a widget into the given area, registering it so it appears in view menus.
	/// This is the primary entry point for adding docks. If a dock with this name already exists
	/// (e.g. after a hotload), its content is replaced instead. Pass <paramref name="relativeTo"/>
	/// to place it relative to an existing dock instead - <see cref="DockArea.Center"/> docks it
	/// as a tab, other areas split the target dock's space.
	/// </summary>
	public DockWidget AddDock( string name, string icon, Widget widget, DockArea area = DockArea.Left, DockWidget relativeTo = null )
	{
		ArgumentNullException.ThrowIfNull( widget );

		if ( !docks.TryGetValue( name, out var info ) )
		{
			info = new DockInfo { Title = name, CreateAction = () => widget };
			docks[name] = info;
		}

		info.Icon = icon;
		info.Area = area;

		if ( FindDockWidget( name ) is { } existing )
		{
			var previous = existing.Widget;
			if ( previous == widget ) return existing;

			existing.Widget = widget;
			previous?.Destroy();
			return existing;
		}

		var dockWidget = CreateDockWidget( name, icon, widget );

		if ( relativeTo is not null )
			AddDock( dockWidget, area, relativeTo );
		else
			AddDock( dockWidget, area );

		return dockWidget;
	}

	/// <summary>
	/// Sets a widget as the central (always present, non-closable) area. Must be
	/// called before any other dock is added. Returns the dock hosting it, which
	/// can be used as a target for relative docking.
	/// </summary>
	public DockWidget SetCentralWidget( Widget widget )
	{
		ArgumentNullException.ThrowIfNull( widget );

		var dock = CreateDockWidget( CentralName, string.Empty, widget );

		if ( _central is not null || _widgets.Count > 0 )
		{
			Log.Warning( "The central widget has to be set before any docks are added" );
			return dock;
		}

		dock.SetFeature( DockWidgetFeature.Closable | DockWidgetFeature.Movable | DockWidgetFeature.Floatable | DockWidgetFeature.Pinnable, false );
		dock.SetFeature( DockWidgetFeature.NoTab, true );

		_central = dock;
		Place( dock, Side.CenterDockWidgetArea, null );
		return dock;
	}

	/// <summary>
	/// Sets the relative proportions of every visible area in the splitter containing <paramref name="dock"/>.
	/// Values are ordered left-to-right or top-to-bottom.
	/// </summary>
	/// <param name="dock">Any dock in the splitter.</param>
	/// <param name="proportions">One relative proportion for each visible area. Values do not need to total 1.</param>
	/// <returns>Whether the proportions were applied.</returns>
	public bool SetSplitterProportions( DockWidget dock, params ReadOnlySpan<float> proportions )
	{
		if ( dock is null || proportions.Length < 2 )
			return false;

		var total = 0.0f;
		foreach ( var proportion in proportions )
		{
			if ( !float.IsFinite( proportion ) || proportion < 0.0f )
				return false;

			total += proportion;
		}

		if ( total <= 0 || dock.Area?.Splitter is not { } splitter )
			return false;

		// Before it's on screen nobody knows how much there is to share, only how
		var room = splitter.IsHorizontal ? splitter.Width : splitter.Height;
		if ( !splitter.Visible ) room = 10000;
		if ( room <= 0 ) return false;

		var sizes = new int[splitter.Count];
		var next = 0;

		for ( var i = 0; i < sizes.Length; i++ )
		{
			if ( splitter.WidgetAt( i ).Hidden ) continue;
			if ( next >= proportions.Length ) return false;
			sizes[i] = (int)MathF.Round( proportions[next++] / total * room );
		}

		if ( next != proportions.Length ) return false;

		splitter.SetSizes( sizes );
		return true;
	}

	/// <summary>
	/// Whether the named dock is currently open (visible).
	/// </summary>
	public bool IsDockOpen( string name )
	{
		var dock = FindDockWidget( name );
		return dock is not null && !dock.IsClosed;
	}

	/// <summary>
	/// Whether the dock containing the given widget is currently open.
	/// </summary>
	public bool IsDockOpen( Widget widget )
	{
		var dock = FindDockWidget( widget );
		return dock is not null && !dock.IsClosed;
	}

	/// <summary>
	/// Remove a dock widget from the manager.
	/// </summary>
	public void RemoveDock( DockWidget widget )
	{
		if ( widget is null ) return;

		Forget( widget );
		widget.IsClosed = true;
	}

	/// <summary>
	/// Raise a dock to the front of its tab group.
	/// </summary>
	public bool RaiseDock( string name )
	{
		return Raise( FindDockWidget( name ) );
	}

	/// <summary>
	/// Raise the dock containing the given widget to the front of its tab group.
	/// </summary>
	public bool RaiseDock( Widget widget )
	{
		return Raise( FindDockWidget( widget ) );
	}

	static bool Raise( DockWidget dock )
	{
		if ( dock is null ) return false;

		dock.SetAsCurrentTab();
		if ( !dock.IsClosed && dock.Area?.Pinned is { } pinned ) pinned.Area.Container.Expand( pinned );
		return true;
	}

	/// <summary>
	/// Toggle a registered dock's visibility by name. If the dock doesn't exist yet, it will
	/// be created from its registered <see cref="DockInfo"/>.
	/// </summary>
	public void SetDockState( string name, bool visible )
	{
		var existing = FindDockWidget( name );
		if ( existing is not null )
		{
			existing.ToggleView( visible );
			return;
		}

		// Nothing to hide if it doesn't exist
		if ( !visible )
			return;

		// Create from registered dock type
		if ( !docks.TryGetValue( name, out var info ) )
			return;

		var widget = info.CreateAction();
		if ( widget is null )
			return;

		AddDock( info.Title, info.Icon, widget, info.Area );
	}

	/// <summary>
	/// Open a registered dock and move it into the given area, creating it if needed.
	/// </summary>
	public DockWidget OpenDock( string name, DockArea area, DockWidget relativeTo = null )
	{
		SetDockState( name, true );

		var dock = FindDockWidget( name );
		if ( dock is null ) return null;

		AddDock( dock, area, relativeTo );
		return dock;
	}

	/// <summary>
	/// Clear all registered dock types.
	/// </summary>
	public void Clear()
	{
		docks.Clear();
	}

	//
	// What the above comes down to
	//

	void Register( DockWidget dock ) => _widgets[dock.Name] = dock;

	/// <summary>
	/// Put a dock beside an area, or in it, or with no area along an edge of the main window. It moves if it's already
	/// somewhere.
	/// </summary>
	void Place( DockWidget dock, Side side, DockAreaWidget target )
	{
		var length = PinnedLength( dock, side );

		if ( target is not null && target == dock.Area )
		{
			// With itself: it's already there, or it's being split from the others
			if ( side == Side.CenterDockWidgetArea || target.Docks.Count == 1 )
			{
				Register( dock );
				dock.SetAsCurrentTab();
				return;
			}
		}

		Leave( dock );
		Register( dock );

		if ( side.IsPinned() )
		{
			(target?.Container ?? _main).AddPinned( dock, side, length );
		}
		else if ( target is null )
		{
			_main.AddToEdge( _main.CreateArea( dock ), side == 0 ? Side.CenterDockWidgetArea : side );
		}
		else if ( side is Side.CenterDockWidgetArea or 0 )
		{
			target.Insert( target.Docks.Count, dock );
			if ( !dock.IsClosed ) target.Current = dock;
		}
		else
		{
			target.Container.AddBeside( target.Container.CreateArea( dock ), side, target, half: false );
		}

		Refresh();
	}

	/// <summary>
	/// Take a dock out of wherever it is. An area with no docks left goes with it.
	/// </summary>
	void Leave( DockWidget dock )
	{
		if ( dock.Area is not { } area ) return;

		area.Remove( dock );

		if ( area.Pinned is { } pinned )
		{
			area.Container.RemovePinned( pinned );
		}
		else if ( area.Docks.Count == 0 )
		{
			area.Container.RemoveArea( area );
			area.Destroy();
		}
	}

	/// <summary>
	/// The dock isn't one of ours any more.
	/// </summary>
	internal void Forget( DockWidget dock )
	{
		if ( _central == dock ) _central = null;
		if ( _widgets.GetValueOrDefault( dock.Name ) == dock ) _widgets.Remove( dock.Name );
		if ( dock.Area is null ) return;

		Leave( dock );
		Refresh();
	}

	/// <summary>
	/// Bring everything on screen up to date after docks moved, opened or closed.
	/// </summary>
	internal void Refresh()
	{
		if ( _restoring || !IsValid ) return;

		_main.Refresh();

		foreach ( var window in _floating.ToArray() )
		{
			if ( window.Container.HasDocks )
			{
				window.Container.Refresh();
				continue;
			}

			_floating.Remove( window );
			window.Destroy();
		}
	}

	/// <summary>
	/// Open a dock where it was, or close it. Opening one that's open brings it to the front.
	/// </summary>
	internal void SetOpen( DockWidget dock, bool open )
	{
		if ( !IsValid || !dock.IsValid ) return;

		if ( open && dock.Area is null )
		{
			dock.IsClosed = false;
			Register( dock );
			Float( dock, null );
			return;
		}

		var changed = dock.IsClosed == open;
		dock.IsClosed = !open;
		if ( dock.Area is not { } area ) return;

		if ( open )
		{
			area.Current = dock;
		}
		else if ( area.Current == dock && area.NextOpen( dock ) is { } next )
		{
			area.Current = next;
		}

		if ( changed ) area.TitleBar.OnTabsChanged();
		Refresh();

		if ( !open ) return;
		if ( area.Pinned is { } pinned ) area.Container.Expand( pinned );
		else if ( !changed && area.Container.Floating is { } window ) window.BringToFront();
	}

	/// <summary>
	/// Close every one of these that can be.
	/// </summary>
	internal void Close( IEnumerable<DockWidget> closing )
	{
		foreach ( var dock in closing.ToArray() )
		{
			if ( !dock.IsClosed && dock.Has( DockWidgetFeature.Closable ) ) SetOpen( dock, false );
		}
	}

	private protected override void ArrangeParts( bool contentsChanged )
	{
		_main.SetGeometry( LayoutArea );

		if ( !contentsChanged ) return;
		UpdateGeometry();
		ShowFloating();
	}

	private protected override LayoutSize BaseSizeHint() => _main.QuerySizeHint();
	private protected override LayoutSize BaseMinimumSizeHint() => WidgetItem.LeastSize( _main );
}
