using System.Numerics;

namespace Sandbox.AssetCompiler.Textures;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>Changes a picture before a texture is made from it. Versioned like <see cref="MipProcessors"/>.</summary>
static class ImageProcessors
{
	public static readonly (string Name, uint Version)[] Versions =
	[
		("LegacySource1InvertNormals", 1), ("Brightness", 1), ("Image Mod2X", 1), ("Image NormalizeNormals", 1), ("Image FillToPowerOfTwo", 1),
		("Image ScaleToPowerOfTwo", 1), ("Image HeightToNormal", 1), ("Image Inverse", 1), ("Image YCoCg Conversion", 1), ("Image Dilate Color", 1), ("Image Encode RGBM", 1),
	];

	/// <summary>
	/// The changed picture, and whether only the part that was there before should show. Can change <paramref name="image"/>
	/// itself. <paramref name="use"/> is told the name of the version that matters.
	/// </summary>
	public static (FloatImage Image, bool Padded) Run( TextureProcessor processor, FloatImage image, Action<string> use )
	{
		switch ( processor.Algorithm.ToLowerInvariant() )
		{
			case "" or "none":
				return (image, false);
			case "mod2xcenter":
				use( "Image Mod2X" );
				Center( image );
				return (image, false);
			case "normalizenormals":
				use( "Image NormalizeNormals" );
				NormalizeNormals( image );
				return (image, false);
			case "filltopoweroftwo":
				return Fill( image, x => (int)BitOperations.RoundUpToPowerOf2( (uint)x ), use );
			case "filltomultipleoffour":
				return Fill( image, x => x + 3 & ~3, use );
			case "scaletopoweroftwo":
				var (width, height) = ((int)BitOperations.RoundUpToPowerOf2( (uint)image.Width ), (int)BitOperations.RoundUpToPowerOf2( (uint)image.Height ));
				if ( width == image.Width && height == image.Height ) return (image, false);
				use( "Image ScaleToPowerOfTwo" );
				return (ImageFilters.Resize( image, width, height, true ), false);
			case "heighttonormal":
				return (HeightToNormal( image, use ), false);
			case "inverse":
				use( "Image Inverse" );
				image.ForEachRow( Channels.All, row =>
				{
					foreach ( ref var value in row ) value = 1 - value;
				} );
				return (image, false);
			case "converttoycocg":
				use( "Image YCoCg Conversion" );
				return (ToYCoCg( image ), false);
			case "dilatecolorintransparentpixels":
				use( "Image Dilate Color" );
				DilateColor( image );
				return (image, false);
			case "encodergbm":
				use( "Image Encode RGBM" );
				Rgbm.Encode( image );
				return (image, false);
			default:
				throw new CompileException( $"Unknown image algorithm \"{processor.Algorithm}\"" );
		}
	}

	/// <summary>Turns over the green of normals drawn for engines whose textures start at the other end.</summary>
	public static void InvertNormals( FloatImage image, Action<string> use )
	{
		use( "LegacySource1InvertNormals" );
		Need( image, Channels.Color, "Inverted normals" );
		var green = image[1];
		for ( var i = 0; i < green.Length; i++ ) green[i] = 1 - green[i];
	}

	public static void Brighten( FloatImage image, float scale, float offset, Action<string> use )
	{
		use( "Brightness" );
		image.ForEachRow( Channels.All, row =>
		{
			foreach ( ref var value in row ) value = value * scale + offset;
		} );
	}

	/// <summary>Normals from how red slopes. The picture repeats.</summary>
	public static FloatImage HeightToNormal( FloatImage image, Action<string> use )
	{
		use( "Image HeightToNormal" );
		var result = new FloatImage( image.Width, image.Height, image.Depth, Channels.Color );
		FloatImage.Rows( image.Height * image.Depth, image.Width * 4, y =>
		{
			for ( var i = y * image.Width; i < (y + 1) * image.Width; i++ )
			{
				var slope = MipProcessors.Slope( image, i );
				var squared = slope.LengthSquared();
				if ( squared > 1 )
				{
					slope /= MathF.Sqrt( squared );
					squared = 1;
				}
				result[0][i] = slope.X * 0.5f + 0.5f;
				result[1][i] = slope.Y * 0.5f + 0.5f;
				result[2][i] = MathF.Sqrt( 1 - squared ) * 0.5f + 0.5f;
			}
		} );
		return result;
	}

	static void Need( FloatImage image, Channels channels, string what )
	{
		if ( !image.HasAll( channels ) ) throw new CompileException( $"{what} need a picture with {(channels == Channels.All ? "red, green, blue and alpha" : "red, green and blue")}" );
	}

	/// <summary>Makes a detail texture's average neither brighten nor darken what it's multiplied with at twice its value.</summary>
	static void Center( FloatImage image )
	{
		var average = image.Average();
		for ( var c = 0; c < 4; c++ )
		{
			if ( image[c] is not { } channel ) continue;
			var offset = 0.5f - average[c];
			for ( var i = 0; i < channel.Length; i++ ) channel[i] += offset;
		}
	}

