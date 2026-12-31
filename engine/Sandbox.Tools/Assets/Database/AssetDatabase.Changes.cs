using NativeEngine;
using System;
using System.Collections.Concurrent;
using System.IO;

namespace Editor;

internal static partial class AssetDatabase
{
	static readonly Dictionary<AssetFolder, FolderWatcher> watchers = new();

	// Appeared: it's new, so if it's a folder its files are too
	record struct Change( AssetFolder Folder, string Path, bool Appeared );

	static readonly ConcurrentQueue<Change> changes = new();

	/// <summary>
	/// Folders that had more changes at once than could be reported.
	/// </summary>
	static readonly ConcurrentQueue<AssetFolder> missedChanges = new();

	/// <summary>
	/// Files something was still writing when they changed, and when to look again.
	/// </summary>
	static readonly Dictionary<string, (Change Change, int Attempts, RealTimeUntil Again)> beingWritten = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Files compiles read that aren't assets, as they were when they last changed.
	/// </summary>
	static readonly Dictionary<string, FileStamp> otherFiles = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Files are looked at again for about five minutes, each time after twice as long.
	/// </summary>
	const int MaxWriteAttempts = 12;

	/// <summary>
	/// Registering what a compile just published, which is no change to build.
	/// </summary>
	static bool publishing;

	static void Watch( AssetFolder folder )
	{
		var watcher = new FolderWatcher( folder.Path.TrimEnd( '/' ) ) { IncludeSubdirectories = true };

		void Changed( string path, bool appeared )
		{
			path = path.Replace( '\\', '/' );
			if ( folder.Contains( path ) ) changes.Enqueue( new( folder, path[folder.Path.Length..], appeared ) );
		}

		watcher.Changed += ( _, e ) => Changed( e.FullPath, false );
		watcher.Created += ( _, e ) => Changed( e.FullPath, true );
		watcher.Deleted += ( _, e ) => Changed( e.FullPath, false );
		watcher.Renamed += ( _, e ) =>
		{
			Changed( e.OldFullPath, false );
			Changed( e.FullPath, true );
		};
		watcher.Overflowed += () => missedChanges.Enqueue( folder );

		try
		{
			watcher.EnableRaisingEvents = true;
			watchers[folder] = watcher;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ArgumentException )
		{
			Log.Warning( $"Changes in {folder.Path} won't be noticed: {e.Message}" );
			watcher.Dispose();
		}
	}

	static void StopWatching( AssetFolder folder )
	{
		if ( watchers.Remove( folder, out var watcher ) ) watcher.Dispose();
	}

	/// <summary>
	/// Takes in what changed on disk, and reloads what's loaded of it.
	/// </summary>
	public static void RunFrame()
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		for ( var count = changes.Count; count > 0 && changes.TryDequeue( out var change ); count-- )
		{
			// A folder that appeared matters once more than a change to it
			if ( !seen.Add( $"{change.Folder.Path}{change.Path}|{change.Appeared}" ) ) continue;
			if ( folders.Contains( change.Folder ) ) Changed( change );
		}

		foreach ( var (path, waiting) in beingWritten.Where( x => x.Value.Again ).ToList() )
		{
			beingWritten.Remove( path );
			Changed( waiting.Change, waiting.Attempts );
		}
		RemoveFilesOfGoneFolders();

