using System;
using System.IO;

namespace Editor;

/// <summary>
/// Finds the images tools name without a full path, such as "toolimages:common/icon.png" or "common/icon.png", and the ones in
/// a project's folder, such as "project:org.ident/presentation/thumb-square.png".
/// </summary>
static class ToolImages
{
	const string Prefix = "toolimages:";
	const string ProjectPrefix = "project:";

	static readonly List<string> folders = new();

	/// <summary>
	/// Gives the full path of a project's folder from its ident, or null if there's no such project.
	/// </summary>
	internal static Func<string, string> FindProjectFolder { get; set; }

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
		else if ( filename.StartsWith( ProjectPrefix, StringComparison.Ordinal ) )
			return FindInProject( filename[ProjectPrefix.Length..] );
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

	/// <summary>
	/// The full path of an image named by its project's ident and where it is in the project's folder, or null.
	/// </summary>
	static string FindInProject( string filename )
	{
		var separator = filename.IndexOf( '/' );
		if ( separator < 0 ) return null;

		var image = filename[(separator + 1)..];
		if ( image.Contains( ':' ) || Path.IsPathRooted( image ) || image.Split( '/', '\\' ).Contains( ".." ) ) return null;

		var folder = FindProjectFolder?.Invoke( filename[..separator] );
		if ( string.IsNullOrEmpty( folder ) ) return null;

		var path = Path.Combine( folder, image );
		return File.Exists( path ) ? path : null;
	}
}
