using System.IO;

namespace Borealis.Source2.Compression;

/// <summary>
/// An LZ4 block decoder (the raw block format, no frame), which KV3 resources and some textures use. Its input is untrusted:
/// a block that reads or writes past its ends throws <see cref="InvalidDataException"/>.
/// </summary>
public static class Lz4
{
	/// <summary>
	/// Decompress one block to exactly <paramref name="size"/> bytes.
	/// </summary>
	public static byte[] Decompress( ReadOnlySpan<byte> source, int size )
	{
		if ( size < 0 ) throw new InvalidDataException( $"LZ4 block of {size} bytes" );
		var output = new byte[size];
		var written = Decompress( source, output );
		if ( written != size ) throw new InvalidDataException( $"LZ4 block held {written} bytes, expected {size}" );
		return output;
	}

	/// <summary>
	/// Decompress one block into <paramref name="output"/>; returns the bytes written.
	/// </summary>
	public static int Decompress( ReadOnlySpan<byte> source, Span<byte> output ) => Decompress( source, output, 0 );

	/// <summary>
	/// Decompress one block of a stream into <paramref name="output"/> from <paramref name="start"/>, its matches reaching
	/// back into the blocks before it (<c>LZ4_decompress_safe_continue</c>); returns where it ended.
	/// </summary>
	public static int Decompress( ReadOnlySpan<byte> source, Span<byte> output, int start )
	{
		if ( start < 0 || start > output.Length ) throw new InvalidDataException( $"LZ4 block starting at {start} of {output.Length}" );

		var input = 0;
		var position = start;
		while ( input < source.Length )
		{
			var token = source[input++];

			var literals = Length( source, ref input, token >> 4 );
			if ( literals > source.Length - input || literals > output.Length - position ) throw new InvalidDataException( $"LZ4 literals of {literals} at {position} run past the block" );
			source.Slice( input, literals ).CopyTo( output[position..] );
			input += literals;
			position += literals;

			// The last sequence has literals only
			if ( input >= source.Length ) break;

			if ( input + 2 > source.Length ) throw new InvalidDataException( "LZ4 match offset runs past the block" );
			var offset = source[input] | source[input + 1] << 8;
			input += 2;
			if ( offset == 0 || offset > position ) throw new InvalidDataException( $"LZ4 match offset {offset} at {position}" );

			var length = Length( source, ref input, token & 15 );
			if ( length > output.Length - position - 4 ) throw new InvalidDataException( $"LZ4 match of {length + 4} at {position} runs past the output" );
			length += 4;
			var from = position - offset;
			if ( offset >= length )
			{
				output.Slice( from, length ).CopyTo( output[position..] );
				position += length;
			}
			else
			{
				for ( int i = 0; i < length; i++ ) output[position++] = output[from++];
			}
		}

		return position;
	}

	/// <summary>A literal or match length: the token's four bits, and while they're all set, bytes added on until one isn't 255.</summary>
	static int Length( ReadOnlySpan<byte> source, ref int input, int length )
	{
		if ( length != 15 ) return length;

		byte b;
		do
		{
			if ( input >= source.Length ) throw new InvalidDataException( "LZ4 length runs past the block" );
			b = source[input++];
			length += b;
			if ( length > int.MaxValue - 255 ) throw new InvalidDataException( "LZ4 length is out of range" );
		}
		while ( b == 255 );

		return length;
	}
}
