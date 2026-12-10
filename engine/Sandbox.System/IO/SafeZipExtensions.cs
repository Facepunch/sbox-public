using System;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Internal;

// Addon calls to ZipArchiveEntry.Open and OpenAsync are redirected here. Global namespace so the rewritten call binds without a using.
[EditorBrowsable( EditorBrowsableState.Never )]
public static class SafeZipExtensions
{
	public static Stream SafeOpen( this ZipArchiveEntry entry ) => Wrap( entry, entry.Open() );
	public static Stream SafeOpen( this ZipArchiveEntry entry, FileAccess access ) => Wrap( entry, entry.Open( access ) );
	public static Stream SafeOpen( this ZipArchiveEntry entry, ReadOnlySpan<char> password ) => Wrap( entry, entry.Open( password ) );
	public static Stream SafeOpen( this ZipArchiveEntry entry, FileAccess access, ReadOnlySpan<char> password ) => Wrap( entry, entry.Open( access, password ) );

	public static Task<Stream> SafeOpenAsync( this ZipArchiveEntry entry, CancellationToken cancellationToken = default ) => Wrap( entry, entry.OpenAsync( cancellationToken ) );
	public static Task<Stream> SafeOpenAsync( this ZipArchiveEntry entry, FileAccess access, CancellationToken cancellationToken = default ) => Wrap( entry, entry.OpenAsync( access, cancellationToken ) );
	public static Task<Stream> SafeOpenAsync( this ZipArchiveEntry entry, ReadOnlySpan<char> password, CancellationToken cancellationToken = default ) => Wrap( entry, entry.OpenAsync( password, cancellationToken ) );
	public static Task<Stream> SafeOpenAsync( this ZipArchiveEntry entry, FileAccess access, ReadOnlySpan<char> password, CancellationToken cancellationToken = default ) => Wrap( entry, entry.OpenAsync( access, password, cancellationToken ) );

	static async Task<Stream> Wrap( ZipArchiveEntry entry, Task<Stream> open ) => Wrap( entry, await open.ConfigureAwait( false ) );

	// Only a SafeZipArchive keeps a buffer for its entries' zlib streams, a writable entry of any other archive isn't handed out
	static Stream Wrap( ZipArchiveEntry entry, Stream stream )
	{
		if ( !stream.CanWrite )
			return new EntryStream( stream, null );

		if ( entry.Archive is SafeZipArchive archive )
			return new EntryStream( stream, archive.EntryInput );

		stream.Dispose();
		throw new NotSupportedException( "Game code can only write entries of archives it opened" );
	}
}
