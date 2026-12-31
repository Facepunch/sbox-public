using System;

namespace Editor;

/// <summary>
/// A bar that picks a position in a range. The ones in a <see cref="ScrollArea"/> are kept up to date by it.
/// </summary>
public partial class ScrollBar : Widget
{
	/// <summary>
	/// How thick a scroll bar is, unless a stylesheet says otherwise.
	/// </summary>
	const int DefaultThickness = 8;

	// How long the mouse is held on the track before it goes again, and how often after that
	const float RepeatDelay = 0.5f;
	const float RepeatInterval = 0.05f;

	readonly bool _vertical;

	int _value;
	int _maximum = 99;

	// Where in the handle it was taken hold of, or null when it isn't
	int? _held;

	// Going a page at a time towards the mouse
	int _paging;
	Vector2 _mouse;
	RealTimeUntil _nextPage;

	/// <summary>
	/// The value changed, whoever changed it.
	/// </summary>
	internal Action ValueChanged { get; set; }

	/// <summary>
	/// The range changed.
	/// </summary>
	internal Action RangeChanged { get; set; }

	internal ScrollBar( Widget parent, bool vertical ) : base( parent )
	{
		_vertical = vertical;
		Cursor = CursorShape.Arrow;
	}

	/// <summary>
	/// The smallest <see cref="Value"/>.
	/// </summary>
	public int Minimum
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			_maximum = Math.Max( _maximum, value );
			OnRange();
		}
	}

	/// <summary>
	/// The largest <see cref="Value"/>.
	/// </summary>
	public int Maximum
	{
		get => _maximum;
		set
		{
			if ( _maximum == value ) return;
			_maximum = value;
			if ( Minimum > value ) Minimum = value;
			else OnRange();
		}
	}

	void OnRange()
	{
		Update();
		RangeChanged?.Invoke();
		Value = _value;
	}

	/// <summary>
	/// Where the bar is, between <see cref="Minimum"/> and <see cref="Maximum"/>.
	/// </summary>
	public int Value
	{
		get => _value;
		set
		{
			value = Math.Clamp( value, Minimum, _maximum );
			if ( !_gliding ) _goal = null;
			if ( _value == value ) return;

			_value = value;
			Update();
			ValueChanged?.Invoke();
		}
	}

	/// <summary>
	/// Where the handle is. The same as <see cref="Value"/>, as that follows it while it's dragged.
	/// </summary>
	public int SliderPosition
	{
		get => Value;
		set => Value = value;
	}

	/// <summary>
	/// How far a press beside the handle goes, or Page Down. How much of the range is in view, which sizes the handle.
	/// </summary>
	public int PageStep
	{
		get;
		set
		{
			value = Math.Abs( value );
			if ( field == value ) return;
			field = value;
			Update();
		}
	} = 10;

	/// <summary>
	/// How far a small step goes. The mouse wheel takes three.
	/// </summary>
	public int SingleStep { get; set; } = 1;

	StyleState Direction => _vertical ? StyleState.Vertical : StyleState.Horizontal;

	internal override StyleState StyleState => base.StyleState | Direction;

	/// <summary>
	/// How much room it takes up beside what it scrolls.
	/// </summary>
	internal int Thickness => LayoutSize.ToUnit( (_vertical ? ComputedStyle.Width : ComputedStyle.Height) ?? DefaultThickness );

	private protected override LayoutSize BaseSizeHint() => _vertical ? new( Thickness, Thickness * 3 ) : new( Thickness * 3, Thickness );
	private protected override LayoutSize BaseMinimumSizeHint() => BaseSizeHint();

	/// <summary>
	/// Where the handle can go.
	/// </summary>
	Rect Track => ComputedStyle.ContentRect( LocalRect );

	(int Start, int Length) Handle()
	{
		var track = Track;
		var length = (int)(_vertical ? track.Height : track.Width);
		var range = (long)_maximum - Minimum;
		if ( range <= 0 || length <= 0 ) return (0, Math.Max( length, 0 ));

		var style = PartStyle( "handle", Direction );
		var least = LayoutSize.ToUnit( (_vertical ? style.MinHeight : style.MinWidth) ?? DefaultThickness );

		var size = Math.Clamp( (int)(length * (long)PageStep / (range + PageStep)), Math.Min( least, length ), length );
		return ((int)((_value - (long)Minimum) * (length - size) / range), size);
	}

	Rect HandleRect()
	{
		var track = Track;
		var (start, length) = Handle();
		return _vertical ? new Rect( track.Left, track.Top + start, track.Width, length ) : new Rect( track.Left + start, track.Top, length, track.Height );
	}

	private protected override void DrawContents( Painter painter, Rect rect, float scale )
	{
		var state = Direction;
		if ( IsUnderMouse ) state |= StyleState.Hover;
		if ( _held is not null ) state |= StyleState.Pressed;

		var handle = HandleRect();
		PartStyle( "handle", state ).DrawBox( painter, new Rect( rect.Position + handle.Position * scale, handle.Size * scale ), scale );
	}

	int Along( Vector2 position ) => (int)(_vertical ? position.y - Track.Top : position.x - Track.Left);

	protected override void OnMousePress( MouseEvent e )
	{
		e.Accepted = true;
		if ( _maximum <= Minimum ) return;

		var (start, length) = Handle();
		_mouse = e.LocalPosition;

		if ( e.MiddleMouseButton )
		{
			// Straight to where it was pressed
			_held = length / 2;
			DragTo( _mouse );
		}
		else if ( e.LeftMouseButton )
		{
			var at = Along( _mouse );

			if ( at >= start && at < start + length )
			{
				_held = at - start;
			}
			else
			{
				_paging = at < start ? -1 : 1;
				Page();
				_nextPage = RepeatDelay;
			}
		}

		Update();
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		_mouse = e.LocalPosition;
		if ( _held is not null ) DragTo( _mouse );
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		e.Accepted = true;
		_held = null;
		_paging = 0;
		Update();
	}

	void DragTo( Vector2 position )
	{
		var track = Track;
		var (_, length) = Handle();
		var room = (int)(_vertical ? track.Height : track.Width) - length;
		if ( room <= 0 || _held is not { } held ) return;

		var at = Math.Clamp( Along( position ) - held, 0, room );
		Value = Minimum + (int)MathF.Round( at * (float)((long)_maximum - Minimum) / room );
	}

	/// <summary>
	/// Go a page towards the mouse, until the handle gets there.
	/// </summary>
	void Page()
	{
		var (start, length) = Handle();
		var at = Along( _mouse );
		if ( _paging < 0 ? at >= start : at < start + length ) return;

		Value += _paging * PageStep;
	}

	internal override void OnHeld()
	{
		if ( _paging == 0 || _nextPage > 0 ) return;
		_nextPage = RepeatInterval;
		Page();
	}

	protected override void OnMouseWheel( WheelEvent e )
	{
		if ( Scroll( _vertical || e.AngleDelta.x == 0 ? e.AngleDelta.y : e.AngleDelta.x ) ) e.Accept();
	}

	float _scrolled;

	/// <summary>
	/// Scroll with the mouse wheel: 120 is a notch. Whether it went anywhere.
	/// </summary>
	internal bool Scroll( float delta )
	{
		if ( delta == 0 || _maximum <= Minimum ) return false;

		// A touchpad sends less than a unit at a time. It's kept, unless it turned round.
		var distance = -delta / 120 * SingleStep * 3;
		if ( _scrolled * distance < 0 ) _scrolled = 0;
		_scrolled += Math.Clamp( distance, -PageStep, PageStep );

		var whole = (int)_scrolled;
		_scrolled -= whole;

		var from = _goal ?? _value;
		var to = Math.Clamp( from + whole, Minimum, _maximum );
		if ( to != from ) GlideTo( to );
		if ( to != from ) return true;

		if ( _value == Minimum || _value == _maximum ) _scrolled = 0;
		return whole == 0 && _scrolled != 0;
	}

	// Where the wheel is taking it, while it's on its way
	int? _goal;
	float _at;
	bool _gliding;
	static readonly List<ScrollBar> _moving = new();

	void GlideTo( int value )
	{
		if ( !CanAnimate )
		{
			Value = value;
			return;
		}

		if ( _goal is null ) _at = _value;
		_goal = value;
		if ( !_moving.Contains( this ) ) _moving.Add( this );
	}

	static RealTimeSince _sinceGlide;

	/// <summary>
	/// Move the ones the wheel was turned on closer to where they're going.
	/// </summary>
	internal static void GlideAll()
	{
		var passed = MathF.Min( _sinceGlide, 0.05f );
		_sinceGlide = 0;

		for ( var i = _moving.Count - 1; i >= 0; i-- )
		{
			var bar = _moving[i];
			if ( !bar.IsValid || !bar.Glide( passed ) ) _moving.RemoveAt( i );
		}
	}

	bool Glide( float seconds )
	{
		if ( _goal is not { } goal ) return false;

		_at += (goal - _at) * (1 - MathF.Exp( -seconds * 22 ));
		var arrived = MathF.Abs( goal - _at ) < 0.75f;

		_gliding = true;
		Value = arrived ? goal : (int)MathF.Round( _at );
		_gliding = false;

		if ( arrived ) _goal = null;
		return !arrived;
	}

	protected override void OnContextMenu( ContextMenuEvent e ) => e.Accepted = true;
}
