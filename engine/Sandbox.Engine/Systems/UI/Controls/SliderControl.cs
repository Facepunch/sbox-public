using Microsoft.AspNetCore.Components;
using System;
using Sandbox.UI.Construct;

namespace Sandbox.UI;

/// <summary>
/// A float control drawn as a draggable slider, optionally with a text entry.
/// </summary>
[StyleSheet.Inline( "slidercontrol", Styles )]
[CustomEditor( typeof( float ), WithAllAttributes = [typeof( RangeAttribute )] )]
[CustomEditor( typeof( double ), WithAllAttributes = [typeof( RangeAttribute )] )]
[CustomEditor( typeof( int ), WithAllAttributes = [typeof( RangeAttribute )] )]
public class SliderControl : BaseControl
{
	const string Styles = """

		.slidercontrol
		{
		    flex-direction: row;
		    min-width: 50px;
		    position: relative;
		    flex-shrink: 0;
		    cursor: pointer;
		    gap: 8px;
		    flex-grow: 1;
		    align-items: center;
		    pointer-events: all;

		    > .inner
		    {
		        flex-direction: column;
		        flex-shrink: 1;
		        flex-grow: 1;
		        min-height: 24px;
		        justify-content: center;

		        > .values
		        {
		            width: 100%;
		            pointer-events: none;
		            font-size: 12px;
		            opacity: 0.6;
		            margin-bottom: 2px;

		            > .left
		            {
		                flex-grow: 1;
		            }
		        }

		        > .track
		        {
		            position: relative;
		            background-color: #3a3e47;
		            height: 6px;
		            margin: 9px 8px;
		            align-items: center;
		            border-radius: 3px;

		            > .track-active
		            {
		                background-color: #3273EB;
		                position: absolute;
		                height: 100%;
		                left: 0px;
		                border-radius: 3px;
		            }

		            > .tick
		            {
		                position: absolute;
		                top: 0px;
		                bottom: 0px;
		                width: 2px;
		                background-color: #ffffff38;
		                transform: translateX( -50% );
		            }

		            > .thumb
		            {
		                position: relative;
		                background-color: #fff;
		                border-radius: 100px;
		                width: 14px;
		                height: 14px;
		                transform: translateX( -50% );
		                box-shadow: 0 1px 4px #000a;
		                transition: box-shadow 0.1s ease-out;
		                z-index: 1;
		            }
		        }
		    }

		    &:hover > .inner > .track > .thumb
		    {
		        box-shadow: 0 1px 4px #000a, 0 0 0 4px #3273EB40;
		    }

		    &:active > .inner > .track > .thumb
		    {
		        box-shadow: 0 1px 4px #000a, 0 0 0 6px #3273EB60;
		    }

		    > .entry
		    {
		        flex-shrink: 0;
		        flex-grow: 0;
		        width: 50px;

		        > numberentry
		        {
		            background-color: transparent;

		            > .content-label
		            {
		                padding: 0 4px;
		            }
		        }
		    }
		}


		.slidercontrol .value-tooltip
		{
		    position: absolute;
		    bottom: 150%;
		    left: -8px;
		    z-index: 1000;
		    flex-direction: column;

		    > .label
		    {
		        background-color: #0c0d0f;
		        padding: 4px 8px;
		        border-radius: 4px;
		        font-size: 12px;
		    }

		    >.tail
		    {
		        bottom: -0px;
		        background-color: #0c0d0f;
		        width: 10px;
		        height: 10px;
		        transform: rotateZ(45 deg) translateX( 4px );
		        position: absolute;
		    }
		}

		// Bound to a property it's laid out like the editor's float control: one box with an f chip
		// to scrub from, the track, and the value on the right
		.slidercontrol.property
		{
		    gap: 0px;
		    min-height: 32px;
		    padding: 0px 4px;
		    border-radius: 8px;
		    background-color: #000a;

		    > .prefix-chip
		    {
		        order: -1;
		        flex-shrink: 0;
		        width: 24px;
		        height: 24px;
		        border-radius: 5px;
		        font-weight: 600;
		        text-align: center;
		        justify-content: center;
		        align-items: center;
		        color: #B0E24D;
		        background-color: #B0E24D1a;
		        cursor: ew-resize;
		    }

		    &:hover > .prefix-chip
		    {
		        background-color: #B0E24D33;
		    }

		    > .inner
		    {
		        min-height: 0px;
		    }

		    > .entry
		    {
		        order: 1;
		        width: 60px;

		        > numberentry
		        {
		            height: 28px;
		            padding: 0px 6px;
		            border: 0px solid transparent;
		        }
		    }
		}
		""";

	public override bool SupportsMultiEdit => true;

