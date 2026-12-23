using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Zio;

namespace Sandbox.Internal;

/// <summary>
/// A readonly filesystem that has a list of files, and a list of redirects. When accessing a file, it'll access the redirect file invisibly.
/// </summary>
class RedirectFileSystem : Zio.FileSystems.PhysicalFileSystem
{
	// MountLock serializes updates with file-check batches. Lookups can also run outside those batches.
	readonly ConcurrentDictionary<UPath, UPath> files = new( UPathComparer.OrdinalIgnoreCase );
	public IReadOnlyDictionary<UPath, UPath> Files => files;

	// How many files are under each folder. A lookup through every newer mount asks whether its path is a folder.
	readonly ConcurrentDictionary<UPath, int> folders = new( UPathComparer.OrdinalIgnoreCase );

	// Under the mount lock
	void CountInFolders( UPath file, int change )
	{
		for ( var folder = file.GetDirectory(); !folder.IsNull; folder = folder.GetDirectory() )
		{
			if ( folders.AddOrUpdate( folder, change, ( _, count ) => count + change ) == 0 ) folders.TryRemove( folder, out _ );
		}
	}

	public static RedirectFileSystem Create( string rootPath )
	{
		return new RedirectFileSystem();
	}

	private RedirectFileSystem() : base()
	{

	}

	protected override void Dispose( bool disposing )
	{
		if ( disposing )
		{
			using var mounts = BaseFileSystem.KeepMountsStable();

			// Free our reference to any symlinks
			foreach ( var (local, target) in files )
			{
				NativeEngine.FullFileSystem.RemoveSymLink( local.FullName[1..], "GAME" );
			}
		}

		base.Dispose( disposing );
	}

	/// <summary>
	/// Add a redirect path
	/// </summary>
	public void AddAbsFile( string localPath, string absoluteTargetFile )
	{
		// Don't add files with no extension. UPath is dodgy, it allows paths like "blah/blah.dll/" and will resolve it to "blah/blah.dll"
		// which would allow people to bypass extension checks - unless we check for no extension!
		var extension = System.IO.Path.GetExtension( localPath );
		if ( string.IsNullOrWhiteSpace( extension ) ) return;

		localPath = localPath.NormalizeFilename( true );

		//	Log.Info( $"[{localPath}] => [{absoluteTargetFile}]" );

		using var mounts = BaseFileSystem.KeepMountsStable();
		var target = ConvertPathFromInternal( absoluteTargetFile );
		if ( files.TryAdd( localPath, target ) ) CountInFolders( localPath, 1 );
		else files[localPath] = target;

		// The engine wants a local path with no initial slash (which we normalize to), and an absolute path to map it to
		NativeEngine.FullFileSystem.AddSymLink( localPath[1..], "GAME", absoluteTargetFile );
	}

	internal void RemoveRedirect( string localPath )
	{
		localPath = localPath.NormalizeFilename( true );
		using var mounts = BaseFileSystem.KeepMountsStable();
		if ( files.TryRemove( localPath, out _ ) )
		{
			CountInFolders( localPath, -1 );
			NativeEngine.FullFileSystem.RemoveSymLink( localPath[1..], "GAME" );
		}
	}

	/// <summary>
	/// Point a file we already have at another target, like an outdated shader at its recompiled copy. Native keeps a
	/// link's first target while anything else references it, so do it before anything loads the file.
	/// </summary>
	public void Repoint( string localPath, string absoluteTargetFile )
	{
		localPath = localPath.NormalizeFilename( true );
		using var mounts = BaseFileSystem.KeepMountsStable();
		if ( !files.ContainsKey( localPath ) ) return;

		NativeEngine.FullFileSystem.RemoveSymLink( localPath[1..], "GAME" );
		AddAbsFile( localPath, absoluteTargetFile );
	}

	internal string GetTarget( UPath path ) => Files.TryGetValue( path, out var target ) ? base.ConvertPathToInternalImpl( target ) : null;

	protected override string ConvertPathToInternalImpl( UPath path ) => GetTarget( path ) ?? base.ConvertPathToInternalImpl( path );

	protected override void CopyFileImpl( UPath srcPath, UPath destPath, bool overwrite )
	{
		throw new NotImplementedException();
	}

	protected override void CreateDirectoryImpl( UPath path )
	{
		throw new NotImplementedException();
	}

