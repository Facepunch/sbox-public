using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Zio.FileSystems;

namespace Sandbox;

/// <summary>
/// A filesystem. Could be on disk, or in memory, or in the cloud. Could be writable or read only.
/// Or it could be an aggregation of all those things, merged together and read only.
/// </summary>
public class BaseFileSystem
{
	internal static JsonSerializerOptions JsonSerializerOptions { get; set; }

	protected Zio.IFileSystem system;
	protected Zio.IFileSystemWatcher watcher;

	private protected static readonly System.Threading.Lock MountLock = new();

	/// <summary>
	/// Keep the mount graph and redirect targets stable while preparing and checking the initial network file tables.
	/// Workers only resolve and read files. They must not acquire this scope or dispatch work to the caller.
	/// </summary>
	internal static System.Threading.Lock.Scope KeepMountsStable() => MountLock.EnterScope();

	// A nested aggregate can keep a parent's Zio backend alive. Key by backend so we can still unmount from it.
	private ConditionalWeakTable<Zio.FileSystems.AggregateFileSystem, BaseFileSystem> mountedIn;

	internal List<FileWatch> watchers { get; } = new List<FileWatch>();
	internal HashSet<string> changedFiles { get; } = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

	internal BaseFileSystem( Zio.IFileSystem system )
	{
		this.system = system;
	}

	internal BaseFileSystem()
	{
	}

	/// <inheritdoc cref="IValid.IsValid"/>
	public bool IsValid => system != null;

	/// <summary>
	/// Returns true if this filesystem is read only
	/// </summary>
	public bool IsReadOnly => system is ReadOnlyFileSystem;

	internal bool WatchEnabled = true;
	internal bool PendingDispose = false;
	internal bool TraceChanges = false;

	// Zio's finalizer does no cleanup for sub/readonly/physical filesystems, it only throws on the finalizer thread if a Dispose failed part way
	internal static void SuppressZioFinalizer( Zio.IFileSystem fs ) => GC.SuppressFinalize( fs );

	internal virtual void Dispose()
	{
		Zio.IFileSystem disposedSystem;
		Zio.IFileSystemWatcher disposedWatcher;

		lock ( FileWatch.WithChanges )
		{
			if ( PendingDispose ) return;

			WatchEnabled = false;
			PendingDispose = true;

			disposedWatcher = watcher;
			watcher = null;

			foreach ( var watcherSbox in watchers.ToArray() ) watcherSbox.Dispose();
			watchers.Clear();

			changedFiles.Clear();
			FileWatch.WithChanges.Remove( this );
		}

		// Unmounting can dispose a watcher. Leave the change lock free for its event thread.
		lock ( MountLock )
		{
			if ( mountedIn is not null )
			{
				foreach ( var parent in mountedIn )
				{
					parent.Value.UnMount( this );
				}

				mountedIn = null;
			}

			disposedSystem = system;
			system = null;
		}

		try
		{
			disposedWatcher?.Dispose();
		}
		finally
		{
			disposedSystem?.Dispose();
		}
	}

	/// <summary>
	/// Get a list of directories
	/// </summary>
	public IEnumerable<string> FindDirectory( string folder, string pattern = "*", bool recursive = false )
	{
		// Zio hands back normalized paths ("./code" becomes "/code"), so strip the normalized folder off them
		folder = ((Zio.UPath)FixPath( folder )).FullName;

		List<string> foundDirs = new();

		try
		{
			foreach ( var path in system.EnumeratePaths( folder, pattern, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly, Zio.SearchTarget.Directory ) )
			{
				foundDirs.Add( path.FullName.Substring( folder.Length ).Trim( '/' ) );
			}
		}
		catch ( System.IO.DirectoryNotFoundException ) { } // If directory not found, doesn't matter

		return foundDirs;
	}

	/// <summary>
	/// Unoptimal, for debugging purposes - don't expose
	/// </summary>
	internal int FileCount => FindFile( "/", recursive: true ).ToArray().Length;

