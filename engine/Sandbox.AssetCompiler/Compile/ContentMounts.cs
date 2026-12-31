namespace Sandbox.AssetCompiler;

/// <param name="Mod">What compiled files call it.</param>
/// <param name="Path">Its folder.</param>
/// <param name="IsReadOnly">What's in it is used as it is, never compiled there (downloaded packages).</param>
public sealed record ContentMount( string Mod, string Path, bool IsReadOnly = false );

/// <param name="FullPath">Absolute, with forward slashes.</param>
/// <param name="Mod">The mount it's in, or null for a file outside them all.</param>
/// <param name="RelativePath">Its path in that mount, or the full one outside them.</param>
public sealed record ContentFile( string FullPath, string Mod, string RelativePath );

/// <summary>The content folders a compile finds files in. Each hides files of the same path in the ones before it.</summary>
public sealed class ContentMounts
{
	readonly ContentMount[] mounts;
	readonly Func<string, string> spelling;

	/// <param name="mounts">Their paths can be relative.</param>
	/// <param name="spelling">
	/// Spells a full path as the disk does, as far as it's there, where names that differ in case are different files. Null
	/// where they aren't.
	/// </param>
	public ContentMounts( IEnumerable<ContentMount> mounts, Func<string, string> spelling = null )
	{
		this.mounts = [.. mounts.Select( x => x with { Path = Slashes( Path.GetFullPath( x.Path ) ).TrimEnd( '/' ) + "/" } )];
		this.spelling = spelling;
	}

	/// <summary>Their paths are absolute, with forward slashes and one at the end.</summary>
	public IReadOnlyList<ContentMount> Mounts => mounts;

	/// <summary>A full path with the case it has on disk.</summary>
	public string OnDisk( string fullPath ) => spelling is null ? fullPath : spelling( fullPath );

	static string Slashes( string path ) => path.Replace( '\\', '/' );

	/// <summary>A file that's there, by its full path or its path in the mounts. Null when it isn't.</summary>
	public ContentFile Find( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return null;
		if ( Path.IsPathFullyQualified( path ) ) return FindFile( path );

		path = Slashes( path ).TrimStart( '/' );
		for ( var i = mounts.Length - 1; i >= 0; i-- )
		{
			if ( FindFile( mounts[i].Path + path ) is { } found ) return found;
		}
		return null;
	}

	ContentFile FindFile( string fullPath )
	{
		var full = OnDisk( fullPath );
		return File.Exists( full ) ? Describe( full ) : null;
	}

	/// <summary>The file, or where it would be in <paramref name="mod"/> if it isn't anywhere.</summary>
	public ContentFile Locate( string path, string mod )
	{
		if ( Find( path ) is { } found ) return found;
		if ( Path.IsPathFullyQualified( path ) ) return Describe( OnDisk( path ) );

		path = Slashes( path ).TrimStart( '/' );
		var mount = mounts.LastOrDefault( x => string.Equals( x.Mod, mod, StringComparison.OrdinalIgnoreCase ) ) ?? mounts[^1];
		return Describe( OnDisk( mount.Path + path ) );
	}

	/// <summary>Where a full path is in the mounts, whether or not anything is there. The innermost mount has it.</summary>
	public ContentFile Describe( string fullPath )
	{
		var full = Slashes( Path.GetFullPath( fullPath ) );
		return MountOf( full ) is { } mount ? new( full, mount.Mod, full[mount.Path.Length..] ) : new( full, null, full );
	}

	/// <summary>Whether a file is used as it is, rather than compiled where it is.</summary>
	public bool IsReadOnly( ContentFile file ) => MountOf( file.FullPath )?.IsReadOnly == true;

	ContentMount MountOf( string full )
	{
		ContentMount found = null;
		foreach ( var mount in mounts )
		{
			if ( mount.Path.Length >= (found?.Path.Length ?? 0) && full.StartsWith( mount.Path, StringComparison.OrdinalIgnoreCase ) ) found = mount;
		}
		return found;
	}
}
