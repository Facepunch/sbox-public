using System;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// A dock that's pinned to a side. It's out of sight until its tab there is hovered or clicked, and then slides out over
/// the other docks.
/// </summary>
internal sealed class DockPinned : Widget
{
	const int HandleSize = 4;

	/// <summary>
	/// The least it comes out.
	/// </summary>
	const int LeastLength = 64;

	/// <summary>
	/// How much of what's under it can always be seen.
	/// </summary>
	const int LeastLeft = 30;

	readonly DockContainer _container;
	readonly Handle _handle;

	public DockPinned( DockContainer container, DockWidget dock, Side side, int length ) : base( container )
	{
		_container = container;
		Dock = dock;
		Side = side;
		Length = length;
		ArrangesItself = true;
		Visible = false;

		Area = new DockAreaWidget( container.Manager, this ) { Container = container };
		_handle = new Handle( this );

		Area.Insert( 0, dock );
	}

	public DockWidget Dock { get; }
	public DockAreaWidget Area { get; }
	public Side Side { get; }

	/// <summary>
	/// How far it comes out.
	/// </summary>
	public int Length { get; internal set; }

	/// <summary>
	/// It comes out from the status bar (<see cref="DockDrawerBar"/>), and stays out when the mouse leaves it.
	/// </summary>
	public bool IsDrawer => Side == Side.BottomAutoHideArea && _container.Floating is null && _container.Manager.Drawers is { IsValid: true };

	/// <summary>
	/// Put it along its side of the container.
	/// </summary>
	public void Arrange( LayoutRect inner )
	{
		var room = Side.IsSideways() ? inner.Width : inner.Height;
		var length = Math.Clamp( Length, Math.Min( LeastLength, room ), Math.Max( room - LeastLeft, Math.Min( LeastLength, room ) ) );

		SetGeometry( Side switch
		{
			Side.LeftAutoHideArea => inner with { Width = length },
			Side.RightAutoHideArea => inner with { X = inner.X + inner.Width - length, Width = length },
			Side.TopAutoHideArea => inner with { Height = length },
			_ => inner with { Y = inner.Y + inner.Height - (int)(length * SlidOut), Height = length }
		} );
	}

	const float SlideSeconds = 0.12f;

	RealTimeSince _sinceSliding = SlideSeconds;
	bool _sliding;

	float SlidOut => _sliding ? MathF.Max( 1 - MathF.Pow( 1 - Math.Clamp( _sinceSliding / SlideSeconds, 0, 1 ), 3 ), 0.05f ) : 1;

	/// <summary>
	/// It's about to be shown. A drawer slides up to where it goes.
	/// </summary>
	public void StartSliding()
	{
		_sinceSliding = 0;
		_sliding = IsDrawer;
		_dragWasInside = false;
	}

	// Something being dragged has been over it since it came out
	bool _dragWasInside;

	/// <summary>
	/// Slide it up, and put it away when something's dragged out of it, as that's going to what's behind.
	/// </summary>
	[EditorEvent.Frame]
	void Frame()
	{
		if ( !IsDrawer || _container.Expanded != this ) return;

		if ( _sliding )
		{
			if ( _sinceSliding >= SlideSeconds ) _sliding = false;
			_container.ArrangePinned();
		}

		if ( !WidgetInput.Dragging )
		{
			_dragWasInside = false;
			return;
		}

		if ( ScreenRect.IsInside( Application.CursorPosition ) ) _dragWasInside = true;
		else if ( _dragWasInside ) _container.Expand( null );
	}

	void Resize( float length )
	{
		var room = Side.IsSideways() ? _container.Inner.Width : _container.Inner.Height;
		Length = (int)Math.Clamp( length, LeastLength, MathF.Max( room - LeastLeft, LeastLength ) );
		_container.ArrangePinned();
	}

	private protected override void ArrangeParts( bool contentsChanged )
	{
		var all = new LayoutRect( 0, 0, Geometry.Width, Geometry.Height );

		var (area, handle) = Side switch
		{
			Side.LeftAutoHideArea => (all with { Width = all.Width - HandleSize }, all with { X = all.Width - HandleSize, Width = HandleSize }),
			Side.RightAutoHideArea => (all with { X = HandleSize, Width = all.Width - HandleSize }, all with { Width = HandleSize }),
			Side.TopAutoHideArea => (all with { Height = all.Height - HandleSize }, all with { Y = all.Height - HandleSize, Height = HandleSize }),
			_ => (all with { Y = HandleSize, Height = all.Height - HandleSize }, all with { Height = HandleSize })
		};

		Area.SetGeometry( area );
		_handle.SetGeometry( handle );
	}

	//
	// Coming and going
	//

	protected override void OnMouseEnter()
	{
		base.OnMouseEnter();
		_container.Manager.KeepPinned();
	}

	protected override void OnMouseLeave()
	{
		base.OnMouseLeave();
		if ( !IsDrawer ) _container.Manager.HoverPinned( this, false );
	}

	protected override void OnMousePress( MouseEvent e ) => e.Accepted = true;

	/// <summary>
	/// A press anywhere else in the container puts it away. Its tab looks after itself.
	/// </summary>
	[Event( "qt.mousepressed" )]
	void OnGlobalMousePressed()
	{
		if ( _container.Expanded != this || IsUnderMouse || !_container.IsUnderMouse ) return;
		if ( _container.SideBar( Side ).IsOverTab( this ) ) return;

		_container.Expand( null );
	}

	/// <summary>
	/// The edge that's dragged to change how far it comes out.
	/// </summary>
	sealed class Handle : Widget
	{
		readonly DockPinned _pinned;
		(Vector2 Mouse, int Length)? _pressed;

		public Handle( DockPinned pinned ) : base( pinned )
		{
			_pinned = pinned;
			Cursor = pinned.Side.IsSideways() ? CursorShape.SizeH : CursorShape.SizeV;
		}

		protected override void OnMousePress( MouseEvent e )
		{
			e.Accepted = true;
			var size = _pinned.Geometry.Size;
			if ( e.LeftMouseButton ) _pressed = (e.ScreenPosition, _pinned.Side.IsSideways() ? size.Width : size.Height);
		}

		protected override void OnMouseMove( MouseEvent e )
		{
			if ( _pressed is not { } pressed ) return;

			var moved = e.ScreenPosition - pressed.Mouse;
			var outwards = _pinned.Side switch
			{
				Side.LeftAutoHideArea => moved.x,
				Side.RightAutoHideArea => -moved.x,
				Side.TopAutoHideArea => moved.y,
				_ => -moved.y
			};

			_pinned.Resize( pressed.Length + outwards );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			e.Accepted = true;
			if ( e.LeftMouseButton ) _pressed = null;
		}

		internal override void OnMouseLost() => _pressed = null;

		protected override void OnPaint()
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.WindowBackground );
			Paint.DrawRect( LocalRect );

			Paint.SetBrush( Theme.Border );
			Paint.DrawRect( _pinned.Side switch
			{
				Side.LeftAutoHideArea => LocalRect with { Left = Width - 1 },
				Side.RightAutoHideArea => LocalRect with { Width = 1 },
				Side.TopAutoHideArea => LocalRect with { Top = Height - 1 },
				_ => LocalRect with { Height = 1 }
			} );
		}
	}
}