	protected override void DeleteDirectoryImpl( UPath path, bool isRecursive )
	{
		throw new NotImplementedException();
	}

	protected override void DeleteFileImpl( UPath path )
	{
		throw new NotImplementedException();
	}

	protected override bool DirectoryExistsImpl( UPath path ) => folders.ContainsKey( path );

	protected override IEnumerable<UPath> EnumeratePathsImpl( UPath path, string searchPattern, SearchOption searchOption, SearchTarget searchTarget )
	{
		var sp = SearchPattern.Parse( ref path, ref searchPattern );

		var paths = files.Select( static x => x.Key );
		if ( searchTarget == SearchTarget.Directory ) paths = paths.Select( x => x.GetDirectory() ).Distinct().Where( x => x != path );

		return paths.Where( x => sp.Match( x ) && x.IsInDirectory( path, searchOption == SearchOption.AllDirectories ) );
	}

	protected override bool FileExistsImpl( UPath path )
	{
		//Log.Info( $"File Exists: {path}" );

		if ( Files.TryGetValue( path, out var realPath ) )
		{
			//Log.Info( $"    => {realPath}" );
			return base.FileExistsImpl( realPath );
		}

		return false;
	}

	protected override FileAttributes GetAttributesImpl( UPath path )
	{
		//Log.Info( $"GetAttributesImpl: {path}" );
		if ( Files.TryGetValue( path, out var realPath ) )
		{
			//Log.Info( $"    => {realPath}" );
			return base.GetAttributesImpl( realPath );
		}

		return default;
	}

	protected override DateTime GetCreationTimeImpl( UPath path )
	{
		if ( Files.TryGetValue( path, out var realPath ) )
			return base.GetCreationTimeImpl( realPath );

		return default;
	}

	protected override long GetFileLengthImpl( UPath path )
	{
		if ( Files.TryGetValue( path, out var realPath ) )
			return base.GetFileLengthImpl( realPath );

		return 0;
	}

	protected override DateTime GetLastAccessTimeImpl( UPath path )
	{
		throw new NotImplementedException();
	}

	protected override DateTime GetLastWriteTimeImpl( UPath path )
	{
		return Files.TryGetValue( path, out var realPath ) ? base.GetLastWriteTimeImpl( realPath ) : default;
	}

	protected override void MoveDirectoryImpl( UPath srcPath, UPath destPath )
	{
		throw new NotImplementedException();
	}

	protected override void MoveFileImpl( UPath srcPath, UPath destPath )
	{
		throw new NotImplementedException();
	}

	protected override Stream OpenFileImpl( UPath path, FileMode mode, FileAccess access, FileShare share )
	{
		//Log.Info( $"OpenFileImpl: {path}" );
		if ( Files.TryGetValue( path, out var realPath ) )
		{
			//Log.Info( $"    => {realPath}" );
			return base.OpenFileImpl( realPath, mode, access, share );
		}

		return null;
	}

	protected override void ReplaceFileImpl( UPath srcPath, UPath destPath, UPath destBackupPath, bool ignoreMetadataErrors )
	{
		throw new NotImplementedException();
	}

	protected override void SetAttributesImpl( UPath path, FileAttributes attributes )
	{
		throw new NotImplementedException();
	}

	protected override void SetCreationTimeImpl( UPath path, DateTime time )
	{
		throw new NotImplementedException();
	}

	protected override void SetLastAccessTimeImpl( UPath path, DateTime time )
	{
		throw new NotImplementedException();
	}

	protected override void SetLastWriteTimeImpl( UPath path, DateTime time )
	{
		throw new NotImplementedException();
	}

	protected override IFileSystemWatcher WatchImpl( UPath path )
	{
		return null;
	}

	protected override bool CanWatchImpl( UPath path )
	{
		return false;
	}
}


file class UPathComparer : IEqualityComparer<UPath>
{
	internal static UPathComparer OrdinalIgnoreCase = new UPathComparer();

	public bool Equals( UPath x, UPath y )
	{
		return string.Equals( x.FullName, y.FullName, StringComparison.OrdinalIgnoreCase );
	}

	public int GetHashCode( [DisallowNull] UPath obj )
	{
		return obj.FullName is { } name ? StringComparer.OrdinalIgnoreCase.GetHashCode( name ) : 0;
	}
}
