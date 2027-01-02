using System;

namespace Editor;

[CustomEditor( typeof( float ) )]
[CustomEditor( typeof( decimal ) )]
[CustomEditor( typeof( double ) )]
public class FloatControlWidget : StringControlWidget
{
	public Color HighlightColor { get; set; }

	/// <summary>
	/// Green and blue only say what type of number it is.
	/// </summary>
	Color SliderColor => HighlightColor == Theme.Green || HighlightColor == Theme.Blue ? Theme.TextControl : HighlightColor;

	/// <summary>
	/// Have a strip of <see cref="HighlightColor"/> down the left instead of the icon or label. It's for things like the
	/// axes of a vector, where the colour already says which one it is.
	/// </summary>
	public bool HasStrip
	{
		get;
		set
		{
			field = value;
			OnHandleChanged();
		}
	}

	/// <summary>
	/// There's nothing on the left to drag, so there's a grip that shows under the mouse.
	/// </summary>
	bool HasGrip => !HasStrip && string.IsNullOrEmpty( Icon ) && string.IsNullOrEmpty( Label );

	/// <summary>
	/// How wide the part on the left is, that's dragged to change the value.
	/// </summary>
	float HandleWidth => HasStrip || HasGrip ? 12 : Theme.RowHeight;

	/// <summary>
	/// An icon to have on the left.
	/// </summary>
	public string Icon
	{
		get;
		set
		{
			field = value;
			OnHandleChanged();
		}
	}

	/// <summary>
	/// A letter or so to have on the left, that says which of several values this is.
	/// </summary>
	public string Label
	{
		get;
		set
		{
			field = value;
			OnHandleChanged();
		}
	}

	void OnHandleChanged() => TextPadding = HasStrip || HasGrip ? 2 : 8;

	public Action<Rect, float> SliderPaint { get; set; }

	/// <summary>
	/// If true we can draw a slider
	/// </summary>
	public bool HasRange { get; set; }

	/// <summary>
	/// The range, min and max
	/// </summary>
	public Vector2 Range { get; set; }

	/// <summary>
	/// The step size between range
	/// </summary>
	public float RangeStep { get; set; }

	/// <summary>
	/// True if the range is clamped between min and max
	/// </summary>
	public bool RangeClamped { get; set; }

	private FloatSlider SliderWidget;

	IconButton _stepUpButton;
	IconButton _stepDownButton;

	public FloatControlWidget( SerializedProperty property ) : base( property )
	{
		Cursor = CursorShape.SizeH;
		HighlightColor = Theme.Green;
		MinimumWidth = 60;
		OnHandleChanged();

		MakeRanged( property );
	}

	internal void MakeRanged( SerializedProperty property )
	{
		var attributes = property.GetAttributes();

		var stepAttribute = attributes.OfType<StepAttribute>().FirstOrDefault();
		if ( stepAttribute is not null )
		{
			RangeStep = stepAttribute.Step;

			CreateStepButtons();
		}

		var clampAttribute = attributes.OfType<RangeAttribute>().FirstOrDefault();
		if ( clampAttribute is not null )
		{
			MakeRanged(
				new Vector2( clampAttribute.Min, clampAttribute.Max ),
				RangeStep,
				clampAttribute.Clamped,
				clampAttribute.Slider
			);
		}

		if ( SliderWidget is not null )
		{
			SliderWidget.TrackGradient = attributes.OfType<SliderGradientAttribute>().FirstOrDefault()?.CreateGradient();
		}
	}

	void CreateStepButtons()
	{
		_stepUpButton ??= new IconButton( "expand_less", () => StepValue( +1 ), this );
		_stepUpButton.Background = Color.Transparent;
		_stepDownButton ??= new IconButton( "expand_more", () => StepValue( -1 ), this );
		_stepDownButton.Background = Color.Transparent;

		UpdateStepButtonState();
	}

	void StepValue( int direction )
	{
		if ( ReadOnly || !SerializedProperty.IsEditable )
			return;

		var old = SerializedProperty.As.Float;
		var value = ApplyStep( old, direction );

		if ( value == old )
			return;

		PropertyStartEdit();

		SerializedProperty.As.Float = value;
		LineEdit.Text = ValueToString();

		SignalValuesChanged();
		UpdateStepButtonState();

		PropertyFinishEdit();
	}

