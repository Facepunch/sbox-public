using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Textures;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>Stores pictures in formats without blocks.</summary>
static class PixelWriter
{
	/// <summary>
	/// Red, green, blue and alpha of each texel in 8 bits. Halves round to even numbers where rows are whole groups of four
	/// texels and up where they aren't, as compiled textures always have.
	/// </summary>
	public static byte[] ToRgba8( FloatImage image )
	{
		var bytes = new byte[checked(image.Texels * 4)];
		var toEven = image.Width % 4 == 0 && image.Present == Channels.All;
		FloatImage.Rows( image.Height * image.Depth, image.Width, i =>
		{
			var (z, y) = Math.DivRem( i, image.Height );
			var row = bytes.AsSpan( i * image.Width * 4, image.Width * 4 );
			for ( var c = 0; c < 4; c++ ) ToBytes( image, c, y, z, row[c..], 4, toEven );
		} );
		return bytes;
	}

	/// <summary>A row of a channel in 8 bits, into every <paramref name="step"/>th byte.</summary>
	static void ToBytes( FloatImage image, int channel, int y, int z, Span<byte> to, int step, bool toEven )
	{
		var from = image.Row( channel, y, z );
		if ( from.IsEmpty )
		{
			var value = ToByte( image.Constant( channel ), toEven );
			for ( var x = 0; x < image.Width; x++ ) to[x * step] = value;
			return;
		}
		for ( var x = 0; x < from.Length; x++ ) to[x * step] = ToByte( from[x], toEven );
	}

	static byte ToByte( float value, bool toEven )
	{
		// A NaN is black
		value = Math.Max( 0, Math.Min( value * 255, 255 ) );
		if ( float.IsNaN( value ) ) return 0;
		return toEven ? (byte)MathF.Round( value ) : (byte)(value + 0.5f);
	}

	static int ToShort( float value ) => (int)Math.Clamp( value * 65535 + 0.5f, 0, 65535 );

	/// <summary>Brightness as it was measured on televisions, which grey formats keep.</summary>
	static byte ToGray( float value ) => (byte)(Math.Clamp( (int)(1023 * value + 0.5f), 0, 1023 ) >> 2);

	public static byte[] Write( FloatImage image, TextureFormat format )
	{
		if ( format == TextureFormat.Rgba8888 ) return ToRgba8( image );

		var unit = format.UnitBytes;
		var bytes = new byte[format.Bytes( image.Width, image.Height, image.Depth )];
		FloatImage.Rows( image.Height * image.Depth, image.Width * 2, y =>
		{
			var first = y * image.Width;
			for ( var x = 0; x < image.Width; x++ )
			{
				var texel = image.Texel( first + x );
				var to = bytes.AsSpan( (first + x) * unit, unit );
				switch ( format )
				{
					case TextureFormat.Bgra8888:
						(to[0], to[1], to[2], to[3]) = (ToByte( texel.Z, false ), ToByte( texel.Y, false ), ToByte( texel.X, false ), ToByte( texel.W, false ));
						break;
					case TextureFormat.I8 or TextureFormat.Ia88:
						to[0] = ToGray( Vector3.Dot( new( texel.X, texel.Y, texel.Z ), new( 0.299f, 0.587f, 0.114f ) ) );
						if ( unit == 2 ) to[1] = ToGray( texel.W );
						break;
					case TextureFormat.R16 or TextureFormat.Rg1616 or TextureFormat.Rgba16161616:
						for ( var c = 0; c < unit / 2; c++ ) BinaryPrimitives.WriteUInt16LittleEndian( to[(c * 2)..], (ushort)ToShort( texel[c] ) );
						break;
					case TextureFormat.R16F or TextureFormat.Rg1616F or TextureFormat.Rgba16161616F:
						for ( var c = 0; c < unit / 2; c++ ) BinaryPrimitives.WriteHalfLittleEndian( to[(c * 2)..], (Half)texel[c] );
						break;
					case TextureFormat.R32F or TextureFormat.Rg3232F or TextureFormat.Rgb323232F or TextureFormat.Rgba32323232F:
						for ( var c = 0; c < unit / 4; c++ ) BinaryPrimitives.WriteSingleLittleEndian( to[(c * 4)..], texel[c] );
						break;
					default:
						throw new CompileException( $"Textures can't be stored as {format.Name}" );
				}
			}
		} );
		return bytes;
	}
}
