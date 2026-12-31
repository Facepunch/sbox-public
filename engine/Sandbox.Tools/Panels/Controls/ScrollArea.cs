using System;

namespace Editor;

/// <summary>
/// A widget that can scroll its <see cref="Canvas"/>.
/// </summary>
public class ScrollArea : Frame
{
	/// <summary>
	/// How far a small step of the scroll bars goes.
	/// </summary>
	const int Step = 20;

	/// <summary>
	/// About the height of a line of text, which its size is measured in when nothing says what it should be.
	/// </summary>
	const int LineHeight = 16;

	readonly ScrollBarPair _bars;
	readonly ScrollViewport _viewport;

	bool _arranging;

	/// <summary>
	/// The bar down the right.
	/// </summary>
	public ScrollBar VerticalScrollbar { get; init; }

	/// <summary>
	/// The bar along the bottom.
	/// </summary>
	public ScrollBar HorizontalScrollbar { get; init; }

	/// <summary>
	/// The default scroll area constructor
	/// </summary>
	public ScrollArea( Widget parent ) : base( parent )
	{
		SetSizeMode( SizeMode.Flexible, SizeMode.Flexible );
		FocusMode = FocusMode.TabOrClick;

		ArrangesItself = true;

		_viewport = new ScrollViewport( this );
		_bars = new ScrollBarPair( this, Arrange );

		VerticalScrollbar = _bars.Vertical;
		HorizontalScrollbar = _bars.Horizontal;
		VerticalScrollbar.SingleStep = HorizontalScrollbar.SingleStep = Step;
		VerticalScrollbar.ValueChanged = HorizontalScrollbar.ValueChanged = PlaceCanvas;
	}

	Widget _canvas;

	/// <summary>
	/// The content widget to scroll.
	/// </summary>
	public Widget Canvas
	{
		get => _canvas is { IsValid: true } ? _canvas : null;
		set
		{
			if ( value is not null )
			{
				Assert.False( value == this, "Tried to set scrollarea canvas to itself!" );
				Assert.False( value.IsAncestorOf( this ), "Tried to set scrollarea canvas to a parent of itself!" );
			}

			if ( _canvas == value ) return;

			var old = Canvas;
			_canvas = value;
			old?.Destroy();

			VerticalScrollbar.Value = 0;
			HorizontalScrollbar.Value = 0;

			if ( value is not null ) value.Parent = _viewport;
			UpdateGeometry();
			Arrange();
		}
	}

	/// <inheritdoc cref="BaseScrollWidget.HorizontalScrollbarMode"/>
	public ScrollbarMode HorizontalScrollbarMode
	{
		get => _bars.HorizontalMode;
		set => _bars.HorizontalMode = value;
	}

	/// <inheritdoc cref="BaseScrollWidget.VerticalScrollbarMode"/>
	public ScrollbarMode VerticalScrollbarMode
	{
		get => _bars.VerticalMode;
		set => _bars.VerticalMode = value;
	}

	private protected override void ArrangeParts( bool contentsChanged ) => Arrange();

	/// <summary>
	/// Fit the canvas to the space there is, or as near as it can be, and the scroll bars to that.
	/// </summary>
	void Arrange()
	{
		if ( _arranging || _bars is null ) return;
		_arranging = true;

		// A bar takes space, which can mean the other one's needed, or neither
		for ( var i = 0; i < 4; i++ )
		{
			_viewport.SetGeometry( new LayoutRect( 0, 0, _bars.Area.Width, _bars.Area.Height ) );
			FitCanvas();
			if ( !_bars.Arrange() ) break;
		}

		PlaceCanvas();
		_arranging = false;
	}

	void FitCanvas()
	{
		if ( Canvas is not { } canvas )
		{
			SetRange( HorizontalScrollbar, 0, _bars.Area.Width );
			SetRange( VerticalScrollbar, 0, _bars.Area.Height );
			return;
		}

		var area = _bars.Area;
		var largest = _bars.LargestArea;
		var min = WidgetItem.LeastSize( canvas );
		var max = WidgetItem.MostSize( canvas );

		if ( canvas.HasHeightForWidth )
		{
			var fitted = area.AtLeast( min ).AtMost( max );
			var height = canvas.HeightForWidth( fitted.Width );

			if ( VerticalScrollbarMode == ScrollbarMode.Auto )
			{
				// If it only fits beside the scroll bar, and not without it, the bar would come and go for ever.
				// Somewhere in between is a width where it fits.
				var spare = VerticalScrollbar.Thickness;
				var width = largest.AtLeast( min ).AtMost( max );

				if ( canvas.HeightForWidth( width.Width - spare ) <= largest.Height )
				{
					for ( ; height > largest.Height && spare > 0; spare-- )
					{
						width = width with { Width = width.Width - 1 };
						height = canvas.HeightForWidth( width.Width );
					}
				}

				max = new LayoutSize( width.Width, Math.Max( width.Height, height ) );
			}

			min = new LayoutSize( fitted.Width, Math.Max( fitted.Height, height ) );
		}

		// It would all fit without them
		if ( largest.AtLeast( min ) == largest && largest.AtMost( max ) == largest ) area = largest;

		var size = area.AtLeast( min ).AtMost( max );
		canvas.SetGeometry( canvas.Geometry with { Width = size.Width, Height = size.Height } );

		SetRange( HorizontalScrollbar, canvas.Geometry.Width - area.Width, area.Width );
		SetRange( VerticalScrollbar, canvas.Geometry.Height - area.Height, area.Height );
	}