	float ApplyStep( float value, int direction )
	{
		var step = RangeStep > 0 ? RangeStep : 0.01f;

		value += direction * step;

		if ( HasRange && RangeClamped )
			value = value.Clamp( Range.x, Range.y );

		return step > 0 ? value.SnapToGrid( step ) : value;
	}

	void UpdateStepButtonState()
	{
		if ( _stepUpButton is null )
			return;

		var value = SerializedProperty.As.Float;
		var canStepUp = true;
		var canStepDown = true;

		if ( HasRange && RangeClamped )
		{
			canStepUp = value < Range.y;
			canStepDown = value > Range.x;
		}

		_stepUpButton.Enabled = canStepUp && !ReadOnly;
		_stepDownButton.Enabled = canStepDown && !ReadOnly;
	}

	/// <summary>Adjust a slider or scrub value before writing it. Typed input bypasses this.</summary>
	protected virtual float AdjustDragValue( float value ) => value;

	public void MakeRanged( Vector2 range, float step, bool clamped, bool slider )
	{
		HasRange = true;
		Range = range;
		RangeStep = step;
		RangeClamped = clamped;

		if ( !slider )
			return;

		SliderWidget ??= new FloatSlider( this );
		SliderWidget.SliderPaint = PaintSliderInternal;
		SliderWidget.Minimum = Range.x;
		SliderWidget.Maximum = Range.y;
		SliderWidget.Step = RangeStep;
		SliderWidget.HighlightColor = SliderColor;
		SliderWidget.OnValueEdited = () =>
		{
			if ( ReadOnly ) return;
			SerializedProperty.As.Float = AdjustDragValue( SliderWidget.Value );
			LineEdit.Blur();
		};
		SliderWidget.EditingStarted += PropertyStartEdit;
		SliderWidget.EditingFinished += PropertyFinishEdit;
	}

	protected override void DoLayout()
	{
		var rect = LocalRect;
		rect.Left += HandleWidth;

		if ( SliderWidget is not null )
		{
			var sliderRect = rect.Shrink( 2, 0, SliderDrawing.ValueWidth, 0 );
			SliderWidget.Position = sliderRect.Position;
			SliderWidget.Size = sliderRect.Size;

			rect.Left += SliderWidget.Width + 2;
		}

		if ( _stepUpButton is not null )
		{
			var buttonWidth = Theme.RowHeight * 0.5f;
			var padding = 2.0f;

			var upRect = new Rect(
				rect.Right - buttonWidth - padding,
				rect.Top,
				buttonWidth,
				rect.Height * 0.5f
			);

			var downRect = new Rect(
				rect.Right - buttonWidth - padding,
				rect.Center.y,
				buttonWidth,
				rect.Height * 0.5f
			);

			_stepUpButton.Position = upRect.Position;
			_stepUpButton.FixedSize = upRect.Size;

			_stepDownButton.Position = downRect.Position;
			_stepDownButton.FixedSize = downRect.Size;

			rect.Right -= buttonWidth + padding + 2;
		}

		LineEdit.Position = rect.Position;
		LineEdit.Size = rect.Size;
	}

	internal static string ValueToStringImpl( SerializedProperty property )
	{
		var value = property.As.Double;

		// Ensure positive zero
		if ( value == 0.0d ) value = 0.0d;

		return value.ToString( "0.###" );
	}

	internal static object StringToValueImpl( string text, SerializedProperty property )
	{
		Type underlyingType = Nullable.GetUnderlyingType( property.PropertyType ) ?? property.PropertyType;
		return Convert.ChangeType( text.ToDoubleEval( property.As.Double ), underlyingType );
	}

	protected override string ValueToString() => ValueToStringImpl( SerializedProperty );

	protected override object StringToValue( string text ) => StringToValueImpl( text, SerializedProperty );

	internal void PaintSliderInternal( Rect rect, float pos )
	{
		if ( SliderPaint is null )
		{
			PaintSlider( rect, pos );
		}
		else
		{
			SliderPaint( rect, pos );
		}
	}

	protected virtual void PaintSlider( Rect rect, float pos )
	{
		if ( SliderWidget is null )
			return;

		SliderWidget.HighlightColor = SliderColor;
		SliderWidget.PaintSlider( rect, pos );
	}

