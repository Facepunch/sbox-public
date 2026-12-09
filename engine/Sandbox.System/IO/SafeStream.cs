using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Internal;

// The slots the framework calls. Through them an override gets arrays from the game pool, never a caller's array, unfilled buffer or stream.
public abstract class SafeStreamBridge : Stream
{
	private protected static ArrayPool<byte> Pool => PublicArrayPool<byte>.Shared;

	private protected SafeStreamBridge() { }

	private protected abstract int ReadCore( byte[] buffer, int offset, int count );
	private protected abstract void WriteCore( ReadOnlySpan<byte> buffer );
	private protected abstract ValueTask<int> ReadCoreAsync( Memory<byte> buffer, CancellationToken cancellationToken );
	private protected abstract ValueTask WriteCoreAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken );

	public sealed override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );

	public sealed override int Read( Span<byte> buffer )
	{
		var rented = Pool.Rent( buffer.Length );
		try
		{
			var read = ReadCore( rented, 0, buffer.Length );
			rented.AsSpan( 0, read ).CopyTo( buffer );
			return read;
		}
		finally
		{
			Pool.Return( rented );
		}
	}

	public sealed override void Write( byte[] buffer, int offset, int count ) => WriteCore( buffer.AsSpan( offset, count ) );
	public sealed override void Write( ReadOnlySpan<byte> buffer ) => WriteCore( buffer );

	public sealed override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) =>
		ReadAsync( buffer.AsMemory( offset, count ), cancellationToken ).AsTask();

	public sealed override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
	{
		var rented = Pool.Rent( buffer.Length );
		try
		{
			var read = await ReadCoreAsync( rented.AsMemory( 0, buffer.Length ), cancellationToken ).ConfigureAwait( false );
			rented.AsSpan( 0, read ).CopyTo( buffer.Span );
			return read;
		}
		finally
		{
			Pool.Return( rented );
		}
	}

	public sealed override Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) =>
		WriteAsync( new ReadOnlyMemory<byte>( buffer, offset, count ), cancellationToken ).AsTask();

	// A Memory can be kept, so an override gets a copy
	public sealed override async ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default )
	{
		var rented = Pool.Rent( buffer.Length );
		try
		{
			buffer.Span.CopyTo( rented );
			await WriteCoreAsync( rented.AsMemory( 0, buffer.Length ), cancellationToken ).ConfigureAwait( false );
		}
		finally
		{
			Pool.Return( rented );
		}
	}

	// Stream's own loops, sealed so the destination never reaches an override
	public sealed override void CopyTo( Stream destination, int bufferSize ) => base.CopyTo( destination, bufferSize );
	public sealed override Task CopyToAsync( Stream destination, int bufferSize, CancellationToken cancellationToken ) => base.CopyToAsync( destination, bufferSize, cancellationToken );

	// Stream.Synchronized and Stream's async defaults call these with arrays rented from the shared pool
	public sealed override IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) =>
		TaskToAsyncResult.Begin( ReadAsync( buffer, offset, count, CancellationToken.None ), callback, state );
	public sealed override int EndRead( IAsyncResult asyncResult ) => TaskToAsyncResult.End<int>( asyncResult );
	public sealed override IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) =>
		TaskToAsyncResult.Begin( WriteAsync( buffer, offset, count, CancellationToken.None ), callback, state );
	public sealed override void EndWrite( IAsyncResult asyncResult ) => TaskToAsyncResult.End( asyncResult );
}

// What a package's ": Stream" is rewritten to. Its overrides bind to these slots, which only the package and the bridge call.
public abstract class SafeStream : SafeStreamBridge
{
	protected SafeStream() { }

	public new abstract int Read( byte[] buffer, int offset, int count );
	public new abstract void Write( byte[] buffer, int offset, int count );

