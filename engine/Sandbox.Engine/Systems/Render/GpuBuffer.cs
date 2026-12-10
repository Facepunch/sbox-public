using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// A GPU data buffer intended for use with a <see cref="ComputeShader"/>.
/// 
/// You can read and write arbitrary data to and from the CPU and GPU.
/// This allows for efficient parallel data processing on the GPU.
/// 
/// Different GPU buffer types can be used depending on the provided <see cref="UsageFlags"/>.
/// Using the default <see cref="UsageFlags.Structured"/> type buffers map to StructuredBuffer&lt;T&gt; and RWStructuredBuffer&lt;T&gt; in HLSL.
/// </summary>
///
/// <example>
/// This example shows how to use the GpuBuffer class to send data to a compute shader:
/// <code>
/// struct MyData
/// {
///     public float Value;
/// }
/// 
/// // Allocate the GPU buffer
/// using (var buffer = new GpuBuffer&lt;MyData&gt;( 2 ))
/// {
///		// Upload data to the GPU buffer
///		var data = new MyData[] { new MyData { Value = 1.0f }, new MyData { Value = 2.0f } };
///		buffer.SetData( data );
/// 
///     // Pass the buffer to a compute shader
///     ComputeShader.Attributes.Set( "myData", buffer );
///     
///     // Dispatch the shader
///     ComputeShader.Dispatch();
/// }
/// </code>
/// </example>
/// 
/// <example>
/// This example shows how to retrieve data from a GPU using the GpuBuffer class:
/// <code>
/// struct MyData
/// {
///     public float Value;
/// }
/// 
/// using (var buffer = new GpuBuffer&lt;MyData&gt;( 8 ))
/// {
///     // Pass the buffer to a compute shader
///     ComputeShader.Attributes.Set( "myData", buffer );
///     
///     // Dispatch the shader
///     ComputeShader.Dispatch();
///     
///		// Retrieve the data from the GPU
///		var data = new MyData[ 8 ];
///		buffer.GetData( data, 0, 8 );
/// }
/// </code>
/// </example>
///
/// <seealso cref="ComputeShader"/>
/// <seealso cref="RenderAttributes.Set(in StringToken, in GpuBuffer)"/>
[Expose]
public partial class GpuBuffer : IValid, IDisposable
{
	/// <summary>
	/// Number of elements in the buffer.
	/// </summary>
	public int ElementCount { get; private set; }

	/// <summary>
	/// Size of a single element in the buffer.
	/// </summary>
	public int ElementSize { get; private set; }

	/// <summary>
	/// What sort of buffer this is
	/// </summary>
	public UsageFlags Usage { get; private set; }

	/// <summary>
	/// The name it was made with, or null: the devices give it to their copies, so it's what GPU debuggers, resource lists
	/// and crash reports call it.
	/// </summary>
	internal string DebugName { get; private set; }

	public bool IsValid => deviceOnly || DrawnAfterDispose;

	/// <summary>
	/// The hand-over (<see cref="Rendering.RenderSync.Epoch"/>) of the frame that may still be drawing with this when the main
	/// thread disposed of it, else -1. That frame's command lists were recorded with it: on the render thread it stays valid
	/// for them (its backing is released once the frame is drawn), while everyone else sees it disposed.
	/// </summary>
	long disposedEpoch = -1;

	bool DrawnAfterDispose => disposedEpoch >= 0 && disposedEpoch == Rendering.RenderSync.Epoch && Rendering.RenderSync.OnRenderThread;

	/// <summary>
	/// Held by the devices alone: <see cref="RenderBackend.Default"/>'s backing holds it, and this stays valid until disposed.
	/// </summary>
	bool deviceOnly;

	/// <summary>
	/// The device that was being recorded for when this was made: another device's backing starts with what that device's
	/// copy holds, this one's starts empty.
	/// </summary>
	internal RenderBackend Origin { get; private set; }

