using Borealis.Content;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Borealis.Source2.Compression;

/// <summary>
/// A PNG decoder to 8-bit RGBA: what a compiled texture of the <c>PNG_RGBA8888</c> format holds (an image file a game
/// ships, compiled as is). Every colour type and bit depth, palettes with transparency, and interlacing; 16-bit samples
/// keep their high byte. Ancillary chunks (gamma, colour profiles) are ignored, as the engine ignores them.
/// </summary>
internal static class Png
{
	static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

	/// <summary>Whether <paramref name="data"/> starts with a PNG signature.</summary>
	public static bool Is( ReadOnlySpan<byte> data ) => data.StartsWith( Signature );

	/// <summary>
	/// Bytes of the PNG at the start of <paramref name="data"/> up to the end of its <c>IEND</c> chunk; when that chunk
	/// isn't in <paramref name="data"/> yet, more than it holds (<see cref="int.MaxValue"/>), so a reader reads the rest.
	/// </summary>
	public static long Length( ReadOnlySpan<byte> data )
	{
		long position = Signature.Length;
		while ( position + 8 <= data.Length )
		{
			var length = BinaryPrimitives.ReadUInt32BigEndian( data[(int)position..] );
			var type = BinaryPrimitives.ReadUInt32BigEndian( data[(int)(position + 4)..] );
			position += 12 + length;
			if ( type == Iend ) return position;
		}

		return int.MaxValue;
	}

	const uint Ihdr = 0x49484452, Plte = 0x504C5445, Trns = 0x74524E53, Idat = 0x49444154, Iend = 0x49454E44;

	/// <summary>Decode the PNG in <paramref name="data"/>: its size, and its pixels as RGBA8, rows top first.</summary>
	public static (int Width, int Height, byte[] Rgba) Decode( ReadOnlySpan<byte> data ) => Decode( data, false, out _ );

	/// <summary>Decode into the texture streamer's pool. The caller owns the returned piece.</summary>
	internal static ContentBuffer DecodePooled( ReadOnlySpan<byte> data, int width, int height )
	{
		var decoded = Decode( data, true, out var pixels );
		if ( decoded.Width == width && decoded.Height == height ) return pixels;
		ContentBuffers.Return( pixels );
		throw new InvalidDataException( $"Texture's PNG is {decoded.Width}x{decoded.Height}, not {width}x{height}" );
	}

	static (int Width, int Height, byte[] Rgba) Decode( ReadOnlySpan<byte> data, bool pooled, out ContentBuffer pixels )
	{
		ContentBuffer filtered = default;
		pixels = default;
		try
		{
			return Decode( data, pooled, ref filtered, ref pixels );
		}
		catch
		{
			ContentBuffers.Return( pixels );
			throw;
		}
		finally
		{
			ContentBuffers.Return( filtered );
		}
	}

