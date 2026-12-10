using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using Sandbox.Internal;

namespace SystemTests;

[TestClass]
[DoNotParallelize]
public class SafeCompressionStreamTest
{
	sealed class Sink : Stream
	{
		public bool Fail;
		public MemoryStream Written = new();

		public override bool CanRead => false;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => Written.Length;
		public override long Position { get => Written.Position; set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override int Read( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();

		public override void Write( byte[] buffer, int offset, int count )
		{
			if ( Fail ) throw new IOException( "sink full" );
			Written.Write( buffer, offset, count );
		}
	}

	// No CopyTo of its own, so Stream.CopyTo pushes it through an array rented from the shared ArrayPool
	sealed class Source( byte[] data ) : Stream
	{
		readonly MemoryStream _data = new( data );

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override int Read( byte[] buffer, int offset, int count ) => _data.Read( buffer, offset, count );
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}

	static readonly Action<Stream, byte[]> SyncWrite = ( stream, input ) => stream.Write( input, 0, input.Length );
	static readonly Action<Stream, byte[]> AsyncWrite = ( stream, input ) => stream.WriteAsync( input.AsMemory() ).AsTask().GetAwaiter().GetResult();
	static readonly Action<Stream, byte[]> ApmWrite = ( stream, input ) => stream.EndWrite( stream.BeginWrite( input, 0, input.Length, null, null ) );

	// Compressed bytes emitted after the inner stream threw mid-write and the caller then reused its buffer
	static string AfterFailedWrite( Func<Stream, Stream> create, byte reuse, Action<Stream, byte[]> write = null )
	{
		var input = new byte[256 * 1024];
		new Random( 1 ).NextBytes( input );

		using var sink = new Sink { Fail = true };
		var stream = create( sink );
		Assert.ThrowsException<IOException>( () => (write ?? SyncWrite)( stream, input ) );

		input.AsSpan().Fill( reuse );
		sink.Fail = false;
		stream.Dispose();
		return Convert.ToHexString( SHA256.HashData( sink.Written.ToArray() ) );
	}

	static byte[] Packed( Func<Stream, Stream> compress )
	{
		var packed = new MemoryStream();
		using ( var writer = compress( packed ) )
			writer.Write( new byte[1 << 20] );

		return packed.ToArray();
	}

	// What reads out after CopyTo's destination threw mid-inflate and the shared pool handed its arrays to someone else
	static string AfterFailedCopy( Stream stream, byte reuse )
	{
		using var sink = new Sink { Fail = true };
		Assert.ThrowsException<IOException>( () => stream.CopyTo( sink, 4096 ) );

		var rented = Enumerable.Range( 0, 32 ).Select( _ => ArrayPool<byte>.Shared.Rent( 4096 ) ).ToArray();
		foreach ( var array in rented )
		{
			array.AsSpan().Fill( reuse );
			ArrayPool<byte>.Shared.Return( array );
		}

		var output = new MemoryStream();
		var error = "";
		try
		{
			var buffer = new byte[4096];
			int read;
			while ( (read = stream.Read( buffer, 0, buffer.Length )) != 0 )
				output.Write( buffer, 0, read );
		}
		catch ( Exception e )
		{
			error = e.GetType().Name;
		}

		stream.Dispose();
		return $"{output.Length} {Convert.ToHexString( SHA256.HashData( output.ToArray() ) )} {error}";
	}

	static string AfterFailedEntryCopy( Func<ZipArchiveEntry, Stream> open, byte reuse )
	{
		var archive = new MemoryStream();
		using ( var writer = new ZipArchive( archive, ZipArchiveMode.Create, true ) )
		{
			using var entry = writer.CreateEntry( "zeros.bin", "secret", ZipEncryptionMethod.Aes256 ).Open();
			entry.Write( new byte[1 << 20] );
		}

		archive.Position = 0;
		using var reader = new ZipArchive( archive, ZipArchiveMode.Read );
		return AfterFailedCopy( open( reader.GetEntry( "zeros.bin" ) ), reuse );
	}

	// What an archive holds after an entry write threw mid-deflate and the caller then reused its buffer
	static string AfterFailedEntryWrite( Func<Stream, ZipArchive> create, Func<ZipArchiveEntry, Stream> open, byte reuse, Action<Stream, byte[]> write )
	{
		var input = new byte[256 * 1024];
		new Random( 3 ).NextBytes( input );

		using var sink = new Sink();
		var error = "";
		try
		{
			using var archive = create( sink );
			using var entry = open( archive.CreateEntry( "a.bin" ) );
			entry.WriteByte( 1 );

			sink.Fail = true;
			Assert.ThrowsException<IOException>( () => write( entry, input ) );
			input.AsSpan().Fill( reuse );
			sink.Fail = false;
		}
		catch ( Exception e ) when ( e is not AssertFailedException )
		{
			error = e.GetType().Name;
		}

		return $"{Convert.ToHexString( SHA256.HashData( sink.Written.ToArray() ) )} {error}";
	}

	[TestMethod]
	public void FrameworkStreamsReadBuffersTheyDontOwnAfterAFailure()
	{
		var deflated = Packed( s => new DeflateStream( s, CompressionLevel.Optimal ) );

		Assert.AreNotEqual( AfterFailedWrite( s => new DeflateStream( s, CompressionLevel.Fastest ), 0x00 ), AfterFailedWrite( s => new DeflateStream( s, CompressionLevel.Fastest ), 0xFF ),
			"a failed write should leave zlib reading the caller's buffer, or this test proves nothing" );
		Assert.AreNotEqual( AfterFailedWrite( s => new DeflateStream( s, CompressionLevel.Fastest ), 0x00, AsyncWrite ), AfterFailedWrite( s => new DeflateStream( s, CompressionLevel.Fastest ), 0xFF, AsyncWrite ),
			"a failed async write should leave zlib reading the caller's buffer, or this test proves nothing" );
		Assert.AreNotEqual( AfterFailedWrite( s => new GZipStream( s, CompressionLevel.Fastest ), 0x00, ApmWrite ), AfterFailedWrite( s => new GZipStream( s, CompressionLevel.Fastest ), 0xFF, ApmWrite ),
			"a failed BeginWrite should leave zlib reading the caller's buffer, or this test proves nothing" );
		Assert.AreNotEqual( AfterFailedEntryWrite( s => new ZipArchive( s, ZipArchiveMode.Create, true ), x => x.Open(), 0x00, SyncWrite ), AfterFailedEntryWrite( s => new ZipArchive( s, ZipArchiveMode.Create, true ), x => x.Open(), 0xFF, SyncWrite ),
			"a failed zip entry write should leave zlib reading the caller's buffer, or this test proves nothing" );
		Assert.AreNotEqual( AfterFailedCopy( new DeflateStream( new Source( deflated ), CompressionMode.Decompress ), 0x00 ), AfterFailedCopy( new DeflateStream( new Source( deflated ), CompressionMode.Decompress ), 0xFF ),
			"a failed CopyTo should leave zlib reading a pooled array, or this test proves nothing" );
		Assert.AreNotEqual( AfterFailedEntryCopy( x => x.Open( "secret" ), 0x00 ), AfterFailedEntryCopy( x => x.Open( "secret" ), 0xFF ),
			"a failed CopyTo from an encrypted zip entry should leave zlib reading a pooled array, or this test proves nothing" );
	}

	[TestMethod]
	public void SafeStreamsNeverReadTheCallersBufferAfterAFailedWrite()
	{
		Assert.AreEqual( AfterFailedWrite( s => new SafeDeflateStream( s, CompressionLevel.Fastest ), 0x00 ), AfterFailedWrite( s => new SafeDeflateStream( s, CompressionLevel.Fastest ), 0xFF ) );
		Assert.AreEqual( AfterFailedWrite( s => new SafeGZipStream( s, CompressionLevel.Fastest ), 0x00 ), AfterFailedWrite( s => new SafeGZipStream( s, CompressionLevel.Fastest ), 0xFF ) );

		foreach ( var write in new[] { AsyncWrite, ApmWrite } )
		{
			Assert.AreEqual( AfterFailedWrite( s => new SafeDeflateStream( s, CompressionLevel.Fastest ), 0x00, write ), AfterFailedWrite( s => new SafeDeflateStream( s, CompressionLevel.Fastest ), 0xFF, write ) );
			Assert.AreEqual( AfterFailedWrite( s => new SafeGZipStream( s, CompressionLevel.Fastest ), 0x00, write ), AfterFailedWrite( s => new SafeGZipStream( s, CompressionLevel.Fastest ), 0xFF, write ) );
		}

		foreach ( var write in new[] { SyncWrite, AsyncWrite, ApmWrite } )
		{
			Assert.AreEqual( AfterFailedEntryWrite( s => new SafeZipArchive( s, ZipArchiveMode.Create, true ), x => x.SafeOpen(), 0x00, write ),
				AfterFailedEntryWrite( s => new SafeZipArchive( s, ZipArchiveMode.Create, true ), x => x.SafeOpen(), 0xFF, write ) );
		}
	}

	[TestMethod]
	public void SafeStreamsNeverReadAPooledArrayAfterAFailedCopy()
	{
		var deflated = Packed( s => new DeflateStream( s, CompressionLevel.Optimal ) );
		var gzipped = Packed( s => new GZipStream( s, CompressionLevel.Optimal ) );

		Assert.AreEqual( AfterFailedCopy( new SafeDeflateStream( new Source( deflated ), CompressionMode.Decompress ), 0x00 ),
			AfterFailedCopy( new SafeDeflateStream( new Source( deflated ), CompressionMode.Decompress ), 0xFF ) );
		Assert.AreEqual( AfterFailedCopy( new SafeGZipStream( new Source( gzipped ), CompressionMode.Decompress ), 0x00 ),
			AfterFailedCopy( new SafeGZipStream( new Source( gzipped ), CompressionMode.Decompress ), 0xFF ) );
		Assert.AreEqual( AfterFailedEntryCopy( x => x.SafeOpen( "secret" ), 0x00 ), AfterFailedEntryCopy( x => x.SafeOpen( "secret" ), 0xFF ) );
	}

	[TestMethod]
	public void SafeStreamsRoundTrip()
	{
		var input = new byte[100_000];
		new Random( 2 ).NextBytes( input.AsSpan( 0, 50_000 ) );

		foreach ( var (compress, decompress) in new (Func<Stream, Stream>, Func<Stream, Stream>)[]
		{
			(s => new SafeDeflateStream( s, CompressionMode.Compress, true ), s => new SafeDeflateStream( s, CompressionMode.Decompress )),
			(s => new SafeGZipStream( s, CompressionLevel.Optimal, true ), s => new SafeGZipStream( s, CompressionMode.Decompress )),
		} )
		{
			var packed = new MemoryStream();
			using ( var writer = compress( packed ) )
			{
				writer.Write( input.AsSpan( 0, 7 ) );
				writer.WriteByte( input[7] );
				writer.Write( input, 8, input.Length - 8 );
			}

			packed.Position = 0;
			using var reader = decompress( packed );
			var output = new MemoryStream();
			reader.CopyTo( output );
			CollectionAssert.AreEqual( input, output.ToArray() );
		}
	}

	[TestMethod]
	public void SafeZipArchiveRoundTrips()
	{
		var archive = new MemoryStream();
		using ( var writer = new SafeZipArchive( archive, ZipArchiveMode.Create, true ) )
		{
			using var entry = writer.CreateEntry( "a.txt" ).SafeOpen();
			entry.Write( "hello"u8 );
		}

		archive.Position = 0;
		using ( var updater = new SafeZipArchive( archive, ZipArchiveMode.Update, true ) )
		{
			using var entry = updater.GetEntry( "a.txt" ).SafeOpen();
			entry.Seek( 0, SeekOrigin.End );
			entry.WriteAsync( " world"u8.ToArray() ).AsTask().GetAwaiter().GetResult();
		}

		archive.Position = 0;
		using ( var reader = new SafeZipArchive( archive, ZipArchiveMode.Read, true ) )
		{
			using var entry = new StreamReader( reader.GetEntry( "a.txt" ).SafeOpen() );
			Assert.AreEqual( "hello world", entry.ReadToEnd() );
		}

		using var other = new ZipArchive( new MemoryStream(), ZipArchiveMode.Create );
		Assert.ThrowsException<NotSupportedException>( () => other.CreateEntry( "b.txt" ).SafeOpen() );
	}

	// An empty write is still checked like the framework stream's
	[TestMethod]
	[DataRow( "Deflate" )]
	[DataRow( "GZip" )]
	public void EmptyWritesKeepTheFrameworkChecks( string kind )
	{
		Stream Make( CompressionMode mode ) => kind == "Deflate"
			? (mode == CompressionMode.Compress ? new SafeDeflateStream( new MemoryStream(), CompressionLevel.Fastest ) : new SafeDeflateStream( new MemoryStream(), mode ))
			: (mode == CompressionMode.Compress ? new SafeGZipStream( new MemoryStream(), CompressionLevel.Fastest ) : new SafeGZipStream( new MemoryStream(), mode ));

		using var cancelled = new System.Threading.CancellationTokenSource();
		cancelled.Cancel();

		using ( var open = Make( CompressionMode.Compress ) )
		{
			open.Write( [], 0, 0 );
			Assert.IsTrue( open.WriteAsync( ReadOnlyMemory<byte>.Empty, cancelled.Token ).IsCanceled, "An empty async write ignored a cancelled token" );
		}

		var disposed = Make( CompressionMode.Compress );
		disposed.Dispose();
		Assert.ThrowsException<ObjectDisposedException>( () => disposed.Write( [], 0, 0 ) );
		Assert.ThrowsException<ObjectDisposedException>( () => disposed.WriteAsync( ReadOnlyMemory<byte>.Empty ).AsTask().GetAwaiter().GetResult() );

		using var reading = Make( CompressionMode.Decompress );
		Assert.ThrowsException<InvalidOperationException>( () => reading.Write( [], 0, 0 ) );
	}
}
