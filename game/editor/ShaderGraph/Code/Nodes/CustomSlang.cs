using Sandbox;
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	internal const string DefaultSlang = "float3 Pattern( float2 UV, float Scale )\n{\n    return float3( frac( UV * Scale ), 0 );\n}";
	internal string Slang => ReadText( "Slang" ) ?? DefaultSlang;
	private NodeDefinition custom;
	internal NodeDefinition CustomOperation => custom ??= ReadOperation();

	private NodeDefinition ReadOperation()
	{
		try { return DefineSlang( Slang ); }
		catch ( ArgumentException error )
		{
			// Keep malformed imports editable, with any existing wires still visible.
			var message = error.Message;
			return new( "CustomSlang", Inputs.Keys.ToArray(), ["Result"],
				(_, node, _) => throw GraphCompileException.At( node.Id, "Slang", message ), Category: "Utility", Title: "Custom Slang" );
		}
	}

	internal void SetSlang( GraphDocument document, string code )
	{
		if ( Kind != "CustomSlang" ) throw new ArgumentException( "Choose a Custom Slang node." );
		var next = DefineSlang( code );
		foreach ( var port in Inputs.Keys )
			if ( !next.Inputs.Contains( port ) ) throw new ArgumentException( $"Disconnect '{port}' before removing it." );
		SetText( document, "Slang", code );
	}

	// Only read the signature here. The normal ShaderFunction path emits and deduplicates the body.
	internal static NodeDefinition DefineSlang( string source, string title = null )
	{
		var match = Regex.Match( source ?? "", @"^\s*(float[234]?)\s+([a-zA-Z_]\w*)\s*\(([^()]*)\)\s*\{(.*)\}\s*$",
			RegexOptions.Singleline | RegexOptions.NonBacktracking );
		if ( !match.Success || source.Contains( '#' ) )
			throw new ArgumentException( "Supply one Slang function using float through float4 without preprocessor directives." );
		var body = match.Groups[4].Value.Trim();
		int depth = 0;
		foreach ( var c in body )
		{
			if ( c == '{' ) depth++;
			if ( c == '}' && --depth < 0 ) break;
		}
		if ( depth != 0 ) throw new ArgumentException( "Check the braces in your Slang function." );
		var args = match.Groups[3].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
		var inputs = args.Select( Argument ).ToArray();
		var names = inputs.Select( input => input.Name ).ToHashSet();
		if ( inputs.Any( input => names.Contains( input.StorageKey ) ) )
			throw new ArgumentException( "An argument has the same name as another input's saved default." );
		var fn = new ShaderFunction( Width( match.Groups[1].Value ), inputs, body );
		var id = "Custom_" + GraphAssets.Revision( source )[..16];
		return fn.Define( id, new DisplayInfo { Name = title ?? match.Groups[2].Value, Group = "Utility" } ) with
		{
			Name = "CustomSlang", Icon = "code", Description = "Edit a typed Slang function in Properties. A float2 UV input defaults to mesh UVs.",
			UsesScreenDerivatives = Regex.IsMatch( body, @"\b(ddx|ddy|fwidth)\w*\s*\(" )
		};

		static int Width( string type ) => type.Length == 5 ? 1 : type[^1] - '0';
		static ShaderInput Argument( string arg )
		{
			var m = Regex.Match( arg, @"^(float[234]?)\s+([a-zA-Z_]\w*)$" );
			if ( !m.Success || GraphDocument.ReservedPortName( m.Groups[2].Value ) || m.Groups[2].Value is "Slang" or "BypassInput" or "Result" )
				throw new ArgumentException( $"Invalid argument '{arg}'. Use a type and name such as float3 Tint." );
			var name = m.Groups[2].Value;
			var width = Width( m.Groups[1].Value );
			return name == "UV" && width == 2 ? ShaderInput.Uv( name ) : new( name, width, "1" );
		}
	}
}