	/// <summary>
	/// Creates a new GPU buffer with a specified number of elements and a specific buffer type.
	/// </summary>
	/// <param name="elementCount">The total number of elements that the GpuBuffer can hold. This represents the buffer's size in terms of elements, not bytes.</param>
	/// <param name="elementSize">The total number of elements that the GpuBuffer can hold. This represents the buffer's size in terms of elements, not bytes.</param>
	/// <param name="flags">Defines the usage pattern of the GPU buffer. This can affect performance depending on how the buffer is utilized.</param>
	/// <param name="debugName">What GPU debuggers, resource lists and crash reports call the buffer.</param>
	public GpuBuffer( int elementCount, int elementSize, UsageFlags flags = UsageFlags.Structured, string debugName = null )
	{
		Initialize( elementCount, elementSize, flags, debugName );
	}

	protected GpuBuffer() { }

	protected void Initialize( int elementCount, int elementSize, UsageFlags usageFlags = UsageFlags.Structured, string debugName = null )
	{
		if ( elementCount <= 0 ) throw new ArgumentException( "Element count must be greater than zero." );
		if ( elementSize <= 0 ) throw new ArgumentException( "Element size must be greater than zero." );
		if ( ElementCount != 0 ) throw new InvalidOperationException( "GpuBuffer is already initialized." );

		// Structured buffers element size must be 4 byte aligned
		if ( usageFlags.HasFlag( UsageFlags.Structured ) )
		{
			if ( elementSize % 4 != 0 )
			{
				throw new InvalidOperationException( $"Structured buffers element size must be divisible by 4" );
			}
		}

		// short or int
		if ( usageFlags.HasFlag( UsageFlags.Index ) )
		{
			if ( elementSize != 2 && elementSize != 4 )
			{
				throw new InvalidOperationException( $"Index buffers element size must be 2 or 4 bytes" );
			}
		}

		// Buffers can usually be as big as VRAM, but this seems reasonable until someone complains
		if ( (ulong)elementSize * (ulong)elementCount > UInt32.MaxValue )
		{
			throw new InvalidOperationException( $"Buffer can't exceed 4GB" );
		}

		// The default device's backing is all there is
		deviceOnly = true;

		ElementCount = elementCount;
		ElementSize = elementSize;
		Usage = usageFlags;
		DebugName = string.IsNullOrEmpty( debugName ) ? null : debugName;
		Origin = Graphics.Backend;
	}

	/// <summary>
	/// Destroys the GPU buffer, don't use it no more
	/// </summary>
	public void Dispose()
	{
		ThreadSafe.AssertIsMainThread();

		// A frame handed over may still draw with it
		if ( Rendering.RenderSync.Overlapping && !Rendering.RenderSync.OnRenderThread && IsValid ) disposedEpoch = Rendering.RenderSync.Epoch;

		// The devices hold its backings (Source 2's empty device makes no buffers)
		RenderBackend.ReleaseEverywhere( this );
		deviceOnly = false;
	}

	/// <summary>
	/// Retrieves the GPU buffer and copies them into a provided Span.
	/// </summary>
	/// <remarks>
	/// This operation is synchronous and will block until the data has been fully downloaded from the GPU. It throws inside a
	/// render block or a custom object's drawing, where what was written hasn't run yet: use <see cref="GetDataAsync{T}(Action{ReadOnlySpan{T}})"/> there.
	/// </remarks>
	/// <param name="data">A Span of type T which the GPU buffer's contents will be copied into.</param>
	public void GetData<T>( Span<T> data ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		GetData( data, 0, data.Length );
	}

	/// <summary>
	/// Retrieves a number of elements from the GPU buffer and copies them into a provided Span.
	/// </summary>
	/// <remarks>
	/// This operation is synchronous and will block until the specified range of data has been fully downloaded from the GPU. It throws inside a
	/// render block or a custom object's drawing, where what was written hasn't run yet: use <see cref="GetDataAsync{T}(Action{ReadOnlySpan{T}})"/> there.
	/// </remarks>
	/// <param name="data">A Span of type T which the GPU buffer's contents will be copied into.</param>
	/// <param name="start">The starting index from which to begin retrieving data. This index is in terms of elements, not bytes.</param>
	/// <param name="count">The number of elements to retrieve from the GPU buffer. This count is also in terms of elements, not bytes.</param>
	public void GetData<T>( Span<T> data, int start, int count ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		if ( count <= 0 || count > data.Length )
			throw new ArgumentOutOfRangeException( nameof( count ) );

		if ( !SandboxedUnsafe.IsAcceptablePod( typeof( T ) ) )
			throw new InvalidOperationException( $"{typeof( T )} is not allowed in GPU buffers" );

		var (offset, size) = ByteRange( start, count, Unsafe.SizeOf<T>(), "GetData" );
		GetDataInternal( MemoryMarshal.Cast<T, byte>( data ), offset, size );
	}

