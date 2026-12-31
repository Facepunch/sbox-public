using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Facepunch.InteropGen;

/// <summary>
/// Persists generated output to disk: the main file plus any named sub-files. Files that are already
/// up to date are left untouched, and stale sub-files from a previous run are cleaned up.
/// </summary>
internal static class FileWriter
{
	public static void Save( string rootFullName, string file, string mainContent, IReadOnlyDictionary<string, string> subFiles )
	{
		string fullname = Path.GetFullPath( Path.Combine( rootFullName, file ) );
		string path = Path.GetDirectoryName( fullname );

		CleanStaleSubFiles( fullname, subFiles );

		foreach ( KeyValuePair<string, string> sub in subFiles )
		{
			WriteIfChanged( Path.Combine( path, sub.Key ), sub.Value );
		}

		Log.WriteLine( $"Writing File {file}" );

		WriteIfChanged( fullname, mainContent );
	}

	/// <summary>
	/// Delete managed bindings beside <paramref name="outputs"/>, or in any of <paramref name="folders"/> with a project, that
	/// no definition writes any more. Projects compile every .cs file in their folder, so these would break the build.
	/// </summary>
	public static void CleanRemovedDefinitions( IReadOnlyCollection<string> outputs, string[] folders )
	{
		var projects = folders.Where( x => Directory.EnumerateFiles( x, "*.csproj" ).Any() );
		foreach ( string folder in outputs.Select( Path.GetDirectoryName ).Union( projects, StringComparer.OrdinalIgnoreCase ) )
		{
			foreach ( string file in Directory.EnumerateFiles( folder, "Interop.*.cs" ) )
			{
				if ( outputs.Any( output => IsOutputOrSubFile( file, output ) ) )
				{
					continue;
				}

				Log.WriteLine( $"Removing {file}" );
				File.Delete( file );
			}
		}
	}

	private static bool IsOutputOrSubFile( string file, string output )
	{
		return string.Equals( file, output, StringComparison.OrdinalIgnoreCase )
			|| file.StartsWith( Path.ChangeExtension( output, null ) + ".", StringComparison.OrdinalIgnoreCase );
	}

	private static void WriteIfChanged( string filename, string text )
	{
		// Don't rewrite a file that's already up to date
		if ( File.Exists( filename ) && File.ReadAllText( filename ) == text )
		{
			return;
		}

		File.WriteAllText( filename, text );
	}

	/// <summary>
	/// Delete any children of this filename. Children of interop.engine.h look like interop.engine.childname.h.
	/// We clear them out incase they're left over from a previous run - since they're quite messy they might be
	/// and we'll be in the situation of our code #including stuff that only exists on our local computer.
	/// </summary>
	private static void CleanStaleSubFiles( string filename, IReadOnlyDictionary<string, string> subFiles )
	{
		string folder = Path.GetDirectoryName( filename );
		string fileName = Path.GetFileNameWithoutExtension( filename );
		string extension = Path.GetExtension( filename );

		foreach ( string file in Directory.EnumerateFiles( folder, $"{fileName}.*{extension}" ) )
		{
			// Don't delete active subfiles, that way we can compare and not rewrite them
			if ( subFiles.ContainsKey( Path.GetFileName( file ) ) )
			{
				continue;
			}

			File.Delete( file );
		}
	}
}