	protected override void PaintControl()
	{
		var h = Size.y;
		bool hovered = IsUnderMouse;
		if ( !Enabled ) hovered = false;

		var alpha = IsControlDisabled ? 0.4f : 1.0f;

		if ( HasStrip )
		{
			// It's square where it meets the rest of the box
			Paint.ClearPen();
			Paint.SetBrush( Color.Lerp( HighlightColor, Color.White, hovered ? 0.25f : 0 ).WithAlphaMultiplied( alpha ) );
			Paint.DrawRect( new Rect( 0, 0, 5, h ), Theme.ControlRadius );
			Paint.DrawRect( new Rect( 3, 0, 2, h ) );
			return;
		}

		if ( HasGrip )
		{
			if ( !hovered || IsControlDisabled ) return;

			Paint.ClearPen();
			Paint.SetBrush( Theme.TextLight );
			for ( var i = -1; i <= 1; i++ ) Paint.DrawRect( new Rect( 5, MathF.Round( h * 0.5f + i * 4 ) - 1, 2, 2 ), 1 );
			return;
		}

		Paint.SetPen( Color.Lerp( Theme.TextLight, HighlightColor, hovered ? 1 : 0.35f ).WithAlphaMultiplied( alpha ) );

		if ( string.IsNullOrEmpty( Label ) )
		{
			Paint.DrawIcon( new Rect( 0, h ), Icon, h - 6, TextFlag.Center );
		}
		else
		{
			Paint.SetDefaultFont( 9, 500 );
			Paint.DrawText( new Rect( 1, h - 1 ), Label, TextFlag.Center );
		}
	}

	float dragValue = default;
	bool dragging = false;
	bool dragPressed = false;

	protected override void OnMousePress( MouseEvent e )
	{
		base.OnMousePress( e );

		if ( e.RightMouseButton && !dragPressed )
		{
			LineEdit.Focus();
			LineEdit.SelectAll();
		}

		if ( e.LeftMouseButton && !ReadOnly && e.LocalPosition.x < HandleWidth )
		{
			LineEdit.Blur();

			dragPressed = true;
			dragValue = SerializedProperty.As.Float;
			e.Accepted = true;
			PropertyStartEdit();
			return;
		}
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		base.OnMouseReleased( e );

		if ( e.LeftMouseButton && !ReadOnly && dragging )
		{
			LineEdit.Focus();
			e.Accepted = true;
		}

		if ( e.LeftMouseButton )
		{
			dragPressed = false;
			Cursor = CursorShape.SizeH;
			dragging = false;
			PropertyFinishEdit();
		}

		if ( e.MiddleMouseButton && !ReadOnly )
		{
			SerializedProperty.SetValue( SerializedProperty.GetDefault() );
			LineEdit.Text = ValueToString();
			LineEdit.Blur();
			Update();
		}
	}

	protected virtual void OnDragValue( decimal add ) { /*Value = add;*/ }
	protected override void OnMouseMove( MouseEvent e )
	{
		base.OnMouseMove( e );

		if ( !dragPressed )
			return;

		if ( e.ButtonState.Contains( MouseButtons.Left ) )
		{
			dragging = true;
			Update();

			var dragStep = (RangeStep > 0f) ? RangeStep : (HasRange ? (Range.y - Range.x) / 1000.0f : 0.01f);
			var delta = Application.CursorDelta.x * dragStep;
			if ( e.ButtonState.Contains( MouseButtons.Right ) ) delta *= 0.1f;

			dragValue += delta;
			if ( HasRange && (RangeClamped || SliderWidget is not null) ) dragValue = dragValue.Clamp( Range.x, Range.y );

			var steppedValue = (RangeStep != 0.0f) ? dragValue.SnapToGrid( RangeStep ) : dragValue;
			SerializedProperty.As.Float = AdjustDragValue( steppedValue );

			LineEdit.Text = ValueToString();
			SignalValuesChanged();

			Application.CursorPosition = ScreenPosition + new Vector2( HandleWidth, Height ) * 0.5f;
			Cursor = CursorShape.Blank;

			e.Accepted = true;

			return;
		}
	}

	protected override void OnValueChanged()
	{
		base.OnValueChanged();

		SliderWidget?.Value = SerializedProperty.As.Float;

		UpdateStepButtonState();
	}

	bool _keyEditing;

