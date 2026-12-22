using Borealis.Content;
using Borealis.Source2.Compression;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace BorealisVulkanTests;

/// <summary>PNG decoding: image data split over chunks, and broken or lying files throw rather than overrun.</summary>
[TestClass]
public class PngTests
{
	const int Width = 5, Height = 3;

	/// <summary>An RGBA8 image's filtered rows, filter 0, every byte a different value.</summary>
	static byte[] Rows()
	{
		var rows = new byte[(1 + Width * 4) * Height];
		for ( int i = 0; i < rows.Length; i++ ) rows[i] = i % (1 + Width * 4) == 0 ? (byte)0 : (byte)i;
		return rows;
	}

	static byte[] Compress( byte[] data )
	{
		using var output = new MemoryStream();
		using ( var zlib = new ZLibStream( output, CompressionLevel.Optimal ) ) zlib.Write( data );
		return output.ToArray();
	}

	static byte[] Chunk( string type, ReadOnlySpan<byte> body )
	{
		var chunk = new byte[12 + body.Length];
		BinaryPrimitives.WriteInt32BigEndian( chunk, body.Length );
		System.Text.Encoding.ASCII.GetBytes( type, chunk.AsSpan( 4 ) );
		body.CopyTo( chunk.AsSpan( 8 ) );
		return chunk;
	}

	/// <summary>A PNG of <paramref name="compressed"/> image data, split into IDAT chunks of <paramref name="chunkSize"/> bytes.</summary>
	static byte[] File( byte[] compressed, int chunkSize, int width = Width, int height = Height )
	{
		var header = new byte[13];
		BinaryPrimitives.WriteInt32BigEndian( header, width );
		BinaryPrimitives.WriteInt32BigEndian( header.AsSpan( 4 ), height );
		header[8] = 8;
		header[9] = 6;

		var file = new List<byte> { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };
		file.AddRange( Chunk( "IHDR", header ) );
		for ( int i = 0; i < compressed.Length; i += chunkSize ) file.AddRange( Chunk( "IDAT", compressed.AsSpan( i, Math.Min( chunkSize, compressed.Length - i ) ) ) );
		file.AddRange( Chunk( "IEND", [] ) );
		return file.ToArray();
	}

	static byte[] Pixels( byte[] rows ) => rows.Where( ( _, i ) => i % (1 + Width * 4) != 0 ).ToArray();

	[TestMethod]
	public void DataSplitOverChunksDecodes()
	{
		var compressed = Compress( Rows() );
		foreach ( var chunkSize in new[] { 1, 2, 3, 7, compressed.Length - 4, compressed.Length } )
		{
			var (width, height, rgba) = Png.Decode( File( compressed, chunkSize ) );
			Assert.AreEqual( (Width, Height), (width, height) );
			CollectionAssert.AreEqual( Pixels( Rows() ), rgba, $"{chunkSize}-byte chunks" );
		}
	}

	[TestMethod]
	public void PooledDecodeWritesOnlyItsPiece()
	{
		var file = File( Compress( Rows() ), 3 );
		var guard = ContentBuffers.Rent( 128 );
		try
		{
			guard.Span.Fill( 0xa5 );
			var pixels = Png.DecodePooled( file, Width, Height );
			try
			{
				CollectionAssert.AreEqual( Pixels( Rows() ), pixels.Span.ToArray() );
				Assert.IsFalse( guard.Span.ContainsAnyExcept( (byte)0xa5 ) );
			}
			finally
			{
				ContentBuffers.Return( pixels );
			}

			Assert.ThrowsException<InvalidDataException>( () => Png.DecodePooled( file, Width + 1, Height ) );
			var rows = Rows();
			rows[0] = 7;
			Assert.ThrowsException<InvalidDataException>( () => Png.DecodePooled( File( Compress( rows ), 3 ), Width, Height ) );
		}
		finally
		{
			ContentBuffers.Return( guard );
		}
	}

	[TestMethod]
	public void PooledRgbaCompactionMatchesEveryRowFilter()
	{
		const int height = 250;
		var rows = new byte[(Width * 4 + 1) * height];
		new Random( 41 ).NextBytes( rows );
		for ( int y = 0; y < height; y++ ) rows[y * (Width * 4 + 1)] = (byte)(y % 5);
		var png = File( Compress( rows ), 13, height: height );
		var pixels = Png.DecodePooled( png, Width, height );
		try
		{
			CollectionAssert.AreEqual( Png.Decode( png ).Rgba, pixels.Span.ToArray() );
		}
		finally
		{
			ContentBuffers.Return( pixels );
		}
	}

	[TestMethod]
	public void TruncatedDataThrows()
	{
		var compressed = Compress( Rows() );
		for ( int length = 0; length < compressed.Length; length++ )
			Assert.ThrowsException<InvalidDataException>( () => Png.Decode( File( compressed[..length], 3 ) ), $"{length} bytes" );
	}

	/// <summary>The stream's checksum is checked, even in a later chunk than the image's last byte.</summary>
	[TestMethod]
	public void BadChecksumThrows()
	{
		var compressed = Compress( Rows() );
		compressed[^1] ^= 1;
		foreach ( var chunkSize in new[] { 1, 3, compressed.Length - 4, compressed.Length } )
			Assert.ThrowsException<InvalidDataException>( () => Png.Decode( File( compressed, chunkSize ) ), $"{chunkSize}-byte chunks" );
	}

	[TestMethod]
	public void CorruptDataThrows()
	{
		var compressed = Compress( Rows() );
		compressed[0] ^= 0x80;
		Assert.ThrowsException<InvalidDataException>( () => Png.Decode( File( compressed, 4 ) ) );
	}

	/// <summary>A header bigger than the data is too little data; smaller, and the data past the image is ignored.</summary>
	[TestMethod]
	public void WrongSizeInHeader()
	{
		var compressed = Compress( Rows() );
		Assert.ThrowsException<InvalidDataException>( () => Png.Decode( File( compressed, 4, height: Height + 1 ) ) );

		var (_, height, rgba) = Png.Decode( File( compressed, 4, height: Height - 1 ) );
		Assert.AreEqual( Height - 1, height );
		CollectionAssert.AreEqual( Pixels( Rows() )[..(Width * 4 * (Height - 1))], rgba );
	}

	/// <summary>A header claiming more than its data could inflate to is refused before the image is allocated.</summary>
	[TestMethod]
	public void HugeHeaderThrows()
	{
		var compressed = Compress( Rows() );
		Assert.ThrowsException<InvalidDataException>( () => Png.Decode( File( compressed, 4, 20000, 20000 ) ) );
	}

	[TestMethod]
	public void DataBeforeHeaderThrows()
	{
		var file = File( Compress( Rows() ), 1 << 16 );
		var ihdr = file[8..33];
		var idat = file[33..^12];
		Assert.ThrowsException<InvalidDataException>( () => Png.Decode( [.. file[..8], .. idat, .. ihdr, .. file[^12..]] ) );
	}
}
