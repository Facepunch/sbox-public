using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Editor.ShaderGraph;

internal sealed partial class GraphNode
{
	internal const string DefaultSlang = "float3 Pattern( float2 UV, float Scale )\n{\n    return float3( frac( UV * Scale ), 0 );\n}";
	internal string Slang => ReadText( "Slang" ) ?? DefaultSlang;

	// Older nodes allowed unrelated functions to share the same name, even across
	// graph assets. Keep their private symbols on edit, copy and save.
	internal const string NamedFunctionField = "$named";
	private bool PrivateSlang => data[NamedFunctionField] == null;
	private NodeDefinition custom;
	internal NodeDefinition CustomOperation => custom ??= ReadOperation();

	private NodeDefinition ReadOperation()
	{
		try { return DefineSlang( Slang, privateSymbol: PrivateSlang ); }
		catch ( ArgumentException error )
		{
			// Keep malformed imports editable without advertising a fictitious preview output.
			var message = error.Message;
			return new( "CustomSlang", Inputs.Keys.ToArray(), [],
				(_, node, _) => throw GraphCompileException.At( node.Id, "Slang", message ), Category: "Utility", Title: "Custom Slang" );
		}
	}

	internal void SetSlang( GraphDocument document, string code )
	{
		if ( Kind != "CustomSlang" ) throw new ArgumentException( "Choose a Custom Slang node." );
		var next = DefineSlang( code, privateSymbol: PrivateSlang );
		if ( !next.Supports( document.Domain ) ) throw GraphCompileException.At( Id, "Slang", next.DomainError );
		foreach ( var port in Inputs.Keys )
		{
			if ( !next.Inputs.Contains( port ) ) throw new ArgumentException( $"Disconnect '{port}' before removing it." );
			if ( next.Parameter( port )?.TextureKind != CustomOperation.Parameter( port )?.TextureKind )
				throw new ArgumentException( $"Disconnect '{port}' before changing its texture type." );
		}
		// A broken import may still have wires even when its signature could not be read.
		foreach ( var wire in document.OutputWires( Id ) )
			if ( !next.Outputs.Contains( wire.Output ) ) throw new ArgumentException( $"Disconnect '{wire.Output}' before removing it." );
		SetText( document, "Slang", code );
		custom = next;
	}

