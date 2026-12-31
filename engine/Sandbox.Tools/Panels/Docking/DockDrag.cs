using System;
using Feature = Editor.DockManager.DockWidgetFeature;

namespace Editor;

/// <summary>
/// Docks on their way somewhere else: one by its tab, several by their title bar, or a whole floating window.
/// </summary>
internal sealed class DockDrag
{
	/// <summary>
	/// How far the mouse goes with the button held before it's a drag.
	/// </summary>
	public const float StartDistance = 15;

	readonly DockManager _manager;
	readonly DockWidget _dock;
	readonly DockAreaWidget _area;
	readonly DockFloatingWindow _window;

	// Where the mouse is in what's dragged
	readonly Vector2 _offset;
	readonly Vector2 _size;
	readonly Vector2 _windowStart;
	readonly DockDragPreview _preview;

	DockSnapPreview _snapPreview;
	Rect? _snap;
	bool _snapMaximizes;

	DockContainer _over;
	DockPlace? _target;

	/// <summary>
	/// The one going on, if there is one.
	/// </summary>
	public static DockDrag Current { get; private set; }

	DockDrag( DockManager manager, DockWidget dock, DockAreaWidget area, DockFloatingWindow window, Vector2 offset )
	{
		_manager = manager;
		_dock = dock;
		_area = area;
		_window = window;
		_offset = offset;

		if ( window is not null )
		{
			_windowStart = window.Position;
			return;
		}

		var from = area ?? dock.Area;
		_size = from.Visible ? from.Size : new Vector2( 400, 300 );
		_preview = new DockDragPreview( manager, dock ?? area.Current, _size );
	}

	public static void Start( DockWidget dock, Vector2 offset )
	{
		// All of an area is dragged when there's only one dock in it. Closed ones stay, to open where they were.
		if ( dock.Area is { Pinned: null, Docks.Count: 1 } area ) Begin( new DockDrag( dock.GetDockManager(), null, area, null, offset ) );
		else Begin( new DockDrag( dock.GetDockManager(), dock, null, null, offset ) );
	}

	public static void Start( DockAreaWidget area, Vector2 offset ) => Begin( new DockDrag( area.Manager, null, area, null, offset ) );
	public static void Start( DockFloatingWindow window, Vector2 offset ) => Begin( new DockDrag( window.Manager, null, null, window, offset ) );

	static void Begin( DockDrag drag )
	{
		Current?.Cancel();
		Current = drag;
		WidgetInput.OnEscape = drag.Cancel;

		foreach ( var window in drag._manager.Floating ) drag.PutAway( window.Container );
		drag.PutAway( drag._manager.Main );
	}

	/// <summary>
	/// A pinned dock that's out is in the way, unless it's the one that's dragged: that has the mouse.
	/// </summary>
	void PutAway( DockContainer container )
	{
		if ( container.Expanded is not { } pinned || pinned.Area == _area || pinned.Dock == _dock ) return;
		container.Expand( null );
	}

	/// <summary>
	/// The area that's being dragged, all of it that's open.
	/// </summary>
	public DockAreaWidget WholeArea => _area ?? (_dock?.Area is { Pinned: null, OpenCount: 1 } area ? area : null);

	/// <summary>
	/// Whether everything dragged can do something.
	/// </summary>
	public bool Has( Feature feature )
	{
		if ( _dock is not null ) return _dock.Has( feature );
		if ( _area is not null ) return _area.Has( feature );
		return _window.Container.Docks.All( x => x.IsClosed || x.Has( feature ) );
	}