	/// <summary>
	/// The bytes of <paramref name="count"/> units of <paramref name="unitSize"/> bytes from unit <paramref name="start"/>:
	/// within the buffer, with the offset and the size each one the readers can take (under 2GB), though together they may
	/// reach past 2GB.
	/// </summary>
	(int Offset, int Size) ByteRange( int start, int count, int unitSize, string call ) => ByteRange( (long)ElementCount * ElementSize, start, count, unitSize, call );

	/// <inheritdoc cref="ByteRange(int, int, int, string)"/>
	internal static (int Offset, int Size) ByteRange( long capacity, int start, int count, int unitSize, string call )
	{
		long offset = (long)start * unitSize;
		long size = (long)count * unitSize;
		if ( offset < 0 || size < 0 || offset + size > capacity )
			throw new ArgumentOutOfRangeException( nameof( start ), $"Range {offset}+{size} exceeds GpuBuffer size {capacity}" );

		if ( offset > int.MaxValue || size > int.MaxValue )
			throw new ArgumentOutOfRangeException( nameof( count ), $"{call} can't read from an offset past 2GB, or more than 2GB at once" );

		return ((int)offset, (int)size);
	}

	private unsafe void GetDataInternal( Span<byte> data, int startInBytes, int countInBytes )
	{
		// The same rule whether the drawing runs in a block or is recorded for the render thread to replay (a custom object's
		// drawing in the extract): what it wrote and dispatched hasn't run yet, so a synchronous read can't see it
		if ( Graphics.IsActive )
			throw new NotSupportedException( "GpuBuffer.GetData can't read back inside a render block or a custom object's drawing: what was written there hasn't run yet. Use GetDataAsync, whose callback sees it." );

		RenderBackend.Default.ReadBuffer( this, data[..countInBytes], startInBytes );
	}

	/// <summary>
	/// Asynchronously retrieves data from the GPU buffer and provides it to the callback.
	/// </summary>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// The data span is only valid during the callback execution.
	/// </remarks>
	/// <typeparam name="T">The type of data to retrieve.</typeparam>
	/// <param name="callback">Callback that receives the data when the read operation completes.</param>
	public void GetDataAsync<T>( Action<ReadOnlySpan<T>> callback ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		GetElementsAsync( callback, 0, ElementCount );
	}

	/// <summary>
	/// Asynchronously retrieves a number of elements from the GPU buffer and provides it to the callback.
	/// </summary>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// The data span is only valid during the callback execution. The range counts elements of <typeparamref name="T"/>, as
	/// <see cref="GetData{T}(Span{T}, int, int)"/> and <see cref="SetData{T}(ReadOnlySpan{T}, int)"/> do; to count the
	/// buffer's own elements (<see cref="ElementSize"/>) and read them as <typeparamref name="T"/>, use
	/// <see cref="GetElementsAsync{T}(Action{ReadOnlySpan{T}}, int, int)"/>.
	/// </remarks>
	/// <typeparam name="T">The type of data to retrieve.</typeparam>
	/// <param name="callback">Callback that receives the data when the read operation completes.</param>
	/// <param name="start">The starting index from which to begin retrieving data, in elements of <typeparamref name="T"/>, not bytes.</param>
	/// <param name="count">The number of elements of <typeparamref name="T"/> to retrieve, not bytes.</param>
	public void GetDataAsync<T>( Action<ReadOnlySpan<T>> callback, int start, int count ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		if ( count <= 0 ) throw new ArgumentOutOfRangeException( nameof( count ) );

		if ( Unsafe.SizeOf<T>() != ElementSize && !warnedRangeUnits && CountedElementsBefore( start, count ) ) WarnRangeUnits( typeof( T ).Name, Unsafe.SizeOf<T>(), start, count );
		ReadAsync( callback, ByteRange( start, count, Unsafe.SizeOf<T>(), "GetDataAsync" ) );
	}

