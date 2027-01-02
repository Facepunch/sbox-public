namespace Sandbox.UI;

// Opt in to step-sized drags separately from the ordinary slider [Step].
internal sealed class ScrubStepAttribute( float step, Func<int, RangeAttribute> range ) : StepAttribute( step )
{
	internal RangeAttribute RangeFor( string component ) => range( component switch { "y" => 1, "z" => 2, "w" => 3, _ => 0 } );
}

/// <summary>
/// Dragging the label in front of a number pushes its value up and down, the same as the
/// editor's number widgets. Holding the right button at the same time moves it in finer steps.
/// </summary>
public partial class NumberEntry
{
	/// <summary>
	/// How much one pixel of drag is worth when there's no range to work it out from.
	/// </summary>
	const float DefaultStep = 0.01f;

	/// <summary>
	/// How much finer the step gets while the right button is held.
	/// </summary>
	const float FineScale = 0.1f;

	float _scrubValue;
	float _step;
	RangeAttribute _scrubRange;

	// A UI increment can be smaller than the tolerance used by SnapToGrid.
	internal static float SnapToStep( float value, float step )
	{
		if ( step <= 0 || !float.IsFinite( step ) ) return value;
		var snapped = System.MathF.Round( value / step ) * step;
		if ( !float.IsFinite( snapped ) ) return value;
		return snapped == 0 ? 0 : snapped;
	}

	/// <summary>
	/// Is this position over the label in front of the number - the part you drag?
	/// </summary>
	bool IsOnScrubHandle( Vector2 screenPosition )
	{
		if ( !PrefixLabel.IsValid() ) return false;

		return PrefixLabel.Box.Rect.IsInside( screenPosition );
	}

	/// <summary>
	/// What one pixel of drag is worth. A ranged number covers its range over a thousand
	/// pixels, anything else moves in hundredths.
	/// </summary>
	float ScrubStep
	{
		get
		{
			if ( MinValue.HasValue && MaxValue.HasValue )
				return (MaxValue.Value - MinValue.Value) / 1000.0f;

			return DefaultStep;
		}
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( CanEdit && e.Button == "mouseleft" && IsOnScrubHandle( ScreenMousePosition ) )
		{
			// Vector entries edit a component, but the step belongs to the whole property.
			var property = Parent is VectorControl vector ? vector.Property : Property;
			var step = property?.GetAttributes<ScrubStepAttribute>().FirstOrDefault();
			_step = step?.Step ?? 0;
			_scrubRange = step?.RangeFor( Property?.Name );
			_scrubValue = CurrentValue();
			SetMouseCapture( true );

			// Typing and scrubbing at the same time makes no sense
			Blur();

			e.StopPropagation();
			return;
		}

		base.OnMouseDown( e );
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		// The cursor says the label is a handle before you press it
		Style.Cursor = IsOnScrubHandle( ScreenMousePosition ) ? "ew-resize" : null;

		if ( HasMouseCapture )
		{
			if ( CanEdit ) Scrub( e.MouseDelta.x * ScaleFromScreen );
			e.StopPropagation();
			return;
		}

		base.OnMouseMove( e );
	}

	/// <summary>
	/// Release the cursor if the entry becomes read-only during a drag.
	/// </summary>
	public override void Tick()
	{
		base.Tick();

		if ( HasMouseCapture && !CanEdit ) SetMouseCapture( false );
	}

	void Scrub( float moved )
	{
		if ( moved == 0 ) return;

		// Accumulate fractional movement so slow drags can still reach the next increment.
		const float pixelsPerStep = 4;
		var step = _step > 0 ? _step / pixelsPerStep : ScrubStep;
		if ( UISystem.Input.RightMouseDown ) step *= FineScale;

		var min = _scrubRange?.Min ?? MinValue;
		var max = _scrubRange?.Max ?? MaxValue;
		_scrubValue += moved * step;
		_scrubValue = _scrubValue.Clamp( min ?? _scrubValue, max ?? _scrubValue );

		var value = SnapToStep( _scrubValue, _step );
		SetValue( value.Clamp( min ?? value, max ?? value ) );
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( HasMouseCapture )
		{
			if ( e.MouseButton == MouseButtons.Left ) SetMouseCapture( false );
			e.StopPropagation();
			return;
		}

		base.OnMouseUp( e );
	}

	/// <summary>
	/// Selection is driven from the surface rather than through mouse events, so stopping those
	/// isn't enough - a scrub would drag-select the text underneath it too.
	/// </summary>
	protected override void OnDragSelect( SelectionEvent e )
	{
		if ( HasMouseCapture ) return;

		base.OnDragSelect( e );
	}

	/// <summary>
	/// The number as it stands, from the property if there is one.
	/// </summary>
	float CurrentValue()
	{
		if ( Property is not null ) return Property.As.Float;

		return float.TryParse( Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value ) ? value : 0.0f;
	}

	/// <summary>
	/// Write a scrubbed value out, rounded when this is a whole number entry.
	/// </summary>
	void SetValue( float value )
	{
		if ( WholeNumbers ) value = MathF.Round( value );

		if ( Property is not null )
		{
			Property.As.Float = value;
		}

		Text = value.ToString( WholeNumbers ? "0" : NumberFormat, System.Globalization.CultureInfo.InvariantCulture );

		OnValueChanged();
	}
}
