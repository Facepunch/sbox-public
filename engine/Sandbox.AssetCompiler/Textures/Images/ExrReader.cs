using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Reads OpenEXR pictures: scan lines or tiles of half, float or integer channels, uncompressed or with run-length, ZIP, PIZ or
/// PXR24 compression.
/// </summary>
static class ExrReader
{
	enum Packing
	{
		None,
		RunLength,
		ZipLine,
		Zip,
		Piz,
		Pxr24,
	}

	enum Sample
	{
		Integer,
		Half,
		Float,
	}

	/// <param name="Target">Which of the picture's channels it becomes, or -1.</param>
	readonly record struct Channel( string Name, Sample Sample, int Target )
	{
		public int Bytes => Sample == Sample.Half ? 2 : 4;
	}

	public static FloatImage Read( byte[] data )
	{
		if ( data.Length < 8 || BinaryPrimitives.ReadInt32LittleEndian( data ) != 20000630 ) throw new InvalidDataException( "it isn't an OpenEXR file" );
		var version = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( 4 ) );
		if ( (version & 0x1800) != 0 ) throw new InvalidDataException( "OpenEXR files with several parts or deep data can't be read" );
		var tiled = (version & 0x200) != 0;

		var at = 8;
		var channels = new List<Channel>();
		var packing = 0;
		int left = 0, top = 0, right = -1, bottom = -1, tileWidth = 0, tileHeight = 0;
		while ( true )
		{
			var name = Text( data, ref at );
			if ( name.Length == 0 ) break;
			var type = Text( data, ref at );
			var size = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( at ) );
			var value = data.AsSpan( at + 4, size );
			at += 4 + size;
			switch ( name )
			{
				case "channels" when type == "chlist":
					ReadChannels( value.ToArray(), channels );
					break;
				case "compression":
					packing = value[0];
					break;
				case "dataWindow":
					left = BinaryPrimitives.ReadInt32LittleEndian( value );
					top = BinaryPrimitives.ReadInt32LittleEndian( value[4..] );
					right = BinaryPrimitives.ReadInt32LittleEndian( value[8..] );
					bottom = BinaryPrimitives.ReadInt32LittleEndian( value[12..] );
					break;
				case "tiles":
					tileWidth = BinaryPrimitives.ReadInt32LittleEndian( value );
					tileHeight = BinaryPrimitives.ReadInt32LittleEndian( value[4..] );
					break;
			}
		}

		if ( packing > (int)Packing.Pxr24 ) throw new InvalidDataException( $"its compression ({(packing < 8 ? "B44" : "DWA")}) can't be read, save it with ZIP or PIZ" );
		for ( var c = 0; c < 3; c++ )
		{
			if ( !channels.Any( x => x.Target == c ) ) throw new InvalidDataException( $"it has no {"RGB"[c]} channel (it has {string.Join( ", ", channels.Select( x => x.Name ) )})" );
		}
		ImageFile.CheckSize( (long)right - left + 1, (long)bottom - top + 1 );
		var width = right - left + 1;
		var height = bottom - top + 1;
		if ( tiled )
		{
			if ( tileWidth <= 0 || tileHeight <= 0 ) throw new InvalidDataException( "its tiles have no size" );
			tileWidth = Math.Min( tileWidth, width );
			tileHeight = Math.Min( tileHeight, height );
		}
		else
		{
			tileWidth = width;
			tileHeight = (Packing)packing switch { Packing.Zip or Packing.Pxr24 => 16, Packing.Piz => 32, _ => 1 };
		}

		var image = new FloatImage( width, height, 1, channels.Any( x => x.Target == 3 ) ? Channels.All : Channels.Color );
		if ( !image.Has( 3 ) ) image.Require( 3 );

		// The full size picture's blocks come first in the table, whatever smaller ones follow
		var across = (width + tileWidth - 1) / tileWidth;
		var down = (height + tileHeight - 1) / tileHeight;
		var table = at;
		if ( data.Length - table < (long)across * down * 8 ) throw new InvalidDataException( "it's cut short" );

		// Blocks are read at the same time, so two of the same place would leave parts of each
		var taken = new int[across * down];
		Exception failure = null;
		Parallel.For( 0, across * down, ( i, loop ) =>
		{
			try
			{
				var offset = checked((int)BinaryPrimitives.ReadUInt64LittleEndian( data.AsSpan( table + i * 8 ) ));
				var block = data.AsSpan( offset );
				int x = 0, y;
				if ( tiled )
				{
					x = checked(BinaryPrimitives.ReadInt32LittleEndian( block ) * tileWidth);
					y = checked(BinaryPrimitives.ReadInt32LittleEndian( block[4..] ) * tileHeight);
					block = block[16..];
				}
				else
				{
					y = BinaryPrimitives.ReadInt32LittleEndian( block ) - top;
					block = block[4..];
				}
				var size = BinaryPrimitives.ReadInt32LittleEndian( block );
				if ( x < 0 || y < 0 || x >= width || y >= height ) throw new InvalidDataException( "a block is outside the picture" );
				if ( y % tileHeight != 0 || Interlocked.Exchange( ref taken[y / tileHeight * across + x / tileWidth], 1 ) != 0 ) throw new InvalidDataException( "its blocks overlap" );
				ReadBlock( block.Slice( 4, size ).ToArray(), (Packing)packing, channels, image, x, y, Math.Min( tileWidth, width - x ), Math.Min( tileHeight, height - y ) );
			}
			catch ( Exception e )
			{
				failure = e;
				loop.Stop();
			}
		} );
		if ( failure is not null ) throw new InvalidDataException( failure.Message );
		return image;
	}

	static string Text( byte[] data, ref int at )
	{
		var end = Array.IndexOf( data, (byte)0, at );
		if ( end < 0 ) throw new InvalidDataException( "it's cut short" );
		var text = Encoding.ASCII.GetString( data, at, end - at );
		at = end + 1;
		return text;
	}

	static void ReadChannels( byte[] value, List<Channel> channels )
	{
		for ( var at = 0; ; at += 16 )
		{
			var name = Text( value, ref at );
			if ( name.Length == 0 ) break;
			var sample = BinaryPrimitives.ReadInt32LittleEndian( value.AsSpan( at ) );
			if ( sample is < 0 or > 2 ) throw new InvalidDataException( $"channel {name} has an unknown type" );
			if ( BinaryPrimitives.ReadInt32LittleEndian( value.AsSpan( at + 8 ) ) != 1 || BinaryPrimitives.ReadInt32LittleEndian( value.AsSpan( at + 12 ) ) != 1 )
				throw new InvalidDataException( $"channel {name} is smaller than the picture" );
			channels.Add( new( name, (Sample)sample, name switch { "R" => 0, "G" => 1, "B" => 2, "A" => 3, _ => -1 } ) );
		}
	}

	static void ReadBlock( byte[] packed, Packing packing, List<Channel> channels, FloatImage image, int left, int top, int width, int height )
	{
		var length = checked(channels.Sum( x => x.Bytes ) * width * height);
		var block = packed.Length >= length ? packed : packing switch
		{
			Packing.None => throw new InvalidDataException( "it's cut short" ),
			Packing.RunLength => Reorder( RunLength( packed, length ) ),
			Packing.ZipLine or Packing.Zip => Reorder( Inflate( packed, length ) ),
			Packing.Piz => ExrPiz.Unpack( packed, channels.ConvertAll( x => x.Bytes / 2 ), width, height, length ),
			_ => Pxr24( packed, channels, width, height, length ),
		};

		var at = 0;
		for ( var y = 0; y < height; y++ )
		{
			foreach ( var channel in channels )
			{
				var row = block.AsSpan( at, width * channel.Bytes );
				at += row.Length;
				if ( channel.Target < 0 ) continue;
				var target = image.Row( channel.Target, top + y ).Slice( left, width );
				for ( var x = 0; x < width; x++ )
				{
					target[x] = channel.Sample switch
					{
						Sample.Half => (float)BinaryPrimitives.ReadHalfLittleEndian( row[(x * 2)..] ),
						Sample.Float => BinaryPrimitives.ReadSingleLittleEndian( row[(x * 4)..] ),
						_ => BinaryPrimitives.ReadUInt32LittleEndian( row[(x * 4)..] ),
					};
				}
			}
		}
	}

	static byte[] Inflate( byte[] packed, int length )
	{
		var result = new byte[length];
		using var stream = new ZLibStream( new MemoryStream( packed ), CompressionMode.Decompress );
		stream.ReadExactly( result );
		return result;
	}

	static byte[] RunLength( ReadOnlySpan<byte> packed, int length )
	{
		var result = new byte[length];
		var target = result.AsSpan();
		while ( target.Length > 0 )
		{
			var count = (int)(sbyte)packed[0];
			packed = packed[1..];
			if ( count < 0 )
			{
				packed[..-count].CopyTo( target );
				target = target[-count..];
				packed = packed[-count..];
			}
			else
			{
				target[..(count + 1)].Fill( packed[0] );
				target = target[(count + 1)..];
				packed = packed[1..];
			}
		}
		return result;
	}

	/// <summary>Bytes are stored as differences, low bytes first and then high ones.</summary>
	static byte[] Reorder( byte[] bytes )
	{
		for ( var i = 1; i < bytes.Length; i++ ) bytes[i] = (byte)(bytes[i] + bytes[i - 1] - 128);
		var result = new byte[bytes.Length];
		var half = (bytes.Length + 1) / 2;
		for ( var i = 0; i < bytes.Length; i++ ) result[i] = bytes[(i & 1) == 0 ? i / 2 : half + i / 2];
		return result;
	}

	/// <summary>Floats lose their low byte. Each byte of a row's samples is stored on its own, high ones first.</summary>
	static byte[] Pxr24( byte[] packed, List<Channel> channels, int width, int height, int length )
	{
		var planes = Inflate( packed, channels.Sum( x => x.Sample switch { Sample.Half => 2, Sample.Float => 3, _ => 4 } ) * width * height );
		var result = new byte[length];
		int from = 0, to = 0;
		for ( var y = 0; y < height; y++ )
		{
			foreach ( var channel in channels )
			{
				var stored = channel.Sample switch { Sample.Half => 2, Sample.Float => 3, _ => 4 };
				var value = 0u;
				for ( var x = 0; x < width; x++, to += channel.Bytes )
				{
					var step = 0u;
					for ( var b = 0; b < stored; b++ ) step = step << 8 | planes[from + b * width + x];
					value += channel.Sample == Sample.Float ? step << 8 : step;
					if ( channel.Sample == Sample.Half ) BinaryPrimitives.WriteUInt16LittleEndian( result.AsSpan( to ), (ushort)value );
					else BinaryPrimitives.WriteUInt32LittleEndian( result.AsSpan( to ), value );
				}
				from += stored * width;
			}
		}
		return result;
	}
}