	public void Move( Vector2 screenPosition )
	{
		if ( _window is not null )
		{
			var others = _manager.Floating.Where( x => x != _window && !x.Hidden ).Select( static x => x.ScreenRect );
			_window.Position = DockSnap.Stick( new Rect( screenPosition - _offset, _window.Size ), others );
		}
		else
		{
			_preview.Follow( screenPosition - _offset );
		}

		var over = Has( Feature.Movable ) ? _manager.ContainerAt( screenPosition, _window ) : null;

		if ( over != _over )
		{
			_over?.Overlay.Stop();
			_over = over;
		}

		_target = over?.Overlay.Track( this, screenPosition );
		ShowSnap( _target is null && Has( Feature.Floatable ) ? DockSnap.ZoneAt( screenPosition, out _snapMaximizes ) : null );
	}

	void ShowSnap( Rect? zone )
	{
		if ( zone == _snap ) return;
		_snap = zone;

		if ( zone is not { } rect )
		{
			_snapPreview?.Hide();
			return;
		}

		_snapPreview ??= new DockSnapPreview( _manager );
		_snapPreview.ShowAt( rect );
	}

	public void Drop( Vector2 screenPosition )
	{
		Move( screenPosition );
		var (target, snap, maximizes) = (_target, _snap, _snapMaximizes);
		End();

		using var _ = PostedEvents.Dispatch();

		if ( target is { } to )
		{
			if ( _dock is not null ) _manager.Drop( _dock, to );
			else if ( _area is not null ) _manager.Drop( _area, to );
			else _manager.Drop( _window, to );
			return;
		}

		var window = _window;

		// Dropped nowhere in particular. A window already has its own place.
		if ( window is null )
		{
			if ( !Has( Feature.Floatable ) ) return;

			var rect = new Rect( screenPosition - _offset, _size );
			if ( _area is not null && _area.IsOnlyArea && _area.Container.Floating is { } own )
			{
				window = own;
				window.PlaceContents( rect );
			}
			else
			{
				window = _dock is not null ? _manager.Float( _dock, rect ) : _manager.Float( _area, rect );
				window.BringToFront();
			}
		}

		if ( snap is { } zone ) window.SnapTo( zone, maximizes );
	}

	public void Cancel()
	{
		if ( Current != this ) return;

		if ( _window is { IsValid: true } ) _window.Position = _windowStart;
		End();
	}

	void End()
	{
		if ( Current != this ) return;
		Current = null;
		WidgetInput.OnEscape = null;

		if ( _over is { IsValid: true } ) _over.Overlay.Stop();
		_over = null;
		_target = null;
		_snap = null;
		_snapPreview?.Destroy();
		_preview?.Destroy();
	}
}

/// <summary>
/// Follows the mouse while docks are dragged, as big as they'd be.
/// </summary>
internal sealed class DockDragPreview : Widget
{
	const WindowFlags Flags = WindowFlags.Tool | WindowFlags.FramelessWindowHint | WindowFlags.WindowTransparentForInput
		| WindowFlags.WindowDoesNotAcceptFocus | WindowFlags.NoDropShadowWindowHint;

	readonly DockWidget _dock;

	public DockDragPreview( DockManager manager, DockWidget dock, Vector2 size ) : base( false )
	{
		Create( manager, Flags );
		_dock = dock;
		ShowWithoutActivating = true;
		DisableWindowActivation();
		WindowOpacity = 0.6f;
		Size = size;
	}

	public void Follow( Vector2 position )
	{
		Position = position;
		if ( Hidden ) Show();
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.SurfaceBackground );
		Paint.DrawRect( LocalRect );

		var title = LocalRect with { Height = DockTitleBar.TitleHeight };
		Paint.SetBrush( Theme.TabBackground );
		Paint.DrawRect( title );

		Paint.SetPen( Theme.Text );
		Paint.SetDefaultFont( weight: 500 );
		Paint.DrawText( title.Shrink( 10, 2, 4, 0 ), _dock.WindowTitle, TextFlag.LeftCenter | TextFlag.SingleLine );

		Paint.ClearBrush();
		Paint.SetPen( DockDropOverlay.BorderColor, 1 );
		Paint.DrawRect( LocalRect.Shrink( 0.5f ) );
	}
}