	/// <summary>
	/// Get a list of files
	/// </summary>
	public IEnumerable<string> FindFile( string folder, string pattern = "*", bool recursive = false ) => FindFiles( folder, pattern, recursive );

	internal List<string> FindFiles( string folder, string pattern, bool recursive )
	{
		// Zio hands back normalized paths ("./code" becomes "/code"), so strip the normalized folder off them
		folder = ((Zio.UPath)FixPath( folder )).FullName;

		List<string> foundFiles = new();

		bool hasPattern = !string.IsNullOrWhiteSpace( pattern ) && pattern != "*";

		try
		{
			foreach ( var path in system.EnumeratePaths( folder, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly, Zio.SearchTarget.File ) )
			{
				// zio's pattern matching is case sensitive, which we don't want
				if ( hasPattern && !FileSystemName.MatchesSimpleExpression( pattern, Path.GetFileName( path.FullName.AsSpan() ), ignoreCase: true ) )
					continue;

				var found = path.FullName.AsSpan( folder.Length ).Trim( '/' ).ToString();
				foundFiles.Add( found );
			}
		}
		catch ( System.IO.DirectoryNotFoundException ) { }// If directory not found, doesn't matter

		return foundFiles;
	}

	/// <summary>
	/// Delete a folder and optionally all of its contents
	/// </summary>
	public void DeleteDirectory( string folder, bool recursive = false )
	{
		system.DeleteDirectory( FixPath( folder ), recursive );
	}


	/// <summary>
	/// Delete a file
	/// </summary>
	public void DeleteFile( string path )
	{
		system.DeleteFile( FixPath( path ) );
	}

	/// <summary>
	/// Create a directory - or a tree of directories.
	/// Returns silently if the directory already exists.
	/// </summary>
	/// <param name="folder"></param>
	public void CreateDirectory( string folder )
	{
		if ( string.IsNullOrWhiteSpace( folder ) )
			return;

		system.CreateDirectory( FixPath( folder ) );
	}

	/// <summary>
	/// Returns true if the file exists on this filesystem
	/// </summary>
	public bool FileExists( string path )
	{
		Assert.NotNull( system );

		if ( string.IsNullOrEmpty( path ) ) return false;
		if ( path.Contains( ":" ) ) return false;

		return system.FileExists( FixPath( path ) );
	}

	/// <summary>
	///  Returns true if the directory exists on this filesystem
	/// </summary>
	public bool DirectoryExists( string path ) => system.DirectoryExists( FixPath( path ) );

	/// <summary>
	/// Returns the full physical path to a file or folder on disk,
	/// or null if it isn't on disk.
	/// </summary>
	public string GetFullPath( string path )
	{
		if ( path.Contains( ":" ) )
			return path;

		// AggregateFileSystem derives from ReadOnlyFileSystem, so it has to be checked first
		if ( system is Zio.FileSystems.AggregateFileSystem afs )
		{
			// This probably isn't optimal
			var entry = afs.FindFirstFileSystemEntry( FixPath( path ) );
			if ( entry == null ) return null;

			return entry?.FileSystem.ConvertPathToInternal( entry.Path );
		}

		if ( system is Zio.FileSystems.SubFileSystem or Zio.FileSystems.ReadOnlyFileSystem )
		{
			return system.ConvertPathToInternal( FixPath( path ) );
		}

		return null;
	}

	static string GetRelativePath( Zio.IFileSystem system, string path )
	{
		if ( system is Zio.FileSystems.SubFileSystem sfs )
		{
			try
			{
				return sfs.ConvertPathFromInternal( path ).FullName;
			}
			catch ( System.ArgumentException ) // System.ArgumentException: Path `C:/git/sbox-boomer/code/UI/Info.razor` must be absolute (Parameter 'path')
			{
				return null;
			}
		}

		if ( system is Zio.FileSystems.AggregateFileSystem afs )
		{
			foreach ( var e in afs.GetFileSystems() )
			{
				try
				{
					var a = GetRelativePath( e, path );
					if ( a is not null )
						return a;
				}
				catch ( System.InvalidOperationException )
				{
					continue;
				}
				catch ( System.ArgumentException ) // System.ArgumentException: Path must be absolute (Parameter 'path')
				{
					continue;
				}
			}
		}

		return null;
	}

