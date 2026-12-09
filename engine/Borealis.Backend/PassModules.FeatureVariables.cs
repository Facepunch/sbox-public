using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using Borealis.Source2.Shaders;
using Borealis.Slang;

namespace Borealis.Backend;

public sealed partial class PassModules
{
	// VFX supplies these uniforms implicitly. Embedded HLSL reads them without declaring them,
	// and their values come from the material's features rather than ordinary material parameters.
	internal static IEnumerable<ShaderVariable> FeatureVariables( ShaderFile shader, ShaderProgramType program )
	{
		var features = shader.Features?.StaticCombos;
		if ( features is null ) yield break;

		var variables = shader[program]?.Variables ?? [];
		foreach ( var variable in variables )
		{
			if ( FeatureType( variable ) is null || variable.SourceIndex < 0 || variable.SourceIndex >= features.Length ) continue;
			if ( features[variable.SourceIndex].Name != variable.Name || !Identifier().IsMatch( variable.Name ) ) continue;
			if ( variables.Count( v => v.Name == variable.Name ) != 1 ) continue;
			yield return variable;
		}
	}

	static string FeatureType( ShaderVariable variable ) => (variable.Source, variable.Type) switch
	{
		(VariableSource.FeatureToInt, VariableType.Int ) => "int",
		(VariableSource.FeatureToBool, VariableType.Bool ) => "bool",
		(VariableSource.FeatureToFloat, VariableType.Float ) => "float",
		_ => null
	};

	internal static IReadOnlyDictionary<string, string> WithFeatureVariables( ShaderFile shader, IReadOnlyDictionary<string, string> programs )
	{
		Dictionary<string, string> changed = null;
		foreach ( var (key, program) in new[] { ("VFX_PROGRAM_VS", ShaderProgramType.Vertex), ("VFX_PROGRAM_PS", ShaderProgramType.Pixel), ("VFX_PROGRAM_CS", ShaderProgramType.Compute) } )
		{
			if ( !programs.TryGetValue( key, out var text ) ) continue;
			var variables = FeatureVariables( shader, program ).OrderBy( v => v.Name, StringComparer.Ordinal ).ToArray();
			if ( variables.Length == 0 ) continue;

			var bare = ShaderDeclaration.Masked( text ).Bare;
			var prefix = new StringBuilder();
			foreach ( var variable in variables )
			{
				// Include the binding metadata even for an explicit declaration: changing only its source
				// must invalidate the converted module and its compiled-stage caches too.
				prefix.Append( "// Embedded feature uniform: " ).Append( variable.Name ).Append( ' ' )
					.Append( FeatureType( variable ) ).Append( ' ' ).Append( variable.Source ).Append( ' ' )
					.Append( variable.SourceIndex ).Append( '\n' );
				if ( DeclaresFeature( text, bare, variable.Name ) ) continue;
				prefix.Append( FeatureType( variable ) ).Append( ' ' ).Append( variable.Name ).Append( ";\n" );
			}

			changed ??= new Dictionary<string, string>( programs, StringComparer.Ordinal );
			changed[key] = prefix.Append( text ).ToString();
		}
		return changed ?? programs;
	}

	static bool DeclaresFeature( string text, string bare, string name )
	{
		if ( Regex.IsMatch( bare, $@"(?m)^[ \t]*#[ \t]*define[ \t]+{Regex.Escape( name )}\b" ) ) return true;
		return Declares( 0, bare.Length );

		bool Declares( int start, int end )
		{
			foreach ( var member in SurfaceSyntax.Members( text, bare, start, end ) )
			{
				if ( member.Field?.Name == name || member.Method == name ) return true;
				var declaration = bare[member.Start..member.End];
				// The shared reader's fields use Slang attributes; VFX's trailing <annotations>
				// also declare a name, as do constants and arrays. Never inject over them.
				var head = DeclarationHead().Match( declaration );
				if ( head.Success && head.Groups["name"].Value == name ) return true;
				if ( !member.HasBody && head.Success )
				{
					// A comma declaration can give the feature a different type too. Commas inside
					// an initializer, array or annotation's arguments do not start another variable.
					var depth = 0;
					for ( var i = head.Length; i < declaration.Length; i++ )
					{
						var c = declaration[i];
						if ( c is '(' or '[' or '{' ) depth++;
						else if ( c is ')' or ']' or '}' ) depth--;
						else if ( c == ',' && depth == 0 )
						{
							var rest = declaration.AsSpan( i + 1 ).TrimStart();
							if ( rest.StartsWith( name, StringComparison.Ordinal ) && (rest.Length == name.Length
								|| !(char.IsLetterOrDigit( rest[name.Length] ) || rest[name.Length] == '_')) ) return true;
						}
					}
				}
				if ( member.HasBody && head.Success && head.Groups["type"].Value is "cbuffer" or "tbuffer" )
				{
					var open = bare.IndexOf( '{', member.Start );
					if ( open >= 0 && Declares( open + 1, member.End - 1 ) ) return true;
				}
			}
			return false;
		}
	}

	[GeneratedRegex( @"^[A-Za-z_]\w*$", RegexOptions.CultureInvariant )]
	private static partial Regex Identifier();

	[GeneratedRegex( @"^\s*(?:(?:static|const|uniform|extern|volatile|precise)\s+)*(?<type>[A-Za-z_]\w*)\s+(?<name>[A-Za-z_]\w*)\b", RegexOptions.CultureInvariant )]
	private static partial Regex DeclarationHead();
}
