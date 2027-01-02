using System;
using System.IO;

namespace Editor;

/// <summary>
/// Workshop paths must resolve to the same ordinary file or directory on every supported filesystem.
/// </summary>
internal static class AssetPackPaths
{
	static readonly EnumerationOptions FindName = new()
	{
		MatchCasing = MatchCasing.CaseInsensitive,
		MatchType = MatchType.Simple,
		AttributesToSkip = 0,
		IgnoreInaccessible = false
	};

	internal static void ValidateName( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) || name.EndsWith( '.' ) || name.EndsWith( ' ' )
			|| name.Any( c => c < ' ' || "<>:\"/\\|?*".Contains( c ) )
			|| SafePath.IsReservedDeviceName( name ) )
			throw new InvalidDataException( $"Unsafe asset pack path component '{name}'." );
	}

	internal static void CheckDirectory( string directory, bool required = true )
	{
		var parent = Directory.GetParent( directory );
		if ( parent is not null ) CheckDirectory( parent.FullName );

		if ( !required && !File.Exists( directory ) && !Directory.Exists( directory ) )
		{
			try
			{
				if ( File.GetAttributes( directory ).HasFlag( FileAttributes.ReparsePoint ) )
					throw new IOException( $"Expected an ordinary directory at '{directory}'." );
			}
			catch ( Exception e ) when ( e is FileNotFoundException or DirectoryNotFoundException )
			{
			}

			return;
		}

		var flags = File.GetAttributes( directory );
		if ( flags.HasFlag( FileAttributes.ReparsePoint ) || !flags.HasFlag( FileAttributes.Directory ) )
			throw new IOException( $"Expected an ordinary directory at '{directory}'." );
	}

	/// <summary>
	/// Checks spelling as well as type, including dangling links and Windows short-name aliases.
	/// The root has already been checked. Missing destination components are permitted.
	/// </summary>
	internal static string Resolve( string root, string relative, bool directory, bool required )
	{
		var parts = relative.Split( '/' );
		var path = root;
		for ( var i = 0; i < parts.Length; i++ )
		{
			var name = parts[i];
			ValidateName( name );
			var parent = path;
			path = Path.Combine( parent, name );
			if ( !required && !Directory.Exists( parent ) ) continue;

			var matches = new DirectoryInfo( parent ).EnumerateFileSystemInfos( name, FindName ).Take( 2 ).ToArray();
			if ( matches.Length == 0 && !required && !File.Exists( path ) && !Directory.Exists( path ) ) continue;

			if ( matches.Length != 1 || matches[0].Name != name || matches[0].Attributes.HasFlag( FileAttributes.ReparsePoint )
				|| matches[0].Attributes.HasFlag( FileAttributes.Directory ) != (directory || i < parts.Length - 1) )
				throw new IOException( $"Missing, aliased or incompatible path '{path}'." );
		}

		return path;
	}

	internal static string RelativeDestination( string rootDirectory, string destination, string rootName = "Assets" )
	{
		if ( !Path.IsPathFullyQualified( destination ) ) throw new IOException( $"Select a folder beneath the project's {rootName} directory." );
		var relative = Path.GetRelativePath( rootDirectory, destination ).Replace( Path.DirectorySeparatorChar, '/' );
		if ( relative == "." ) return "";
		Resolve( rootDirectory, relative, directory: true, required: false );
		return relative;
	}
}
