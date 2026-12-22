using System;
using System.IO;

namespace Editor;

/// <summary>
/// Finds the images tools name without a full path, such as "toolimages:common/icon.png" or "common/icon.png".
/// </summary>
static class ToolImages
{
	const string Prefix = "toolimages:";

	static readonly List<string> folders = new();

	/// <summary>
	/// Look in a folder on disk, after the ones already added.
	/// </summary>
	internal static void AddFolder( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return;

		lock ( folders )
		{
			if ( !folders.Contains( path ) ) folders.Add( path );
		}
	}

	/// <summary>
	/// The full path of an image that exists, or null.
	/// </summary>
	internal static string Find( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) ) return null;

		if ( filename.StartsWith( Prefix, StringComparison.OrdinalIgnoreCase ) )
			filename = filename[Prefix.Length..];
		else if ( filename.Contains( ':' ) || Path.IsPathRooted( filename ) )
			return File.Exists( filename ) ? filename : null;

		filename = filename.TrimStart( '/', '\\' );

		lock ( folders )
		{
			foreach ( var folder in folders )
			{
				var path = Path.Combine( folder, filename );
				if ( File.Exists( path ) ) return path;
			}
		}

		return null;
	}
}
