using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Editor.TerrainEditor;

/// <summary>
/// Heights read from and written to files other programs use: raw 8 or 16-bit samples, and images. The engine's image
/// loading keeps 8 bits a channel, which would step a terrain, so 16-bit PNGs are read and written here.
/// </summary>
public static class TerrainHeightFile
{
	static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

	/// <summary>
	/// Guess the size and depth of a square raw file. A length that's square both ways is 16-bit, unless the extension says 8.
	/// </summary>
	public static bool GuessRaw( long length, string extension, out int size, out int bits )
	{
		int wide = (int)Math.Sqrt( length / 2.0 ), narrow = (int)Math.Sqrt( length );
		bool is16 = length > 0 && (long)wide * wide * 2 == length;
		bool is8 = length > 0 && (long)narrow * narrow == length;
		if ( is8 && extension?.TrimStart( '.' ).Equals( "r8", StringComparison.OrdinalIgnoreCase ) == true ) is16 = false;

		(size, bits) = is16 ? (wide, 16) : is8 ? (narrow, 8) : (0, 16);
		return is16 || is8;
	}

	/// <summary>Read square raw heights. 8-bit samples spread over the whole range.</summary>
	public static ushort[] ReadRaw( ReadOnlySpan<byte> file, int size, int bits, bool bigEndian = false )
	{
		if ( bits is not (8 or 16) ) throw new ArgumentOutOfRangeException( nameof( bits ), "Raw heights are 8 or 16-bit." );
		if ( size < 1 || file.Length != (long)size * size * (bits / 8) )
			throw new InvalidDataException( $"The file is {file.Length:n0} bytes. {size}x{size} at {bits}-bit is {(long)size * size * (bits / 8):n0}." );

		var heights = new ushort[size * size];
		for ( int i = 0; i < heights.Length; i++ )
		{
			heights[i] = bits == 8 ? (ushort)(file[i] * 257)
				: bigEndian ? BinaryPrimitives.ReadUInt16BigEndian( file[(i * 2)..] )
				: BinaryPrimitives.ReadUInt16LittleEndian( file[(i * 2)..] );
		}

		return heights;
	}

