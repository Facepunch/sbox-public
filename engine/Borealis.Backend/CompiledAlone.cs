using System.IO;
using Borealis.Slang;

namespace Borealis.Backend;

/// <summary>
/// Extracts the source embedded in a standalone <c>.shader_c</c> or <c>.slang_c</c> for compilation with the
/// current compiler.
/// </summary>
internal static class CompiledAlone
{
	static readonly HashSet<string> rejected = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Returns the cached source path, or null if the compiled shader is missing or unusable. Reports each rejected
	/// file once, with its package name when available.
	/// </summary>
	public static string SourceFor( string source, string game, Action<string> error, string package = null )
	{
		var full = Path.GetFullPath( source );
		var compiled = ShaderFormat.IsSlangCompiledFile( full ) ? full : SlangOutput.PathOf( full );
		if ( !File.Exists( compiled ) ) return null;

		string path, problem;
		try
		{
			path = SlangOutput.SourceOf( compiled, Path.Combine( game, ".source2", "borealisslangsource" ), out problem );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			path = null;
			problem = $"its source couldn't be written out ({e.Message})";
		}

		if ( path is not null ) return path;
		lock ( rejected )
		{
			if ( !rejected.Add( compiled ) ) return null;
		}

		error?.Invoke( ShaderApi.Rejection( ShaderName( compiled ), package, problem ) );
		return null;
	}

	/// <summary>The name materials give the shader of a compiled file: <c>shaders/foo.shader</c> for <c>.../shaders/foo.slang_c</c> or <c>.../shaders/foo.shader_c</c>.</summary>
	internal static string ShaderName( string compiled )
	{
		var path = compiled.Replace( '\\', '/' );
		var at = path.LastIndexOf( "/shaders/", StringComparison.OrdinalIgnoreCase );
		var relative = at >= 0 ? path[(at + 1)..] : Path.GetFileName( path );
		return relative.EndsWith( SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase ) ? ShaderFormat.ShaderNameOf( relative ) : relative + ".shader";
	}
}
