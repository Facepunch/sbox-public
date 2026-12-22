using Borealis.Source2.Compression;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>Zstandard decoding of untrusted data: good frames decode, bad ones throw and never write past the destination.</summary>
[TestClass]
[DoNotParallelize]
public class ZstdTests
{
	/// <summary>One frame holding <paramref name="data"/> as a raw block, its size in the header.</summary>
	static byte[] RawFrame( byte[] data )
	{
		var block = 1 | (data.Length << 3);
		return [0x28, 0xB5, 0x2F, 0xFD, 0x20, (byte)data.Length, (byte)block, (byte)(block >> 8), (byte)(block >> 16), .. data];
	}

	/// <summary>Some compressible bytes, compressed into one frame.</summary>
	static (byte[] Data, byte[] Frame) Compressed( ZstandardDictionary dictionary = null )
	{
		var data = new byte[20000];
		for ( var i = 0; i < data.Length; i++ ) data[i] = (byte)(i * 7 % 251 ^ i / 100);

		var frame = new byte[ZstandardEncoder.GetMaxCompressedLength( data.Length )];
		var compressed = dictionary is null
			? ZstandardEncoder.TryCompress( data, frame, out var written )
			: ZstandardEncoder.TryCompress( data, frame, out written, dictionary, 0 );
		Assert.IsTrue( compressed );
		return (data, frame[..written]);
	}

	[TestMethod]
	public void ARawFrameDecodes()
	{
		var frame = RawFrame( [1, 2, 3, 4, 5] );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5 }, Zstd.Decompress( frame, 5 ) );
	}

	[TestMethod]
	public void ConsecutiveFramesDecodeTogether()
	{
		byte[] frames = [.. RawFrame( [1, 2, 3] ), .. RawFrame( [4, 5] )];
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5 }, Zstd.Decompress( frames, 5 ) );
	}

	[TestMethod]
	public void AVfxDictionaryFrameDecodes()
	{
		var (data, frame) = Compressed( Zstd.VfxDictionary );
		CollectionAssert.AreEqual( data, Zstd.Decompress( frame, data.Length, Zstd.VfxDictionary ) );
	}

	[TestMethod]
	public void ATruncatedFrameThrows()
	{
		var (data, frame) = Compressed();
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( frame[..^4], data.Length ) );
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( frame[..9], data.Length ) );
	}

	[TestMethod]
	public void GarbageThrows()
	{
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( [1, 2, 3, 4, 5, 6, 7, 8, 9], 10 ) );
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( [0x28, 0xB5, 0x2F, 0xFD], 10 ) );
	}

	[TestMethod]
	public void TheWrongSizeThrows()
	{
		var (data, frame) = Compressed();
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( frame, data.Length + 1 ) );
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( frame, data.Length - 1 ) );
	}

	/// <summary>A destination too small throws, and nothing past its end is written.</summary>
	[TestMethod]
	public void ASmallDestinationIsntOverrun()
	{
		var (data, frame) = Compressed();
		var buffer = new byte[data.Length];
		Array.Fill( buffer, (byte)0xAB );

		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( frame, buffer.AsSpan( 0, data.Length / 2 ) ) );
		Assert.IsTrue( buffer.AsSpan( data.Length / 2 ).IndexOfAnyExcept( (byte)0xAB ) < 0 );
	}

	/// <summary>Frames made with a dictionary don't decode without it.</summary>
	[TestMethod]
	public void ADictionaryFrameWithoutItsDictionaryThrows()
	{
		var (data, frame) = Compressed( Zstd.VfxDictionary );
		Assert.ThrowsException<InvalidDataException>( () => Zstd.Decompress( frame, data.Length ) );
	}

	/// <summary>Textures stream from the thread pool: a decode allocates nothing, on a new thread too.</summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void ANewThreadsDecodeAllocatesNothing()
	{
		var frame = RawFrame( [1, 2, 3, 4, 5, 6, 7, 8] );
		var output = new byte[8];

		Allocations.AssertBytesSettle( "A new thread's decode", () =>
		{
			long allocated = -1;
			var thread = new Thread( () =>
			{
				var before = GC.GetAllocatedBytesForCurrentThread();
				Zstd.Decompress( frame, output );
				allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			} );

			thread.Start();
			thread.Join();
			return allocated;
		} );

		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, output );
	}
}
