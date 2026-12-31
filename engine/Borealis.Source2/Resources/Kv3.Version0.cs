using Borealis.Source2.Compression;
using System.Buffers.Binary;
using System.IO;

namespace Borealis.Source2.Resources;

public static partial class Kv3
{
	static readonly Guid Binary = new( "1b860500-f7d8-40c1-ad82-75a48267e714" );
	static readonly Guid BinaryBlock = new( "95791a46-95bc-4f6c-a70b-05bca1b7dfd2" );
	static readonly Guid BinaryLz4 = new( "6847348a-63a1-4f5c-a197-53806fd9b119" );

	static object ReadVersion0( ReadOnlySpan<byte> block )
	{
		var stream = new ByteReader( UnpackVersion0( block ) );
		var result = new Parser( stream ).Root();
		if ( stream.UInt() != uint.MaxValue || stream.Remaining != 0 ) throw new InvalidDataException( "Invalid KV3 version 0 trailer" );
		return result;
	}

	/// <summary>What a version 0 file holds after its header, unpacked.</summary>
	internal static byte[] UnpackVersion0( ReadOnlySpan<byte> block )
	{
		if ( block.Length < 36 ) throw new InvalidDataException( "Truncated KV3 version 0 header" );
		var encoding = new Guid( block.Slice( 4, 16 ) );
		var source = block[36..];
		if ( encoding == Binary ) return source.ToArray();
		if ( encoding != BinaryBlock && encoding != BinaryLz4 ) throw new InvalidDataException( $"Unknown KV3 encoding {encoding}" );
		if ( source.Length < 4 ) throw new InvalidDataException( "Missing KV3 decompressed size" );
		var size = BinaryPrimitives.ReadUInt32LittleEndian( source );
		source = source[4..];
		bool stored = encoding == BinaryBlock && (size & 0x80000000) != 0;
		if ( stored ) size &= 0x7fffffff;
		if ( size > MaxSize ) throw new InvalidDataException( "KV3 decompressed size exceeds limit" );
		if ( stored ) return size == source.Length ? source.ToArray() : throw new InvalidDataException( "Incorrect KV3 stored block size" );
		if ( size > (long)source.Length * (encoding == BinaryBlock ? 9 : 256) ) throw new InvalidDataException( "Invalid KV3 compressed size" );

		var data = GC.AllocateUninitializedArray<byte>( (int)size );
		if ( encoding == BinaryBlock ) DecodeBlock( source, data );
		else if ( Lz4.Decompress( source, data ) != size ) throw new InvalidDataException( "Incorrect KV3 LZ4 output size" );
		return data;
	}

	// A mask describes sixteen literals or matches, least-significant bit first.
	static void DecodeBlock( ReadOnlySpan<byte> source, Span<byte> output )
	{
		int read = 0, written = 0;
		while ( written < output.Length )
		{
			if ( source.Length - read < 2 ) throw new InvalidDataException( "Truncated KV3 block mask" );
			int mask = BinaryPrimitives.ReadUInt16LittleEndian( source[read..] );
			read += 2;
			for ( int bit = 0; bit < 16 && written < output.Length; bit++, mask >>= 1 )
			{
				if ( (mask & 1) == 0 )
				{
					if ( read == source.Length ) throw new InvalidDataException( "Truncated KV3 block literal" );
					output[written++] = source[read++];
					continue;
				}

				if ( source.Length - read < 2 ) throw new InvalidDataException( "Truncated KV3 block match" );
				int match = BinaryPrimitives.ReadUInt16LittleEndian( source[read..] );
				read += 2;
				int distance = (match >> 4) + 1, length = (match & 15) + 3;
				if ( distance > written || length > output.Length - written ) throw new InvalidDataException( "Invalid KV3 block match" );
				for ( int i = 0; i < length; i++, written++ ) output[written] = output[written - distance];
			}
		}
	}
}
