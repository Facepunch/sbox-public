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
		var prefix = boolean ? "g_b" : width == 1 ? "g_fl" : "g_v";
		var attribute = model.UsesRenderAttribute;
		var key = GraphDocument.ValidateParameterKey( model, model.ParameterKey( prefix ), prefix, attribute );
		parameters ??= new( StringComparer.OrdinalIgnoreCase );
		if ( !parameters.TryAdd( key, model ) )
		{
			if ( parameters[key] != model ) throw GraphCompileException.At( model.Id, "Name", $"Another parameter already uses '{key}'." );
			return key;
		}
		if ( preview ) return key;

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
			AppendParameterRange( model, width );
		}
		fields.AppendLine( $"] {(boolean ? "bool" : FloatType( width ))} {key} = {literal};" );
		return key;
	}

	private void AppendParameterRange( GraphNode model, int width )
	{
		Span<float> range = stackalloc float[2 * width];
		var min = range[..width];
		var max = range[width..];
		if ( !model.ReadParameterRange( min, max ) ) return;

		// A material range applies to the whole vector. Component limits stay in the graph.
		if ( min[0] < max[0] && !min.ContainsAnyExcept( min[0] ) && !max.ContainsAnyExcept( max[0] ) )
			fields.Append( $", Range( {Number( min[0] )}, {Number( max[0] )} )" );
	}
}
