using Borealis.Source2.Compression;
using System.Buffers.Binary;
using System.IO;

namespace Borealis.Source2.Resources;

/// <summary>
/// Reads binary KeyValues3 versions 0 through 5 from compiled resource <c>DATA</c> blocks. Objects decode to
/// <see cref="Dictionary{TKey,TValue}"/>, arrays to <c>object[]</c>, and blobs to <c>byte[]</c>.
/// </summary>
/// <remarks>
/// Blob lengths follow the types, before the <c>0xFFEEDD00</c> marker. For LZ4, the following ushort lengths
/// describe chunks of one stream, so matches can refer to earlier chunks.
/// </remarks>
public static partial class Kv3
{
	const uint Version0 = 0x03564B56;
	const uint Version1 = 0x4B563301;
	const uint Version2 = 0x4B563302;
	const uint Version3 = 0x4B563303;
	const uint Version4 = 0x4B563304;
	const uint Version5 = 0x4B563305;

	// The version 2 header, including its four-byte magic. The body is read from the original block.
	const int Version2HeaderBytes = 64;

	// Cap decompressed block allocations for untrusted content.
	const int MaxSize = 1 << 30;

	/// <summary>Limit nesting depth to bound parser stack usage.</summary>
	const int MaxDepth = 256;

	/// <summary>A header field that's a size or a count: from 0 to <see cref="MaxSize"/>.</summary>
	static int Size( ByteReader header, string name )
	{
		var value = header.UInt();
		if ( value > MaxSize ) throw new InvalidDataException( $"KV3 {name} {value} is out of range" );
		return (int)value;
	}

	internal static bool IsBinaryKv3( ReadOnlySpan<byte> block ) => block.Length >= 4
		&& BinaryPrimitives.ReadUInt32LittleEndian( block ) is Version0 or >= Version1 and <= Version5;

	/// <summary>Read a KV3 block's root value. A corrupt block throws <see cref="InvalidDataException"/>.</summary>
	public static object Read( ReadOnlySpan<byte> block )
	{
		if ( block.Length < 4 ) throw new InvalidDataException( "KV3 block is too short" );
		var magic = BinaryPrimitives.ReadUInt32LittleEndian( block );
		if ( magic == Version0 ) return ReadVersion0( block );
		if ( magic == Version1 ) return ReadVersion1( block );
		if ( magic is not (Version2 or Version3 or Version4 or Version5) ) throw new InvalidDataException( $"KV3 format {magic:X8} isn't supported" );

		var headerBytes = magic switch { Version5 => 120, Version4 => 72, _ => Version2HeaderBytes };
		if ( block.Length < headerBytes ) throw new InvalidDataException( "Truncated KV3 header" );
		var header = new ByteReader( block[4..headerBytes].ToArray() );
		header.Skip( 16 );
		var compression = header.UInt();
		header.UShort();
		var frameSize = (int)header.UShort();
		var byteCount = Size( header, "byte count" );
		var intCount = Size( header, "int count" );
		var eightCount = Size( header, "eight-byte count" );
		var stringsAndTypes = Size( header, "string and type size" );
		header.UShort();
		header.UShort();
		var size = Size( header, "size" );
		var packed = Size( header, "compressed size" );
		var blockCount = Size( header, "blob count" );
		var blockTotal = Size( header, "blob size" );
		var shortCount = magic >= Version4 ? Size( header, "two-byte count" ) : 0;
		if ( magic >= Version4 ) Size( header, "compressed blob size table" );
		if ( magic == Version5 )
			return ReadVersion5( header, block[headerBytes..], new( byteCount, shortCount, intCount, eightCount ),
				compression, size, packed, stringsAndTypes, blockCount, blockTotal, frameSize );

		var body = block[(4 + header.Position)..];
		byte[] data;
		ReadOnlySpan<byte> blobSource;
		switch ( compression )
		{
			case 0:
				if ( size > body.Length ) throw new InvalidDataException( $"KV3 data of {size} bytes runs past the block" );
				data = body[..size].ToArray();
				blobSource = body[size..];
				break;
			case 1:
				// LZ4 expands a byte to 255 at the most
				if ( packed > body.Length || size > packed * 255L + 64 ) throw new InvalidDataException( $"KV3 LZ4 data of {packed} bytes to {size}" );
				data = Lz4.Decompress( body[..packed], size );
				blobSource = body[packed..];
				break;
			case 2:
				// One frame for the main section and the blobs after it
				if ( packed > body.Length || (long)size + blockTotal > MaxSize ) throw new InvalidDataException( $"KV3 zstd data of {packed} bytes to {(long)size + blockTotal}" );
				var all = Zstd.Decompress( body[..packed], size + blockTotal );
				data = blockTotal == 0 ? all : all[..size];
				blobSource = all.AsSpan( size );
				break;
			default:
				throw new InvalidDataException( $"KV3 compression {compression}" );
		}

