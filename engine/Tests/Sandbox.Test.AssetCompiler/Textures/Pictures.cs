using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Sandbox.AssetCompiler.Textures;

namespace TestAssetCompiler.Textures;

/// <summary>Small pictures for tests, and files of them.</summary>
static class Pictures
{
	/// <summary>A picture whose texels come from their place in it.</summary>
	public static FloatImage Make( int width, int height, Func<int, int, (double R, double G, double B, double A)> texel )
	{
		var image = new FloatImage( width, height );
		for ( var y = 0; y < height; y++ )
		{
			for ( var x = 0; x < width; x++ )
			{
				var (r, g, b, a) = texel( x, y );
				var at = image.Index( x, y );
				(image[0][at], image[1][at], image[2][at], image[3][at]) = ((float)r, (float)g, (float)b, (float)a);
			}
		}
		return image;
	}

	/// <summary>Smooth colors with some detail, the same every time.</summary>
	/// <param name="noise">How much each texel is off, of the whole range.</param>
	public static FloatImage Photo( int width, int height, bool alpha = false, double noise = 0.06 )
	{
		var random = new Random( 5 );
		return Make( width, height, ( x, y ) =>
		{
			var (u, v) = ((double)x / width, (double)y / height);
			var off = (random.NextDouble() - 0.5) * noise;
			return (0.5 + 0.4 * Math.Sin( u * 7 ) + off, 0.5 + 0.35 * Math.Cos( v * 5 + u ) + off, 0.3 + 0.2 * u + off, alpha ? Math.Clamp( 1.5 - Math.Abs( u - 0.5 ) * 3, 0, 1 ) : 1);
		} );
	}

	public static byte[] Bytes( FloatImage image ) => PixelWriter.ToRgba8( image );

	/// <summary>A Targa file with 32 bits for each texel, bottom row first.</summary>
	public static byte[] Tga( FloatImage image )
	{
		var rgba = Bytes( image );
		var file = new byte[18 + rgba.Length];
		file[2] = 2;
		BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( 12 ), (ushort)image.Width );
		BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( 14 ), (ushort)image.Height );
		(file[16], file[17]) = (32, 8);
		for ( var y = 0; y < image.Height; y++ )
		{
			for ( var x = 0; x < image.Width; x++ )
			{
				var from = rgba.AsSpan( ((image.Height - 1 - y) * image.Width + x) * 4, 4 );
				var to = file.AsSpan( 18 + (y * image.Width + x) * 4, 4 );
				(to[0], to[1], to[2], to[3]) = (from[2], from[1], from[0], from[3]);
			}
		}
		return file;
	}

	/// <summary>A PNG file of rows that each start with how they're filtered.</summary>
	public static byte[] Png( int width, int height, int bits, int kind, byte[] rows, bool interlaced = false, params (string Name, byte[] Data)[] chunks )
	{
		using var file = new MemoryStream();
		file.Write( [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10] );
		var header = new byte[13];
		BinaryPrimitives.WriteInt32BigEndian( header, width );
		BinaryPrimitives.WriteInt32BigEndian( header.AsSpan( 4 ), height );
		(header[8], header[9], header[12]) = ((byte)bits, (byte)kind, interlaced ? (byte)1 : (byte)0);
		Chunk( "IHDR", header );
		foreach ( var (name, data) in chunks ) Chunk( name, data );
		using var packed = new MemoryStream();
		using ( var zlib = new ZLibStream( packed, CompressionLevel.Fastest, true ) ) zlib.Write( rows );
		Chunk( "IDAT", packed.ToArray() );
		Chunk( "IEND", [] );
		return file.ToArray();

		void Chunk( string name, byte[] data )
		{
			Span<byte> number = stackalloc byte[4];
			BinaryPrimitives.WriteInt32BigEndian( number, data.Length );
			file.Write( number );
			file.Write( Encoding.ASCII.GetBytes( name ) );
			file.Write( data );
			file.Write( [0, 0, 0, 0] );
		}
	}

	/// <summary>An OpenEXR file of half floats, one line at a time and uncompressed, or in ZIP's groups of 16.</summary>
	public static byte[] Exr( FloatImage image, string channels, bool zip )
	{
		using var file = new MemoryStream();
		using var writer = new BinaryWriter( file );
		void Attribute( string name, string type, byte[] value )
		{
			writer.Write( Encoding.ASCII.GetBytes( $"{name}\0{type}\0" ) );
			writer.Write( value.Length );
			writer.Write( value );
		}
		static byte[] Ints( params int[] values ) => [.. values.SelectMany( BitConverter.GetBytes )];

		writer.Write( 20000630 );
		writer.Write( 2 );
		var order = channels.Order().ToList();
		Attribute( "channels", "chlist", [.. order.SelectMany( x => (byte[])[(byte)x, 0, .. Ints( 1, 0, 1, 1 )] ), 0] );
		Attribute( "compression", "compression", [zip ? (byte)3 : (byte)0] );
		Attribute( "dataWindow", "box2i", Ints( 0, 0, image.Width - 1, image.Height - 1 ) );
		Attribute( "displayWindow", "box2i", Ints( 0, 0, image.Width - 1, image.Height - 1 ) );
		Attribute( "lineOrder", "lineOrder", [0] );
		writer.Write( (byte)0 );

		var lines = zip ? 16 : 1;
		var blocks = new List<byte[]>();
		for ( var y = 0; y < image.Height; y += lines )
		{
			var plain = new List<byte>();
			for ( var line = y; line < Math.Min( image.Height, y + lines ); line++ )
			{
				foreach ( var channel in order )
				{
					foreach ( var value in image.Row( "RGBA".IndexOf( channel ), line ) ) plain.AddRange( BitConverter.GetBytes( (Half)value ) );
				}
			}
			var data = zip ? Zip( [.. plain] ) : [.. plain];
			blocks.Add( [.. Ints( y, Math.Min( data.Length, plain.Count ) ), .. data.Length < plain.Count ? data : [.. plain]] );
		}
		var at = file.Position + blocks.Count * 8;
		foreach ( var block in blocks )
		{
			writer.Write( at );
			at += block.Length;
		}
		foreach ( var block in blocks ) writer.Write( block );
		return file.ToArray();

		static byte[] Zip( byte[] plain )
		{
			// Every other byte first, then how much each differs from the one before
			byte[] split = [.. plain.Where( ( _, i ) => i % 2 == 0 ), .. plain.Where( ( _, i ) => i % 2 == 1 )];
			for ( var i = split.Length - 1; i > 0; i-- ) split[i] = (byte)(split[i] - split[i - 1] + 128);
			using var packed = new MemoryStream();
			using ( var zlib = new ZLibStream( packed, CompressionLevel.Optimal, true ) ) zlib.Write( split );
			return packed.ToArray();
		}
	}

	/// <summary>How close two pictures are in decibels, over the channels named.</summary>
	public static double Quality( FloatImage one, FloatImage other, string channels = "rgba", double scale = 1 )
	{
		double sum = 0;
		foreach ( var channel in channels )
		{
			var c = "rgba".IndexOf( channel );
			for ( var i = 0; i < one.Texels; i++ )
			{
				var difference = (one[c, i] - other[c, i]) / scale;
				sum += difference * difference;
			}
		}
		return sum == 0 ? 100 : -10 * Math.Log10( sum / one.Texels / channels.Length );
	}
}
