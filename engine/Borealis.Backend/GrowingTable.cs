using Borealis.Vulkan;

namespace Borealis.Backend;

/// <summary>
/// A storage buffer the CPU fills and the GPU reads at fixed byte offsets through a bindless slot, moving into bigger
/// buffers as it fills. Its bytes are owned by a CPU array: that is what <see cref="Read"/> reads and what a bigger buffer
/// is filled from. The GPU's copy is in write-combined upload memory, where the CPU reads at a fraction of the speed it
/// writes, so it is only ever written.
/// </summary>
/// <remarks>
/// Not thread-safe: the owner locks around it. A buffer it moved out of stays alive until <see cref="FreeRetired"/> finds
/// the frames that could still read it done, by whichever frame count the owner keeps.
/// With <paramref name="zeroed"/> bytes never written read zero in both copies; otherwise they are undefined.
/// </remarks>
internal sealed class GrowingTable( Device gpu, string name, long initial, bool zeroed = false ) : IDisposable
{
	byte[] bytes = [];
	readonly List<(BufferHandle Buffer, long Frame)> retired = new();

	/// <summary>The buffer the GPU reads now, invalid until the first <see cref="Grow"/>.</summary>
	public BufferHandle Buffer { get; private set; }

	/// <summary>The bindless slot of <see cref="Buffer"/>.</summary>
	public int Slot { get; private set; } = -1;

	/// <summary>Bytes it holds now.</summary>
	public long Size => bytes.Length;

	/// <summary>Buffers it moved out of, still waiting to go.</summary>
	public int Retired => retired.Count;

	/// <summary>
	/// Move into a buffer of at least <paramref name="needed"/> bytes (each twice the last, from the first size), keeping
	/// the first <paramref name="keep"/> bytes at their offsets. A new <see cref="Buffer"/> and <see cref="Slot"/> follow.
	/// </summary>
	public void Grow( long needed, long keep, long frame )
	{
		var size = Math.Max( initial, Size * 2 );
		while ( size < needed ) size *= 2;
		Move( size, (int)keep, frame );
	}

	/// <summary>Start again in a buffer of at least <paramref name="needed"/> bytes, keeping nothing.</summary>
	public void Restart( long needed, long frame )
	{
		var size = initial;
		while ( size < needed ) size *= 2;
		Move( size, 0, frame );
	}

	void Move( long size, int keep, long frame )
	{
		var length = checked((int)size);
		var grown = zeroed ? new byte[length] : GC.AllocateUninitializedArray<byte>( length );
		bytes.AsSpan( 0, keep ).CopyTo( grown );
		var buffer = gpu.CreateBuffer( new BufferInfo { Size = size, Usage = BufferUsage.Storage, Memory = MemoryLocation.Upload, Name = name } );

		// Filled from the CPU's copy: upload memory is write-combined, so reading the old buffer back runs ~100x slower than writing
		var mapped = gpu.Map( buffer );
		grown.AsSpan( 0, keep ).CopyTo( mapped );
		if ( zeroed ) mapped[keep..].Clear();

		if ( Buffer.IsValid ) retired.Add( (Buffer, frame) );
		Buffer = buffer;
		Slot = gpu.BindlessIndex( buffer );
		bytes = grown;
	}

	/// <summary>Write <paramref name="data"/> at <paramref name="offset"/>, in both copies.</summary>
	public void Write( long offset, ReadOnlySpan<byte> data )
	{
		data.CopyTo( bytes.AsSpan( (int)offset ) );
		data.CopyTo( gpu.Map( Buffer )[(int)offset..] );
	}

	/// <summary>Zero <paramref name="length"/> bytes at <paramref name="offset"/>, in both copies.</summary>
	public void Clear( long offset, int length )
	{
		bytes.AsSpan( (int)offset, length ).Clear();
		gpu.Map( Buffer ).Slice( (int)offset, length ).Clear();
	}

	/// <summary>Read what was written at <paramref name="offset"/>, from the CPU's copy.</summary>
	public void Read( long offset, Span<byte> data ) => bytes.AsSpan( (int)offset, data.Length ).CopyTo( data );

	/// <summary>
	/// The CPU's copy of a range, for an owner that orders its stores to the GPU's copy itself (<see cref="Mapped"/>): it
	/// writes both, this one first.
	/// </summary>
	public Span<byte> Own( long offset, int length ) => bytes.AsSpan( (int)offset, length );

	/// <summary>The GPU's copy of a range, for ordered stores the GPU may read between. Write only.</summary>
	public Span<byte> Mapped( long offset, int length ) => gpu.Map( Buffer ).Slice( (int)offset, length );

	/// <summary>Free the buffers it moved out of <paramref name="keep"/> or more frames before <paramref name="frame"/>.</summary>
	public void FreeRetired( long frame, long keep )
	{
		for ( int i = retired.Count - 1; i >= 0; i-- )
		{
			if ( frame - retired[i].Frame < keep ) continue;
			gpu.Destroy( retired[i].Buffer );
			retired.RemoveAt( i );
		}
	}

	public void Dispose()
	{
		if ( Buffer.IsValid ) gpu.Destroy( Buffer );
		foreach ( var (old, _) in retired ) gpu.Destroy( old );
		retired.Clear();
		Buffer = default;
		Slot = -1;
		bytes = [];
	}
}
