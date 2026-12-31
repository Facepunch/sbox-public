using System;

namespace Editor;

/// <summary>
/// A widget with scroll bars, that draws what they're scrolled to itself.
/// </summary>
public partial class BaseScrollWidget : Frame
{
	readonly ScrollBarPair _bars;

	/// <summary>
	/// The vertical scroll bar.
	/// </summary>
	public ScrollBar VerticalScrollbar { get; init; }

	/// <summary>
	/// The horizontal scroll bar.
	/// </summary>
	public ScrollBar HorizontalScrollbar { get; init; }

	/// <summary>
	/// Whether the mouse wheel and Page Up and Down glide to where they're going.
	/// </summary>
	public bool SmoothScrolling { get; set; } = true;

	/// <summary>
	/// The default scroll widget constructor
	/// </summary>
	public BaseScrollWidget( Widget parent = null ) : base( parent )
	{
		SetSizeMode( SizeMode.Flexible, SizeMode.Flexible );
		FocusMode = FocusMode.TabOrClick;

		_bars = new ScrollBarPair( this, () => _bars?.Arrange() );
		VerticalScrollbar = _bars.Vertical;
		HorizontalScrollbar = _bars.Horizontal;

		// Nothing to scroll until something says there is
		VerticalScrollbar.Maximum = HorizontalScrollbar.Maximum = 0;
		VerticalScrollbar.ValueChanged = HorizontalScrollbar.ValueChanged = Scrolled;

		MouseTracking = true;
	}

	/// <summary>
	/// <see cref="HorizontalScrollbar"/> mode.
	/// </summary>
	public ScrollbarMode HorizontalScrollbarMode
	{
		get => _bars.HorizontalMode;
		set => _bars.HorizontalMode = value;
	}

	/// <summary>
	/// <see cref="VerticalScrollbar"/> mode.
	/// </summary>
	public ScrollbarMode VerticalScrollbarMode
	{
		get => _bars.VerticalMode;
		set => _bars.VerticalMode = value;
	}

	private protected override void ArrangeParts( bool contentsChanged ) => _bars.Arrange();

	private protected override LayoutSize BaseSizeHint() => new( 256, 192 );
	private protected override LayoutSize BaseMinimumSizeHint() => _bars.MinimumSize;

	void Scrolled()
	{
		Update();
		Guard.Run( this, static x => x.OnScrollChanged() );
	}

	/// <summary>
	/// Called when the scroll position has changed.
	/// </summary>
	protected virtual void OnScrollChanged()
	{

	}

	//
	// smooth scrolling
	//

	/// <summary>
	/// The smooth scrolling wants to move by this amount
	/// </summary>
	public float SmoothScrollTarget { get; set; }

	/// <summary>
	/// We save off the scroll value to a float during smooth scroll so it can
	/// keep hold of fractions, that way we don't get chunky rounding errors.
	/// </summary>
	float SmoothValue;

	protected override void OnMouseWheel( WheelEvent e )
	{
		if ( !SmoothScrolling )
		{
			base.OnMouseWheel( e );
			return;
		}

		e.Accept();

		if ( e.Delta < 0 ) SmoothScrollTarget += VerticalScrollbar.SingleStep;
		else SmoothScrollTarget -= VerticalScrollbar.SingleStep;
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		float? distance = !SmoothScrolling ? null : e.Key switch
		{
			KeyCode.PageDown => VerticalScrollbar.PageStep,
			KeyCode.PageUp => -VerticalScrollbar.PageStep,
			KeyCode.Home => VerticalScrollbar.Minimum - VerticalScrollbar.Value,
			KeyCode.End => VerticalScrollbar.Maximum - VerticalScrollbar.Value,
			_ => null
		};

		if ( distance is null )
		{
			base.OnKeyPress( e );
			return;
		}

		SmoothScrollTarget += distance.Value;
		e.Accepted = true;
	}

	float smoothScrollVelocity;
	float lastScrollbarValue = 0.0f;

	/// <summary>
	/// Carry on scrolling to where it was asked to. Called every frame.
	/// </summary>
	[EditorEvent.Frame]
	public virtual void ScrollingFrame()
	{
		if ( !IsValid )
			return;

		if ( VerticalScrollbar is not { IsValid: true } )
			return;

		const float scrollTime = 0.2f;

		//
		// Scrollbar value changed, obey the scrollbar
		//
		if ( lastScrollbarValue != VerticalScrollbar.Value )
		{
			lastScrollbarValue = VerticalScrollbar.Value;
			SmoothScrollTarget = 0;
			SmoothValue = lastScrollbarValue;
			OnScrollChanged();
			return;
		}

		if ( SmoothScrollTarget.AlmostEqual( 0.0f, 0.01f ) )
		{
			//
			// Sync this in case the user drags the scrollbar manually
			//
			SmoothValue = VerticalScrollbar.Value;
			return;
		}

		var dest = MathX.SmoothDamp( SmoothScrollTarget, 0, ref smoothScrollVelocity, scrollTime, RealTime.Delta );

		var difference = SmoothScrollTarget - dest;
		SmoothScrollTarget = dest;

		SmoothValue += difference;
		if ( SmoothValue < VerticalScrollbar.Minimum ) SmoothValue = VerticalScrollbar.Minimum;
		if ( SmoothValue > VerticalScrollbar.Maximum ) SmoothValue = VerticalScrollbar.Maximum;

		VerticalScrollbar.Value = (int)SmoothValue;
		lastScrollbarValue = VerticalScrollbar.Value;
	}
}
