using Sandbox;
using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

/// <summary>How a numeric constant is edited in the graph and exposed on a material.</summary>
public enum NumericControl
{
	[Icon( "numbers" ), Description( "Edit the components as numbers. Use the material editor's default control." )]
	Auto,
	[Icon( "tune" ), Description( "Drag within a range or type an exact value, including values outside the range." )]
	Slider,
	[Icon( "palette" ), Description( "Pick an HDR color. Three components use RGB and four include alpha." )]
	Color
}

internal sealed partial class GraphNode
{
	// Null fields defer to the import. In particular, a step edit must preserve custom
	// control names and legacy ranges with different bounds for each component.
	internal readonly record struct NumericStyle( NumericControl? Control = null, float? Step = null, float[] Limits = null );
	private StyleEdit styleEdit;
	internal NumericStyle Style => styleEdit?.Value ?? default;
	internal NumericControl ControlType => Style.Control ?? defaults?.Control ?? ImportedControl;
	internal bool IsIntegerConstant => NodeCatalog.IsIntegerConstant( Kind );
	internal float ParameterStep => IsIntegerConstant ? 1 : Style.Step ?? defaults?.Step ?? ImportedStep;

	private NumericControl ImportedControl => MaterialSettings?["Type"]?.ToString() switch
	{
		"Color" => NumericControl.Color,
		"Slider" => NumericControl.Slider,
		_ => NumericControl.Auto
	};

	private float ImportedStep => MaterialSettings?["Step"] is JsonValue value &&
		value.TryGetValue<float>( out var step ) && float.IsFinite( step ) && step > 0 ? step : 0;

	// An editor load prepares these once on the worker. A drag or rename shares the
	// same immutable defaults with every subsequent compile, including concurrent ones.
	private sealed record NumericDefaults( NumericControl Control, float Step, string Group, float[] Limits, string Warning = null, GraphDiagnostic Error = null );
	private static readonly NumericDefaults PlainNumber = new( NumericControl.Auto, 0, "Parameters", null );
	private NumericDefaults defaults;

	private NumericDefaults CaptureParameter( int width )
	{
		// A material switch has scalar UI settings and no numeric constant.
		float[] limits = null;
		try
		{
			if ( width > 0 ) Constant( width );
			if ( defaults != null ) return defaults;
			if ( data["Min"] != null && data["Max"] != null )
			{
				int count = Math.Max( 1, width );
				limits = new float[2 * count];
				ReadLimit( "Min", limits.AsSpan( 0, count ) );
				ReadLimit( "Max", limits.AsSpan( count ) );
			}
		}
		catch ( GraphCompileException e )
		{
			// Report a damaged import only if the shader actually reads that value or range.
			return new( ImportedControl, ImportedStep, MaterialGroup( "Parameters" ), null, MaterialSettingsError, e.Diagnostic );
		}

		return defaults = limits == null && data["UI"] == null && Details?.Changed != true ? PlainNumber
			: new( ImportedControl, ImportedStep, MaterialGroup( "Parameters" ), limits, MaterialSettingsError );
	}

	private float[] ParameterLimits => Style.Limits ?? defaults?.Limits;
	internal bool HasParameterRange => ParameterLimits != null || (defaults == null && data["Min"] != null && data["Max"] != null);

	internal bool ReadParameterRange( Span<float> min, Span<float> max )
	{
		// Imported and edited limits use the same immutable layout as Borealis, all minima then all maxima.
		if ( ParameterLimits is {} limits )
		{
			limits.AsSpan( 0, min.Length ).CopyTo( min );
			limits.AsSpan( min.Length ).CopyTo( max );
			return true;
		}
		if ( defaults?.Error is {} error ) throw new GraphCompileException( error );
		if ( !HasParameterRange ) return false;
		ReadLimit( "Min", min );
		ReadLimit( "Max", max );
		return true;
	}

	private void ReadLimit( string property, Span<float> values )
	{
		var count = GraphNumbers.ReadComponents( Id, property, data[property], values );
		if ( count == 1 ) values.Fill( values[0] );
		else if ( count != values.Length ) throw GraphCompileException.At( Id, property, $"Enter {values.Length} components for this range." );
	}

	// A negative index asks for the range shared by all components.
	internal Vector2? SliderRange( int width, int index = -1 )
	{
		Span<float> min = stackalloc float[width], max = stackalloc float[width];
		try
		{
			if ( !ReadParameterRange( min, max ) ) return new Vector2( 0, 1 );
		}
		catch ( GraphCompileException ) { return null; } // Keep the value editable and offer a range reset.
		if ( index < 0 )
		{
			if ( min.ContainsAnyExcept( min[0] ) || max.ContainsAnyExcept( max[0] ) ) return null;
			index = 0;
		}
		return min[index] < max[index] && float.IsFinite( max[index] - min[index] )
			? new Vector2( min[index], max[index] ) : null;
	}

	internal void SetStyle( GraphDocument document, NumericStyle value )
	{
		if ( Style == value ) return;
		styleEdit ??= (StyleEdit)EditBlock( "UI" );
		if ( value.Limits != null && !fieldEdits.ContainsKey( "Min" ) )
		{
			fieldEdits.Add( "Min", new Bound( this, 0 ) );
			fieldEdits.Add( "Max", new Bound( this, 1 ) );
		}
		document.History.SetSetting( document, this, styleEdit, value );
	}

	private sealed class StyleEdit : OptionBlock, ISetting<NumericStyle>
	{
		public NumericStyle Value { get; set; }
		public override bool Changed => Value.Control.HasValue || Value.Step.HasValue || base.Changed;

		public void Apply( GraphDocument document, GraphNode node, NumericStyle value )
		{
			Value = value;
			document.MaterialChanged( node );
		}

		protected override bool Replaced( string name ) => name switch
		{
			"Type" => Value.Control.HasValue,
			"Step" => Value.Step.HasValue,
			_ => base.Replaced( name )
		};

		protected override void WriteChanges( Utf8JsonWriter writer )
		{
			base.WriteChanges( writer );
			if ( Value.Control is {} type && type != NumericControl.Auto ) writer.WriteString( "Type", type.ToString() );
			if ( Value.Step is > 0 ) writer.WriteNumber( "Step", Value.Step.Value );
		}

		public override JsonNode Encode( JsonNode copy )
		{
			var ui = base.Encode( copy ).AsObject();
			if ( Value.Control is {} control )
			{
				if ( control == NumericControl.Auto ) ui.Remove( "Type" );
				else ui["Type"] = control.ToString();
			}
			if ( Value.Step is {} step )
			{
				if ( step == 0 ) ui.Remove( "Step" );
				else ui["Step"] = step;
			}
			return ui;
		}
	}

	private sealed class Bound( GraphNode node, int index ) : IFieldEdit
	{
		public bool Changed => node.Style.Limits != null;
		public bool Removed => false;
		private ReadOnlySpan<float> Values
		{
			get
			{
				var limits = node.Style.Limits;
				var width = limits.Length / 2;
				var values = limits.AsSpan( index * width, width );
				return values.ContainsAnyExcept( values[0] ) ? values : values[..1];
			}
		}

		public JsonNode Encode( JsonNode copy ) => GraphNumbers.Encode( Values, "R" );

		public void Write( Utf8JsonWriter writer, string key, JsonNode imported ) => WriteValue( writer, key, Values );
	}
}
