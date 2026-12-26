using Sandbox.Internal;
using System.IO;
using System.Threading;
using FileInfo = Sandbox.LargeNetworkFiles.LargeFileInfo;

namespace Sandbox;

/// <summary>
/// A snapshot of an immutable filesystem revision. Construction and encoding run on a worker.
/// </summary>
internal sealed record NetworkAssetManifest( Dictionary<string, FileInfo> Files, byte[] Bytes )
{
	// Hash the same ordered payload that we serve. Revision IDs and timestamps are excluded.
	internal ulong Fingerprint { get; } = Utility.Crc64.FromBytes( Bytes );

	// A single byte acknowledges equality. An empty reply remains a failed request.
	internal byte[] Reply( ulong fingerprint ) => fingerprint == Fingerprint ? [1] : Bytes;

	// The fingerprint covers the exact wire bytes.
	const int MaxManifestBytes = 32 * 1024 * 1024;
	const byte FormatVersion = 0xA2; // Distinct from the one-byte match reply even if truncated.

	internal static byte[] Encode( Dictionary<string, FileInfo> entries )
	{
		var stream = ByteStream.Create( 1024 );
		try
		{
			stream.Write( FormatVersion );
			stream.Write( entries.Count );
			foreach ( var (name, info) in entries.OrderBy( x => x.Key, StringComparer.Ordinal ) )
			{
				stream.Write( name );
				stream.Write( info.Size );
				stream.Write( info.CRC );
			}
			if ( stream.Length > MaxManifestBytes ) throw new InvalidDataException( "Asset manifest too large." );
			return stream.ToArray();
		}
		finally
		{
			stream.Dispose();
		}
	}

	internal static NetworkAssetManifest Decode( byte[] bytes, CancellationToken token )
	{
		if ( bytes.Length > MaxManifestBytes ) throw new InvalidDataException( "Asset manifest too large." );
		using var stream = ByteStream.CreateReader( bytes );
		if ( !stream.TryRead( out byte format ) || format != FormatVersion || !stream.TryRead( out int count ) || count < 0 )
			throw new InvalidDataException( "Invalid asset manifest header." );

		// Never allocate from the host's count. Only accept the canonical path order we fingerprint.
		var entries = new Dictionary<string, FileInfo>();
		string previous = null;
		for ( int i = 0; i < count; i++ )
		{
			token.ThrowIfCancellationRequested();
			if ( !stream.TryRead( out int length ) || length <= 0 || length > stream.ReadRemaining )
				throw new InvalidDataException( "Invalid asset path length." );

			using var pathReader = stream.ReadByteStream( length );
			var path = pathReader.GetRemainingBytes();
			if ( !System.Text.Unicode.Utf8.IsValid( path ) || !stream.TryRead( out long size ) || size < 0 || !stream.TryRead( out ulong crc ) )
				throw new InvalidDataException( "Invalid network asset." );

			var name = System.Text.Encoding.UTF8.GetString( path );
			if ( !IsAsset( name ) || string.CompareOrdinal( previous, name ) >= 0 )
				throw new InvalidDataException( "Invalid asset manifest path." );

			entries.Add( name, new( size, crc ) );
			previous = name;
		}

		if ( stream.ReadRemaining != 0 ) throw new InvalidDataException( "Trailing asset manifest data." );
		return new( entries, bytes );
	}

	internal static bool IsAsset( string path ) =>
		WorkshopFileSystem.IsContentFile( path ) && path == path.NormalizeFilename( true ).TrimStart( '/' )
		&& Zio.UPath.TryParse( "/" + path, out var key ) && key.FullName == "/" + path
		&& !path.StartsWith( ".bin/", StringComparison.Ordinal )
		&& !path.EndsWith( ".cll", StringComparison.Ordinal )
		&& !path.EndsWith( ".cs", StringComparison.Ordinal )
		&& !path.EndsWith( ".csx", StringComparison.Ordinal );

	internal static NetworkAssetManifest Build( BaseFileSystem source, CancellationToken token )
	{
		var entries = new Dictionary<string, FileInfo>();
		foreach ( var file in source.FindFile( "/", recursive: true ) )
		{
			token.ThrowIfCancellationRequested();
			var name = file.NormalizeFilename( false );
			if ( !IsAsset( name ) ) continue;

			entries.Add( name, LargeNetworkFiles.ReadFile( source, file, token ) ?? throw new FileNotFoundException( file ) );
		}

		token.ThrowIfCancellationRequested();
		return new( entries, Encode( entries ) );
	}
}

/// <summary>
/// A mounted package can temporarily use the host's revision without changing its installed files.
/// </summary>
internal sealed class NetworkAssetMount( string key, long version ) : IAsyncDisposable
{
	internal string Key { get; } = key;
	internal PackageFileSystem Source { get; } = new();
	RedirectFileSystem files => Source.Redirect;
	(long Version, Task<NetworkAssetManifest> Index)? session;
	internal long Version => session?.Version ?? version;
	readonly CancellationTokenSource lifetime = new();
	Task<NetworkAssetManifest> installed;
	readonly Dictionary<string, string> originals = new();

	// Called on the game thread. Concurrent joins share the scan and its encoded reply.
	internal Task<NetworkAssetManifest> GetIndex()
	{
		var token = lifetime.Token;
		token.ThrowIfCancellationRequested();
		if ( session is { } current ) return current.Index;
		if ( installed is null || installed.IsFaulted )
			installed = Task.Run( () => NetworkAssetManifest.Build( Source, token ), token );
		return installed;
	}

	readonly HashSet<Task> reads = new();
	internal Task PendingReads => Task.WhenAll( reads );

	// Capture the advertised redirect before leaving the game thread. Reset can restore it while we read.
	internal async Task<byte[]> ReadAsync( string name, Func<Stream, byte[]> read )
	{
		lifetime.Token.ThrowIfCancellationRequested();
		var target = files.GetTarget( "/" + name );
		if ( target is null ) return [];

		var task = Task.Run( () =>
		{
			using var stream = File.OpenRead( target );
			return read( stream );
		}, lifetime.Token );

		reads.Add( task );
		try { return await task; }
		finally { reads.Remove( task ); }
	}

	// Native lookups keep the first symlink. Replace it in the item itself so per-item
	// resource scans and native loaders agree. Never write into the Steam install.
	internal void Apply( long revision, NetworkAssetManifest host, Dictionary<string, string> replacements )
	{
		lifetime.Token.ThrowIfCancellationRequested();
		foreach ( var (name, target) in replacements )
		{
			var path = "/" + name;
			originals.TryAdd( name, files.GetTarget( path ) );
			files.RemoveRedirect( name );
			if ( target is not null ) files.AddAbsFile( name, target );
		}
		session = (revision, Task.FromResult( host ));
	}

	internal void Restore()
	{
		if ( lifetime.IsCancellationRequested ) return;
		foreach ( var (name, path) in originals )
		{
			files.RemoveRedirect( name );
			if ( path is not null ) files.AddAbsFile( name, path );
		}
		originals.Clear();
		session = null;
	}

	public async ValueTask DisposeAsync()
	{
		lifetime.Cancel();
		// The requesting join observes worker failures. Teardown only needs the workers to stop.
		if ( installed is not null ) reads.Add( installed );
		await PendingReads.ConfigureAwait( ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext );
		if ( !ThreadSafe.IsMainThread ) await MainThread.Wait();
		Source.Dispose();
		lifetime.Dispose();
	}
}