	/// <summary>
	/// Whether a ranged <see cref="GetDataAsync{T}(Action{ReadOnlySpan{T}}, int, int)"/> of another size than its elements
	/// has been said for this buffer: that call counted the buffer's elements before, and counts the type read now.
	/// </summary>
	bool warnedRangeUnits;

	/// <summary>
	/// Whether this call's range was one the buffer's elements could give, as it read before (within the buffer and its first
	/// 2GB): only then is <see cref="GetElementsAsync{T}"/> what keeps its meaning. One that was out of range then wasn't
	/// code that worked.
	/// </summary>
	bool CountedElementsBefore( int start, int count )
	{
		long offset = (long)start * ElementSize, size = (long)count * ElementSize;
		return offset >= 0 && offset + size <= (long)ElementCount * ElementSize && offset + size <= int.MaxValue;
	}

	// Said once a buffer: code written when the range counted the buffer's elements reads other bytes now, so say how to keep that
	void WarnRangeUnits( string type, int size, int start, int count )
	{
		warnedRangeUnits = true;
		Log.Warning( $"GpuBuffer{(DebugName is null ? "" : $" \"{DebugName}\"")}.GetDataAsync<{type}>( callback, {start}, {count} ) counts its range in {type}s ({size} bytes), not the buffer's {ElementSize}-byte elements, as GetData and SetData do. Code that meant {count} of the buffer's elements from element {start} (what this call read before) should call GetElementsAsync<{type}>( callback, {start}, {count} )." );
	}

	/// <summary>
	/// Asynchronously retrieves a number of the buffer's own elements (<see cref="ElementSize"/> bytes each) and provides
	/// their bytes to the callback as <typeparamref name="T"/>: a buffer of 16 byte structs read as <see cref="uint"/>, four
	/// to an element.
	/// </summary>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// The data span is only valid during the callback execution.
	/// </remarks>
	/// <typeparam name="T">The type the bytes are read as.</typeparam>
	/// <param name="callback">Callback that receives the data when the read operation completes.</param>
	/// <param name="start">The buffer element to begin at.</param>
	/// <param name="count">The number of buffer elements to retrieve.</param>
	public void GetElementsAsync<T>( Action<ReadOnlySpan<T>> callback, int start, int count ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		if ( count <= 0 ) throw new ArgumentOutOfRangeException( nameof( count ) );

		ReadAsync( callback, ByteRange( start, count, ElementSize, "GetElementsAsync" ) );
	}

	void ReadAsync<T>( Action<ReadOnlySpan<T>> callback, (int Offset, int Size) range ) where T : unmanaged
	{
		if ( !SandboxedUnsafe.IsAcceptablePod( typeof( T ) ) )
			throw new InvalidOperationException( $"{typeof( T )} is not allowed in GPU buffers" );

		Graphics.Backend.ReadBufferAsync( this, bytes =>
		{
			// Reinterpret the byte span as a span of T
			var typedSpan = MemoryMarshal.Cast<byte, T>( bytes );
			callback( typedSpan );
		}, range.Offset, range.Size );
	}

	/// <summary>
	/// Synchronously uploads data from a Span to the GPU, replacing the existing data in this GpuBuffer.
	/// </summary>
	/// <remarks>
	/// The data is copied before this returns, and everything recorded after it (draws, dispatches, <see cref="GetDataAsync{T}(Action{ReadOnlySpan{T}})"/>)
	/// sees it, in a render block or a custom object's drawing too. It doesn't wait for the GPU.
	/// </remarks>
	/// <param name="data">The Span of data to upload. It should contain items of type T, which is a struct.</param>
	/// <param name="elementOffset">The offset in terms of elements (not bytes) at which to start uploading data (default is 0).</param>
	public void SetData<T>( ReadOnlySpan<T> data, int elementOffset = 0 ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		if ( !SandboxedUnsafe.IsAcceptablePod( typeof( T ) ) )
			throw new InvalidOperationException( $"{typeof( T )} is not allowed in GPU buffers" );

		var bytes = MemoryMarshal.Cast<T, byte>( data );
		ThrowIfOutOfRange( (long)elementOffset * Unsafe.SizeOf<T>(), bytes.Length );

		// The backends take a write's offset as an int: one past 2GB is refused rather than wrapped
		var offset = (long)elementOffset * Unsafe.SizeOf<T>();
		if ( offset > int.MaxValue ) throw new ArgumentOutOfRangeException( nameof( elementOffset ), "SetData can't write from an offset past 2GB" );
		SetDataInternal( bytes, (int)offset );
	}

	/// <summary>
	/// Synchronously uploads data from a List to the GPU, replacing the existing data in this GpuBuffer.
	/// </summary>
	/// <remarks>
	/// The data is copied before this returns, and everything recorded after it (draws, dispatches, <see cref="GetDataAsync{T}(Action{ReadOnlySpan{T}})"/>)
	/// sees it, in a render block or a custom object's drawing too. It doesn't wait for the GPU.
	/// </remarks>
	/// <param name="data">The List of data to upload. It should contain items of type T, which is a struct.</param>
	/// <param name="elementOffset">The offset in terms of elements (not bytes) at which to start uploading data (default is 0).</param>
	public void SetData<T>( List<T> data, int elementOffset = 0 ) where T : unmanaged
	{
		SetData<T>( CollectionsMarshal.AsSpan( data ), elementOffset );
	}

	private unsafe void SetDataInternal( ReadOnlySpan<byte> data, int elementOffset )
	{
		if ( data.Length > (long)ElementCount * ElementSize )
		{
			throw new ArgumentOutOfRangeException( $"SetData length: {data.Length} exceeds size of GpuBuffer: {(long)ElementCount * ElementSize}" );
		}

		fixed ( byte* dataPtr = data )
		{
			Graphics.Backend.SetBufferData( this, (IntPtr)dataPtr, data.Length, elementOffset );
		}
	}

	/// <summary>
	/// For <see cref="UsageFlags.Append"/> buffers there is a hidden uint 32-bit atomic counter in the buffer that contains the number of 
	/// writes to the buffer after invocation of the compute shader.  In order to get the value of the counter, the data needs to be copied to
	/// another GPU buffer that can be used.
	/// </summary>
	public void CopyStructureCount( GpuBuffer destBuffer, int destBufferOffset = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );
		ObjectDisposedException.ThrowIf( !destBuffer.IsValid, destBuffer );

		if ( !Usage.HasFlag( UsageFlags.Append ) && !Usage.HasFlag( UsageFlags.Structured ) )
			throw new InvalidOperationException( $"GpuBuffer must be created with UsageFlags.Append or UsageFlags.Structured to CopyStructureCount." );

		destBuffer.ThrowIfOutOfRange( destBufferOffset, sizeof( uint ) );

		Graphics.Backend.CopyStructureCount( this, destBuffer, (uint)destBufferOffset );
	}

	internal void ThrowIfOutOfRange( long offsetInBytes, long sizeInBytes )
	{
		if ( offsetInBytes < 0 || sizeInBytes < 0 || offsetInBytes + sizeInBytes > (long)ElementCount * ElementSize )
			throw new ArgumentOutOfRangeException( nameof( offsetInBytes ), $"Range {offsetInBytes}+{sizeInBytes} exceeds GpuBuffer size {(long)ElementCount * ElementSize}" );
	}

	/// <summary>
	/// Fills the entire buffer with a repeated uint32 value.
	/// Uses the native GPU fill command (vkCmdFillBuffer) — no CPU-side allocation needed.
	/// </summary>
	/// <param name="value">The uint32 value to fill with. Defaults to zero.</param>
	public void Clear( uint value = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		Graphics.Backend.FillBuffer( this, value );
	}

	/// <summary>
	/// Sets the counter value for <see cref="UsageFlags.Append"/> or <see cref="UsageFlags.Counter"/> structured buffers.
	/// </summary>
	public void SetCounterValue( uint counterValue )
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );

		if ( !Usage.HasFlag( UsageFlags.Append ) && !Usage.HasFlag( UsageFlags.Structured ) ) throw new InvalidOperationException( $"GpuBuffer must be created with UsageFlags.Append or UsageFlags.Structured to SetCounterValue." );

		Graphics.Backend.SetStructureCount( this, counterValue );
	}
}