	[Parameter] public Action<float> OnValueChanged { get; set; }

	float _min = 0;
	float _max = 100;

	/// <summary>
	/// The right side of the slider.
	/// </summary>
	[Parameter]
	public float Max
	{
		get => _max;
		set { _max = value; UpdateVisuals(); RebuildTicks(); }
	}

	/// <summary>
	/// The left side of the slider.
	/// </summary>
	[Parameter]
	public float Min
	{
		get => _min;
		set { _min = value; UpdateVisuals(); RebuildTicks(); }
	}

	float _tickStep;
	readonly List<Panel> _ticks = new();

	SliderFill _fill = SliderFill.Left;

	/// <summary>
	/// Which part of the track is drawn filled - from the left up to the thumb by default.
	/// </summary>
	[Parameter]
	public SliderFill Fill
	{
		get => _fill;
		set { _fill = value; UpdateVisuals(); }
	}

	/// <summary>
	/// Draw a mark on the track every this many units, counting up from <see cref="Min"/>. 0 for none.
	/// </summary>
	[Parameter]
	public float TickStep
	{
		get => _tickStep;
		set { _tickStep = value; RebuildTicks(); }
	}

	/// <summary>
	/// If set to 1, value will be rounded to 1's
	/// If set to 10, value will be rounded to 10's
	/// If set to 0.1, value will be rounded to 0.1's
	/// </summary>
	[Parameter] public float Step { get; set; } = 0.001f;

	bool _showRange;

	/// <summary>
	/// Show the range values above the slider
	/// </summary>
	[Parameter]
	public bool ShowRange
	{
		get => _showRange;
		set { _showRange = value; valuesPanel.Style.Display = value ? DisplayMode.Flex : DisplayMode.None; }
	}

	/// <summary>
	/// When changing the value show the tooltip if the text entry is hidden.
	/// </summary>
	[Parameter] public bool ShowValueTooltip { get; set; } = true;

	bool _showTextEntry;

	/// <summary>
	/// Show a text entry next to the slider
	/// </summary>
	[Parameter]
	public bool ShowTextEntry
	{
		get => _showTextEntry;
		set { _showTextEntry = value; entryPanel.Style.Display = value ? DisplayMode.Flex : DisplayMode.None; }
	}

	string _numberFormat = "0.###";

	/// <summary>
	/// How to display numbers in this control
	/// </summary>
	[Parameter]
	public string NumberFormat
	{
		get => _numberFormat;
		set { _numberFormat = value; TextEntryPanel.NumberFormat = value; UpdateVisuals(); }
	}

	float _value;
	bool _applyOnRelease;
	bool _hasPropertyGradient;
	SerializedProperty _pendingProperty;

	/// <summary>
	/// The value displayed by the slider, including an edit awaiting release.
	/// </summary>
	[Parameter]
	public float Value
	{
		get => _pendingProperty is not null ? _value : Property?.As.Float ?? _value;

		set
		{
			if ( Property is not null )
			{
				_pendingProperty = null;
				WriteProperty( Property, value );
				UpdateVisuals();
				return;
			}

			if ( _value == value )
				return;

			_value = value;
			UpdateVisuals();
		}
	}

	static void WriteProperty( SerializedProperty property, float value )
	{
		if ( property.PropertyType == typeof( int ) )
			property.As.Int = (int)MathF.Round( value );
		else if ( property.PropertyType == typeof( double ) )
			property.As.Double = value;
		else
			property.As.Float = value;
	}

	void SetFromInput( float value )
	{
		if ( Property is not null ) value = value.Clamp( Min, Max );

		if ( _applyOnRelease && Property is not null )
		{
			_pendingProperty = Property;
			_value = value;
			UpdateVisuals();
		}
		else
		{
			Value = value;
		}

		OnValueChanged?.Invoke( Value );
	}

	void CommitPending()
	{
		if ( _pendingProperty is not { } property ) return;

		_pendingProperty = null;
		WriteProperty( property, _value );
	}

	Panel entryPanel;
	Panel valuesPanel;
	Panel trackActivePanel;
	Panel tooltipPanel;
	Label tooltipLabel;
	Label minLabel;
	Label maxLabel;

	Panel TrackPanel { get; set; }
	Panel ThumbPanel { get; set; }
	TextEntry TextEntryPanel { get; set; }

	Label _prefixChip;
	float _scrubValue;

