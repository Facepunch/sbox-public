using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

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

		// Watchers also catch replacements with preserved size and timestamps.
		internal void Invalidate( string name ) => files.TryRemove( name.TrimStart( '/' ), out _ );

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
			if ( files.IsEmpty ) return;
			var current = new HashSet<string>( names, files.Comparer );
			foreach ( var pair in files )
				if ( !current.Contains( pair.Key ) ) files.TryRemove( pair.Key, out _ );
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