	/// <summary>Write heights as raw 16-bit samples, low byte first.</summary>
	public static byte[] WriteRaw( ReadOnlySpan<ushort> heights )
	{
		var file = new byte[heights.Length * 2];
		for ( int i = 0; i < heights.Length; i++ ) BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( i * 2 ), heights[i] );
		return file;
	}

	/// <summary>
	/// Read an image's heights from its red channel. Null when it isn't an image. <paramref name="bits"/> is the precision it had.
	/// </summary>
	public static ushort[] ReadImage( byte[] file, out int width, out int height, out int bits )
	{
		if ( ReadPng16( file, out width, out height ) is { } deep )
		{
			bits = 16;
			return deep;
		}

		bits = 8;
		using var bitmap = Bitmap.CreateFromBytes( file );
		if ( bitmap is null ) return null;

		width = bitmap.Width;
		height = bitmap.Height;
		var pixels = bitmap.GetPixels32();
		var heights = new ushort[pixels.Length];
		for ( int i = 0; i < pixels.Length; i++ ) heights[i] = (ushort)(pixels[i].r * 257);
		return heights;
	}

	/// <summary>A 16-bit PNG's first channel. Null for anything else, including an interlaced one.</summary>
	static ushort[] ReadPng16( byte[] file, out int width, out int height )
	{
		width = height = 0;
		if ( file.Length < 33 || !file.AsSpan( 0, 8 ).SequenceEqual( PngSignature ) ) return null;

		// IHDR is always first: size, depth, colour type, compression, filter, interlace
		var header = file.AsSpan( 16, 13 );
		width = BinaryPrimitives.ReadInt32BigEndian( header );
		height = BinaryPrimitives.ReadInt32BigEndian( header[4..] );
		int channels = header[9] switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
		if ( header[8] != 16 || channels == 0 || header[12] != 0 || width < 1 || height < 1 ) return null;
		if ( (long)width * height > 16384L * 16384 ) throw new InvalidDataException( $"The image is too big: {width}x{height}." );

		using var packed = new MemoryStream();
		for ( int at = 8; at + 12 <= file.Length; )
		{
			int length = BinaryPrimitives.ReadInt32BigEndian( file.AsSpan( at ) );
			if ( length < 0 || length > file.Length - at - 12 ) throw new InvalidDataException( "The PNG is cut short." );
			if ( file.AsSpan( at + 4, 4 ).SequenceEqual( "IDAT"u8 ) ) packed.Write( file, at + 8, length );
			at += length + 12;
		}

		packed.Position = 0;
		using var inflater = new ZLibStream( packed, CompressionMode.Decompress );

		int pixel = channels * 2, stride = width * pixel;
		byte[] row = new byte[stride], above = new byte[stride];
		var heights = new ushort[width * height];

		for ( int y = 0; y < height; y++ )
		{
			int filter = inflater.ReadByte();
			if ( filter < 0 || inflater.ReadAtLeast( row, stride, throwOnEndOfStream: false ) < stride ) throw new InvalidDataException( "The PNG is cut short." );

			for ( int i = 0; i < stride; i++ )
			{
				int left = i >= pixel ? row[i - pixel] : 0;
				int up = above[i];
				int corner = i >= pixel ? above[i - pixel] : 0;
				row[i] += (byte)(filter switch
				{
					0 => 0,
					1 => left,
					2 => up,
					3 => (left + up) / 2,
					4 => Paeth( left, up, corner ),
					_ => throw new InvalidDataException( "The PNG has an unknown filter." )
				});
			}

			for ( int x = 0; x < width; x++ ) heights[y * width + x] = BinaryPrimitives.ReadUInt16BigEndian( row.AsSpan( x * pixel ) );
			(row, above) = (above, row);
		}

		return heights;
	}

	static int Paeth( int left, int up, int corner )
	{
		int guess = left + up - corner;
		int toLeft = Math.Abs( guess - left ), toUp = Math.Abs( guess - up ), toCorner = Math.Abs( guess - corner );
		return toLeft <= toUp && toLeft <= toCorner ? left : toUp <= toCorner ? up : corner;
	}

	/// <summary>Write heights as a 16-bit greyscale PNG.</summary>
	public static byte[] WritePng( ReadOnlySpan<ushort> heights, int size )
	{
		if ( heights.Length != (long)size * size ) throw new ArgumentException( $"There are {heights.Length} heights, not {size}x{size}." );

		using var packed = new MemoryStream();
		using ( var deflater = new ZLibStream( packed, CompressionLevel.Fastest, leaveOpen: true ) )
		{
			// Each byte less the one above: neighbouring rows are nearly the same, so it packs far smaller than the heights
			byte[] row = new byte[size * 2], above = new byte[size * 2], line = new byte[size * 2 + 1];
			line[0] = 2;
			for ( int y = 0; y < size; y++ )
			{
				for ( int x = 0; x < size; x++ ) BinaryPrimitives.WriteUInt16BigEndian( row.AsSpan( x * 2 ), heights[y * size + x] );
				for ( int i = 0; i < row.Length; i++ ) line[i + 1] = (byte)(row[i] - above[i]);
				deflater.Write( line );
				(row, above) = (above, row);
			}
		}

		var header = new byte[13];
		BinaryPrimitives.WriteInt32BigEndian( header, size );
		BinaryPrimitives.WriteInt32BigEndian( header.AsSpan( 4 ), size );
		header[8] = 16;

		using var file = new MemoryStream();
		file.Write( PngSignature );
		WriteChunk( file, "IHDR", header );
		WriteChunk( file, "IDAT", packed.ToArray() );
		WriteChunk( file, "IEND", [] );
		return file.ToArray();
	}

	static void WriteChunk( Stream file, string type, byte[] data )
	{
		var typed = new byte[data.Length + 4];
		Encoding.ASCII.GetBytes( type, typed );
		data.CopyTo( typed, 4 );

		Span<byte> number = stackalloc byte[4];
		BinaryPrimitives.WriteInt32BigEndian( number, data.Length );
		file.Write( number );
		file.Write( typed );
		BinaryPrimitives.WriteUInt32BigEndian( number, Sandbox.Utility.Crc32.FromBytes( typed ) );
		file.Write( number );
	}
}
