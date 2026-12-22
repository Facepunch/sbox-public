using System;

namespace Editor;

public partial class DockManager
{
	/// <summary>
	/// Called before a layout state is restored with the names of the open docks saved in that layout.
	/// Dynamic dock types can use this to create their dock widgets before restoration begins.
	/// </summary>
	public Action<IReadOnlyCollection<string>> OnStateRestoring { get; set; }

	/// <summary>
	/// Called when the layout state is loaded, e.g. when the default
	/// layout is applied or a saved layout is restored.
	/// </summary>
	public Action OnLayoutLoaded { get; set; }

	/// <summary>
	/// A string representing the entire state of the dock manager (position of all docks, etc).
	/// Setting this restores the layout and invokes <see cref="OnLayoutLoaded"/>.
	/// </summary>
	public string State
	{
		get => Convert.ToBase64String( CaptureState().ToBytes() );
		set => RestoreState( value );
	}

	/// <summary>
	/// Restore a layout previously captured from <see cref="State"/>. Returns false if the
	/// state couldn't be restored, e.g. it was saved by an incompatible version.
	/// </summary>
	public bool RestoreState( string state )
	{
		if ( _restoring ) return false;

		var layout = DockLayoutState.FromBytes( DecodeLayoutState( state ) );
		OnStateRestoring?.Invoke( layout?.Docks.Where( static x => !x.Closed ).Select( static x => x.Name ).ToHashSet() ?? [] );

		if ( layout is null || !HasCentral( layout ) )
			return false;

		DockDrag.Current?.Cancel();

		using ( PostedEvents.Dispatch() )
		{
			_restoring = true;

			try
			{
				Restore( layout );
			}
			finally
			{
				_restoring = false;
				Refresh();
			}
		}

		OnLayoutLoaded?.Invoke();
		return true;
	}

	/// <summary>
	/// A layout from a window with something else in the middle, or nothing, would lose what's there.
	/// </summary>
	bool HasCentral( DockLayoutState layout )
		=> _central is null || (layout.Central == _central.Name && layout.Docks.Any( x => x.Name == _central.Name && !x.Closed ));

	//
	// Saving
	//

	DockLayoutState CaptureState()
	{
		var state = new DockLayoutState { Central = _central?.Name };
		foreach ( var container in Containers ) state.Containers.Add( Capture( container ) );
		return state;
	}

	static DockLayoutState.Container Capture( DockContainer container )
	{
		var state = new DockLayoutState.Container { Root = Capture( container.Root ) };

		if ( container.Floating is { } window )
		{
			state.Floating = true;
			state.Geometry = window.ContentsGeometry;
			state.Maximized = window.IsMaximized;
		}

		for ( var i = 0; i < DockSides.Pinned.Length; i++ )
		{
			var bar = new DockLayoutState.SideBar { Side = i };
			foreach ( var pinned in container.Pinned )
			{
				if ( pinned.Side == DockSides.Pinned[i] ) bar.Docks.Add( new( pinned.Dock.Name, pinned.Dock.IsClosed, pinned.Length ) );
			}

			if ( bar.Docks.Count > 0 ) state.SideBars.Add( bar );
		}

		return state;
	}

	static DockLayoutState.Splitter Capture( DockSplitter splitter )
	{
		var state = new DockLayoutState.Splitter { Horizontal = splitter.IsHorizontal, Sizes = splitter.Sizes() };

		for ( var i = 0; i < splitter.Count; i++ )
			state.Children.Add( splitter.WidgetAt( i ) is DockSplitter inner ? Capture( inner ) : Capture( (DockAreaWidget)splitter.WidgetAt( i ) ) );

		return state;
	}

	static DockLayoutState.Area Capture( DockAreaWidget area )
	{
		var state = new DockLayoutState.Area { Current = area.Current?.Name };
		foreach ( var dock in area.Docks ) state.Docks.Add( new( dock.Name, dock.IsClosed ) );
		return state;
	}

	//
	// Restoring
	//

