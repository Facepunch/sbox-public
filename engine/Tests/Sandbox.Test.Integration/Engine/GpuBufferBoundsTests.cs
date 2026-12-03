using System;

namespace EngineTests;

[TestClass]
public class GpuBufferBoundsTests
{
	[TestMethod]
	public void RangesPastEndAreRejected()
	{
		using var buffer = new GpuBuffer<int>( 4, GpuBuffer.UsageFlags.Structured );
		using var append = new GpuBuffer<int>( 4, GpuBuffer.UsageFlags.Append );
		if ( !buffer.IsValid || !append.IsValid )
			Missing.Gpu( "Requires a render device that creates GPU buffers." );

		Assert.ThrowsException<ArgumentOutOfRangeException>( () => buffer.GetData( new int[4], 2, 4 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => buffer.GetDataAsync( _ => { }, 3, 2 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => buffer.SetData( new int[2], 3 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => append.CopyStructureCount( buffer, 16 ) );
	}

	/// <summary>
	/// A read's byte range: within the buffer, with its offset and its size each one the readers take (under 2GB). A range
	/// that crosses 2GB is one, as a read from just under 2GB into a larger buffer.
	/// </summary>
	[TestMethod]
	public void RangesCrossing2GBAreReadable()
	{
		const long capacity = 3L << 30;
		Assert.AreEqual( (0x7ffffffc, 8), GpuBuffer.ByteRange( capacity, 0x1fffffff, 2, 4, "GetData" ), "8 bytes from just under 2GB" );
		Assert.AreEqual( (0x7ffffffc, 8), GpuBuffer.ByteRange( capacity, 0x7ffffffc, 8, 1, "GetData" ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => GpuBuffer.ByteRange( capacity, 0x20000000, 1, 4, "GetData" ), "an offset past 2GB" );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => GpuBuffer.ByteRange( 0x80000004L, 0x7ffffffc, 16, 1, "GetData" ), "past the end" );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => GpuBuffer.ByteRange( capacity, -1, 1, 4, "GetData" ), "before the start" );
	}

	class ReinitializedBuffer : GpuBuffer<Matrix>
	{
		public ReinitializedBuffer() : base( 1 ) => Initialize( 1024, 4 );
	}

	[TestMethod]
	public void InitializeTwiceThrows()
	{
		Assert.ThrowsException<InvalidOperationException>( () => new ReinitializedBuffer() );
	}

	[TestMethod]
	public void OversizedConstantBufferIsRejected()
	{
		var attributes = new RenderAttributes();
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => attributes.SetData( "Data", new byte[RenderAttributes.MaxConstantBufferSize + 16] ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => attributes.SetData( "Data", new Vector4[4096] ) );
	}
}
