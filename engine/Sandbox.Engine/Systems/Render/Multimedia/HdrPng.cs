using Sandbox.Utility;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Sandbox;

/// <summary>
/// Writes an HDR10 picture (Rec.2020, PQ) as a 16-bit PNG that says so in its cICP chunk. Viewers that don't know the chunk
/// show it washed out.
/// </summary>
internal static class HdrPng
{
	// Red, green and blue, 16 bits each
	const int PixelBytes = 6;

	/// <summary>Encode <paramref name="pixels"/>, RGBA halves holding PQ values. Alpha is left out.</summary>
	public static byte[] Encode( ReadOnlySpan<Half> pixels, int width, int height )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( width );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( height );
		if ( pixels.Length != (long)width * height * 4 ) throw new ArgumentException( $"{pixels.Length} values for {width}x{height}", nameof( pixels ) );

		var (brightest, average) = LightLevels( pixels );

		using var file = new MemoryStream();
		file.Write( [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A] );

		Span<byte> header = stackalloc byte[13];
		header.Clear();
		BinaryPrimitives.WriteInt32BigEndian( header, width );
		BinaryPrimitives.WriteInt32BigEndian( header[4..], height );
		header[8] = 16;
		header[9] = 2;
		WriteChunk( file, "IHDR", header );

		// Rec.2020 primaries, PQ, RGB, full range
		WriteChunk( file, "cICP", [9, 16, 0, 1] );

		// The brightest pixel and the average, for viewers that fit the picture to a dimmer display. In 0.0001 nits
		Span<byte> levels = stackalloc byte[8];
		BinaryPrimitives.WriteUInt32BigEndian( levels, (uint)(brightest * 10000) );
		BinaryPrimitives.WriteUInt32BigEndian( levels[4..], (uint)(average * 10000) );
		WriteChunk( file, "cLLI", levels );

		using ( var data = new MemoryStream() )
		{
			using ( var zlib = new ZLibStream( data, CompressionLevel.Optimal, leaveOpen: true ) ) WriteRows( zlib, pixels, width, height );
			WriteChunk( file, "IDAT", data.GetBuffer().AsSpan( 0, (int)data.Length ) );
		}

		WriteChunk( file, "IEND", [] );
		return file.ToArray();
	}

	static void WriteRows( Stream output, ReadOnlySpan<Half> pixels, int width, int height )
	{
		var stride = width * PixelBytes;
		var row = new byte[stride];
		var above = new byte[stride];
		var filtered = new byte[1 + stride];
		filtered[0] = 4;

		for ( var y = 0; y < height; y++ )
		{
			var source = pixels.Slice( y * width * 4, width * 4 );
			for ( var x = 0; x < width; x++ )
				for ( var c = 0; c < 3; c++ )
					BinaryPrimitives.WriteUInt16BigEndian( row.AsSpan( x * PixelBytes + c * 2 ), Quantize( source[x * 4 + c] ) );

			for ( var i = 0; i < stride; i++ )
			{
				var left = i < PixelBytes ? 0 : row[i - PixelBytes];
				var corner = i < PixelBytes ? 0 : above[i - PixelBytes];
				filtered[1 + i] = (byte)(row[i] - Paeth( left, above[i], corner ));
			}

			output.Write( filtered );
			(row, above) = (above, row);
		}
	}

	// 12 bits is finer than a step in PQ can be seen, and halves the file. NaN becomes 0
	static ushort Quantize( Half value )
	{
		var v = (float)value;
		var bits = v > 0 ? (int)(Math.Min( v, 1 ) * 4095 + 0.5f) : 0;
		return (ushort)(bits << 4 | bits >> 8);
	}

	static int Paeth( int left, int above, int corner )
	{
		var estimate = left + above - corner;
		int toLeft = Math.Abs( estimate - left ), toAbove = Math.Abs( estimate - above ), toCorner = Math.Abs( estimate - corner );
		return toLeft <= toAbove && toLeft <= toCorner ? left : toAbove <= toCorner ? above : corner;
	}

	// The brightest pixel and the average, each pixel taken by its brightest channel, in nits
	static (double Brightest, double Average) LightLevels( ReadOnlySpan<Half> pixels )
	{
		var counts = new int[4096];
		for ( var i = 0; i < pixels.Length; i += 4 )
			counts[Math.Max( Quantize( pixels[i] ), Math.Max( Quantize( pixels[i + 1] ), Quantize( pixels[i + 2] ) ) ) >> 4]++;

		double brightest = 0, sum = 0;
		for ( var i = 0; i < counts.Length; i++ )
		{
			if ( counts[i] == 0 ) continue;
			brightest = DecodePq( i / 4095.0 );
			sum += brightest * counts[i];
		}

		return (brightest, sum / (pixels.Length / 4));
	}

	// SMPTE ST 2084, to nits
	static double DecodePq( double value )
	{
		var y = Math.Pow( value, 1 / 78.84375 );
		return 10000 * Math.Pow( Math.Max( y - 0.8359375, 0 ) / (18.8515625 - 18.6875 * y), 1 / 0.1593017578125 );
	}

	static void WriteChunk( Stream file, string type, ReadOnlySpan<byte> body )
	{
		var chunk = new byte[12 + body.Length];
		BinaryPrimitives.WriteInt32BigEndian( chunk, body.Length );
		Encoding.ASCII.GetBytes( type, chunk.AsSpan( 4 ) );
		body.CopyTo( chunk.AsSpan( 8 ) );
		BinaryPrimitives.WriteUInt32BigEndian( chunk.AsSpan( 8 + body.Length ), Crc32.FromBytes( new ArraySegment<byte>( chunk, 4, 4 + body.Length ) ) );
		file.Write( chunk );
	}
}