/// <summary>
/// A typed GpuBuffer
/// </summary>
/// <typeparam name="T">
/// The type of data that the GpuBuffer will store.
/// Must be a <see href="https://docs.microsoft.com/en-us/dotnet/framework/interop/blittable-and-non-blittable-types">blittable</see> value type.
/// </typeparam>
public class GpuBuffer<T> : GpuBuffer where T : unmanaged
{
	public GpuBuffer( int elementCount, UsageFlags flags = UsageFlags.Structured, string debugName = null ) : base()
	{
		if ( !SandboxedUnsafe.IsAcceptablePod( typeof( T ) ) )
			throw new InvalidOperationException( $"{typeof( T )} is not allowed in GPU buffers" );

		Initialize( elementCount, Unsafe.SizeOf<T>(), flags, debugName );
	}

	public void GetData( Span<T> data ) => GetData<T>( data );
	public void GetData( Span<T> data, int start, int count ) => GetData<T>( data, start, count );
	public void SetData( Span<T> data, int elementOffset = 0 ) => SetData<T>( data, elementOffset );
	public void GetDataAsync( Action<ReadOnlySpan<T>> callback ) => GetDataAsync<T>( callback );
	public void GetDataAsync( Action<ReadOnlySpan<T>> callback, int start, int count ) => GetDataAsync<T>( callback, start, count );

