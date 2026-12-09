using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Internal;

// zlib keeps a raw pointer to unconsumed input when the stream on the other side throws, and the next call reads it.
// Writes go through a pinned buffer the stream owns, and CopyTo reads instead of letting the source push its own buffers.
static class OwnedInput
{
	internal static byte[] Create() => GC.AllocateArray<byte>( 16 * 1024, pinned: true );

	// zlib's pointer must keep pointing at a buffer we hold, so racing first writes have to agree on one
	internal static byte[] Get( ref byte[] input ) => LazyInitializer.EnsureInitialized( ref input, Create );

	internal static void CopyTo( Stream source, Stream destination, int bufferSize )
	{
		var buffer = ArrayPool<byte>.Shared.Rent( bufferSize );
		try
		{
			int read;
			while ( (read = source.Read( buffer, 0, buffer.Length )) != 0 )
				destination.Write( buffer, 0, read );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	internal static async Task CopyToAsync( Stream source, Stream destination, int bufferSize, CancellationToken cancellationToken )
	{
		var buffer = ArrayPool<byte>.Shared.Rent( bufferSize );
		try
		{
			int read;
			while ( (read = await source.ReadAsync( buffer, cancellationToken ).ConfigureAwait( false )) != 0 )
				await destination.WriteAsync( buffer.AsMemory( 0, read ), cancellationToken ).ConfigureAwait( false );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}
}

public class SafeDeflateStream : DeflateStream
{
	byte[] _input;

	public SafeDeflateStream( Stream stream, CompressionMode mode ) : base( stream, mode ) { }
	public SafeDeflateStream( Stream stream, CompressionMode mode, bool leaveOpen ) : base( stream, mode, leaveOpen ) { }
	public SafeDeflateStream( Stream stream, CompressionLevel compressionLevel ) : base( stream, compressionLevel ) { }
	public SafeDeflateStream( Stream stream, CompressionLevel compressionLevel, bool leaveOpen ) : base( stream, compressionLevel, leaveOpen ) { }

	public override void Write( byte[] buffer, int offset, int count )
	{
		ValidateBufferArguments( buffer, offset, count );
		Write( buffer.AsSpan( offset, count ) );
	}

	public override void WriteByte( byte value ) => Write( new ReadOnlySpan<byte>( in value ) );

	public override void Write( ReadOnlySpan<byte> buffer )
	{
		var input = OwnedInput.Get( ref _input );

		// An empty write still reaches the base, for its disposed, mode and cancellation checks
		do
		{
			var count = Math.Min( buffer.Length, input.Length );
			buffer[..count].CopyTo( input );
			base.Write( input, 0, count );
			buffer = buffer[count..];
		} while ( !buffer.IsEmpty );
	}

	public override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken )
	{
		ValidateBufferArguments( buffer, offset, count );
		return WriteAsync( buffer.AsMemory( offset, count ), cancellationToken ).AsTask();
	}

	// The base memory overload of a derived stream comes back through the array one, so the array overload goes to zlib
	public override async ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default )
	{
		var input = OwnedInput.Get( ref _input );

		do
		{
			var count = Math.Min( buffer.Length, input.Length );
			buffer.Span[..count].CopyTo( input );
			await base.WriteAsync( input, 0, count, cancellationToken ).ConfigureAwait( false );
			buffer = buffer[count..];
		} while ( !buffer.IsEmpty );
	}

	public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
		=> TaskToAsyncResult.Begin( WriteAsync( buffer, offset, count, CancellationToken.None ), callback, state );

	public override void EndWrite( IAsyncResult asyncResult ) => TaskToAsyncResult.End( asyncResult );

	public override void CopyTo( Stream destination, int bufferSize )
	{
		ValidateCopyToArguments( destination, bufferSize );
		OwnedInput.CopyTo( this, destination, bufferSize );
	}

	public override Task CopyToAsync( Stream destination, int bufferSize, CancellationToken cancellationToken )
	{
		ValidateCopyToArguments( destination, bufferSize );
		return OwnedInput.CopyToAsync( this, destination, bufferSize, cancellationToken );
	}
}

public class SafeGZipStream : GZipStream
{
	byte[] _input;

	public SafeGZipStream( Stream stream, CompressionMode mode ) : base( stream, mode ) { }
	public SafeGZipStream( Stream stream, CompressionMode mode, bool leaveOpen ) : base( stream, mode, leaveOpen ) { }
	public SafeGZipStream( Stream stream, CompressionLevel compressionLevel ) : base( stream, compressionLevel ) { }
	public SafeGZipStream( Stream stream, CompressionLevel compressionLevel, bool leaveOpen ) : base( stream, compressionLevel, leaveOpen ) { }

	public override void Write( byte[] buffer, int offset, int count )
	{
		ValidateBufferArguments( buffer, offset, count );
		Write( buffer.AsSpan( offset, count ) );
	}

	public override void WriteByte( byte value ) => Write( new ReadOnlySpan<byte>( in value ) );

	public override void Write( ReadOnlySpan<byte> buffer )
	{
		var input = OwnedInput.Get( ref _input );

		do
		{
			var count = Math.Min( buffer.Length, input.Length );
			buffer[..count].CopyTo( input );
			base.Write( input, 0, count );
			buffer = buffer[count..];
		} while ( !buffer.IsEmpty );
	}