		while ( missedChanges.TryDequeue( out var folder ) ) LookAgain( folder );
		ReloadChanged();
	}

	static void Changed( Change change, int attempts = 0 )
	{
		var full = change.Folder.Path + change.Path;
		if ( change.Path.Split( '/' ).SkipLast( 1 ).Any( ignoredFolders.Contains ) ) return;

		// What's being written goes by another name until it's done
		if ( change.Path.EndsWith( ".tmp", StringComparison.OrdinalIgnoreCase ) ) return;

		if ( Directory.Exists( full ) )
		{
			if ( !change.Appeared || ignoredFolders.Contains( Path.GetFileName( full ) ) ) return;
			foreach ( var (_, file) in Scan( change.Folder, change.Path ) ) FileChanged( change.Folder, file.RelativePath );
			return;
		}

		if ( attempts < MaxWriteAttempts && IsBeingWritten( full ) )
		{
			beingWritten[full] = (change, attempts + 1, 0.1f * (1 << attempts));
			return;
		}

		// It could be a folder, whatever its name looks like, and its files aren't always reported
		if ( !File.Exists( full ) && !AnyCaseExists( full ) && Find( change.Path ) is null ) gone.Add( full );

		FileChanged( change.Folder, change.Path );
	}

	/// <summary>
	/// What was deleted or renamed and isn't an asset, by full path.
	/// </summary>
	static readonly HashSet<string> gone = new( StringComparer.OrdinalIgnoreCase );

	static void RemoveFilesOfGoneFolders()
	{
		if ( gone.Count == 0 ) return;
		if ( RemoveFiles( x => IsInsideAny( gone, x.FullPath ) && !File.Exists( x.FullPath ) ) ) ContentChanged();
		gone.Clear();
	}

	internal static bool IsInsideAny( HashSet<string> folders, string path )
	{
		var lookup = folders.GetAlternateLookup<ReadOnlySpan<char>>();
		var folder = path.AsSpan();
		while ( folder.LastIndexOf( '/' ) is > 0 and var end )
		{
			folder = folder[..end];
			if ( lookup.Contains( folder ) ) return true;
		}
		return false;
	}

	static bool AnyCaseExists( string path ) => !OperatingSystem.IsWindows() && File.Exists( Sandbox.CaseInsensitivePhysicalFileSystem.ResolveNativeCasing( path ) );

	static bool IsBeingWritten( string path )
	{
		try
		{
			using var file = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.Read );
			return false;
		}
		catch ( FileNotFoundException ) { return false; }
		catch ( DirectoryNotFoundException ) { return false; }
		catch ( UnauthorizedAccessException ) { return false; }
		catch ( IOException ) { return true; }
	}

	/// <summary>
	/// Everything in a folder may have changed.
	/// </summary>
	static void LookAgain( AssetFolder folder )
	{
		if ( !folders.Contains( folder ) ) return;

		foreach ( var (_, file) in Scan( folder ) ) FileChanged( folder, file.RelativePath, file.Stamp );
		RemoveFiles( x => x.Folder == folder && !File.Exists( x.FullPath ) );

		// Files that aren't assets could have too
		otherFiles.Clear();
		ContentChanged();
		g_pResourceSystem.InvalidateDatabase();
	}

	/// <summary>
	/// A file is new, changed or gone. Nothing happens if it's as it was known to be.
	/// </summary>
	static void FileChanged( AssetFolder folder, string path ) => FileChanged( folder, path, FileStamp.Of( folder.Path + path ) );

	static void FileChanged( AssetFolder folder, string path, FileStamp? stamp )
	{
		if ( IsIgnored( path ) || AssetType.ForFile( path, out var compiled, out var order ) is not { } type )
		{
			OtherFileChanged( folder, path, stamp );
			return;
		}

		var isResource = compiled && !AssetType.IsPackedMap( path );
		if ( stamp is { } now )
		{
			// The resource system looks its id up by this, so it has to know before it's reloaded
			var known = Find( path )?.HasFile( folder, path, now ) ?? false;
			if ( known ) return;
			if ( isResource ) g_pResourceSystem.NotifyCompiledFileChanged( path, true );

			AddFile( type, new( folder, path, compiled, order, now ) );
		}
		else
		{
			if ( Find( path ) is not { } asset ) return;
			if ( !asset.RemoveFiles( x => x.Folder == folder && string.Equals( x.RelativePath, path, StringComparison.OrdinalIgnoreCase ) ) ) return;
			if ( isResource ) g_pResourceSystem.NotifyCompiledFileChanged( path, false );

			FilesChanged( asset );
		}

		if ( isResource && Find( path ) is { } changed ) reloads.Add( changed );
		ContentChanged();
	}

	static void OtherFileChanged( AssetFolder folder, string path, FileStamp? stamp )
	{
		if ( path.Contains( "/shadercache/", StringComparison.OrdinalIgnoreCase ) ) return;

		var full = folder.Path + path;
		if ( stamp is { } now )
		{
			if ( otherFiles.TryGetValue( full, out var known ) && known == now ) return;
			otherFiles[full] = now;
		}
		else
		{
			otherFiles.Remove( full );
		}

		if ( path.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) )
			g_pResourceSystem.NotifyMetaFileChanged( path[..^".meta".Length], stamp is not null );

		ContentChanged();
	}

	/// <summary>
	/// Files a compile just wrote: they're no change to build, and what's loaded of them reloads right away, so that a
	/// later compile that loads one gets this one.
	/// </summary>
	public static void RegisterOutputs( IReadOnlyCollection<string> fullPaths )
	{
		ThreadSafe.AssertIsMainThread();

		publishing = true;
		try
		{
			foreach ( var fullPath in fullPaths )
			{
				var path = Path.GetFullPath( fullPath ).Replace( '\\', '/' );
				if ( FolderOf( path ) is { } folder ) FileChanged( folder, path[folder.Path.Length..] );
			}
		}
		finally
		{
			publishing = false;
		}
		ReloadChanged();

		// A texture holds nothing of the resource system's: it's read again from its file, as a hotload reads it
		foreach ( var texture in fullPaths.Where( x => x.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var path = Path.GetFullPath( texture ).Replace( '\\', '/' );
			if ( FolderOf( path ) is { } folder ) Texture.Hotload( Sandbox.Engine.GlobalContext.Current.FileMount, path[folder.Path.Length..^2] );
		}
	}

	/// <summary>
	/// Assets whose compiled files changed since they were last reloaded.
	/// </summary>
	static readonly HashSet<FileAsset> reloads = [];

	static void ReloadChanged()
	{
		if ( reloads.Count == 0 ) return;
		var changed = reloads.ToList();
		reloads.Clear();

		foreach ( var sound in changed.Where( x => x.AssetType == AssetType.SoundFile ) ) SoundFile.ReloadIfLoaded( sound.ResourceName );
		Reload( changed.Where( x => !x.IsPreviewed && x.HasCompiledFile ).Select( x => x.ResourceName ) );
	}

	/// <summary>
	/// Reloads the resources that are loaded, all at once.
	/// </summary>
	static void Reload( IEnumerable<string> names )
	{
		var loaded = names.Where( g_pResourceSystem.IsResourceLoaded ).ToList();
		if ( loaded.Count > 0 ) g_pResourceSystem.ReloadResources( string.Join( "\n", loaded ) );
	}
}