	public SliderControl()
	{
		AddClass( "slidercontrol" );

		entryPanel = Add.Panel( "entry" );
		entryPanel.Style.Display = DisplayMode.None;

		var numberEntry = entryPanel.AddChild<NumberEntry>();
		numberEntry.NumberFormat = NumberFormat;
		numberEntry.OnTextEdited = OnTextEntryEdited;
		TextEntryPanel = numberEntry;

		var inner = Add.Panel( "inner" );

		valuesPanel = inner.Add.Panel( "values" );
		valuesPanel.Style.Display = DisplayMode.None;
		minLabel = valuesPanel.Add.Label( "", "left" );
		maxLabel = valuesPanel.Add.Label( "", "right" );

		TrackPanel = inner.Add.Panel( "track" );
		trackActivePanel = TrackPanel.Add.Panel( "track-active" );
		ThumbPanel = TrackPanel.Add.Panel( "thumb" );

		UpdateVisuals();
	}

	public SliderControl( float min, float max, float step = 1.0f ) : this()
	{
		Min = min;
		Max = max;
		Step = step;
	}

	public override void Rebuild()
	{
		SetMouseCapture( false );
		CommitPending();
		_applyOnRelease = Property?.HasAttribute<ApplyOnReleaseAttribute>() == true;
		UpdateTrackGradient();
		if ( Property is null )
		{
			UpdateVisuals();
			return;
		}

		ShowTextEntry = true;
		TextEntryPanel.WholeNumbers = Property.PropertyType == typeof( int );

		// The chip shows the number type and acts as the scrub handle.
		AddClass( "property" );
		_prefixChip ??= Add.Label( "", "prefix-chip" );
		_prefixChip.Text = TextEntryPanel.WholeNumbers ? "i" : "f";

		if ( Property.TryGetAttribute<RangeAttribute>( out var rangeAttribute ) )
		{
			Min = rangeAttribute.Min;
			Max = rangeAttribute.Max;
		}

		if ( Property.TryGetAttribute<StepAttribute>( out var stepAttribute ) )
		{
			Step = stepAttribute.Step;
		}

		UpdateVisuals();
	}

	void UpdateTrackGradient()
	{
		var stops = Property?.GetAttributes<SliderGradientAttribute>().FirstOrDefault()?.CreateGradient().Colors;
		if ( stops is { Count: > 0 } )
		{
			var colors = stops.Select( stop => FormattableString.Invariant( $"{stop.Value.Hex} {stop.Time * 100f}%" ) );
			TrackPanel.Style.Set( $"background-image: linear-gradient(to right, {string.Join( ", ", colors )});" );
			_hasPropertyGradient = true;
		}
		else if ( _hasPropertyGradient )
		{
			TrackPanel.Style.Set( "background-image: none;" );
			_hasPropertyGradient = false;
		}
	}

	/// <inheritdoc/>
	public override void OnDeleted()
	{
		CommitPending();
		base.OnDeleted();
	}

	float renderedValue = float.NaN;

	public override void Tick()
	{
		base.Tick();

		if ( !HasMouseCapture && !HasActive && !TextEntryPanel.HasFocus )
			CommitPending();

		// the bound property can change underneath us
		if ( Value != renderedValue )
		{
			UpdateVisuals();
		}

		UpdateTooltip();
	}

	void RebuildTicks()
	{
		// can be called from a property setter during construction
		if ( TrackPanel is null ) return;

		foreach ( var tick in _ticks ) tick.Delete( true );
		_ticks.Clear();

		if ( _tickStep <= 0 || Max <= Min ) return;

		// A tiny step on a big range would flood the track
		var count = (int)MathF.Floor( (Max - Min) / _tickStep );
		if ( count > 200 ) return;

		for ( int i = 0; i <= count; i++ )
		{
			var tick = TrackPanel.Add.Panel( "tick" );
			tick.Style.Left = Length.Percent( MathX.LerpInverse( Min + i * _tickStep, Min, Max, true ) * 100.0f );
			_ticks.Add( tick );
		}
	}

	void UpdateVisuals()
	{
		// can be called from a property setter during construction
		if ( ThumbPanel is null ) return;

		var value = Value;
		renderedValue = value;

		var position = MathX.LerpInverse( value, Min, Max, true ) * 100.0f;

		var fill = _hasPropertyGradient ? SliderFill.None : _fill;
		var (fillStart, fillWidth) = fill switch
		{
			SliderFill.Right => (position, 100.0f - position),
			SliderFill.Center => (MathF.Min( 50.0f, position ), MathF.Abs( position - 50.0f )),
			SliderFill.None => (0.0f, 0.0f),
			_ => (0.0f, position),
		};

		// A zero-width fill still draws its rounded ends, so it goes away entirely
		trackActivePanel.Style.Display = fillWidth > 0.0f ? DisplayMode.Flex : DisplayMode.None;
		trackActivePanel.Style.Left = Length.Percent( fillStart );
		trackActivePanel.Style.Width = Length.Percent( fillWidth );

		ThumbPanel.Style.Left = Length.Percent( position );

		minLabel.Text = Min.ToString( NumberFormat );
		maxLabel.Text = Max.ToString( NumberFormat );

		if ( !TextEntryPanel.HasFocus )
		{
			TextEntryPanel.Text = value.ToString( NumberFormat );
		}
	}

