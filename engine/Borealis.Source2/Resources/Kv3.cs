using Borealis.Source2.Compression;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>
/// Reads binary KeyValues3 versions 1 and 2 from compiled resource <c>DATA</c> blocks. Objects decode to
/// <see cref="Dictionary{TKey,TValue}"/>, arrays to <c>object[]</c>, and blobs to <c>byte[]</c>.
/// </summary>
/// <remarks>
/// Blob lengths follow the types, before the <c>0xFFEEDD00</c> marker. For LZ4, the following ushort lengths
/// describe chunks of one stream, so matches can refer to earlier chunks.
/// </remarks>
public static class Kv3
{
	const uint Version1 = 0x4B563301;
	const uint Version2 = 0x4B563302;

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

	/// <summary>Read a KV3 block's root value. A corrupt block throws <see cref="InvalidDataException"/>.</summary>
	public static object Read( ReadOnlySpan<byte> block )
	{
		if ( block.Length < 4 ) throw new InvalidDataException( "KV3 block is too short" );
		var magic = BinaryPrimitives.ReadUInt32LittleEndian( block );
		if ( magic == Version1 ) return ReadVersion1( block );
		if ( magic != Version2 ) throw new InvalidDataException( $"KV3 format {magic:X8} isn't supported (only versions 1 and 2)" );

		var header = new ByteReader( block[4..Math.Min( block.Length, Version2HeaderBytes )].ToArray() );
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
				if ( all.Length < size ) throw new InvalidDataException( $"KV3 zstd data held {all.Length} bytes, expected {size}" );
				data = all[..size];
				blobSource = all.AsSpan( size );
				break;
			default:
				throw new InvalidDataException( $"KV3 compression {compression}" );
		}

		var parser = new Parser( data, byteCount, intCount, eightCount );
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

		return new Parser( data, byteCount, intCount, eightCount ).Root();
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

		var blobs = new byte[count][];
		var at = 0;
		if ( compression != 1 )
		{
			if ( total > source.Length ) throw new InvalidDataException( $"KV3 blobs of {total} bytes run past their {source.Length}" );
			for ( int i = 0; i < count; i++ )
			{
				blobs[i] = source.Slice( at, lengths[i] ).ToArray();
				at += lengths[i];
			}

			return blobs;
		}

		// LZ4: one stream, in chunks of up to a frame each; a chunk expands 255 times at the most
		if ( total > source.Length * 255L + 64 ) throw new InvalidDataException( $"KV3 LZ4 blobs of {source.Length} bytes to {total}" );
		var output = new byte[total];
		var position = 0;
		for ( int i = 0; i < count; i++ )
		{
			var end = position + lengths[i];
			while ( position < end )
			{
				var chunk = reader.UShort();
				if ( chunk > source.Length - at ) throw new InvalidDataException( $"KV3 blob chunk of {chunk} bytes runs past the blobs" );
				var written = Lz4.Decompress( source.Slice( at, chunk ), output.AsSpan( 0, Math.Min( end, position + Math.Max( frameSize, 1 ) ) ), position );
				at += chunk;
				if ( written <= position ) throw new InvalidDataException( "KV3 blob chunk decompressed to nothing" );
				position = written;
			}

			blobs[i] = output[(end - lengths[i])..end];
		}

