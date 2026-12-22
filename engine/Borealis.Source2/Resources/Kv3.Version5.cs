using Borealis.Source2.Compression;
using System.IO;

namespace Borealis.Source2.Resources;

public static partial class Kv3
{
	// V5 stores the string table and auxiliary typed arrays in one buffer. The second
	// contains object lengths, main values, types and the optional blob length table.
	static object ReadVersion5( ByteReader header, ReadOnlySpan<byte> body, Counts auxiliaryCounts,
		uint compression, int total, int totalPacked, int typeCount, int blobCount, int blobSize, int frameSize )
	{
		int auxiliarySize = Size( header, "auxiliary size" ), auxiliaryPacked = Size( header, "packed auxiliary size" );
		int mainSize = Size( header, "main size" ), mainPacked = Size( header, "packed main size" );
		var counts = new Counts( Size( header, "byte count" ), Size( header, "short count" ), Size( header, "int count" ), Size( header, "eight-byte count" ) );
		header.Skip( 4 );
		var objects = Size( header, "object count" );
		header.Skip( 8 );
		if ( (long)mainSize + auxiliarySize != total || objects > mainSize / 4 )
			throw new InvalidDataException( "Invalid KV3 v5 buffer sizes" );

		var auxiliaryData = ReadBuffer( ref body, compression, auxiliarySize, auxiliaryPacked );
		var mainData = ReadBuffer( ref body, compression, mainSize, mainPacked );
		var auxiliary = new Values( auxiliaryData, auxiliaryCounts, 0, Version5 );
		var values = new Values( mainData, counts, objects * 4, Version5 );
		if ( typeCount > mainSize - values.End ) throw new InvalidDataException( "KV3 type table exceeds main buffer" );
		var tableEnd = values.End + typeCount;
		var types = new ByteReader( mainData, values.End, tableEnd );
		var parser = new Parser( values, auxiliary, types, new ByteReader( mainData, 0, objects * 4 ) );

		if ( blobCount != 0 )
		{
			ReadOnlySpan<byte> blobs = body;
			if ( compression == 2 )
				blobs = ReadBuffer( ref body, compression, blobSize, totalPacked - auxiliaryPacked - mainPacked );
			parser.Blobs = Blobs( mainData, tableEnd, blobCount, compression, frameSize, blobs );
		}
		else if ( new ByteReader( mainData, tableEnd ).UInt() != 0xFFEEDD00 )
		{
			throw new InvalidDataException( "Invalid KV3 v5 trailer" );
		}

		return parser.Root();
	}

	static byte[] ReadBuffer( ref ReadOnlySpan<byte> body, uint compression, int size, int packed )
	{
		int length = compression == 0 ? size : packed;
		if ( (uint)length > body.Length ) throw new InvalidDataException( "Truncated KV3 buffer" );
		var source = body[..length];
		body = body[length..];
		return compression switch
		{
			0 => source.ToArray(),
			1 when size <= length * 255L + 64 => Lz4.Decompress( source, size ),
			2 => Zstd.Decompress( source, size ),
			_ => throw new InvalidDataException( $"Invalid KV3 compression {compression} or buffer size {size}" )
		};
	}
}
