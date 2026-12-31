using System.Globalization;
using System.Text;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Reads Radiance pictures: three bytes of color that share an exponent, in linear light.</summary>
static class HdrReader
{
	public static FloatImage Read( byte[] data )
	{
		var at = 0;
		if ( !Line( data, ref at ).StartsWith( "#?" ) ) throw new InvalidDataException( "it isn't a Radiance file" );
		while ( Line( data, ref at ).Length > 0 ) { }

		var size = Line( data, ref at ).Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		if ( size.Length != 4 || size[0] is not ("-Y" or "+Y") || size[2] is not ("+X" or "-X") ||
			!int.TryParse( size[1], CultureInfo.InvariantCulture, out var height ) || !int.TryParse( size[3], CultureInfo.InvariantCulture, out var width ) )
			throw new InvalidDataException( "its size can't be read" );
		ImageFile.CheckSize( width, height );

		var image = new FloatImage( width, height, 1, Channels.Color );
		var row = new byte[width * 4];
		for ( var y = 0; y < height; y++ )
		{
			ReadRow( data, ref at, row, width );
			var to = size[0] == "-Y" ? y : height - 1 - y;
			for ( var x = 0; x < width; x++ )
			{
				var column = size[2] == "+X" ? x : width - 1 - x;
				var scale = row[x * 4 + 3] == 0 ? 0 : MathF.ScaleB( 1, row[x * 4 + 3] - 136 );
				for ( var c = 0; c < 3; c++ ) image.Row( c, to )[column] = row[x * 4 + c] * scale;
			}
		}
		return image;
	}

	static string Line( byte[] data, ref int at )
	{
		var start = at;
		while ( at < data.Length && data[at] != '\n' ) at++;
		if ( at >= data.Length ) throw new InvalidDataException( "it's cut short" );
		return Encoding.ASCII.GetString( data, start, at++ - start ).TrimEnd( '\r' );
	}

	static void ReadRow( byte[] data, ref int at, byte[] row, int width )
	{
		// Newer files code each byte of the row on its own
		if ( width is >= 8 and < 32768 && at + 4 <= data.Length && data[at] == 2 && data[at + 1] == 2 && (data[at + 2] << 8 | data[at + 3]) == width )
		{
			at += 4;
			for ( var c = 0; c < 4; c++ )
			{
				for ( var x = 0; x < width; )
				{
					var count = Next( data, ref at );
					var repeated = count > 128;
					if ( repeated ) count -= 128;
					if ( count == 0 || x + count > width ) throw new InvalidDataException( "a row is damaged" );
					var value = repeated ? Next( data, ref at ) : (byte)0;
					for ( ; count > 0; count--, x++ ) row[x * 4 + c] = repeated ? value : Next( data, ref at );
				}
			}
			return;
		}

		var shift = 0;
		for ( var x = 0; x < width; )
		{
			var (r, g, b, e) = (Next( data, ref at ), Next( data, ref at ), Next( data, ref at ), Next( data, ref at ));
			if ( r == 1 && g == 1 && b == 1 && x > 0 )
			{
				// The texel before this one again, as many times as the last byte says
				for ( var count = e << shift; count > 0 && x < width; count--, x++ ) row.AsSpan( x * 4 - 4, 4 ).CopyTo( row.AsSpan( x * 4 ) );
				shift = Math.Min( shift + 8, 24 );
				continue;
			}
			(row[x * 4], row[x * 4 + 1], row[x * 4 + 2], row[x * 4 + 3]) = (r, g, b, e);
			x++;
			shift = 0;
		}
	}

	static byte Next( byte[] data, ref int at ) => at < data.Length ? data[at++] : throw new InvalidDataException( "it's cut short" );
}
