using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Reads Targa pictures: grey, palette and true color, plain or run-length coded.</summary>
static class TgaReader
{
	const int HeaderSize = 18;

	public static ImageFile Read( ReadOnlySpan<byte> data )
	{
		if ( data.Length < HeaderSize ) throw new InvalidDataException( "it's cut short" );

		var type = data[2];
		var paletteStart = BinaryPrimitives.ReadUInt16LittleEndian( data[3..] );
		var paletteLength = BinaryPrimitives.ReadUInt16LittleEndian( data[5..] );
		var paletteBits = data[7];
		var width = BinaryPrimitives.ReadUInt16LittleEndian( data[12..] );
		var height = BinaryPrimitives.ReadUInt16LittleEndian( data[14..] );
		var bits = data[16];
		var descriptor = data[17];

		var compressed = type is 9 or 10 or 11;
		var kind = type & 7;
		if ( type is not (1 or 2 or 3 or 9 or 10 or 11) ) throw new InvalidDataException( $"unknown Targa type {type}" );
		var known = kind switch
		{
			1 => bits == 8 && paletteBits is 15 or 16 or 24 or 32,
			2 => bits is 15 or 16 or 24 or 32,
			_ => bits is 8 or 16,
		};
		if ( !known ) throw new InvalidDataException( $"unknown Targa layout, type {type} with {bits} bits" );

		var texels = ImageFile.CheckSize( width, height );
		var at = HeaderSize + data[0];
		var palette = default( ReadOnlySpan<byte> );
		var paletteStep = (paletteBits + 7) / 8;
		if ( data[1] == 1 )
		{
			palette = Slice( data, at, paletteLength * paletteStep );
			at += palette.Length;
		}
		else if ( kind == 1 )
		{
			throw new InvalidDataException( "it has no palette" );
		}
		if ( at > data.Length ) throw new InvalidDataException( "it's cut short" );

		var step = (bits + 7) / 8;
		var source = data[at..];
		if ( compressed ) source = Unpack( source, texels, step );
		else if ( source.Length < (long)texels * step ) throw new InvalidDataException( "it's cut short" );

		// Rows are stored from the bottom, and texels from the left, unless it says otherwise
		var fromTop = (descriptor & 0x20) != 0;
		var fromRight = (descriptor & 0x10) != 0;
		var rgba = new byte[texels * 4];
		for ( var y = 0; y < height; y++ )
		{
			var row = source.Slice( y * width * step, width * step );
			var target = rgba.AsSpan( (fromTop ? y : height - 1 - y) * width * 4, width * 4 );
			for ( var x = 0; x < width; x++ )
			{
				var texel = row.Slice( x * step, step );
				var to = target.Slice( (fromRight ? width - 1 - x : x) * 4, 4 );
				if ( kind == 3 )
				{
					to[0] = to[1] = to[2] = texel[0];
					to[3] = step == 2 ? texel[1] : (byte)255;
				}
				else if ( kind == 1 )
				{
					var entry = texel[0] - paletteStart;
					if ( entry < 0 || entry >= paletteLength ) throw new InvalidDataException( $"it uses color {texel[0]}, which its palette doesn't have" );
					Color( palette.Slice( entry * paletteStep, paletteStep ), to );
				}
				else
				{
					Color( texel, to );
				}
			}
		}
		return new ImageFile( width, height, rgba ) { HasExactCurve = true };
	}

	static void Color( ReadOnlySpan<byte> from, Span<byte> to )
	{
		if ( from.Length == 2 )
		{
			var packed = BinaryPrimitives.ReadUInt16LittleEndian( from );
			to[0] = Expand( packed >> 10 );
			to[1] = Expand( packed >> 5 );
			to[2] = Expand( packed );
			to[3] = 255;
			return;
		}
		(to[0], to[1], to[2]) = (from[2], from[1], from[0]);
		to[3] = from.Length == 4 ? from[3] : (byte)255;
	}

	static byte Expand( int value ) => (byte)(((value & 31) << 3) | ((value & 31) >> 2));

	/// <summary>Undoes run-length coding. A picture that ends early is black from there.</summary>
	static byte[] Unpack( ReadOnlySpan<byte> source, int texels, int step )
	{
		var result = new byte[(long)texels * step];
		var target = result.AsSpan();
		while ( target.Length > 0 && source.Length > step )
		{
			var count = ((source[0] & 127) + 1) * step;
			var repeated = source[0] >= 128;
			source = source[1..];
			var room = Math.Min( count, target.Length );
			if ( repeated )
			{
				for ( var i = 0; i < room; i += step ) source[..step].CopyTo( target[i..] );
				source = source[step..];
			}
			else
			{
				room = Math.Min( room, source.Length );
				source[..room].CopyTo( target );
				source = source[Math.Min( count, source.Length )..];
			}
			target = target[room..];
		}
		return result;
	}

	static ReadOnlySpan<byte> Slice( ReadOnlySpan<byte> data, int at, int length ) =>
		at + length <= data.Length ? data.Slice( at, length ) : throw new InvalidDataException( "it's cut short" );
}