	protected override void OnKeyPress( KeyEvent e )
	{
		if ( ReadOnly || !SerializedProperty.IsEditable )
		{
			base.OnKeyPress( e );
			return;
		}

		if ( LineEdit.IsFocused && !LineEdit.HasSelectedText &&
			(e.Key == KeyCode.Up || e.Key == KeyCode.Down) )
		{
			if ( !_keyEditing )
			{
				PropertyStartEdit();
				_keyEditing = true;
			}

			SerializedProperty.As.Float = ApplyStep( SerializedProperty.As.Float, (e.Key == KeyCode.Up) ? +1 : -1 );
			LineEdit.Text = ValueToString();

			SignalValuesChanged();

			e.Accepted = true;
			return;
		}

		base.OnKeyPress( e );
	}

	protected override void OnKeyRelease( KeyEvent e )
	{
		if ( _keyEditing && (e.Key == KeyCode.Up || e.Key == KeyCode.Down) && !e.IsAutoRepeat )
		{
			PropertyFinishEdit();
			_keyEditing = false;
		}

		base.OnKeyRelease( e );
	}
}

public class FloatSlider : Widget
{
	/// <summary>
	/// Optional gradient across the whole track, replacing its value-dependent highlight.
	/// </summary>
	internal Gradient? TrackGradient { get; set; }

	public float Minimum { get; set; }
	public float Maximum { get; set; }
	public Action OnValueEdited { get; set; }
	public Color HighlightColor { get; set; } = Theme.TextLight;
	public Action<Rect, float> SliderPaint { get; set; }

	public Action EditingStarted { get; set; }
	public Action EditingFinished { get; set; }

	float _value;

	public float Value
	{
		get => _value;
		set
		{
			var snapped = Step > 0 ? value.SnapToGrid( Step ) : value;
			snapped = snapped.Clamp( Minimum, Maximum );
			if ( _value == snapped ) return;

			_value = snapped;
			Update();
		}
	}

	public float DeltaValue
	{
		get
		{
			return MathX.LerpInverse( Value, Minimum, Maximum, true );
		}

		set
		{
			var v = MathX.LerpTo( Minimum, Maximum, value, true );
			Value = v;
		}

	}

	public float Step { get; set; } = 0.01f;

	public FloatSlider( Widget parent ) : base( parent )
	{
		// Repaint thumb hover when the pointer moves without a button held.
		MouseTracking = true;

		Minimum = 0;
		Maximum = 100;
		Value = 25;

		MinimumSize = Theme.RowHeight;
		MaximumSize = new Vector2( 4096, Theme.RowHeight );

		Cursor = CursorShape.Arrow;
	}

	protected override void OnMouseEnter()
	{
		base.OnMouseEnter();
		Update();
	}

	protected override void OnMouseLeave()
	{
		base.OnMouseLeave();
		Update();
	}

	internal void PaintSlider( Rect rect, float pos )
	{
		var halfHandle = SliderDrawing.HandleWidth * 0.5f;
		var disabled = !Enabled || ReadOnly;

		if ( TrackGradient is { Colors.Count: > 0 } gradient )
		{
			SliderDrawing.DrawGradientTrack( rect, gradient, disabled );
		}
		else
		{
			SliderDrawing.DrawTrack( rect, halfHandle, pos + halfHandle, HighlightColor, disabled );
		}

		SliderDrawing.DrawHandle( this, rect, pos + halfHandle );
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		var pos = DeltaValue * (Width - SliderDrawing.HandleWidth);

		if ( SliderPaint is null )
		{
			PaintSlider( LocalRect, pos );
		}
		else
		{
			SliderPaint( LocalRect, pos );
		}
	}

	void UpdateFromLocalPosition( float position )
	{
		if ( ReadOnly )
			return;

		var delta = (position - SliderDrawing.HandleWidth * 0.5f) / (Width - SliderDrawing.HandleWidth);
		DeltaValue = delta.Clamp( 0.0f, 1.0f );
		OnValueEdited?.Invoke();

		SignalValuesChanged();
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( ReadOnly )
			return;

		e.Accepted = true;

		if ( e.LeftMouseButton )
		{
			EditingStarted?.Invoke();
			UpdateFromLocalPosition( e.LocalPosition.x );
		}
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		Update();

		if ( ReadOnly )
			return;

		e.Accepted = true;

		if ( e.ButtonState.Contains( MouseButtons.Left ) )
		{
			UpdateFromLocalPosition( e.LocalPosition.x );
		}
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		base.OnMouseReleased( e );

		e.Accepted = true;

		if ( e.LeftMouseButton )
		{
			EditingFinished?.Invoke();
		}
	}
}