		return blobs;
	}

	/// <summary>A member of an object, or null.</summary>
	public static object Get( this Dictionary<string, object> obj, string name ) => obj.TryGetValue( name, out var value ) ? value : null;

	/// <summary>
	/// Reads the values from their sections: bytes, ints, eight-byte values, strings, then the types. Every read is checked
	/// against its section, so a corrupt index or count throws <see cref="InvalidDataException"/>.
	/// </summary>
	sealed class Parser
	{
		readonly byte[] data;
		readonly int bytesStart, intsStart, eightsStart, typesStart;
		readonly int byteCount, intCount, eightCount;
		readonly string[] strings;
		int nextByte, nextInt, nextEight, nextType, nextBlob, depth;

		/// <summary>Where the strings start (the types follow them).</summary>
		public readonly int StringsStart;

		/// <summary>The binary blobs, in the order their values come.</summary>
		public byte[][] Blobs = [];

		public Parser( byte[] data, int byteCount, int intCount, int eightCount )
		{
			this.data = data;
			this.byteCount = byteCount;
			this.intCount = intCount;
			this.eightCount = eightCount;
			bytesStart = 0;
			long ints = (byteCount + 3L) & ~3L;
			long eights = (ints + intCount * 4L + 7) & ~7L;
			long stringsStart = eights + eightCount * 8L;
			if ( stringsStart > data.Length ) throw new InvalidDataException( $"KV3 sections of {stringsStart} bytes run past its {data.Length}" );
			intsStart = (int)ints;
			eightsStart = (int)eights;
			StringsStart = (int)stringsStart;

			// The first integer is the string count; each string takes a byte at least
			nextInt = 0;
			strings = new string[Count( data.Length - StringsStart )];
			var position = StringsStart;
			for ( int i = 0; i < strings.Length; i++ )
			{
				var end = Array.IndexOf( data, (byte)0, position );
				if ( end < 0 ) throw new InvalidDataException( $"KV3 string {i} isn't terminated" );
				strings[i] = Encoding.UTF8.GetString( data, position, end - position );
				position = end + 1;
			}

			typesStart = position;
		}

		int Int()
		{
			if ( nextInt >= intCount ) throw new InvalidDataException( $"KV3 reads int {nextInt} of {intCount}" );
			return BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( intsStart + 4 * nextInt++ ) );
		}

		/// <summary>An int that counts something, each taking at least a byte of the <paramref name="most"/> there are.</summary>
		int Count( int most )
		{
			var count = Int();
			if ( count < 0 || count > most ) throw new InvalidDataException( $"KV3 count {count} is out of range 0..{most}" );
			return count;
		}

		ReadOnlySpan<byte> Eight()
		{
			if ( nextEight >= eightCount ) throw new InvalidDataException( $"KV3 reads eight-byte value {nextEight} of {eightCount}" );
			return data.AsSpan( eightsStart + 8 * nextEight++, 8 );
		}

		byte Byte()
		{
			if ( nextByte >= byteCount ) throw new InvalidDataException( $"KV3 reads byte {nextByte} of {byteCount}" );
			return data[bytesStart + nextByte++];
		}

		byte Type()
		{
			if ( typesStart + nextType >= data.Length ) throw new InvalidDataException( "KV3 types run past its data" );
			var type = data[typesStart + nextType++];
			if ( (type & 0x80) != 0 ) nextType++;
			return (byte)(type & 0x7F);
		}

		string String( int index )
		{
			if ( index < 0 ) return "";
			if ( index >= strings.Length ) throw new InvalidDataException( $"KV3 string {index} of {strings.Length}" );
			return strings[index];
		}

		public object Root() => Value( Type() );

		object Value( byte type )
		{
			if ( type is 8 or 9 or 10 )
			{
				if ( ++depth > MaxDepth ) throw new InvalidDataException( $"KV3 values nested deeper than {MaxDepth}" );
				try
				{
					return Container( type );
				}
				finally
				{
					depth--;
				}
			}

			switch ( type )
			{
				case 1: return null;
				case 2: return Byte() != 0;
				case 3: return BinaryPrimitives.ReadInt64LittleEndian( Eight() );
				case 4: return BinaryPrimitives.ReadUInt64LittleEndian( Eight() );
				case 5: return BinaryPrimitives.ReadDoubleLittleEndian( Eight() );
				case 6: return String( Int() );
				case 7:
					if ( nextBlob >= Blobs.Length ) throw new InvalidDataException( "KV3 blob value without a blob" );
					return Blobs[nextBlob++];
				case 11: return Int();
				case 12: return (uint)Int();
				case 13: return true;
				case 14: return false;
				case 15: return 0L;
				case 16: return 1L;
				case 17: return 0.0;
				case 18: return 1.0;
				case 19: return BitConverter.Int32BitsToSingle( Int() );
				default: throw new InvalidDataException( $"KV3 value type {type} isn't supported" );
			}
		}

		// Arrays and objects: an array's members take a type each, an object's a name; a typed array's may take nothing at
		// all, so its count is held to the data's size
		object Container( byte type )
		{
			switch ( type )
			{
				case 8:
					var array = new object[Count( data.Length - typesStart )];
					for ( int i = 0; i < array.Length; i++ ) array[i] = Value( Type() );
					return array;
				case 9:
					var count = Count( intCount );
					var obj = new Dictionary<string, object>( count, StringComparer.Ordinal );
					for ( int i = 0; i < count; i++ )
					{
						var name = String( Int() );
						obj[name] = Value( Type() );
					}

					return obj;
				default:
					var typed = new object[Count( data.Length )];
					var elementType = Type();
					for ( int i = 0; i < typed.Length; i++ ) typed[i] = Value( elementType );
					return typed;
			}
		}
	}
}