	static (int Width, int Height, byte[] Rgba) Decode( ReadOnlySpan<byte> data, bool pooled, ref ContentBuffer filtered, ref ContentBuffer pixels )
	{
		if ( !Is( data ) ) throw new InvalidDataException( "Not a PNG" );

		int width = 0, height = 0, depth = 0, colorType = 0, interlace = 0, bitsPerPixel = 0, expected = 0;
		byte[] palette = null, transparency = null;
		using var inflater = new ZLibDecoder();
		var status = OperationStatus.NeedMoreData;
		var inflated = 0;
		var position = Signature.Length;
		while ( true )
		{
			if ( position + 8 > data.Length ) throw new InvalidDataException( "PNG ends before IEND" );
			var length = (int)BinaryPrimitives.ReadUInt32BigEndian( data[position..] );
			var type = BinaryPrimitives.ReadUInt32BigEndian( data[(position + 4)..] );
			if ( length < 0 || position + 12L + length > data.Length ) throw new InvalidDataException( "PNG chunk runs past the end" );
			var body = data.Slice( position + 8, length );
			position += 12 + length;

			if ( type == Ihdr )
			{
				if ( width != 0 || length < 13 ) throw new InvalidDataException( "PNG header is malformed" );
				width = (int)BinaryPrimitives.ReadUInt32BigEndian( body );
				height = (int)BinaryPrimitives.ReadUInt32BigEndian( body[4..] );
				depth = body[8];
				colorType = body[9];
				interlace = body[12];

				var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException( $"PNG colour type {colorType}" ) };
				if ( width <= 0 || height <= 0 || depth is not (1 or 2 or 4 or 8 or 16) ) throw new InvalidDataException( $"PNG {width}x{height} at {depth} bits" );
				if ( (long)width * height * 4 > Array.MaxLength ) throw new InvalidDataException( $"PNG {width}x{height} is too large" );

				// Sized from the header, so a stream that inflates past it stops there. Deflate makes at most 1032 bytes of
				// each, so a header claiming more than the rest of the file can hold is refused before it's allocated.
				bitsPerPixel = channels * depth;
				var bytes = interlace == 0 ? FilteredBytes( width, height, bitsPerPixel ) : InterlacedBytes( width, height, bitsPerPixel );
				if ( bytes >= Array.MaxLength ) throw new InvalidDataException( $"PNG {width}x{height} is too large" );
				if ( bytes > (data.Length - position) * 1032L ) throw new InvalidDataException( "PNG data ends early" );
				expected = (int)bytes;

				// A spare byte, so the stream inflates on to its end and its checksum is checked even when that's in a later
				// chunk than the image's last byte; a stream holding more than the image stops at the spare
				filtered = ContentBuffers.Rent( expected + 1 );
			}
			else if ( type == Plte ) palette = body.ToArray();
			else if ( type == Trns ) transparency = body.ToArray();
			else if ( type == Idat )
			{
				if ( filtered.IsNull ) throw new InvalidDataException( "PNG data before its header" );
				if ( status == OperationStatus.NeedMoreData )
				{
					status = inflater.Decompress( body, filtered.Span.Slice( inflated, expected + 1 - inflated ), out _, out var written );
					inflated += written;
					if ( status == OperationStatus.InvalidData ) throw new InvalidDataException( "PNG data is corrupt" );
				}
			}
			else if ( type == Iend ) break;
		}

		if ( colorType == 3 && palette is null ) throw new InvalidDataException( "PNG palette image without a palette" );
		if ( status == OperationStatus.NeedMoreData || inflated < expected ) throw new InvalidDataException( "PNG data ends early" );

		// Every pixel is written, by one pass or another
		var size = width * height * 4;
		// Non-interlaced RGBA8 already has the upload layout apart from one filter byte per row.
		// Compact each row toward the start of the same piece as we undo its filter.
		var rows = filtered.Span[..expected];
		if ( pooled && interlace == 0 && colorType == 6 && depth == 8 )
		{
			pixels = filtered.WithLength( size );
			filtered = default;
		}
		else if ( pooled )
		{
			pixels = ContentBuffers.Rent( size );
		}

		var rgba = pixels.Array ?? GC.AllocateUninitializedArray<byte>( size );
		var image = new Image( width, colorType, depth, colorType == 3 ? PaletteColours( palette, transparency ) : null, transparency, rgba.AsSpan( pixels.Offset, size ) );
		if ( interlace == 0 )
		{
			image.Pass( rows, 0, 0, 1, 1, width, height, bitsPerPixel );
			return (width, height, rgba);
		}

		var offset = 0;
		for ( int pass = 0; pass < 7; pass++ )
		{
			var w = (width - StartX[pass] + StepX[pass] - 1) / StepX[pass];
			var h = (height - StartY[pass] + StepY[pass] - 1) / StepY[pass];
			if ( w <= 0 || h <= 0 ) continue;
			var bytes = (1 + (w * bitsPerPixel + 7) / 8) * h;
			if ( offset + bytes > expected ) throw new InvalidDataException( "PNG data ends early" );
			image.Pass( rows.Slice( offset, bytes ), StartX[pass], StartY[pass], StepX[pass], StepY[pass], w, h, bitsPerPixel );
			offset += bytes;
		}

