using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Reads the flattened picture Photoshop keeps in its documents, in grey, palette or RGB and 8, 16 or 32 bits. Its first extra
/// channel is alpha.
/// </summary>
static class PsdReader
{
	public static ImageFile Read( byte[] data )
	{
		if ( data.Length < 26 || BinaryPrimitives.ReadUInt32BigEndian( data ) != 0x38425053 ) throw new InvalidDataException( "it isn't a Photoshop document" );
		var big = BinaryPrimitives.ReadUInt16BigEndian( data.AsSpan( 4 ) ) == 2;
		var channels = BinaryPrimitives.ReadUInt16BigEndian( data.AsSpan( 12 ) );
		var texels = ImageFile.CheckSize( BinaryPrimitives.ReadUInt32BigEndian( data.AsSpan( 18 ) ), BinaryPrimitives.ReadUInt32BigEndian( data.AsSpan( 14 ) ) );
		var height = BinaryPrimitives.ReadInt32BigEndian( data.AsSpan( 14 ) );
		var width = BinaryPrimitives.ReadInt32BigEndian( data.AsSpan( 18 ) );
		var bits = BinaryPrimitives.ReadUInt16BigEndian( data.AsSpan( 22 ) );
		var mode = BinaryPrimitives.ReadUInt16BigEndian( data.AsSpan( 24 ) );
		if ( bits is not (8 or 16 or 32) || mode is not (1 or 2 or 3) || mode == 2 && bits != 8 )
			throw new InvalidDataException( $"only grey, palette and RGB documents of 8, 16 or 32 bits can be read (this is mode {mode} with {bits} bits)" );

		var colors = mode == 3 ? 3 : 1;
		if ( channels < colors ) throw new InvalidDataException( "it has too few channels" );

		// The palette, then image resources and layers, which the flattened picture comes after
		var at = 26L;
		var palette = data.AsSpan( 30, (int)Math.Min( BinaryPrimitives.ReadUInt32BigEndian( data.AsSpan( 26 ) ), data.Length - 30 ) );
		if ( mode == 2 && palette.Length < 768 ) throw new InvalidDataException( "it has no palette" );
		for ( var section = 0; section < 3; section++ )
		{
			var wide = big && section == 2;
			at += wide ? 8 + (long)Math.Min( BinaryPrimitives.ReadUInt64BigEndian( data.AsSpan( checked((int)at) ) ), int.MaxValue )
				: 4 + BinaryPrimitives.ReadUInt32BigEndian( data.AsSpan( checked((int)at) ) );
		}

		var position = checked((int)at);
		var compression = BinaryPrimitives.ReadUInt16BigEndian( data.AsSpan( position ) );
		position += 2;
		if ( compression > 1 ) throw new InvalidDataException( $"unknown Photoshop compression {compression}" );

		var bytesPerRow = width * (bits / 8);
		var read = Math.Min( (int)channels, colors + 1 );
		var planes = new byte[read][];
		var lengths = position;
		if ( compression == 1 ) position += channels * height * (big ? 4 : 2);
		for ( var c = 0; c < read; c++ )
		{
			planes[c] = new byte[(long)texels * (bits / 8)];
			for ( var y = 0; y < height; y++ )
			{
				var row = planes[c].AsSpan( y * bytesPerRow, bytesPerRow );
				if ( compression == 0 )
				{
					data.AsSpan( position, bytesPerRow ).CopyTo( row );
					position += bytesPerRow;
					continue;
				}
				var entry = data.AsSpan( lengths + (c * height + y) * (big ? 4 : 2) );
				var length = big ? BinaryPrimitives.ReadInt32BigEndian( entry ) : BinaryPrimitives.ReadUInt16BigEndian( entry );
				Unpack( data.AsSpan( position, length ), row );
				position += length;
			}
		}

		byte[] At( int channel ) => planes[colors == 1 ? 0 : channel];
		var alpha = read > colors ? planes[colors] : null;

		if ( bits == 32 )
		{
			var image = new FloatImage( width, height );
			for ( var i = 0; i < texels; i++ )
			{
				for ( var c = 0; c < 3; c++ ) image[c][i] = BinaryPrimitives.ReadSingleBigEndian( At( c ).AsSpan( i * 4 ) );
				image[3][i] = alpha is null ? 1 : BinaryPrimitives.ReadSingleBigEndian( alpha.AsSpan( i * 4 ) );
			}
			return new ImageFile( image );
		}

		if ( bits == 16 )
		{
			var rgba = new ushort[texels * 4];
			for ( var i = 0; i < texels; i++ )
			{
				for ( var c = 0; c < 3; c++ ) rgba[i * 4 + c] = BinaryPrimitives.ReadUInt16BigEndian( At( c ).AsSpan( i * 2 ) );
				rgba[i * 4 + 3] = alpha is null ? (ushort)65535 : BinaryPrimitives.ReadUInt16BigEndian( alpha.AsSpan( i * 2 ) );
			}
			return new ImageFile( width, height, rgba );
		}

		var bytes = new byte[texels * 4];
		for ( var i = 0; i < texels; i++ )
		{
			for ( var c = 0; c < 3; c++ ) bytes[i * 4 + c] = mode == 2 ? palette[planes[0][i] + c * 256] : At( c )[i];
			bytes[i * 4 + 3] = alpha is null ? (byte)255 : alpha[i];
		}
		return new ImageFile( width, height, bytes );
	}

	/// <summary>Undoes PackBits: runs of one byte, and runs of bytes as they are.</summary>
	static void Unpack( ReadOnlySpan<byte> from, Span<byte> to )
	{
		while ( to.Length > 0 && from.Length > 1 )
		{
			var count = (sbyte)from[0];
			from = from[1..];
			if ( count == -128 ) continue;
			var length = Math.Min( count >= 0 ? count + 1 : 1 - count, to.Length );
			if ( count >= 0 )
			{
				from[..length].CopyTo( to );
				from = from[length..];
			}
			else
			{
				to[..length].Fill( from[0] );
				from = from[1..];
			}
			to = to[length..];
		}
		if ( to.Length > 0 ) throw new InvalidDataException( "it's cut short" );
	}
}