	void Restore( DockLayoutState layout )
	{
		foreach ( var dock in _widgets.Values ) Leave( dock );
		foreach ( var window in _floating ) window.Destroy();
		_floating.Clear();
		_main.Clear();

		var main = true;
		foreach ( var container in layout.Containers )
		{
			// There's only one main window, and the first is it
			if ( !main && !container.Floating ) continue;
			main = false;
			Restore( container );
		}

		// A dock the layout doesn't know isn't anywhere until it's opened
		foreach ( var dock in _widgets.Values )
		{
			if ( dock.Area is not null ) continue;
			dock.IsClosed = true;
			dock.Parent = this;
			dock.Visible = false;
		}
	}

	void Restore( DockLayoutState.Container state )
	{
		var root = CreateSplitter( state.Root );
		var pinned = state.SideBars.Exists( x => x.Docks.Exists( dock => CanRestore( dock.Name ) is not null ) );
		if ( state.Floating && root is null && !pinned ) return;

		var container = _main;

		if ( state.Floating )
		{
			var window = new DockFloatingWindow( this );
			_floating.Add( window );
			container = window.Container;

			if ( state.Geometry is not { } geometry || !window.TryPlaceContents( geometry ) )
			{
				// Its screen is gone. It's still as big, if that fits.
				var size = state.Geometry is { Width: > 0, Height: > 0 } old ? Vector2.Min( old.Size, ScreenUnits.ScreenAt( this ).WorkArea.Size ) : DefaultFloatingSize;
				window.PlaceContents( new Rect( GetWindow().ScreenRect.Center - size * 0.5f, size ) );
			}

			window.SetMaximized( state.Maximized );
		}

		if ( root is not null ) container.ReplaceRoot( root );

		foreach ( var bar in state.SideBars )
		{
			foreach ( var saved in bar.Docks )
			{
				if ( CanRestore( saved.Name ) is not { } dock ) continue;
				dock.IsClosed = saved.Closed;
				container.AddPinned( dock, DockSides.Pinned[bar.Side], saved.Size > 0 ? saved.Size : DefaultPinnedLength );
			}
		}
	}

	/// <summary>
	/// The dock with a name, unless the layout already had it somewhere.
	/// </summary>
	DockWidget CanRestore( string name ) => FindDockWidget( name ) is { Area: null } dock ? dock : null;

	/// <summary>
	/// Null if there are no docks for anything in it.
	/// </summary>
	DockSplitter CreateSplitter( DockLayoutState.Splitter state )
	{
		var children = new List<Widget>();
		var sizes = new List<int>();

		for ( var i = 0; i < state.Children.Count; i++ )
		{
			Widget child = state.Children[i] is DockLayoutState.Splitter inner ? CreateSplitter( inner ) : CreateArea( (DockLayoutState.Area)state.Children[i] );
			if ( child is null ) continue;

			// What was hidden may have been saved as nothing, which it shouldn't open as
			var size = state.Sizes[i];
			if ( size <= 0 ) size = DefaultPinnedLength;

			// A splitter that only has one thing left in it isn't needed
			if ( child is DockSplitter { Count: 1 } splitter )
			{
				child = splitter.WidgetAt( 0 );
				child.Parent = null;
				splitter.Destroy();
			}

			children.Add( child );
			sizes.Add( size );
		}

		if ( children.Count == 0 ) return null;
		if ( children.Count == 1 && children[0] is DockSplitter only ) return only;

		var result = new DockSplitter( state.Horizontal );
		for ( var i = 0; i < children.Count; i++ ) result.InsertWidget( i, children[i] );
		result.SetSizes( sizes.ToArray() );
		return result;
	}

	DockAreaWidget CreateArea( DockLayoutState.Area state )
	{
		DockAreaWidget area = null;

		foreach ( var saved in state.Docks )
		{
			if ( CanRestore( saved.Name ) is not { } dock ) continue;

			dock.IsClosed = saved.Closed;
			area ??= new DockAreaWidget( this );
			area.Insert( area.Docks.Count, dock );
		}

		if ( area?.Docks.FirstOrDefault( x => x.Name == state.Current && !x.IsClosed ) is { } current ) area.Current = current;
		return area;
	}
}
