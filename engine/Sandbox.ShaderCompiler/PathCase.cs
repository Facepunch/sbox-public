using System.Collections.Concurrent;
using System.IO;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// Includes as Windows finds them: a shader written there names <c>common/classes/depth.hlsl</c> for the engine's
/// <c>Depth.hlsl</c>, and its compiler found it. On a case-sensitive file system the path is matched folder by folder
/// ignoring case when it doesn't exist as written.
/// </summary>
internal static class PathCase
{
	static readonly ConcurrentDictionary<string, string> found = new( StringComparer.Ordinal );

	/// <summary>
	/// <paramref name="full"/> (a full path) as it is on disk when it exists as written or only in another case; null when
	/// there's no such file.
	/// </summary>
	public static string Existing( string full )
	{
		if ( File.Exists( full ) ) return full;
		if ( OperatingSystem.IsWindows() ) return null;
		if ( found.TryGetValue( full, out var known ) && File.Exists( known ) ) return known;

		// Only what's found is kept: a file made later in its own case is found then
		var match = Match( full );
		if ( match is not null ) found[full] = match;
		return match;
	}

	static string Match( string path )
	{
		var root = Path.GetPathRoot( path );
		if ( string.IsNullOrEmpty( root ) ) return null;
		var current = root;
		var parts = path[root.Length..].Split( Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries );
		for ( int i = 0; i < parts.Length; i++ )
		{
			var exact = Path.Combine( current, parts[i] );
			var last = i == parts.Length - 1;
			if ( last ? File.Exists( exact ) : Directory.Exists( exact ) )
			{
				current = exact;
				continue;
			}

			if ( !Directory.Exists( current ) ) return null;
			var entries = last ? Directory.EnumerateFiles( current ) : Directory.EnumerateDirectories( current );
			var match = entries.FirstOrDefault( e => string.Equals( Path.GetFileName( e ), parts[i], StringComparison.OrdinalIgnoreCase ) );
			if ( match is null ) return null;
			current = match;
		}

		return current;
	}
}
