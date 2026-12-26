using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using FileInfo = Sandbox.LargeNetworkFiles.LargeFileInfo;

namespace Sandbox;

internal sealed class LargeFilePrecheck
{
	const int MaxConcurrentChecks = 4;

	readonly record struct FileStamp( string Path, DateTime Written );

	readonly ConcurrentDictionary<string, (FileInfo Info, FileStamp Stamp)> verifiedFiles = new();
	readonly CancellationTokenSource lifetime = new();

	int hits;

	internal int Hits => hits;

	internal void Start( BaseFileSystem mounted, NetworkAssetManifest previous )
	{
		var options = new ParallelOptions
		{
			MaxDegreeOfParallelism = MaxConcurrentChecks,
			CancellationToken = lifetime.Token
		};

		_ = System.Threading.Tasks.Parallel.ForEachAsync( previous.Files, options, ( file, token ) =>
		{
			try
			{
				Verify( mounted, file.Key, file.Value, token );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }

			return ValueTask.CompletedTask;
		} );
	}

	internal void Cancel()
	{
		lifetime.Cancel();
		lifetime.Dispose();
	}

	internal bool Matches( BaseFileSystem mounted, string name, FileInfo info )
	{
		if ( !verifiedFiles.TryGetValue( name, out var verified ) || verified.Info != info )
			return false;

		if ( !mounted.FileExists( name ) )
			return false;

		using var stream = mounted.OpenRead( name );

		if ( GetStamp( stream, info.Size ) != verified.Stamp )
			return false;

		Interlocked.Increment( ref hits );

		return true;
	}

	void Verify( BaseFileSystem mounted, string name, FileInfo info, CancellationToken token )
	{
		Stream stream;

		using ( BaseFileSystem.KeepMountsStable() )
		{
			token.ThrowIfCancellationRequested();

			if ( !mounted.FileExists( name ) )
				return;

			stream = mounted.OpenRead( name );
		}

		using ( stream )
		{
			if ( GetStamp( stream, info.Size ) is { } stamp
				&& Utility.Crc64.FromStream( stream, token ) == info.CRC )
			{
				verifiedFiles[name] = (info, stamp);
			}
		}
	}

	static FileStamp? GetStamp( Stream stream, long size )
	{
		if ( stream is not FileStream file || file.Length != size )
			return null;

		return new FileStamp( file.Name, File.GetLastWriteTimeUtc( file.SafeFileHandle ) );
	}
}
