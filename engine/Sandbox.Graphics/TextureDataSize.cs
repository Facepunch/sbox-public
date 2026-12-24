namespace Sandbox;

/// <summary>CPU texture storage, including block compression and mip tails, without loading the native image library.</summary>
internal static class TextureDataSize
{
	internal static int GetBytes( int width, int height, int depth, ImageFormat format, bool mipmaps )
		=> GetBytes( width, height, depth, mipmaps ? 0 : 1, format );

	internal static int GetBytes( int width, int height, int depth, int mipmaps, ImageFormat format )
	{
		format.ThrowIfInvalid();
		var blockBytes = format switch
		{
			ImageFormat.DXT1 or ImageFormat.DXT1_ONEBITALPHA or ImageFormat.ATI1N or ImageFormat.R8G8B8_ETC2 or ImageFormat.R11_EAC => 8,
			ImageFormat.DXT3 or ImageFormat.DXT5 or ImageFormat.DXT5_NM or ImageFormat.ATI2N or ImageFormat.BC6H or ImageFormat.BC7 or ImageFormat.R8G8B8A8_ETC2_EAC or ImageFormat.RG11_EAC => 16,
			_ => 0
		};
		var bytes = format switch
		{
			ImageFormat.I8 or ImageFormat.A8 or ImageFormat.LINEAR_I8 => 1,
			ImageFormat.RGB565 or ImageFormat.IA88 or ImageFormat.BGR565 or ImageFormat.BGRX5551 or ImageFormat.BGRA4444 or ImageFormat.BGRA5551
				or ImageFormat.LINEAR_BGRX5551 or ImageFormat.R16F or ImageFormat.D16 or ImageFormat.D15S1 or ImageFormat.R16 or ImageFormat.RGBX555 or ImageFormat.I16F => 2,
			ImageFormat.RGB888 or ImageFormat.BGR888 or ImageFormat.LINEAR_RGB888 or ImageFormat.LINEAR_BGR888 => 3,
			ImageFormat.RGBA16161616F or ImageFormat.RGBA16161616 or ImageFormat.LINEAR_RGBA16161616 or ImageFormat.RG3232F or ImageFormat.D32FS8 or ImageFormat.RG3232 => 8,
			ImageFormat.RGB323232F => 12,
			ImageFormat.RGBA32323232F or ImageFormat.RGBA32323232 => 16,
			_ => 4
		};

		depth = Math.Max( depth, 1 );
		if ( mipmaps <= 0 ) mipmaps = 32;
		var total = 0;
		checked
		{
			for ( var mip = 0; mip < mipmaps; mip++ )
			{
				total += blockBytes > 0 ? ((width + 3) / 4) * ((height + 3) / 4) * depth * blockBytes : width * height * depth * bytes;
				if ( width == 1 && height == 1 && depth == 1 ) break;
				width = Math.Max( width >> 1, 1 );
				height = Math.Max( height >> 1, 1 );
				depth = Math.Max( depth >> 1, 1 );
			}
		}
		return total;
	}
}
