using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using FileSystemEntry = System.IO.Enumeration.FileSystemEntry;
using Aggregate = Zio.FileSystems.AggregateFileSystem;
using SubSystem = Zio.FileSystems.SubFileSystem;

namespace Sandbox;

internal partial class GameInstanceDll
{
	// Never retain a Play's file systems or string tables. Only the last batch of disk files is reusable.
	internal sealed class HostFileCache
	{
		readonly record struct Entry( string Path, DateTime Written, PreparedNetworkFile File )
		{
			public long Size => File.Large?.Size ?? File.Contents.LongLength;
		}
		readonly ConcurrentDictionary<string, Entry> files = new( StringComparer.OrdinalIgnoreCase );
		volatile HashSet<string> directories;

		// Watchers also catch replacements with preserved size and timestamps.
		internal void Invalidate( string name )
		{
			name = name.Trim( '/' );
			files.TryRemove( name, out _ );

			// Moving a directory into the project reports the directory, not the files inside it.
			if ( directories?.Contains( name ) == false ) return;
			var prefix = name + "/";
			foreach ( var pair in files )
				if ( pair.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) files.TryRemove( pair.Key, out _ );
		}

		internal PreparedNetworkFile Read( Stream stream, string name, bool large )
		{
			if ( stream is not FileStream disk ) return Prepare( stream, name, large );

			// Open through the current mount graph first: a redirect or higher-priority mount can
			// change the actual download without changing anything in the project directory.
			var time = File.GetLastWriteTimeUtc( disk.SafeFileHandle );
			if ( files.TryGetValue( name, out var cached ) && cached.Path == disk.Name && cached.Written == time
				&& cached.File.Large.HasValue == large && cached.Size == disk.Length )
				return cached.File with { Name = name };

			var file = Prepare( stream, name, large );
			files[name] = new( disk.Name, time, file );
			return file;
		}

		// Files that are no longer published must not keep their contents in memory.
		internal void Trim( string[] names )
		{
			// Keep ordinary watcher events O(1), including writes to files we don't publish.
			var folders = new HashSet<string>( files.Comparer );
			var lookup = folders.GetAlternateLookup<ReadOnlySpan<char>>();
			foreach ( var name in names )
			{
				var path = name.AsSpan();
				int slash;
				while ( (slash = path.LastIndexOf( '/' )) > 0 && lookup.Add( path[..slash] ) )
					path = path[..slash];
			}
			directories = folders;

			if ( files.IsEmpty ) return;
			var current = new HashSet<string>( names, files.Comparer );
			foreach ( var pair in files )
				if ( !current.Contains( pair.Key ) ) files.TryRemove( pair.Key, out _ );
		}

		// Watch the common parent so moving an entire root (Code or Assets) also signals.
		// Unlike a watcher callback, the kernel signal can be checked before the worker returns a hit.
		internal sealed class DirectoryChanges : SafeHandleZeroOrMinusOneIsInvalid
		{
			public DirectoryChanges() : base( true ) { }

			[DllImport( "kernel32.dll", CharSet = CharSet.Unicode )]
			static extern DirectoryChanges FindFirstChangeNotification( string path, bool subtree, NotifyFilters filter );

			[DllImport( "kernel32.dll" )]
			static extern bool FindCloseChangeNotification( IntPtr handle );

			[DllImport( "kernel32.dll" )]
			static extern uint WaitForSingleObject( DirectoryChanges handle, uint milliseconds );

			protected override bool ReleaseHandle() => FindCloseChangeNotification( handle );

			public static DirectoryChanges Watch( string parent )
			{
				// Remote volumes (including mapped drives) may not report changes.
				if ( parent is null || parent.StartsWith( @"\\", StringComparison.Ordinal ) ) return null;
				var drive = new DriveInfo( Path.GetPathRoot( parent ) );
				if ( drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS" ) return null;
				return FindFirstChangeNotification( parent, true, NotifyFilters.FileName | NotifyFilters.DirectoryName );
			}

			// Only WAIT_TIMEOUT means the snapshot is still valid. Never reset a signalled handle.
			public bool Unchanged => WaitForSingleObject( this, 0 ) == 258;
		}

		internal sealed class Listing( HostFileCache cache, BaseFileSystem source, BaseFileSystem mounted, List<string> names, HashSet<string> hits, DirectoryChanges changes = null ) : IDisposable
		{
			internal List<string> Names => names;

			public void Dispose() => changes?.Dispose();

			internal PreparedNetworkFile Read( string name )
			{
				// The mount lock doesn't stop a file being deleted after enumeration.
				if ( hits is not null && hits.Contains( name ) && cache.files.TryGetValue( name, out var cached ) )
				{
					if ( changes is not null && !changes.IsInvalid )
					{
						if ( changes.Unchanged ) return cached.File;
					}
					else if ( File.Exists( cached.Path ) ) return cached.File;

					// A replacement can have the same timestamp and length. Don't reuse it on the next Play either.
					cache.files.TryRemove( name, out _ );
				}

				return ReadNetworkFile( source, mounted, name, cache );
			}
		}

