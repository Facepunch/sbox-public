using System.Globalization;
using System.IO;

namespace Sandbox.Diagnostics;

/// <summary>A synchronous, flushed file sink for hosts without configurable logging targets.</summary>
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
		lock ( gate )
		{
			if ( disposed ) return false;
			// A locked or unwritable folder gets at most one attempt every ten seconds, independent of log timestamps.
			if ( failedAt is long timestamp && clock.GetElapsedTime( timestamp ) < TimeSpan.FromSeconds( 10 ) ) return false;
			failedAt = null;
			try
			{
				if ( writer is not null && (time.Date > day || writer.BaseStream.Length >= maximumBytes) )
				{
					Close();
					Archive();
				}
				if ( writer is null )
				{
					Directory.CreateDirectory( Path.GetDirectoryName( path ) );
					Archive();
					writer = new StreamWriter( new FileStream( path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete ), new UTF8Encoding( false ) ) { AutoFlush = true };
					day = time.Date;
				}

				// One write/flush per record, including multiline messages and exceptions.
				writer.WriteLine( $"{time.ToString( "yyyy/MM/dd HH:mm:ss.ffff", CultureInfo.InvariantCulture )}\t[{name}] {message}\t{exception}" );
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

	void Archive()
	{
		if ( !File.Exists( path ) || new FileInfo( path ).Length == 0 ) return;
		var directory = Path.GetDirectoryName( path );
		var prefix = Path.GetFileNameWithoutExtension( path ) + "-";
		var date = File.GetLastWriteTime( path ).ToString( "yyyy-MM-dd", CultureInfo.InvariantCulture );
		var index = 0;
		string destination;
		do destination = Path.Combine( directory, $"{prefix}{date}.{index++:D4}.log" );
		while ( File.Exists( destination ) );
		File.Move( path, destination );

		// Only our exact date/sequence names qualify, including archives written by the previous sink.
		var archives = Directory.EnumerateFiles( directory, prefix + "*.log" )
			.Select( file => (File: file, Key: ArchiveKey( Path.GetFileNameWithoutExtension( file )[prefix.Length..] )) )
			.Where( item => item.Key is not null ).OrderByDescending( item => item.Key.Value.Date ).ThenByDescending( item => item.Key.Value.Sequence );
		foreach ( var item in archives.Skip( archiveCount ) ) File.Delete( item.File );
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
