using System.Globalization;
using System.IO;

namespace Sandbox.Diagnostics;

/// <summary>A synchronous file sink that flushes each record before returning.</summary>
internal sealed class FileLogSink : IDisposable
{
	readonly object gate = new();
	readonly string path;
	readonly int archiveCount;
	readonly long maximumBytes;
	readonly TimeProvider clock;
	long? failedAt;
	StreamWriter writer;
	DateTime day;
	bool disposed;

	internal FileLogSink( string path, int archiveCount = 10, long maximumBytes = 512L * 1024 * 1024, TimeProvider clock = null )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( archiveCount );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maximumBytes );
		this.path = Path.GetFullPath( path );
		this.archiveCount = archiveCount;
		this.maximumBytes = maximumBytes;
		this.clock = clock ?? TimeProvider.System;
	}

	internal bool Write( string name, string message, Exception exception, DateTime time )
	{
		// Exception formatters can run addon code. Keep them outside the file lock.
		var details = GameLog.FormatException( exception );
		lock ( gate )
		{
			if ( disposed ) return false;
			try
			{
				if ( !EnsureWriter( time.Date ) ) return false;

				Span<char> timestamp = stackalloc char[24];
				time.TryFormat( timestamp, out var length, "yyyy/MM/dd HH:mm:ss.ffff", CultureInfo.InvariantCulture );
				writer.Write( timestamp[..length] );
				writer.Write( "\t[" );
				writer.Write( name );
				writer.Write( "] " );
				writer.Write( message );
				writer.Write( '\t' );
				writer.WriteLine( details );
				writer.Flush();
				return true;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				// A broken log destination must not take down the host or recursively log its own failure.
				Close();
				failedAt = clock.GetTimestamp();
				return false;
			}
		}
	}

	bool EnsureWriter( DateTime date )
	{
		// During a rotation failure we can still append. After a write failure there's no writer.
		if ( failedAt is long failure )
		{
			if ( clock.GetElapsedTime( failure ) < TimeSpan.FromSeconds( 10 ) )
				return writer is not null;

			failedAt = null;
		}
		else if ( writer is not null && date <= day && writer.BaseStream.Position < maximumBytes )
		{
			return true;
		}

		Close();
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		try { Archive( date ); }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			// A reader can block rotation while still allowing us to append.
			failedAt = clock.GetTimestamp();
		}

		writer = new StreamWriter( new FileStream( path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete ), new UTF8Encoding( false ) );
		day = date;
		return true;
	}

	void Archive( DateTime date )
	{
		if ( !File.Exists( path ) || new FileInfo( path ).Length == 0 ) return;
		var directory = Path.GetDirectoryName( path );
		var prefix = Path.GetFileNameWithoutExtension( path ) + "-";

		// Only our exact date/sequence names qualify, including archives written by the previous sink.
		var archives = Directory.EnumerateFiles( directory, prefix + "*.log" )
			.Select( file => (File: file, Key: ArchiveKey( Path.GetFileNameWithoutExtension( file )[prefix.Length..] )) )
			.Where( item => item.Key is not null ).OrderByDescending( item => item.Key.Value.Date ).ThenByDescending( item => item.Key.Value.Sequence ).ToArray();

		// Reusing a gap left by pruning would make the newest archive look like the oldest.
		var last = archives.FirstOrDefault( item => item.Key.Value.Date == date );
		var suffix = last.Key is null ? "" : FormattableString.Invariant( $".{last.Key.Value.Sequence + 1}" );
		var destination = Path.Combine( directory, FormattableString.Invariant( $"{prefix}{date:yyyy-MM-dd}{suffix}.log" ) );
		File.Move( path, destination );
		foreach ( var file in archives.Select( item => item.File ).Prepend( destination ).Skip( archiveCount ) )
		{
			// A locked old archive must not interrupt the live log.
			try { File.Delete( file ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		}
	}

	static (DateTime Date, int Sequence)? ArchiveKey( string suffix )
	{
		if ( suffix.Length < 10 || !DateTime.TryParseExact( suffix.AsSpan( 0, 10 ), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date ) ) return null;
		if ( suffix.Length == 10 ) return (date, 0);
		return suffix[10] == '.' && int.TryParse( suffix.AsSpan( 11 ), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence ) ? (date, sequence) : null;
	}

	void Close()
	{
		var previous = writer;
		writer = null;
		try { previous?.Dispose(); }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
	}

	public void Dispose()
	{
		lock ( gate )
		{
			disposed = true;
			Close();
		}
	}
}
