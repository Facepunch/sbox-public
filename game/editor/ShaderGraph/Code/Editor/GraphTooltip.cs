using Sandbox;
using Sandbox.UI;
using System;
using System.Net;

namespace Editor.ShaderGraph;

/// <summary>Use the control sheet's name, type and help layout. Graph names and descriptions are user text.</summary>
internal static class GraphTooltip
{
	internal static void Show( Panel panel, string name, string description, string type = null, string value = null, string color = "#86C691" )
	{
		var title = $"<span style=\"color: #9CDCFE;\">{WebUtility.HtmlEncode( name )}</span>";
		if ( !string.IsNullOrEmpty( type ) )
			title += $" - <span style=\"color: {color};\">{WebUtility.HtmlEncode( type )}</span>";

		var text = $"<strong>{title}</strong>";
		if ( !string.IsNullOrWhiteSpace( description ) )
			text += $"<br/><br/>{WebUtility.HtmlEncode( description ).ReplaceLineEndings( "<br/>" )}";
		if ( !string.IsNullOrWhiteSpace( value ) )
			text += $"<br/><br/>Default Value: {WebUtility.HtmlEncode( value )}";

		panel.AddChild( new Sandbox.UI.Label { IsRich = true, Text = text } );
	}

	internal static void Property( Panel panel, SerializedProperty property, GraphNumericField field )
	{
		var type = property.PropertyType;
		var input = field?.Input;
		var name = type == typeof( float ) ? "float"
			: type == typeof( bool ) ? "bool"
			: type == typeof( int ) ? "int"
			: type == typeof( string ) ? "string"
			: type.Name;

		// Synthetic properties don't necessarily start at default(T). Only show a declared default.
		string value = null;
		if ( input != null ) value = Default( field.Node, input, field.IsBoolean, useOverride: false );
		else if ( property.TryGetAttribute<DefaultValueAttribute>( out var attribute ) ) value = attribute.Value?.ToString();

		Show( panel, property.DisplayName, input?.Description ?? property.Description, name, value,
			type.IsPrimitive ? "#569CD6" : "#86C691" );
	}

	// A socket shows the fallback used when its wire is disconnected. The inspector shows the declared default.
	internal static string Default( GraphNode node, ShaderInput input, bool boolean, bool useOverride )
	{
		if ( input.IsRequired && (!useOverride || !node.HasOverride( input )) ) return null;
		Span<float> values = stackalloc float[input.Width];
		try
		{
			if ( useOverride ) node.ReadValues( input, values );
			else input.Resolve( node.Id, values, 0 );
		}
		catch ( GraphCompileException ) { return null; }

		return boolean ? (values[0] != 0).ToString() : GraphNumbers.FormatComponents( values, separator: ", " );
	}
}
