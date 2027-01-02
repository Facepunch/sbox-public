using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	private Dictionary<string, GraphNode> parameters;
	private int staticSwitches;

	/// <summary>Preserve material keys used in existing vmats. Components and shader stages reuse the same field.</summary>
	private string MaterialParameter( GraphNode model, string name, int width, string literal, bool boolean = false )
	{
		var prefix = GraphDocument.ParameterPrefix( model.Kind );
		var attribute = model.UsesRenderAttribute;
		var key = GraphDocument.ValidateParameterKey( model, model.ParameterKey( prefix ), prefix, attribute );
		parameters ??= new( StringComparer.OrdinalIgnoreCase );
		if ( !parameters.TryAdd( key, model ) )
		{
			if ( parameters[key].SharedId != model.SharedId ) throw GraphCompileException.At( model.Id, "Name", $"Another parameter already uses '{key}'." );
			return key;
		}
		if ( preview ) return key;
		var kind = boolean ? NumberKind.Bool : model.IsIntegerConstant ? NumberKind.Int : NumberKind.Float;
		if ( Sky )
		{
			WriteSkyParameter( model, name, key, width, literal, kind );
			return key;
		}

		fields.Append( "    [" );
		if ( attribute || PostProcess )
		{
			var label = attribute ? name : key[prefix.Length..];
			fields.Append( $"Attribute( \"{Escape( label )}\" )" );
		}
		else
		{
			fields.Append( $"ParameterKey( \"{key.AsSpan( prefix.Length )}\" ), Group( \"{Escape( model.MaterialGroup( "Parameters" ) )}\" )" );
			if ( boolean && Switch.Read( model ) == (int)SwitchMode.Static )
			{
				if ( ++staticSwitches > 48 ) throw GraphCompileException.At( model.Id, "SwitchMode", "Borealis supports 48 specialized switches. Choose Dynamic." );
				fields.Append( ", Specialize" );
			}
			if ( model.ControlType == NumericControl.Color ) fields.Append( ", Color" );
			AppendParameterSettings( model, width, kind );
		}
		fields.AppendLine( $"] {kind.SlangType( width )} {key} = {literal};" );
		return key;
	}

	private void AppendParameterSettings( GraphNode model, int width, NumberKind kind )
	{
		var step = model.ParameterStep;
		if ( kind == NumberKind.Float && step > 0 && model.ControlType != NumericControl.Color )
			fields.Append( Sky ? $"UiStep( {Number( step )} ); " : $", Step( {Number( step )} )" );

		Span<float> range = stackalloc float[2 * width];
		var min = range[..width];
		var max = range[width..];
		if ( !model.ReadParameterRange( min, max ) ) return;

		for ( int i = 0; i < width; i++ )
			if ( min[i] >= max[i] ) return;

		// Pass annotations store every minimum followed by every maximum. Surface
		// attributes only support a single range shared by the whole vector.
		if ( Sky )
		{
			fields.Append( "Range" );
			if ( width > 1 ) fields.Append( width );
			fields.Append( "( " ).Append( Number( range[0] ) );
			foreach ( var value in range[1..] ) fields.Append( ", " ).Append( Number( value ) );
			fields.Append( " ); " );
		}
		else if ( !min.ContainsAnyExcept( min[0] ) && !max.ContainsAnyExcept( max[0] ) )
			fields.Append( ", Range( " ).Append( Number( min[0] ) ).Append( ", " ).Append( Number( max[0] ) ).Append( " )" );
	}
}