	public override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken )
	{
		ValidateBufferArguments( buffer, offset, count );
		return WriteAsync( buffer.AsMemory( offset, count ), cancellationToken ).AsTask();
	}

	// The base memory overload of a derived stream comes back through the array one, so the array overload goes to zlib
	public override async ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default )
	{
		var input = OwnedInput.Get( ref _input );

		do
		{
			var count = Math.Min( buffer.Length, input.Length );
			buffer.Span[..count].CopyTo( input );
			await base.WriteAsync( input, 0, count, cancellationToken ).ConfigureAwait( false );
			buffer = buffer[count..];
		} while ( !buffer.IsEmpty );
	}

	public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
		=> TaskToAsyncResult.Begin( WriteAsync( buffer, offset, count, CancellationToken.None ), callback, state );

	public override void EndWrite( IAsyncResult asyncResult ) => TaskToAsyncResult.End( asyncResult );

	public override void CopyTo( Stream destination, int bufferSize )
	{
		ValidateCopyToArguments( destination, bufferSize );
		OwnedInput.CopyTo( this, destination, bufferSize );
	}

	public override Task CopyToAsync( Stream destination, int bufferSize, CancellationToken cancellationToken )
	{
		ValidateCopyToArguments( destination, bufferSize );
		return OwnedInput.CopyToAsync( this, destination, bufferSize, cancellationToken );
	}
}

public class SafeZipArchive : ZipArchive
{
	byte[] _entryInput;

	public SafeZipArchive( Stream stream ) : base( stream ) { }
	public SafeZipArchive( Stream stream, ZipArchiveMode mode ) : base( stream, mode ) { }
	public SafeZipArchive( Stream stream, ZipArchiveMode mode, bool leaveOpen ) : base( stream, mode, leaveOpen ) { }
	public SafeZipArchive( Stream stream, ZipArchiveMode mode, bool leaveOpen, Encoding entryNameEncoding ) : base( stream, mode, leaveOpen, entryNameEncoding ) { }

	// An entry's zlib stream lives as long as the archive, which finishes it on dispose, so the buffer it points at does too
	internal byte[] EntryInput => OwnedInput.Get( ref _entryInput );
}

// An encrypted entry opens as the framework's own DeflateStream. Only its reads are passed on, so CopyTo is Stream's read loop.
// Writes reach the archive's zlib stream through the archive's own buffer.
sealed class EntryStream( Stream inner, byte[] input ) : Stream
{
	public override bool CanRead => inner.CanRead;
	public override bool CanSeek => inner.CanSeek;
	public override bool CanWrite => input is not null && inner.CanWrite;
	public override long Length => inner.Length;
	public override long Position { get => inner.Position; set => inner.Position = value; }

	public override int Read( byte[] buffer, int offset, int count ) => inner.Read( buffer, offset, count );
	public override int Read( Span<byte> buffer ) => inner.Read( buffer );
	public override int ReadByte() => inner.ReadByte();
	public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) => inner.ReadAsync( buffer, offset, count, cancellationToken );
	public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default ) => inner.ReadAsync( buffer, cancellationToken );
	public override long Seek( long offset, SeekOrigin origin ) => inner.Seek( offset, origin );

	public override void Flush()
	{
		if ( CanWrite )
			inner.Flush();
	}

	public override Task FlushAsync( CancellationToken cancellationToken ) => CanWrite ? inner.FlushAsync( cancellationToken ) : Task.CompletedTask;

	public override void SetLength( long value )
	{
		EnsureWritable();
		inner.SetLength( value );
	}

	public override void Write( byte[] buffer, int offset, int count )
	{
		ValidateBufferArguments( buffer, offset, count );
		Write( buffer.AsSpan( offset, count ) );
	}

	public override void WriteByte( byte value ) => Write( new ReadOnlySpan<byte>( in value ) );

	public override void Write( ReadOnlySpan<byte> buffer )
	{
		EnsureWritable();

		do
		{
			var count = Math.Min( buffer.Length, input.Length );
			buffer[..count].CopyTo( input );
			inner.Write( input, 0, count );
			buffer = buffer[count..];
		} while ( !buffer.IsEmpty );
	}

	public override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken )
	{
		ValidateBufferArguments( buffer, offset, count );
		return WriteAsync( buffer.AsMemory( offset, count ), cancellationToken ).AsTask();
	}

	public override async ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default )
	{
		EnsureWritable();

		do
		{
			var count = Math.Min( buffer.Length, input.Length );
			buffer.Span[..count].CopyTo( input );
			await inner.WriteAsync( input.AsMemory( 0, count ), cancellationToken ).ConfigureAwait( false );
			buffer = buffer[count..];
		} while ( !buffer.IsEmpty );
	}

	public override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state )
		=> TaskToAsyncResult.Begin( WriteAsync( buffer, offset, count, CancellationToken.None ), callback, state );

	public override void EndWrite( IAsyncResult asyncResult ) => TaskToAsyncResult.End( asyncResult );

	void EnsureWritable()
	{
		if ( !CanWrite )
			throw new NotSupportedException( "This zip entry can't be written" );
	}

	protected override void Dispose( bool disposing )
	{
		if ( disposing )
			inner.Dispose();

		base.Dispose( disposing );
	}
}