	/// <summary>
	/// Returns the relative path
	/// </summary>
	internal string GetRelativePath( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return null;
		return GetRelativePath( system, path )?.ToLowerInvariant();
	}

	/// <summary>
	/// Writes the contents to the path, overwriting an existing file. Briefly retries opening a locked file.
	/// </summary>
	public void WriteAllText( string path, string contents )
	{
		using var stream = OpenTextFileForWriting( path );
		using var writer = new StreamWriter( stream );
		writer.Write( contents );
	}

	private Stream OpenTextFileForWriting( string path )
	{
		const int maxRetries = 2;
		for ( int attempt = 0; ; attempt++ )
		{
			try
			{
				return OpenWrite( path );
			}
			catch ( IOException ex ) when ( attempt < maxRetries && IsFileLockError( ex ) )
			{
				System.Threading.Thread.Sleep( 5 );
			}
		}
	}

	private static bool IsFileLockError( IOException ex )
	{
		// Windows reports HRESULTs for ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
		if ( OperatingSystem.IsWindows() )
			return (uint)ex.HResult is 0x80070020 or 0x80070021;

		// FileStream reports the native EWOULDBLOCK errno on Unix.
		return (OperatingSystem.IsLinux() && ex.HResult == 11) || (OperatingSystem.IsMacOS() && ex.HResult == 35);
	}

