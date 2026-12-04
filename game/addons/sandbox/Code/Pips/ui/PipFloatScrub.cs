using System.Globalization;
using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// A MidPip's float setting. Dragging previews the edit and releasing applies it through the inspector property.
/// </summary>
internal sealed class PipFloatScrub : Panel
{
	readonly SerializedProperty _property;
	readonly RangeAttribute _range;
	readonly float _step;
	readonly string _numberFormat = "0.0#####";
	readonly Panel _fill;
	readonly Label _number;
	float _start;
	float _raw;
	float _shown = float.NaN;

	internal static bool CanEdit( SerializedProperty property ) => property.IsProperty && property.PropertyType == typeof( float ) && property.IsEditable;

	internal PipFloatScrub( Panel parent, SerializedProperty property ) : base( parent )
	{
		AddClass( "pip-float-scrub" );
		_property = property;
		if ( property.TryGetAttribute<RangeAttribute>( out var range ) && float.IsFinite( range.Min ) && float.IsFinite( range.Max ) && range.Max > range.Min )
		{
			_range = range;
			_fill = AddChild<Panel>( "scrub-fill" );
		}

		if ( property.TryGetAttribute<StepAttribute>( out var step ) && step.Step > 0f && float.IsFinite( step.Step ) )
		{
			_step = step.Step;
			// A step of 0.1 shows one decimal place, and a step of 0.25 shows two.
			var text = _step.ToString( "0.######", CultureInfo.InvariantCulture );
			var point = text.IndexOf( '.' );
			_numberFormat = point < 0 ? "F0" : $"F{text.Length - point - 1}";
		}
		AddChild<Label>( "scrub-caption" ).Text = LocalizedText.Resolve( property.DisplayName );
		_number = AddChild<Label>( "scrub-value" );
		RefreshValue();
	}

	internal void RefreshValue() => Show( _property.GetValue<float>() );

	internal void BeginDrag()
	{
		_start = _property.GetValue<float>();
		_raw = _start;
		Show( _raw );
	}

	internal void Drag( float delta, bool fine )
	{
		if ( delta == 0 ) return;
		_raw += delta / (fine ? 320f : 32f);
		if ( _range is not null ) _raw = _raw.Clamp( _range.Min, _range.Max );

		// Keep the movement between steps so slow drags still add up.
		var value = _step > 0 ? MathF.Round( _raw / _step ) * _step : _raw;
		Show( _range is null ? value : value.Clamp( _range.Min, _range.Max ) );
	}

	internal void Commit()
	{
		if ( _shown != _start && _shown != _property.GetValue<float>() ) _property.SetValue( _shown );
	}

	void Show( float value )
	{
		if ( _shown == value ) return;
		_shown = value;
		_number.Text = value.ToString( _numberFormat );
		if ( _fill is null ) return;

		var fraction = ((value - _range.Min) / (_range.Max - _range.Min)).Clamp( 0f, 1f );
		_fill.Style.Width = Length.Percent( fraction * 100f );
	}
}