	/// <summary>
	/// Tell the GPU to copy all elements from this buffer to <paramref name="dst"/>.
	/// </summary>
	public void CopyTo( GpuBuffer<T> dst )
	{
		CopyTo( dst, 0, 0, ElementCount );
	}

	/// <inheritdoc cref="CopyTo(GpuBuffer{T},int,int,int)"/>
	public void CopyTo( GpuBuffer<T> dst, int elementCount )
	{
		CopyTo( dst, 0, 0, elementCount );
	}

	/// <summary>
	/// Tell the GPU to copy a range of elements from this buffer to <paramref name="dst"/>.
	/// </summary>
	public void CopyTo( GpuBuffer<T> dst, int srcElementOffset, int destElementOffset, int elementCount )
	{
		ThreadSafe.AssertIsMainThread();
		ObjectDisposedException.ThrowIf( !IsValid, this );
		ObjectDisposedException.ThrowIf( !dst.IsValid, dst );

		ArgumentOutOfRangeException.ThrowIfNegative( elementCount );

		ArgumentOutOfRangeException.ThrowIfNegative( srcElementOffset );
		ArgumentOutOfRangeException.ThrowIfNegative( destElementOffset );

		var srcEndOffset = checked(srcElementOffset + elementCount);
		var dstEndOffset = checked(destElementOffset + elementCount);

		ArgumentOutOfRangeException.ThrowIfGreaterThan( srcEndOffset, ElementCount );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( dstEndOffset, dst.ElementCount );

		if ( elementCount == 0 ) return;

		var elementSize = Unsafe.SizeOf<T>();
		ThrowIfOutOfRange( (long)srcElementOffset * elementSize, (long)elementCount * elementSize );
		dst.ThrowIfOutOfRange( (long)destElementOffset * elementSize, (long)elementCount * elementSize );

		Graphics.Backend.CopyBuffer( this, dst,
			checked((uint)(srcElementOffset * elementSize)),
			checked((uint)(destElementOffset * elementSize)),
			checked((uint)(elementCount * elementSize)) );
	}
}
