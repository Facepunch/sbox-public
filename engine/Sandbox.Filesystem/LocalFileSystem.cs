using System.IO;
using System.IO.Enumeration;
using Zio;
using Zio.FileSystems;
using FileSystemEntry = System.IO.Enumeration.FileSystemEntry;

namespace Sandbox;

/// <summary>
/// A directory on a disk
/// </summary>
internal class LocalFileSystem : BaseFileSystem
{
	Zio.FileSystems.PhysicalFileSystem Physical { get; }

	internal LocalFileSystem( string rootFolder, bool makereadonly = false )
	{
		// on Linux we're going to have a case sensitive filesystem
		// instead of fucking everything up everywhere and relying on people to nail case
		// we wrap our highest filesystem and resolve it there
		if ( OperatingSystem.IsLinux() )
		{
			Physical = new CaseInsensitivePhysicalFileSystem();
		}
		// on sane operating systems with case insensitive filesystems
		// windows + macos do the normal path
		else
		{
			Physical = new WatchedPhysicalFileSystem();
		}

		// A relative root is under the current directory. Zio resolves it that way on Windows and refuses it elsewhere
		rootFolder = System.IO.Path.GetFullPath( rootFolder );

		// Everything the physical filesystem hands back is in real on-disk casing, so if we root
		// the sub filesystem below at a differently cased path then nothing underneath it comes
		// back rooted correctly and SubFileSystem throws at us. Fix the case first.
		rootFolder = Physical.ConvertPathToInternal( Physical.ConvertPathFromInternal( rootFolder ) );

		var rootPath = Physical.ConvertPathFromInternal( rootFolder );
		system = OperatingSystem.IsWindows()
			? new LocalSubFileSystem( Physical, rootPath )
			: new SubFileSystem( Physical, rootPath );
		SuppressZioFinalizer( Physical );
		SuppressZioFinalizer( system );

		if ( makereadonly )
		{
			system = new Zio.FileSystems.ReadOnlyFileSystem( system );
			SuppressZioFinalizer( system );
		}
	}

	internal override void Dispose()
	{
		base.Dispose();

		Physical?.Dispose();
	}
}

/// <summary>
/// Resource discovery lists every file under each mount. Make the mount-relative path directly from
/// the directory entry, avoiding an absolute Windows path and its Zio drive path for every file.
/// Keep this below the read-only and aggregate layers so their rules still apply.
/// </summary>
internal sealed class LocalSubFileSystem( PhysicalFileSystem physical, UPath root ) : SubFileSystem( physical, root )
{
	protected override IEnumerable<UPath> EnumeratePathsImpl( UPath path, string searchPattern, SearchOption searchOption, SearchTarget searchTarget )
	{
		if ( searchPattern != "*" || searchTarget != SearchTarget.File || searchOption != SearchOption.AllDirectories )
			return base.EnumeratePathsImpl( path, searchPattern, searchOption, searchTarget );

		// Core and addon mounts normally enumerate a subdirectory of the game root.
		var prefix = path == UPath.Root ? "/" : path.FullName + "/";
		return EnumerateFiles<UPath>( ConvertPathToInternal( path ), ( ref FileSystemEntry entry ) => RelativePath( prefix, ref entry ) );
	}

	internal static FileSystemEnumerable<T> EnumerateFiles<T>( string root, FileSystemEnumerable<T>.FindTransform transform )
	{
		return new FileSystemEnumerable<T>( root, transform, new EnumerationOptions
		{
			RecurseSubdirectories = true,
			AttributesToSkip = 0,
			IgnoreInaccessible = false
		} )
		{
			ShouldIncludePredicate = static ( ref FileSystemEntry entry ) => !entry.IsDirectory
		};
	}

	internal static string RelativePath( string prefix, ref FileSystemEntry entry )
	{
		// RootDirectory may include a trailing separator. Prefix all results with a single slash.
		var directory = entry.Directory[entry.RootDirectory.Length..].TrimStart( '\\' );
		var length = prefix.Length + (directory.IsEmpty ? 0 : directory.Length + 1) + entry.FileName.Length;
		Span<char> path = length <= 512 ? stackalloc char[length] : new char[length];
		prefix.AsSpan().CopyTo( path );
		if ( !directory.IsEmpty )
		{
			directory.Replace( path[prefix.Length..], '\\', '/' );
			path[directory.Length + prefix.Length] = '/';
		}
		entry.FileName.CopyTo( path[(length - entry.FileName.Length)..] );
		return new string( path );
	}
}
