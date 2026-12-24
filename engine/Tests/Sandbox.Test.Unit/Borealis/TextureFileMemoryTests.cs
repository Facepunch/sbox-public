using Borealis.Content;
using Borealis.Source2.Materials;
using System;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Linq;

namespace BorealisTests;

[TestClass]
public class TextureFileMemoryTests
{
	const int Side = 256, MipCount = 9, CompressAbove = 32 * 1024;

	/// <summary>RGBA8 mips, largest first, half their bytes random: compressible, but not to nothing.</summary>
	static byte[][] Pixels()
	{
		var random = new Random( 1 );
		var mips = new byte[MipCount][];
		for ( int mip = 0; mip < MipCount; mip++ )
		{
			var side = Side >> mip;
			var bytes = new byte[side * side * 4];
			for ( int i = 0; i < bytes.Length; i += 4 ) (bytes[i], bytes[i + 1]) = ((byte)random.Next(), (byte)random.Next());
			mips[mip] = bytes;
		}

		return mips;
	}

	// The writer stores small mips raw, after the DATA block in smallest-first order.
	static byte[] Vtex( byte[][] mips, bool compress = true )
	{
		var stored = mips.ToArray();
		for ( int i = 0; i < mips.Length; i++ )
		{
			if ( !compress || mips[i].Length <= CompressAbove ) continue;
			var frame = new byte[ZstandardEncoder.GetMaxCompressedLength( mips[i].Length )];
			Assert.IsTrue( ZstandardEncoder.TryCompress( mips[i], frame, out var written ) );
			stored[i] = frame[..written];
		}

		var header = new byte[64 + 4 * MipCount];
		header[0] = 1;
		BinaryPrimitives.WriteUInt16LittleEndian( header.AsSpan( 20 ), Side );
		BinaryPrimitives.WriteUInt16LittleEndian( header.AsSpan( 22 ), Side );
		header[24] = 1;
		header[26] = 4; // RGBA8888
		header[27] = MipCount;
		if ( compress )
		{
			// Extra data entry for Zstandard mip sizes.
			int[] extra = [8, 1, 4, 8, 12 + 4 * MipCount, 2, 8, MipCount, .. stored.Select( mip => mip.Length )];
			for ( int i = 0; i < extra.Length; i++ )
				BinaryPrimitives.WriteInt32LittleEndian( header.AsSpan( 32 + 4 * i ), extra[i] );
		}

		return [.. ResourceFixture.Build( 0, ("DATA", header) ), .. stored.Reverse().SelectMany( mip => mip )];
	}

	static ContentBuffer Pooled( byte[] bytes )
	{
		var buffer = ContentBuffers.Rent( bytes.Length );
		bytes.CopyTo( buffer.Span );
		return buffer;
	}

	static void AssertMips( byte[][] mips, TextureFile file )
	{
		for ( int mip = file.TopMip; mip < file.Mips; mip++ ) Assert.IsTrue( mips[mip].AsSpan().SequenceEqual( file.Mip( mip ) ), $"mip {mip}" );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void DecodingReleasesTheOriginalFile( bool immediate )
	{
		var mips = Pixels();
		var buffer = Pooled( Vtex( mips ) );
		var file = TextureFile.ReadPooled( buffer, 0, decode: immediate );
		try
		{
			if ( !immediate )
			{
				Assert.AreEqual( (long)buffer.Capacity, file.HeldBytes );
				Assert.AreEqual( 0L, file.DecodedBytes );
				file.Decode();
			}

			long decoded = mips[0].Length + mips[1].Length;
			Assert.AreEqual( decoded, file.DecodedBytes );
			Assert.IsTrue( file.HeldBytes <= decoded + 2 * mips.Skip( 2 ).Sum( mip => mip.Length ) );
			AssertMips( mips, file );
		}
		finally
		{
			file.Release();
		}

		Assert.AreEqual( 0L, file.HeldBytes );
	}

	[TestMethod]
	public void AMipLeftCompressedDecodesWhereItWasMoved()
	{
		var mips = Pixels();
		var bytes = Vtex( mips );
		var stored = TextureFile.StoredMips( bytes );
		var whole = TextureFile.ReadPooledUndecodedFrom( Pooled( bytes ), 0, int.MaxValue );
		var file = TextureFile.ReadPooledUndecodedFrom( Pooled( bytes ), 0, 1 );
		try
		{
			Assert.AreEqual( (long)mips[0].Length, file.DecodedBytes, "only the finest decoded" );
			var kept = stored[1].Stored + mips.Skip( 2 ).Sum( mip => mip.Length );
			Assert.IsTrue( file.HeldBytes <= mips[0].Length + 2 * kept, $"held {file.HeldBytes} bytes, {kept} kept of the file" );
			Assert.AreEqual( whole.ContentHash( 0 ), file.ContentHash( 0 ) );
			Assert.AreEqual( whole.ContentHash( 1 ), file.ContentHash( 1 ) );
			Assert.AreNotEqual( 0L, file.ContentHash( 1 ) );

			AssertMips( mips, file );
			Assert.AreEqual( (long)mips[0].Length + mips[1].Length, file.DecodedBytes, "mip 1 decoded when it was read" );
		}
		finally
		{
			whole.Release();
			file.Release();
		}
	}

	[TestMethod]
	[DataRow( TextureFile.Tail, TextureFile.TailBytes + 16384, true )]
	[DataRow( MipCount - 1, ContentBuffers.MinPieceBytes, false )]
	[DataRow( 0, int.MaxValue, false )]
	public void RawMipsMoveOnlyWhenTheRentalCanShrink( int top, int prefix, bool moves )
	{
		var mips = Pixels();
		var bytes = Vtex( mips, compress: false );
		var buffer = Pooled( bytes[..Math.Min( bytes.Length, prefix )] );
		var file = TextureFile.ReadPooled( buffer, top );
		try
		{
			file.Decode();
			Assert.AreEqual( top == TextureFile.Tail ? file.TailTop : top, file.TopMip );
			Assert.AreEqual( 0L, file.DecodedBytes );
			Assert.AreEqual( moves, file.HeldBytes < buffer.Capacity );
			if ( !moves ) Assert.IsTrue( file.Mip( file.TopMip ).Overlaps( buffer.Span ) );
			AssertMips( mips, file );
		}
		finally
		{
			file.Release();
		}
	}
}