	static void NormalizeNormals( FloatImage image )
	{
		Need( image, Channels.Color, "Normals" );
		FloatImage.Rows( image.Height * image.Depth, image.Width, y =>
		{
			for ( var i = y * image.Width; i < (y + 1) * image.Width; i++ )
			{
				var texel = new Vector3( image[0][i], image[1][i], image[2][i] );
				var normal = texel * 2 - Vector3.One;
				var length = normal.Length();
				normal = texel == Vector3.Zero || length < 1e-6f ? Vector3.UnitZ : normal / length;
				normal = normal * 0.5f + new Vector3( 0.5f );
				(image[0][i], image[1][i], image[2][i]) = (normal.X, normal.Y, normal.Z);
			}
		} );
	}

	/// <summary>Repeats the right and bottom edges until the sides are long enough.</summary>
	static (FloatImage, bool) Fill( FloatImage image, Func<int, int> round, Action<string> use )
	{
		if ( image.Depth > 1 ) throw new CompileException( "Only flat pictures can be filled to a size" );
		var (width, height) = (round( image.Width ), round( image.Height ));
		if ( width == image.Width && height == image.Height ) return (image, false);

		use( "Image FillToPowerOfTwo" );
		var result = image.Like( width, height, 1 );
		for ( var c = 0; c < 4; c++ )
		{
			if ( !image.Has( c ) ) continue;
			for ( var y = 0; y < height; y++ )
			{
				var from = image.Row( c, Math.Min( y, image.Height - 1 ) );
				var to = result.Row( c, y );
				from.CopyTo( to );
				to[from.Length..].Fill( from[^1] );
			}
		}

		// A single color shows the same however it's stretched
		return (result, image.Width > 1 || image.Height > 1);
	}

	/// <summary>
	/// Splits color into brightness, which goes in the alpha that DXT5 keeps best, and what's left, scaled up in blocks where
	/// there's little of it.
	/// </summary>
	static FloatImage ToYCoCg( FloatImage image )
	{
		Need( image, Channels.Color, "YCoCg textures" );
		var bytes = PixelWriter.ToRgba8( image );
		for ( var i = 0; i < bytes.Length; i += 4 )
		{
			int r = bytes[i], g = bytes[i + 1], b = bytes[i + 2];
			var luma = (r + 2 * g + b + 2) >> 2;
			var orange = 128 + ((2 * r - 2 * b + 2) >> 2);
			var green = 128 + ((2 * g - r - b + 2) >> 2);
			bytes[i] = (byte)Math.Clamp( orange, 0, 255 );
			bytes[i + 1] = (byte)Math.Clamp( green, 0, 255 );
			bytes[i + 2] = 0;
			bytes[i + 3] = (byte)Math.Clamp( luma, 0, 255 );
		}

		for ( var z = 0; z < image.Depth; z++ )
		{
			for ( var top = 0; top < image.Height; top += 4 )
			{
				for ( var left = 0; left < image.Width; left += 4 ) ScaleBlock( bytes, image, left, top, z );
			}
		}

		var result = new FloatImage( image.Width, image.Height, image.Depth );
		for ( var i = 0; i < bytes.Length; i++ ) result[i & 3][i >> 2] = bytes[i] / 255f;
		return result;
	}

	static void ScaleBlock( byte[] bytes, FloatImage image, int left, int top, int z )
	{
		var right = Math.Min( left + 4, image.Width );
		var bottom = Math.Min( top + 4, image.Height );
		var most = 0;
		for ( var y = top; y < bottom; y++ )
		{
			for ( var x = left; x < right; x++ )
			{
				var at = image.Index( x, y, z ) * 4;
				most = Math.Max( most, Math.Max( Math.Abs( bytes[at] - 128 ), Math.Abs( bytes[at + 1] - 128 ) ) );
			}
		}

		var scale = most < 32 ? 4 : most < 64 ? 2 : 1;
		for ( var y = top; y < bottom; y++ )
		{
			for ( var x = left; x < right; x++ )
			{
				var at = image.Index( x, y, z ) * 4;
				bytes[at] = (byte)((bytes[at] - 128) * scale + 128);
				bytes[at + 1] = (byte)((bytes[at + 1] - 128) * scale + 128);
				bytes[at + 2] = (byte)((scale - 1) << 3);
			}
		}
	}

	/// <summary>Gives see-through texels the color of ones beside them, one texel after another so that it spreads.</summary>
	static void DilateColor( FloatImage image )
	{
		Need( image, Channels.All, "Dilated colors" );
		for ( var z = 0; z < image.Depth; z++ )
		{
			for ( var y = 0; y < image.Height; y++ )
			{
				for ( var x = 0; x < image.Width; x++ )
				{
					var at = image.Index( x, y, z );
					if ( image[3][at] != 0 ) continue;
					var sum = Vector4.Zero;
					for ( var ny = y - 1; ny <= y + 1; ny++ )
					{
						for ( var nx = x - 1; nx <= x + 1; nx++ )
						{
							var texel = image.Texel( image.Index( Math.Clamp( nx, 0, image.Width - 1 ), Math.Clamp( ny, 0, image.Height - 1 ), z ) );
							if ( texel.W != 0 ) sum += new Vector4( texel.X, texel.Y, texel.Z, 1 );
						}
					}
					if ( sum.W == 0 ) continue;
					for ( var c = 0; c < 3; c++ ) image[c][at] = sum[c] / sum.W;
				}
			}
		}
	}
}