		return (width, height, rgba);
	}

	// Adam7: seven reduced images one after another, each filtered on its own
	static ReadOnlySpan<int> StartX => [0, 4, 0, 2, 0, 1, 0];
	static ReadOnlySpan<int> StartY => [0, 0, 4, 0, 2, 0, 1];
	static ReadOnlySpan<int> StepX => [8, 8, 4, 4, 2, 2, 1];
	static ReadOnlySpan<int> StepY => [8, 8, 8, 4, 4, 2, 2];

	/// <summary>Filtered bytes of a (reduced) image: a filter byte and the packed samples per row.</summary>
	static long FilteredBytes( long width, long height, int bitsPerPixel ) => (1 + (width * bitsPerPixel + 7) / 8) * height;

	static long InterlacedBytes( int width, int height, int bitsPerPixel )
	{
		long total = 0;
		for ( int pass = 0; pass < 7; pass++ )
		{
			var w = (width - StartX[pass] + StepX[pass] - 1) / StepX[pass];
			var h = (height - StartY[pass] + StepY[pass] - 1) / StepY[pass];
			if ( w > 0 && h > 0 ) total += FilteredBytes( w, h, bitsPerPixel );
		}

		return total;
	}

	/// <summary>Every palette index's RGBA pixel: black past the palette's end, opaque past tRNS's.</summary>
	static uint[] PaletteColours( byte[] palette, byte[] transparency )
	{
		var colours = new uint[256];
		for ( int i = 0; i < 256; i++ )
		{
			uint colour = i * 3 + 2 < palette.Length ? Rgb( palette[i * 3], palette[i * 3 + 1], palette[i * 3 + 2] ) : 0;
			uint alpha = transparency is not null && i < transparency.Length ? transparency[i] : 255u;
			colours[i] = colour | alpha << 24;
		}

		return colours;
	}

	/// <summary>Red, green and blue as an RGBA pixel's little-endian uint, alpha zero.</summary>
	static uint Rgb( uint r, uint g, uint b ) => r | g << 8 | b << 16;

	/// <summary>Each of eight bytes added, without carries between them.</summary>
	static ulong AddBytes( ulong x, ulong y ) => ((x & 0x7F7F7F7F7F7F7F7F) + (y & 0x7F7F7F7F7F7F7F7F)) ^ ((x ^ y) & 0x8080808080808080);

	/// <summary>Each of eight bytes averaged, rounding down.</summary>
	static ulong AverageBytes( ulong x, ulong y ) => (x & y) + (((x ^ y) & 0xFEFEFEFEFEFEFEFE) >> 1);

	readonly ref struct Image( int width, int colorType, int depth, uint[] paletteColours, byte[] transparency, Span<byte> destination )
	{
		readonly Span<byte> rgba = destination;

		/// <summary>Unfilter a (reduced) image's rows and write its pixels at their places in the whole.</summary>
		public void Pass( Span<byte> data, int x0, int y0, int dx, int dy, int w, int h, int bitsPerPixel )
		{
			var stride = (w * bitsPerPixel + 7) / 8;
			var bpp = Math.Max( bitsPerPixel / 8, 1 );
			if ( data.Length < (stride + 1) * h ) throw new InvalidDataException( "PNG data ends early" );

			// RGBA8 rows that are whole rows of the image unfilter straight into it
			var direct = colorType == 6 && depth == 8 && dx == 1;

			ReadOnlySpan<byte> previous = default;
			for ( int y = 0; y < h; y++ )
			{
				var filter = data[y * (stride + 1)];
				var source = data.Slice( y * (stride + 1) + 1, stride );
				var o = ((y0 + y * dy) * width + x0) * 4;
				if ( direct )
				{
					var target = rgba.Slice( o, stride );
					if ( source.Overlaps( target ) )
					{
						source.CopyTo( target );
						source = target;
					}
					Unfilter( filter, source, target, previous, bpp );
					previous = target;
					continue;
				}

				Unfilter( filter, source, source, previous, bpp );
				previous = source;
				if ( dx == 1 && Expand( source, MemoryMarshal.Cast<byte, uint>( rgba.Slice( o, w * 4 ) ) ) ) continue;
				for ( int x = 0; x < w; x++, o += dx * 4 ) Pixel( source, x, rgba.Slice( o, 4 ) );
			}
		}

		/// <summary>
		/// Undo a row's filter from <paramref name="source"/> into <paramref name="row"/>, which may be the same bytes.
		/// <paramref name="previous"/> is the row above unfiltered, empty for the first.
		/// </summary>
		static void Unfilter( byte filter, ReadOnlySpan<byte> source, Span<byte> row, ReadOnlySpan<byte> previous, int bpp )
		{
			if ( filter > 4 ) throw new InvalidDataException( $"PNG filter {filter}" );
			if ( filter == 0 || (filter == 2 && previous.IsEmpty) )
			{
				source.CopyTo( row );
				return;
			}

			if ( filter == 2 )
			{
				Up( source, row, previous );
				return;
			}

			// Sub, Average and Paeth predict from the pixel to the left: a pixel at a time, its bytes at once. Above the first
			// row is zeros, where Paeth is Sub.
			if ( filter == 4 && !previous.IsEmpty )
			{
				Paeth( source, row, previous, bpp );
				return;
			}

			ulong left = 0;
			for ( int i = 0; i < row.Length; i += bpp )
			{
				var predictor = filter != 3 ? left : AverageBytes( left, previous.IsEmpty ? 0 : Load( previous, i, bpp ) );
				left = AddBytes( Load( source, i, bpp ), predictor );
				Store( row, i, bpp, left );
			}
		}

		static void Up( ReadOnlySpan<byte> source, Span<byte> row, ReadOnlySpan<byte> previous )
		{
			var i = 0;
			for ( ; i + Vector128<byte>.Count <= row.Length; i += Vector128<byte>.Count )
				(Vector128.Create( source[i..] ) + Vector128.Create( previous[i..] )).CopyTo( row[i..] );
			for ( ; i < row.Length; i++ ) row[i] = (byte)(source[i] + previous[i]);
		}

		/// <summary>A pixel of up to eight bytes at <paramref name="i"/>, little-endian.</summary>
		static ulong Load( ReadOnlySpan<byte> data, int i, int bpp )
		{
			if ( i + 8 <= data.Length ) return MemoryMarshal.Read<ulong>( data[i..] ) & (ulong.MaxValue >> (64 - bpp * 8));

			ulong pixel = 0;
			for ( int k = bpp - 1; k >= 0; k-- ) pixel = pixel << 8 | data[i + k];
			return pixel;
		}

		/// <summary>Write just a pixel's bytes: past them may be the source still to unfilter.</summary>
		static void Store( Span<byte> data, int i, int bpp, ulong pixel )
		{
			if ( bpp == 4 ) MemoryMarshal.Write( data[i..], (uint)pixel );
			else if ( bpp == 8 ) MemoryMarshal.Write( data[i..], pixel );
			else for ( int k = 0; k < bpp; k++, pixel >>= 8 ) data[i + k] = (byte)pixel;
		}

		/// <summary>
		/// Paeth: each byte predicted by left, above or above-left, whichever is nearest left + above - above-left. A pixel's
		/// bytes at once, widened to shorts.
		/// </summary>
		static void Paeth( ReadOnlySpan<byte> source, Span<byte> row, ReadOnlySpan<byte> previous, int bpp )
		{
			Vector128<short> a = default, c = default;
			for ( int i = 0; i < row.Length; i += bpp )
			{
				var b = Widen( Load( previous, i, bpp ) );
				var pa = Vector128.Abs( b - c );
				var pb = Vector128.Abs( a - c );
				var pc = Vector128.Abs( a + b - c - c );
				var predictor = Vector128.ConditionalSelect( Vector128.LessThanOrEqual( pa, pb ) & Vector128.LessThanOrEqual( pa, pc ), a,
					Vector128.ConditionalSelect( Vector128.LessThanOrEqual( pb, pc ), b, c ) );
				a = (Widen( Load( source, i, bpp ) ) + predictor) & Vector128.Create( (short)0xFF );
				Store( row, i, bpp, Vector128.Narrow( a.AsUInt16(), a.AsUInt16() ).AsUInt64().ToScalar() );
				c = b;
			}
		}

		static Vector128<short> Widen( ulong pixel ) => Vector128.WidenLower( Vector128.CreateScalar( pixel ).AsByte() ).AsInt16();

		/// <summary>A row of 8 or 16-bit samples into whole pixels; false for what <see cref="Pixel"/> does one at a time.</summary>
		bool Expand( ReadOnlySpan<byte> row, Span<uint> pixels )
		{
			if ( depth == 16 ) return Expand16( row, pixels );
			if ( depth != 8 ) return false;

			switch ( colorType )
			{
				case 0 when transparency is null:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = row[x] * 0x010101u | 0xFF000000;
					return true;

				case 2 when transparency is null:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = Rgb( row[x * 3], row[x * 3 + 1], row[x * 3 + 2] ) | 0xFF000000;
					return true;

				case 3:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = paletteColours[row[x]];
					return true;

				case 4:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = row[x * 2] * 0x010101u | (uint)row[x * 2 + 1] << 24;
					return true;
			}

			return false;
		}

		/// <summary>16-bit samples keep their high byte, the first.</summary>
		bool Expand16( ReadOnlySpan<byte> row, Span<uint> pixels )
		{
			switch ( colorType )
			{
				case 0 when transparency is null:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = row[x * 2] * 0x010101u | 0xFF000000;
					return true;

				case 2 when transparency is null:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = Rgb( row[x * 6], row[x * 6 + 2], row[x * 6 + 4] ) | 0xFF000000;
					return true;

				case 4:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = row[x * 4] * 0x010101u | (uint)row[x * 4 + 2] << 24;
					return true;

				case 6:
					for ( int x = 0; x < pixels.Length; x++ ) pixels[x] = Rgb( row[x * 8], row[x * 8 + 2], row[x * 8 + 4] ) | (uint)row[x * 8 + 6] << 24;
					return true;
			}

			return false;
		}

		/// <summary>Sample <paramref name="index"/> of a row (a channel of a pixel), as 8 bits; palette and grey sub-byte samples raw.</summary>
		int Sample( ReadOnlySpan<byte> row, int index )
		{
			if ( depth == 8 ) return row[index];
			if ( depth == 16 ) return row[index * 2];
			var bit = index * depth;
			return (row[bit >> 3] >> (8 - depth - (bit & 7))) & ((1 << depth) - 1);
		}

		// Sub-byte greys spread over 0..255
		int Grey( int value ) => depth >= 8 ? value : value * 255 / ((1 << depth) - 1);

		void Pixel( ReadOnlySpan<byte> row, int x, Span<byte> into )
		{
			switch ( colorType )
			{
				case 0:
					{
						var g = Sample( row, x );
						into[0] = into[1] = into[2] = (byte)Grey( g );
						into[3] = (byte)(transparency is { Length: >= 2 } && Raw( row, x, 1 ) == BinaryPrimitives.ReadUInt16BigEndian( transparency ) ? 0 : 255);
						break;
					}
				case 2:
					into[0] = (byte)Sample( row, x * 3 );
					into[1] = (byte)Sample( row, x * 3 + 1 );
					into[2] = (byte)Sample( row, x * 3 + 2 );
					into[3] = (byte)(transparency is { Length: >= 6 } && Raw( row, x, 3 ) == Key( transparency ) ? 0 : 255);
					break;
				case 3:
					BinaryPrimitives.WriteUInt32LittleEndian( into, paletteColours[Sample( row, x )] );
					break;
				case 4:
					into[0] = into[1] = into[2] = (byte)Sample( row, x * 2 );
					into[3] = (byte)Sample( row, x * 2 + 1 );
					break;
				case 6:
					into[0] = (byte)Sample( row, x * 4 );
					into[1] = (byte)Sample( row, x * 4 + 1 );
					into[2] = (byte)Sample( row, x * 4 + 2 );
					into[3] = (byte)Sample( row, x * 4 + 3 );
					break;
			}
		}

		// A pixel's samples at full precision, packed, to compare with a tRNS colour key
		long Raw( ReadOnlySpan<byte> row, int x, int channels )
		{
			long key = 0;
			for ( int c = 0; c < channels; c++ )
			{
				var index = x * channels + c;
				var value = depth == 16 ? BinaryPrimitives.ReadUInt16BigEndian( row[(index * 2)..] ) : depth == 8 ? row[index] : Sample( row, index );
				key = (key << 16) | (long)value;
			}

			return key;
		}

		static long Key( ReadOnlySpan<byte> transparency )
			=> ((long)BinaryPrimitives.ReadUInt16BigEndian( transparency ) << 32) | ((long)BinaryPrimitives.ReadUInt16BigEndian( transparency[2..] ) << 16) | BinaryPrimitives.ReadUInt16BigEndian( transparency[4..] );
	}
}