		var parser = new Parser( data, new( byteCount, shortCount, intCount, eightCount ), magic, stringsAndTypes );
		if ( blockCount > 0 ) parser.Blobs = Blobs( data, (long)parser.StringsStart + stringsAndTypes, blockCount, compression, frameSize, blobSource );
		return parser.Root();
	}

	/// <summary>
	/// Version 1 (<c>0x4B563301</c>), which older compiled models still have: the format's guid, the compression (0 none,
	/// 1 one LZ4 block), the byte, int and eight-byte counts, then the size of the data and the data, laid out as version
	/// 2's main section (strings and types after the eight-byte values, a 4-byte trailer after the types). No blobs.
	/// </summary>
	static object ReadVersion1( ReadOnlySpan<byte> block )
	{
		var header = new ByteReader( block[4..Math.Min( block.Length, 4 + 16 + 4 * 5 )].ToArray() );
		header.Skip( 16 );
		var compression = header.UInt();
		var byteCount = Size( header, "byte count" );
		var intCount = Size( header, "int count" );
		var eightCount = Size( header, "eight-byte count" );
		var size = Size( header, "size" );

		var body = block[(4 + header.Position)..];
		var data = compression switch
		{
			0 when size <= body.Length => body[..size].ToArray(),
			0 => throw new InvalidDataException( $"KV3 data of {size} bytes runs past the block" ),
			// LZ4 expands a byte to 255 at the most
			1 when size <= body.Length * 255L + 64 => Lz4.Decompress( body, size ),
			1 => throw new InvalidDataException( $"KV3 LZ4 data of {body.Length} bytes to {size}" ),
			_ => throw new InvalidDataException( $"KV3 compression {compression}" ),
		};

		return new Parser( data, new( byteCount, 0, intCount, eightCount ), Version1, null ).Root();
	}

	/// <summary>The binary blobs, from their lengths after the types and the data after the main section.</summary>
	static byte[][] Blobs( byte[] data, long lengthsStart, int count, uint compression, int frameSize, ReadOnlySpan<byte> source )
	{
		if ( lengthsStart > data.Length || count > (data.Length - lengthsStart) / 4 ) throw new InvalidDataException( $"KV3 has {count} blob lengths past its data" );
		var reader = new ByteReader( data, (int)lengthsStart );
		var lengths = new int[count];
		long total = 0;
		for ( int i = 0; i < count; i++ )
		{
			var length = reader.UInt();
			total += length;
			if ( total > MaxSize ) throw new InvalidDataException( $"KV3 blobs of {total} bytes" );
			lengths[i] = (int)length;
		}

		if ( reader.UInt() != 0xFFEEDD00 ) throw new InvalidDataException( "KV3 blob lengths aren't followed by their trailer" );

		// LZ4 frames can span several blobs and use earlier frames as their dictionary.
		if ( compression == 1 )
		{
			if ( total > source.Length * 255L + 64 ) throw new InvalidDataException( $"KV3 LZ4 blobs of {source.Length} bytes to {total}" );
			var output = new byte[total];
			var position = 0;
			while ( position < total )
			{
				var chunk = reader.UShort();
				if ( chunk > source.Length ) throw new InvalidDataException( "Truncated KV3 blob chunk" );
				var end = Math.Min( output.Length, position + frameSize );
				var written = Lz4.Decompress( source[..chunk], output.AsSpan( 0, end ), position );
				if ( written <= position ) throw new InvalidDataException( "Empty KV3 blob chunk" );
				source = source[chunk..];
				position = written;
			}

			// One blob is the whole output: hand it over rather than copy it
			if ( count == 1 ) return [output];
			source = output;
		}

		if ( total > source.Length ) throw new InvalidDataException( $"KV3 blobs of {total} bytes run past their {source.Length}" );
		var blobs = new byte[count][];
		for ( int i = 0; i < count; i++ )
		{
			blobs[i] = source[..lengths[i]].ToArray();
			source = source[lengths[i]..];
		}

		return blobs;
	}

	/// <summary>A member of an object, or null.</summary>
	public static object Get( this Dictionary<string, object> obj, string name ) => obj.TryGetValue( name, out var value ) ? value : null;
}