	/// <summary>
	/// The tooltip only exists while we're being dragged without a visible text entry.
	/// </summary>
	void UpdateTooltip()
	{
		var show = HasActive && ShowValueTooltip && !ShowTextEntry;

		if ( show && tooltipPanel is null )
		{
			tooltipPanel = ThumbPanel.Add.Panel( "value-tooltip" );
			tooltipLabel = tooltipPanel.Add.Label( "" );
			tooltipPanel.Add.Panel( "tail" );
		}
		else if ( !show && tooltipPanel is not null )
		{
			tooltipPanel.Delete( true );
			tooltipPanel = null;
			tooltipLabel = null;
		}

		if ( tooltipLabel is not null )
		{
			tooltipLabel.Text = Value.ToString( NumberFormat );
		}
	}

	void OnTextEntryEdited( string text )
	{
		var value = text.ToFloat( Value );
		if ( Property is not null && Step > 0f )
			value = value.Clamp( Min, Max ).SnapToGrid( Step );

		SetFromInput( value );
	}

	/// <summary>
	/// Convert a screen position to a value. The value is clamped, but not snapped.
	/// </summary>
	public virtual float ScreenPosToValue( Vector2 pos )
	{
		var normalized = MathX.LerpInverse( pos.x, TrackPanel.Box.Left, TrackPanel.Box.Right, true );
		var scaled = MathX.LerpTo( Min, Max, normalized, true );
		return Step > 0 ? scaled.SnapToGrid( Step ) : scaled;
	}

	/// <summary>
	/// If we move the mouse while we're being pressed then set the value
	/// </summary>
	protected override void OnMouseMove( MousePanelEvent e )
	{
		base.OnMouseMove( e );

		if ( HasMouseCapture )
		{
			Scrub( e.MouseDelta.x * ScaleFromScreen );
			e.StopPropagation();
			return;
		}

		if ( !HasActive || e.MouseButton == MouseButtons.Middle ) return;

		SetFromInput( ScreenPosToValue( ScreenMousePosition ) );
		e.StopPropagation();
	}

	/// <summary>
	/// On mouse press jump to that position, or start scrubbing if it's on the prefix chip
	/// </summary>
	protected override void OnMouseDown( MousePanelEvent e )
	{
		base.OnMouseDown( e );

		TextEntryPanel?.Blur();
		e.StopPropagation();

		if ( HasMouseCapture ) return;

		if ( e.Button == "mouseleft" && _prefixChip.IsValid() && _prefixChip.Box.Rect.IsInside( ScreenMousePosition ) )
		{
			_scrubValue = Value;
			SetMouseCapture( true );
			return;
		}

		SetFromInput( ScreenPosToValue( ScreenMousePosition ) );
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		base.OnMouseUp( e );

		if ( HasMouseCapture )
		{
			e.StopPropagation();
			if ( e.MouseButton != MouseButtons.Left ) return;

			SetMouseCapture( false );
		}

		if ( !TextEntryPanel.HasFocus ) CommitPending();
	}

	/// <summary>
	/// Dragging the chip moves the value relative to where it was - the whole range over a
	/// thousand pixels, ten times finer with the right button held too, like NumberEntry.
	/// </summary>
	void Scrub( float moved )
	{
		if ( moved == 0 ) return;

		var step = (Max - Min) / 1000.0f;
		if ( UISystem.Input.RightMouseDown ) step *= 0.1f;

		_scrubValue = (_scrubValue + moved * step).Clamp( Min, Max );
		SetFromInput( Step > 0 ? _scrubValue.SnapToGrid( Step ) : _scrubValue );
	}

	protected override void OnMiddleClick( MousePanelEvent e )
	{
		base.OnMiddleClick( e );
		e.StopPropagation();
	}
}

/// <summary>
/// Which part of a slider's track is drawn filled.
/// </summary>
public enum SliderFill
{
	/// <summary>
	/// From the left edge up to the thumb.
	/// </summary>
	Left,

	/// <summary>
	/// From the thumb to the right edge.
	/// </summary>
	Right,

	/// <summary>
	/// From the middle of the track to the thumb, either way. For values that swing about zero.
	/// </summary>
	Center,

	/// <summary>
	/// No fill, just the thumb on the track.
	/// </summary>
	None
}
