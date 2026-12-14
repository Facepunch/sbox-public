using System.IO;
using Borealis.Slang;

namespace Borealis.ShaderRuntime;

/// <summary>Shared cooked surface records, invalidated when the compiled resource changes.</summary>
public static class PrecompiledSurfaceShaders
{
	static readonly Dictionary<string, (long Length, DateTime Written, CompiledShader Shader)> shaders = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The compiled path corresponding to a source or compiled resource path.</summary>
	public static string PathOf( string path ) => path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? path : path + "_c";

	/// <summary>Loads a surface or raw shader; null for a compiled pass module.</summary>
	public static CompiledShader Load( string path )
	{
		path = Path.GetFullPath( PathOf( path ) );
		var info = new FileInfo( path );
		lock ( shaders )
		{
			if ( shaders.TryGetValue( path, out var known ) && known.Length == info.Length && known.Written == info.LastWriteTimeUtc ) return known.Shader;
		}
		var shader = PrecompiledShaderArchive.Load( path ).Surface;
		if ( shader is { Material: not null, Metadata: null } ) throw new InvalidDataException( $"{path}: cooked material metadata is missing. Rebuild its shader_c." );
		lock ( shaders ) shaders[path] = (info.Length, info.LastWriteTimeUtc, shader);
		return shader;
	}

	/// <summary>Whether a surface record has already been loaded and remains current.</summary>
	public static bool Contains( string path )
	{
		path = Path.GetFullPath( PathOf( path ) );
		var info = new FileInfo( path );
		lock ( shaders ) return info.Exists && shaders.TryGetValue( path, out var known ) && known.Length == info.Length && known.Written == info.LastWriteTimeUtc;
	}
}