	/// <summary>Publish a complete file with a same-directory rename, preserving the previous file on write failure.</summary>
	internal void WriteAllTextAtomic( string path, string contents )
	{
		var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			using ( var stream = OpenWrite( temporary ) )
			{
				using var writer = new StreamWriter( stream, new UTF8Encoding( false ), leaveOpen: true );
				writer.Write( contents );
				writer.Flush();
				if ( stream is FileStream file ) file.Flush( flushToDisk: true );
			}
			if ( FileExists( path ) ) system.ReplaceFile( FixPath( temporary ), FixPath( path ), null, false );
			else system.MoveFile( FixPath( temporary ), FixPath( path ) );
		}
		finally
		{
			try
			{
				if ( FileExists( temporary ) ) DeleteFile( temporary );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				// A leftover temporary file must not hide the original write failure.
			}
		}
	}

	internal void MoveFile( string source, string destination ) => system.MoveFile( FixPath( source ), FixWritePath( destination ) );

	/// <summary>
	/// Write the contents to the path. The file will be over-written if the file exists
	/// </summary>
	public void WriteAllBytes( string path, byte[] contents )
	{
		using ( var stream = OpenWrite( path ) )
		{
			stream.Write( contents, 0, contents.Length );
		}
	}

	/// <summary>
	/// Given a filename, create a path to it
	/// </summary>
	void CreatePathForFile( string filePath )
	{
		var directory = Path.GetDirectoryName( filePath );
		if ( string.IsNullOrEmpty( directory ) ) return;
		if ( DirectoryExists( directory ) ) return;

		CreateDirectory( directory );
	}

	/// <summary>
	/// Read the contents of path and return it as a string.
	/// Returns null if file not found.
	/// </summary>
	public string ReadAllText( string path )
	{
		if ( !FileExists( path ) )
			return null;

		using ( var f = OpenRead( path, FileMode.Open ) )
		using ( var r = new StreamReader( f, Encoding.UTF8, true ) )
		{
			return r.ReadToEnd();
		}
	}

	/// <summary>
	/// Read the contents of path and return it as a string
	/// </summary>
	public Span<byte> ReadAllBytes( string path ) => ReadAllBytesArray( path );

	/// <summary>
	/// Read the contents of path and return it as a byte array
	/// </summary>
	internal byte[] ReadAllBytesArray( string path )
	{
		using ( var f = OpenRead( path ) )
		{
			var bytes = new byte[f.Length];
			f.ReadExactly( bytes, 0, bytes.Length );
			return bytes;
		}
	}

	/// <summary>
	/// Read the contents of path and return it as a string
	/// </summary>
	public async Task<byte[]> ReadAllBytesAsync( string path )
	{
		using ( var f = OpenRead( path ) )
		{
			var bytes = new byte[f.Length];
			await f.ReadExactlyAsync( bytes, 0, bytes.Length );
			return bytes;
		}
	}

	/// <summary>
	/// Read the contents of path and return it as a string
	/// </summary>
	public async Task<string> ReadAllTextAsync( string path )
	{
		using ( var f = OpenRead( path ) )
		using ( var r = new StreamReader( f, Encoding.UTF8, true ) )
		{
			return await r.ReadToEndAsync();
		}
	}

	/// <summary>
	/// Create a sub-filesystem at the specified path
	/// </summary>
	public BaseFileSystem CreateSubSystem( string path )
	{
		// Log.Trace( $"CreateFileSystem( {path} ) [{GetFullPath(path)}]" );

		// SubFileSystem roots itself at the path we hand it and expects everything the filesystem
		// underneath gives back to sit under that, so it has to be spelled the way that one
		// spells it - ask for "Code" on a disk that has "code" and it throws at us.
		var sub = new Zio.FileSystems.SubFileSystem( system, ResolveCasing( path ), false, false );
		SuppressZioFinalizer( sub );
		return new BaseFileSystem( sub );
	}

	/// <summary>
	/// <paramref name="path"/> spelled the way whatever is underneath us spells it, so a mis-cased
	/// path that names something real comes back as the real thing. A filesystem with nothing
	/// single to resolve against - an aggregate of several - hands it straight back.
	/// </summary>
	internal string ResolveCasing( string path )
	{
		path = FixPath( path );

		try
		{
			return system.ConvertPathFromInternal( system.ConvertPathToInternal( path ) ).FullName;
		}
		catch ( System.InvalidOperationException )
		{
			return path;
		}
		catch ( System.NotSupportedException )
		{
			return path;
		}
	}



	/// <summary>
	/// Open a file for write. If the file exists we'll overwrite it (by default)
	/// </summary>
	public System.IO.Stream OpenWrite( string path, FileMode mode = FileMode.Create )
	{
		var fixedPath = FixWritePath( path );
		CreatePathForFile( path );

		return system.OpenFile( fixedPath, mode, FileAccess.Write );
	}

	/// <summary>
	/// Open a file for read. Will throw an exception if it doesn't exist.
	/// </summary>
	public System.IO.Stream OpenRead( string path, FileMode mode = FileMode.Open )
	{
		return system.OpenFile( FixPath( path ), mode, FileAccess.Read, FileShare.Read );
	}

	/// <summary>
	/// Read Json from a file using System.Text.Json.JsonSerializer. This will throw exceptions
	/// if not valid json.
	/// </summary>
	public T ReadJson<T>( string filename, T defaultValue = default )
	{
		var text = ReadAllText( filename );
		if ( string.IsNullOrWhiteSpace( text ) )
			return defaultValue;

		return System.Text.Json.JsonSerializer.Deserialize<T>( text, JsonSerializerOptions );
	}

	/// <summary>
	/// The same as ReadJson except will return a default value on missing/error.
	/// </summary>
	public T ReadJsonOrDefault<T>( string filename, T returnOnError = default )
	{
		try
		{
			return ReadJson<T>( filename, returnOnError );
		}
		catch ( System.Exception )
		{
			return returnOnError;
		}
	}

	/// <summary>
	/// Convert object to json and write it to the specified file
	/// </summary>
	public void WriteJson<T>( string filename, T data )





	{
		var text = System.Text.Json.JsonSerializer.Serialize( data, JsonSerializerOptions );
		WriteAllText( filename, text );
	}

	/// <summary>
	/// Gets the size in bytes of all the files in a directory
	/// </summary>
	public int DirectorySize( string path, bool recursive = false )
	{
		return (int)FindFile( path, recursive: recursive ).Sum( x => system.GetFileLength( Path.Combine( path, x ) ) );
	}

	bool watchUnavailable;

	internal FileWatch Watch( string pathglob = null )
	{
		// One watcher for the whole filesystem, shared by every FileWatch handed out. It used
		// to be disposed and rebuilt on each call, which the null check below was clearly not
		// expecting: on Linux that means a fresh set of inotify instances per call - one per
		// mounted filesystem in the aggregate - and the editor watches a stylesheet at a time
		// until it hits the 128 instance limit and the whole thing falls over.
		if ( watcher == null && !watchUnavailable )
		{
			try
			{
				watcher = system.Watch( "/" );
				watcher.NotifyFilter = Zio.NotifyFilters.Attributes | Zio.NotifyFilters.Size | Zio.NotifyFilters.CreationTime | Zio.NotifyFilters.LastWrite | Zio.NotifyFilters.FileName | Zio.NotifyFilters.DirectoryName | Zio.NotifyFilters.Security;
				watcher.IncludeSubdirectories = true;

				watcher.Changed += OnDirectoryContentsChanged;
				watcher.Deleted += OnDirectoryContentsChanged;
				watcher.Created += OnDirectoryContentsChanged;
				watcher.Created += OnFileWritten;
				watcher.Changed += OnFileWritten;
				watcher.Renamed += OnDirectoryContentsRenamed;
				watcher.Error += OnDirectoryContentsError;

				watcher.EnableRaisingEvents = true;
			}
			catch ( System.IO.IOException e )
			{
				// Linux gives every filesystem watch its own inotify instance and caps how many
				// of those a user can have - 128 out of the box, which the editor can exhaust
				// across all the filesystems it mounts. Watching is what makes assets hot
				// reload, so losing it is worth a warning, but it isn't worth refusing to boot.
				watcher?.Dispose();
				watcher = null;
				watchUnavailable = true;

				Log.Warning( $"Couldn't watch {this} for changes, so nothing under it will hot reload ({e.Message})" );
			}
		}

		FileWatch w = (pathglob != null) ? new FileWatch( this, pathglob ) : new FileWatch( this );

		watchers.Add( w );

		return w;
	}

	/// <summary>
	/// Stop watching for changes: the file watches handed out end and the filesystem's own watcher goes. The
	/// filesystem itself stays usable.
	/// </summary>
	internal void StopWatching()
	{
		Zio.IFileSystemWatcher stopped;

		lock ( FileWatch.WithChanges )
		{
			stopped = watcher;
			watcher = null;

			foreach ( var w in watchers.ToArray() ) w.Dispose();
			watchers.Clear();

			changedFiles.Clear();
			FileWatch.WithChanges.Remove( this );
		}

		// Outside the change lock, which its event thread takes
		stopped?.Dispose();
	}

	internal void RemoveWatcher( FileWatch watcher )
	{
		watchers?.Remove( watcher );
	}

	internal void AddChangedFile( string path )
	{
		if ( !WatchEnabled )
			return;

		path = path.ToLowerInvariant();

		// Ignore common visual studio spam
		if ( path.EndsWith( ".tmp" ) || path.EndsWith( "~" ) )
			return;

		if ( path == "/accesslist.txt" )
			return;

		lock ( FileWatch.WithChanges )
		{
			if ( !WatchEnabled || system is null )
				return;

			if ( changedFiles.Contains( path ) )
				return;

			// Log.Info( $"File Changed [{path}]" );

			changedFiles.Add( path );

			if ( !FileWatch.WithChanges.Contains( this ) )
				FileWatch.WithChanges.Add( this );

			FileWatch.TimeSinceLastChange = 0;
		}
	}

	void OnDirectoryContentsChanged( object sender, Zio.FileChangedEventArgs e )
	{
		string path = e.FullPath.FullName;

		if ( TraceChanges )
		{
			Log.Trace( $"File [{e.ChangeType}] - {path} / {e.FullPath} / {e.Name}" );
		}

		AddChangedFile( path );
	}


	/// <summary>
	/// A file was written in a watched file system: created, changed (a writer finishing what it created empty), or renamed
	/// to its name (an editor saving through a temporary file), with its path. Raised on the watcher's thread, and by
	/// <see cref="Wrote"/>. What remembers a path as not found looks again for the ones it cares about (the renderer's shader
	/// library, for a <c>.shader</c> or Slang file written into a folder it searches).
	/// </summary>
	internal static event Action<string> FileWritten;

	/// <summary>
	/// A writer wrote <paramref name="path"/> into a folder no file system watches (the engine's compiled Slang folder):
	/// told as <see cref="FileWritten"/>, as a watcher would have.
	/// </summary>
	internal static void Wrote( string path ) => FileWritten?.Invoke( path );

	void OnFileWritten( object sender, Zio.FileChangedEventArgs e ) => Written( e.FullPath.FullName );

	void Written( string path )
	{
		if ( WatchEnabled ) FileWritten?.Invoke( path );
	}

	private static Stopwatch timeSinceActivity = Stopwatch.StartNew();

	void OnDirectoryContentsRenamed( object sender, Zio.FileRenamedEventArgs e )
	{
		string path = e.FullPath.FullName;
		string oldpath = e.OldFullPath.FullName;

		if ( TraceChanges )
		{
			Log.Trace( $"File [{e.ChangeType}] - {oldpath} -> {path}" );
		}

		AddChangedFile( path );
		AddChangedFile( oldpath );
		Written( path );
	}

	private void OnDirectoryContentsError( object sender, Zio.FileSystemErrorEventArgs e )
	{
		if ( TraceChanges )
		{
			Log.Warning( $"File [Error] - {e.Exception}" );
		}
	}

	/// <summary>
	/// Returns CRC64 of the file contents.
	/// </summary>
	/// <param name="filepath">File path to the file to get CRC of.</param>
	/// <returns>The CRC64, or 0 if file is not found.</returns>
	public async Task<ulong> GetCrcAsync( string filepath )
	{
		try
		{
			using ( var s = OpenRead( filepath, FileMode.Open ) )
			{
				return await Sandbox.Utility.Crc64.FromStreamAsync( s );
			}
		}
		catch ( System.IO.FileNotFoundException )
		{
			return 0;
		}
	}

	/// <summary>
	/// Returns CRC64 of the file contents.
	/// </summary>
	/// <param name="filepath">File path to the file to get CRC of.</param>
	/// <returns>The CRC64, or 0 if file is not found.</returns>
	public ulong GetCrc( string filepath )
	{
		try
		{
			using ( var s = OpenRead( filepath, FileMode.Open ) )
			{
				return Sandbox.Utility.Crc64.FromStream( s );
			}
		}
		catch ( System.IO.FileNotFoundException )
		{
			return 0;
		}
	}

	internal DateTime GetLastWriteTime( string path ) => system.GetLastWriteTime( FixPath( path ) );

	/// <summary>
	/// Returns file size of given file.
	/// </summary>
	/// <param name="filepath">File path to the file to look up size of.</param>
	/// <returns>File size, in bytes.</returns>
	public long FileSize( string filepath )
	{
		return system.GetFileLength( FixPath( filepath ) );
	}

	static int mountChanges;

	/// <summary>
	/// Counts mounts and unmounts, of any file system: what's cached by whether a mounted file exists is looked for again once
	/// it changes.
	/// </summary>
	internal static int MountChanges => System.Threading.Volatile.Read( ref mountChanges );

	/// <summary>
	/// Records an in-place change to mounted redirects so mount-dependent resource caches re-evaluate.
	/// </summary>
	internal static void NotifyMountChanged() => System.Threading.Interlocked.Increment( ref mountChanges );

	/// <summary>
	/// Mount this path on the filesystem
	/// </summary>
	/// <param name="filesystem"></param>
	internal void Mount( BaseFileSystem filesystem )
	{
		lock ( MountLock )
		{
			if ( system is not Zio.FileSystems.AggregateFileSystem fs || filesystem?.system is not { } child ) return;
			if ( fs.GetFileSystems().Contains( child ) ) return;

			// Zio adds the child before it starts its watchers, so even a failed watch needs an unmount.
			(filesystem.mountedIn ??= new()).AddOrUpdate( fs, this );

			try
			{
				fs.AddFileSystem( child );
			}
			catch ( System.IO.IOException e )
			{
				// Adding to an aggregate that's being watched starts a watcher for the new
				// filesystem, and that's what runs us out of inotify instances - see Watch().
				// The mount itself is what matters here; losing the watch costs hot reload.
				Log.Warning( $"Mounted {filesystem} but couldn't watch it for changes ({e.Message})" );
			}
			finally
			{
				// Counted once the child is there: a reader that sees the new count finds the new files, and one that looked
				// before it keeps the old count with what it didn't find, so it looks again
				System.Threading.Interlocked.Increment( ref mountChanges );
			}
		}
	}

	internal void UnMount( BaseFileSystem filesystem )
	{
		lock ( MountLock )
		{
			if ( system is not Zio.FileSystems.AggregateFileSystem fs || filesystem?.system is not { } child ) return;

			if ( fs.GetFileSystems().Contains( child ) )
			{
				fs.RemoveFileSystem( child );
				System.Threading.Interlocked.Increment( ref mountChanges );
			}

			filesystem.mountedIn?.Remove( fs );
		}
	}

	/// <summary>
	/// Mount this path on the filesystem, so it's accessible in Mount
	/// </summary>
	internal BaseFileSystem CreateAndMount( BaseFileSystem system, string path )
	{
		var sub = system.CreateSubSystem( path );
		Mount( sub );
		return sub;
	}

	/// <summary>
	/// Mount this path on the filesystem, so it's accessible in Mount
	/// </summary>
	internal BaseFileSystem CreateAndMount( string path )
	{
		var sub = new LocalFileSystem( path );
		Mount( sub );
		return sub;
	}

	/// <summary>
	/// Zio wants good paths to start with '/' - so we add it here if it isn't already on
	/// </summary>
	internal static string FixPath( string path )
	{
		// Do not allow 0-32 ASCII stuff
		if ( path.Any( c => char.IsControl( c ) ) ) throw new ArgumentException( "Path cannot contain control characters!", "path" );

		if ( path.Length < 1 )
			return "/";

		if ( path[0] == '/' ) return path;
		return string.Concat( "/", path );
	}

	/// <summary>
	/// Whether <paramref name="path"/> can be used as a path here without throwing: it has no control characters,
	/// no segment of three or more dots, and no <c>..</c> that goes above the root.
	/// </summary>
	internal static bool IsValidPath( string path )
	{
		if ( path.Any( char.IsControl ) ) return false;

		return Zio.UPath.TryParse( path.StartsWith( '/' ) ? path : $"/{path}", out _ );
	}

	static string FixWritePath( string path )
	{
		path = FixPath( path );
		if ( SafePath.IsReservedDeviceName( Path.GetFileName( path.AsSpan() ) ) ) throw new ArgumentException( "File name cannot be a reserved device name!", "path" );

		return path;
	}

	/// <summary>
	/// Lowercase the filename and replace \ with /
	/// </summary>
	internal static string NormalizeFilename( string filepath ) => filepath.NormalizeFilename( false );
}
