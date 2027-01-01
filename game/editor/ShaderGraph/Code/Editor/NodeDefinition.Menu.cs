using System.Linq;
using System.Globalization;
using Sandbox;
using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial record NodeDefinition
{
	private string[] outputTips;

	// All instances share the same help. Format only the sockets the user hovers.
	internal const string PreviewHint = "Double-click to preview. Alt+click to disconnect all outgoing wires.";
	internal string OutputTip( string port )
	{
		var index = Array.IndexOf( Outputs, port );
		if ( index < 0 ) return PreviewHint;
		outputTips ??= new string[Outputs.Length];
		if ( outputTips[index] != null ) return outputTips[index];

		var hint = LightingInput != null ? LightingError : RequiresPixel( port ) ? "Pixel stage only. " + PreviewHint : PreviewHint;
		var help = PortDescription( port, true );
		return outputTips[index] = help == null ? hint : $"{help}\n{hint}";
	}

	// Resolve the icon once per definition. Colors follow the active editor theme.
	public string Icon { get; init; } = Name switch
	{
		"CommentNode" => "notes",
		"Reroute" => "route",
		"Time" => "schedule",
		"TextureCoord" or "UV0" or "UV2" or "UV3" or "ScreenCoordinate" => "grid_on",
		"ColorRamp" or "GradientTexture" => "gradient",
		"Boolean" => "toggle_on",
		"LayerBlend" or "Texture2DArray" => "layers",
		"Texture3D" or "TextureCube" => "view_in_ar",
		"TextureSampler" => "image",
		_ => Category switch
		{
			"Texture" => "texture",
			"Texture/Noise" => "grain",
			"Input" => ConstantWidth > 0 ? "tune" : "input",
			"Vector" => "open_with",
			"Transform" => "transform",
			"Channel" => "call_split",
			"Color" => "palette",
			"Camera" => "videocam",
			"Logic" => "alt_route",
			_ => "functions"
		}
	};

	// The picker and MCP share aliases and ranking, including multi-word queries.
	internal static IEnumerable<NodeDefinition> Search( IEnumerable<NodeDefinition> nodes, string filter )
	{
		if ( string.IsNullOrWhiteSpace( filter ) ) return nodes;
		var words = filter.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		return nodes.Select( n => (Node: n, Score: n.Score( words )) )
			.Where( hit => hit.Score > 0 ).OrderByDescending( hit => hit.Score ).Select( hit => hit.Node );
	}

	private int Score( string[] words )
	{
		static bool Contains( string text, string word ) => text != null &&
			CultureInfo.InvariantCulture.CompareInfo.IndexOf( text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreSymbols ) >= 0;

		bool MatchesAlias( string word )
		{
			if ( Aliases == null ) return false;
			foreach ( var alias in Aliases )
				if ( Contains( alias, word ) ) return true;
			return false;
		}

		int score = 0;
		foreach ( var word in words )
		{
			if ( DisplayName.Equals( word, StringComparison.OrdinalIgnoreCase ) ) score += 10;
			else if ( DisplayName.StartsWith( word, StringComparison.OrdinalIgnoreCase ) ) score += 6;
			else if ( Contains( DisplayName, word ) || Contains( Name, word ) ) score += 4;
			else if ( MatchesAlias( word ) ) score += 3;
			else if ( Contains( Category, word ) || Contains( Description, word ) ) score++;
			else return 0;
		}
		return score;
	}

	internal bool TryGetConnectingPort( GraphDocument document, string node, string socket, int declaredWidth, bool input, out string port )
	{
		if ( input )
		{
			var target = document.FindNode( node );
			if ( document.InputTextureKind( target, socket ) is {} texture )
			{
				foreach ( var output in Outputs )
				{
					if ( Name != "Reroute" && TextureOutput( output ) != texture ) continue;
					port = output;
					return true;
				}
				port = null;
				return false;
			}
			var limit = document.WidthLimit( target, socket );
			bool vertex = (PixelOnly || PixelOutputs != null) && document.FeedsVertex( node, socket );
			return FindPort( declaredWidth, true, out port, limit, vertex );
		}

		if ( document.SourceTextureKind( document.FindNode( node ), socket ) is {} resource )
		{
			port = Name == "Reroute" ? "Input" : null;
			if ( Parameters != null )
				foreach ( var parameter in Parameters )
					if ( parameter.TextureKind == resource )
					{
						port = parameter.Name;
						break;
					}
			return port != null;
		}
		// With uniform input widths the first port wins regardless of the source type.
		if ( WidthRule != WidthRule.Append && (Inputs.Length < 2 || InputWidths == null) )
		{
			port = Inputs.Length > 0 && Parameter( Inputs[0] )?.TextureKind == null ? Inputs[0] : null;
			return port != null;
		}
		var width = document.ConnectionWidth( node, socket, declaredWidth );
		if ( WidthRule == WidthRule.Append && width >= 4 )
		{
			port = null;
			return false;
		}
		return FindPort( width, false, out port );
	}

	// A freshly inserted node has only its declared defaults. No graph or shader compilation is needed.
	private int DefaultOutputWidth( string output )
	{
		int width = PortWidth( output, true );
		if ( width != 0 ) return width;
		foreach ( var port in WidthInputs )
		{
			var operand = Parameter( port )?.Width ?? 1;
			width = WidthRule == WidthRule.Append ? width + operand : Math.Max( width, operand );
		}
		return width;
	}

	private bool FindPort( int width, bool output, out string port, int limit = 4, bool vertex = false )
	{
		port = null;
		foreach ( var candidate in output ? Outputs : Inputs )
		{
			if ( (output ? TextureOutput( candidate ) : Parameter( candidate )?.TextureKind) != null ) continue;
			if ( vertex && RequiresPixel( candidate ) ) continue;
			if ( limit < 4 && DefaultOutputWidth( candidate ) > limit ) continue;
			port ??= candidate;
			if ( PortWidth( candidate, output ) != width ) continue;
			port = candidate;
			break;
		}
		return port != null;
	}
}