	// Parse the interface once per edit. ShaderFunction handles declaration and call order.
	internal static NodeDefinition DefineSlang( string source, string title = null, bool privateSymbol = false )
	{
		var code = Regex.Replace( source ?? "", @"//[^\r\n]*|/\*.*?\*/", " ", RegexOptions.Singleline | RegexOptions.NonBacktracking );
		var includes = new List<string>();
		code = code.TrimStart();
		while ( code.StartsWith( '#' ) )
		{
			var end = code.IndexOf( '\n' );
			var include = Regex.Match( end < 0 ? code : code[..end], @"^#\s*include\s+""([^""\r\n]+)""\s*$" );
			var path = include.Groups[1].Value;
			if ( !include.Success || path.StartsWith( '/' ) || path.Contains( '\\' ) || path.Contains( ':' ) ||
				path.Split( '/' ).Any( part => part is "" or "." or ".." ) )
				throw new ArgumentException( "Use #include \"includes/file.slangh\" above the function with a relative asset path." );
			includes.Add( path );
			code = end < 0 ? "" : code[(end + 1)..].TrimStart();
		}
		var match = Regex.Match( code, @"^\s*(void|bool|float[234]?|int[23]?)\s+([a-zA-Z_]\w*)\s*\(([^()]*)\)\s*\{(.*)\}\s*$",
			RegexOptions.Singleline | RegexOptions.NonBacktracking );
		if ( !match.Success || code.Contains( '#' ) )
			throw new ArgumentException( "Supply one Slang function returning void, bool, float through float4 or int through int3. Only #include directives above the function are supported." );
		var body = match.Groups[4].Value.Trim();
		int depth = 0;
		foreach ( var c in body )
		{
			if ( c == '{' ) depth++;
			if ( c == '}' && --depth < 0 ) break;
		}
		if ( depth != 0 ) throw new ArgumentException( "Check the braces in your Slang function." );
		var args = match.Groups[3].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
		var result = match.Groups[1].Value;
		var inputs = new List<ShaderInput>();
		var outputs = new List<(string Name, int Width, NumberKind Kind)>();
		var names = new HashSet<string>();
		foreach ( var arg in args )
		{
			var m = Regex.Match( arg, @"^(out\s+)?(float[234]?|int[23]?|bool|Texture2D|Texture3D|TextureCube|Texture2DArray)\s+([a-zA-Z_]\w*)$" );
			var output = m.Groups[1].Success;
			var type = m.Groups[2].Value;
			var name = m.Groups[3].Value;
			if ( !m.Success || GraphDocument.ReservedPortName( name ) || name is "Slang" or "BypassInput" || (!output && name == "Result") )
				throw new ArgumentException( $"Invalid argument '{arg}'. Use a type and name such as float3 Tint." );
			if ( !names.Add( name ) ) throw new ArgumentException( $"Duplicate argument '{name}'." );
			if ( !output )
			{
				inputs.Add( Input( type, name ) );
				continue;
			}
			if ( result != "void" ) throw new ArgumentException( "Use void as the return type when declaring out parameters." );
			if ( type.StartsWith( "Texture", StringComparison.Ordinal ) )
				throw new ArgumentException( "Outputs must be bool, float through float4 or int through int3." );
			outputs.Add( (name, Width( type ), Kind( type )) );
		}
		if ( outputs.Count > 0 ) CheckOutputWrites( body, outputs );
		var nameOfFunction = match.Groups[2].Value;
		var symbol = privateSymbol ? "Custom_" + GraphAssets.Revision( source )[..16] : nameOfFunction;
		var types = inputs.Select( input => input.SlangType ).Concat( outputs.Select( output => output.Kind.SlangType( output.Width ) ) );
		var fn = new ShaderFunction( result == "void" ? 0 : Width( result ), inputs.ToArray(), body )
		{
			ResultKind = Kind( result ),
			CustomSignature = privateSymbol ? null : $"{symbol}({string.Join( ", ", types )})",
			Includes = includes.ToArray(),
			OutParameters = result == "void" ? outputs.ToArray() : null
		};
		return fn.Define( symbol, new DisplayInfo { Name = title ?? nameOfFunction, Group = "Utility" } ) with
		{
			Name = "CustomSlang", Icon = "code",
			Domain = includes.Count == 0 ? NodeDomain.Any : NodeDomain.Surface | NodeDomain.Sky,
			Description = "Define a named Slang function in Properties. Surface and sky graphs also accept #include directives above it. A float2 UV input defaults to the graph UVs.",
			RequiresUniformFlow = Regex.IsMatch( body, @"\.\s*Sample(Bias|Cmp)?\s*\(" ),
			UsesScreenDerivatives = Regex.IsMatch( body, @"\b(ddx|ddy|fwidth)\w*\s*\(" )
		};

		static int Width( string type ) => char.IsDigit( type[^1] ) ? type[^1] - '0' : 1;
		static NumberKind Kind( string type ) => type switch
		{
			"bool" => NumberKind.Bool,
			"int" or "int2" or "int3" => NumberKind.Int,
			_ => NumberKind.Float
		};
		static ShaderInput Input( string type, string name )
		{
			if ( type == "bool" ) return new( name, 1 ) { Kind = NumberKind.Bool, Description = "Zero is false. Any other value is true." };
			if ( type.StartsWith( "Texture", StringComparison.Ordinal ) )
				return ShaderInput.Texture( name, Enum.Parse<ShaderTextureType>( type ) ) with
				{
					Description = $"Connect a {type} Texture output. Previews use the source texture before material processing."
				};
			var width = Width( type );
			return name == "UV" && type == "float2" ? ShaderInput.Uv( name ) : new( name, width, "1" ) { Kind = Kind( type ) };
		}
	}

	// Slang permits an unwritten out parameter. Catch missing assignments without trying to
	// prove control flow or evaluate the shader. Comments have already been removed.
	private static void CheckOutputWrites( string body, List<(string Name, int Width, NumberKind Kind)> outputs )
	{
		var writes = Regex.Matches( body, @"\b(\w+)\s*(?:\.\w+|\[[^\]]+\])?\s*=(?!=)" )
			.Select( m => m.Groups[1].Value ).ToHashSet();
		foreach ( var (name, _, _) in outputs )
			if ( !writes.Contains( name ) ) throw new ArgumentException( $"Assign a value to out parameter '{name}'." );
	}
}