		// Windows returns size and write time with every directory entry. Reuse those under the
		// mount lock rather than resolving and reopening each unchanged file through every mount.
		// shortcut: NTFS refreshes an entry only when the writer closes the file, and only for the name it was
		// opened by, so a hard link changed through its other name stays a hit; open those if projects link content.
		internal Listing ListFiles( BaseFileSystem source, BaseFileSystem mounted )
		{
			Listing Normal() => new( this, source, mounted, source.FindFiles( "/", "*", true ), null );
			if ( !OperatingSystem.IsWindows() || source is not AggregateFileSystem game || mounted is not AggregateFileSystem all
				|| game.GetMounts() is not [Aggregate { Fallback: null } package] ) return Normal();

			var roots = package.GetFileSystems();
			if ( roots.Any( root => root is not (LocalSubFileSystem or SubSystem { Fallback: LocalSubFileSystem }) ) ) return Normal();
			var mounts = all.GetMounts();
			int index = mounts.IndexOf( package );
			if ( index < 0 ) return Normal();

			var names = new HashSet<string>( StringComparer.Ordinal );
			var hits = new HashSet<string>( StringComparer.Ordinal );
			// Names a higher-priority mount or root already serves. Only the first owner of a name can be a hit.
			var shadowed = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			DirectoryChanges changes = null;
			bool covered = true;
			try
			{
				// A later mount can replace a download without changing the project's copy.
				if ( !files.IsEmpty )
				{
					for ( int i = index + 1; i < mounts.Count; i++ )
						if ( !CollectOverrides( mounts[i] ) ) return Normal();
				}

				string parent = null;
				for ( int i = roots.Count - 1; i >= 0; i-- )
				{
					var root = roots[i].ConvertPathToInternal( Zio.UPath.Root );
					if ( !Directory.Exists( root ) ) continue;
					if ( !files.IsEmpty && covered )
					{
						var folder = Path.GetDirectoryName( Path.TrimEndingDirectorySeparator( root ) );
						if ( parent is null )
						{
							parent = folder;
							changes = DirectoryChanges.Watch( parent );
						}
						covered = changes is not null && parent == folder && (new DirectoryInfo( root ).Attributes & FileAttributes.ReparsePoint) == 0;
					}
					ScanRoot( root );
				}
			}
			catch ( DirectoryNotFoundException )
			{
				changes?.Dispose();
				return Normal();
			}

			// Zio merges aggregate paths in ordinal order, independent of mount order.
			var sorted = names.ToList();
			sorted.Sort( StringComparer.Ordinal );
			if ( !covered ) changes?.Dispose();
			return new( this, source, mounted, sorted, hits, covered ? changes : null );

			// Different roots can shadow each other, but sibling folders can be listed in parallel.
			void ScanRoot( string root )
			{
				var folders = new List<string>();
				var entries = LocalSubFileSystem.EnumerateFiles<(string, bool)>( root, ( ref FileSystemEntry entry ) => Visit( "", ref entry ) );
				entries.ShouldRecursePredicate = ( ref FileSystemEntry entry ) =>
				{
					CheckDirectory( ref entry );
					folders.Add( entry.ToFullPath() );
					return false;
				};
				foreach ( var file in entries ) Add( file );

				var batches = new List<(string, bool)>[folders.Count];
				JobDispatcher.For( folders.Count, folders, ( paths, i ) =>
				{
					var prefix = Path.GetFileName( paths[i] ) + "/";
					var children = LocalSubFileSystem.EnumerateFiles<(string, bool)>( paths[i], ( ref FileSystemEntry entry ) => Visit( prefix, ref entry ) );
					children.ShouldRecursePredicate = CheckDirectory;
					batches[i] = new( children );
				}, itemsPerBatch: 1, maxDegreeOfParallelism: HostFileReadParallelism );

				foreach ( var batch in batches )
					foreach ( var file in batch ) Add( file );
			}

			void Add( (string Name, bool Hit) file )
			{
				names.Add( file.Name );
				if ( shadowed.Add( file.Name ) && file.Hit ) hits.Add( file.Name );
			}

			bool CheckDirectory( ref FileSystemEntry entry )
			{
				// A notification on the parent doesn't cover changes inside a junction's target.
				if ( (entry.Attributes & FileAttributes.ReparsePoint) != 0 ) covered = false;
				return true;
			}

			bool CollectOverrides( Zio.IFileSystem mount )
			{
				if ( mount is Aggregate { Fallback: null } group )
					return group.GetFileSystems().TrueForAll( CollectOverrides );

				if ( mount is Internal.RedirectFileSystem redirects )
				{
					foreach ( var pair in redirects.Files ) shadowed.Add( pair.Key.FullName[1..] );
					return true;
				}

				if ( mount is not (LocalSubFileSystem or SubSystem { Fallback: LocalSubFileSystem }) ) return false;
				if ( !mount.DirectoryExists( Zio.UPath.Root ) ) return true;
				foreach ( var path in mount.EnumeratePaths( Zio.UPath.Root, "*", SearchOption.AllDirectories, Zio.SearchTarget.File ) )
					shadowed.Add( path.FullName[1..] );
				return true;
			}

			(string, bool) Visit( string prefix, ref FileSystemEntry entry )
			{
				var name = LocalSubFileSystem.RelativePath( prefix, ref entry );
				var hit = files.TryGetValue( name, out var cached ) && cached.File.Name == name
					&& (entry.Attributes & FileAttributes.ReparsePoint) == 0 && cached.Size == entry.Length
					&& cached.Written == entry.LastWriteTimeUtc.UtcDateTime && cached.Path == entry.ToFullPath();
				return (name, hit);
			}
		}
	}

	static class EditorHostFiles
	{
		internal static readonly HostFileCache Content = new();
		internal static readonly HostFileCache Transient = new();

		static EditorHostFiles()
		{
			BaseFileSystem.FileWritten += Content.Invalidate;
			BaseFileSystem.FileWritten += Transient.Invalidate;
		}
	}
}