	public new virtual int Read( Span<byte> buffer )
	{
		var rented = Pool.Rent( buffer.Length );
		try
		{
			var read = Read( rented, 0, buffer.Length );
			rented.AsSpan( 0, read ).CopyTo( buffer );
			return read;
		}
		finally
		{
			Pool.Return( rented );
		}
	}

	public new virtual void Write( ReadOnlySpan<byte> buffer )
	{
		var rented = Pool.Rent( buffer.Length );
		try
		{
			buffer.CopyTo( rented );
			Write( rented, 0, buffer.Length );
		}
		finally
		{
			Pool.Return( rented );
		}
	}

	public new virtual Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) =>
		cancellationToken.IsCancellationRequested ? Task.FromCanceled<int>( cancellationToken ) : Serialized( () => Read( buffer, offset, count ) );

	public new virtual Task WriteAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken ) =>
		cancellationToken.IsCancellationRequested ? Task.FromCanceled( cancellationToken ) : Serialized( () => { Write( buffer, offset, count ); return 0; } );

	// A buffer with no array goes through the bridge, which comes back with one from the game pool
	public new virtual ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default ) =>
		MemoryMarshal.TryGetArray( buffer, out ArraySegment<byte> array )
			? new ValueTask<int>( ReadAsync( array.Array, array.Offset, array.Count, cancellationToken ) )
			: base.ReadAsync( buffer, cancellationToken );

	public new virtual ValueTask WriteAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default ) =>
		MemoryMarshal.TryGetArray( buffer, out var array )
			? new ValueTask( WriteAsync( array.Array, array.Offset, array.Count, cancellationToken ) )
			: base.WriteAsync( buffer, cancellationToken );

	public new virtual void CopyTo( Stream destination, int bufferSize ) => base.CopyTo( destination, bufferSize );
	public new virtual Task CopyToAsync( Stream destination, int bufferSize, CancellationToken cancellationToken ) => base.CopyToAsync( destination, bufferSize, cancellationToken );

	public new virtual IAsyncResult BeginRead( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) =>
		TaskToAsyncResult.Begin( ReadAsync( buffer, offset, count, CancellationToken.None ), callback, state );
	public new virtual int EndRead( IAsyncResult asyncResult ) => TaskToAsyncResult.End<int>( asyncResult );
	public new virtual IAsyncResult BeginWrite( byte[] buffer, int offset, int count, AsyncCallback callback, object state ) =>
		TaskToAsyncResult.Begin( WriteAsync( buffer, offset, count, CancellationToken.None ), callback, state );
	public new virtual void EndWrite( IAsyncResult asyncResult ) => TaskToAsyncResult.End( asyncResult );

	SemaphoreSlim asyncActive;

	// Like Stream's default async calls: one at a time on the thread pool
	private async Task<int> Serialized( Func<int> work )
	{
		var semaphore = asyncActive ?? Interlocked.CompareExchange( ref asyncActive, new SemaphoreSlim( 1, 1 ), null ) ?? asyncActive;
		await semaphore.WaitAsync().ConfigureAwait( false );

		try
		{
			return await Task.Run( work ).ConfigureAwait( false );
		}
		finally
		{
			semaphore.Release();
		}
	}

	private delegate int SpanRead( Span<byte> buffer );
	private bool? readsSpans;

	private bool ReadsSpans => readsSpans ??= new SpanRead( Read ).Method.DeclaringType != typeof( SafeStream );

	private protected sealed override int ReadCore( byte[] buffer, int offset, int count ) =>
		ReadsSpans ? Read( buffer.AsSpan( offset, count ) ) : Read( buffer, offset, count );
	private protected sealed override void WriteCore( ReadOnlySpan<byte> buffer ) => Write( buffer );
	private protected sealed override ValueTask<int> ReadCoreAsync( Memory<byte> buffer, CancellationToken cancellationToken ) => ReadAsync( buffer, cancellationToken );
	private protected sealed override ValueTask WriteCoreAsync( ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken ) => WriteAsync( buffer, cancellationToken );
}