	static void SetRange( ScrollBar bar, int maximum, int page )
	{
		bar.PageStep = page;
		bar.Maximum = Math.Max( maximum, 0 );
	}

	void PlaceCanvas()
	{
		if ( Canvas is not { } canvas ) return;
		canvas.Position = new Vector2( -HorizontalScrollbar.Value, -VerticalScrollbar.Value );
	}

	private protected override LayoutSize BaseSizeHint()
	{
		var size = Canvas?.QuerySizeHint().AtLeast( default ) ?? new( 12 * LineHeight, 8 * LineHeight );
		if ( VerticalScrollbarMode == ScrollbarMode.On ) size = size with { Width = size.Width + VerticalScrollbar.Thickness };
		if ( HorizontalScrollbarMode == ScrollbarMode.On ) size = size with { Height = size.Height + HorizontalScrollbar.Thickness };

		return size.AtMost( new( 36 * LineHeight, 24 * LineHeight ) );
	}

	private protected override LayoutSize BaseMinimumSizeHint() => _bars.MinimumSize;

	protected override void OnMouseWheel( WheelEvent e )
	{
		// Sideways if that's how it was scrolled, or if there's nowhere else to go
		var sideways = e.HasAlt || (e.AngleDelta.x != 0 && MathF.Abs( e.AngleDelta.x ) > MathF.Abs( e.AngleDelta.y ));
		var delta = e.AngleDelta.y != 0 && !(sideways && !e.HasAlt) ? e.AngleDelta.y : e.AngleDelta.x;

		if ( (sideways ? HorizontalScrollbar : VerticalScrollbar).Scroll( delta ) ) e.Accept();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		var bar = e.Key is KeyCode.Left or KeyCode.Right ? HorizontalScrollbar : VerticalScrollbar;

		var value = e.Key switch
		{
			KeyCode.Up or KeyCode.Left => bar.Value - bar.SingleStep,
			KeyCode.Down or KeyCode.Right => bar.Value + bar.SingleStep,
			KeyCode.PageUp => bar.Value - bar.PageStep,
			KeyCode.PageDown => bar.Value + bar.PageStep,
			KeyCode.Home => bar.Minimum,
			KeyCode.End => bar.Maximum,
			_ => (int?)null
		};

		if ( value is null )
		{
			base.OnKeyPress( e );
			return;
		}

		bar.Value = value.Value;
		e.Accepted = true;
	}

	/// <summary>
	/// Scroll the least that brings a widget in the canvas into view, with some space around it.
	/// </summary>
	public void MakeVisible( Widget widget )
	{
		if ( widget is null || Canvas is not { } canvas || (widget != canvas && !widget.IsDescendantOf( canvas )) ) return;

		// It may have been added or moved since the last frame
		PostedEvents.Flush();
		MakeVisible( new Rect( widget.WindowOffset - canvas.WindowOffset, widget.Size ), 50 );
	}

	/// <summary>
	/// Scroll the least that brings a position on the canvas into view, with some space around it.
	/// </summary>
	public void MakeVisible( Vector3 pos ) => MakeVisible( new Rect( pos.x.CeilToInt(), pos.y.CeilToInt(), 0, 0 ), 50 );

	void MakeVisible( Rect rect, int margin )
	{
		HorizontalScrollbar.Value = Reveal( HorizontalScrollbar.Value, _viewport.Geometry.Width, rect.Left, rect.Right, margin );
		VerticalScrollbar.Value = Reveal( VerticalScrollbar.Value, _viewport.Geometry.Height, rect.Top, rect.Bottom, margin );
	}

	static int Reveal( int scroll, int view, float start, float end, int margin )
	{
		// More than there's room for: the start of it
		if ( end - start + margin * 2 > view ) margin = Math.Max( 0, (int)(view - (end - start)) / 2 );

		if ( start - margin < scroll || end - start > view ) return (int)start - margin;
		if ( end + margin > scroll + view ) return (int)MathF.Ceiling( end ) + margin - view;
		return scroll;
	}

	/// <summary>
	/// What the canvas shows through. When the canvas wants to be another size, it's the scroll area that sees to it.
	/// </summary>
	sealed class ScrollViewport : Widget
	{
		readonly ScrollArea _area;

		public ScrollViewport( ScrollArea area ) : base( area )
		{
			_area = area;
			Name = "qt_scrollarea_viewport";
		}

		private protected override void ArrangeParts( bool contentsChanged )
		{
			if ( !contentsChanged ) return;
			_area.UpdateGeometry();
			_area.Arrange();
		}

		private protected override void OnChildrenChanged()
		{
			base.OnChildrenChanged();
			if ( Visible ) RequestLayout();
		}
	}
}
