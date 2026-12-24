using Sandbox.Resources;

namespace Sandbox;

internal static class EngineTextureWriter
{
	internal static async Task<byte[]> SaveToVtex( Texture texture, ImageFormat? formatOverride, bool offThread )
	{
		var desc = texture.Desc;

		if ( desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_ARRAY ) )
		{
			throw new System.NotSupportedException( "SaveToVtex does not yet support texture arrays" );
		}

		bool isCubemap = desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_CUBE_TEXTURE );
		bool isVolume = desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE );

		int width = texture.Desc.m_nWidth;
		int height = texture.Desc.m_nHeight;
		int depth = texture.Desc.m_nDepth; // For vtex format, depth is slice count for volumes or 1 for cubemaps
		int mipCount = texture.Desc.m_nNumMipLevels;

		VTexWriter.VTEX_Format_t diskFormat;
		if ( formatOverride.HasValue )
			diskFormat = VTexWriter.RuntimeToVTEX_Format( formatOverride.Value ) ?? VTexWriter.VTEX_Format_t.VTEX_FORMAT_RGBA8888;
		else
			diskFormat = default; // will be calculated after SetTexture

		var writer = new VTexWriter();

		// For cubemaps rendered with inverted scale sampling, we need to:
		// 1. Swap face pairs (+X/-X, +Y/-Y, +Z/-Z) because the lookup direction is negated
		// 2. Apply per-axis flips because UV coordinates change when direction is negated
		int[] cubemapFaceRemap = { 1, 0, 3, 2, 5, 4 };

		for ( var mip = 0; mip < mipCount; mip++ )
		{
			if ( isCubemap )
			{
				for ( int face = 0; face < 6; face++ )
				{
					var faceBitmap = GetFaceBitmap( texture, mip, cubemapFaceRemap[face] );
					writer.SetTexture( faceBitmap, mip, face );
				}
			}
			else if ( isVolume )
			{
				// Store slices in Z order. Stacking an entire volume in one bitmap can exceed its height limit.
				var sliceWidth = Math.Max( 1, width >> mip );
				var sliceHeight = Math.Max( 1, height >> mip );
				var sliceCount = Math.Max( 1, depth >> mip );
				var hdr = texture.ImageFormat == ImageFormat.RGBA16161616F;
				var readFormat = hdr ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;
				var premultiplied = texture.Flags.HasFlag( TextureFlags.PremultipliedAlpha );
				var sliceBytes = TextureDataSize.GetBytes( sliceWidth, sliceHeight, 1, 1, readFormat );

				// One read of the volume's mip. A read a slice copies the whole volume each time
				var volume = new byte[(long)sliceBytes * sliceCount];
				texture.GetPixels3D( (0, 0, 0, sliceWidth, sliceHeight, sliceCount), mip, volume.AsSpan(), readFormat );

				for ( int z = 0; z < sliceCount; z++ )
				{
					var slice = new Bitmap( sliceWidth, sliceHeight, hdr );
					slice.SetPixelData( volume.AsSpan( z * sliceBytes, sliceBytes ), premultiplied );
					writer.SetTexture( slice, mip, z );
				}
			}
			else
			{
				var bitmap = texture.GetBitmap( mip );
				writer.SetTexture( bitmap, mip );
			}
		}

		writer.Header.Width = (ushort)width;
		writer.Header.Height = (ushort)height;
		writer.Header.Depth = (ushort)depth;
		writer.Header.MipCount = (byte)mipCount;

		var flags = VTexWriter.VTEX_Flags_t.NONE;

		if ( isCubemap )
			flags |= VTexWriter.VTEX_Flags_t.VTEX_FLAG_CUBE_TEXTURE;

		if ( isVolume )
			flags |= VTexWriter.VTEX_Flags_t.VTEX_FLAG_VOLUME_TEXTURE;

		if ( desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_NO_LOD ) )
			flags |= VTexWriter.VTEX_Flags_t.VTEX_FLAG_NO_LOD;

		writer.Header.Flags = flags;

		if ( formatOverride.HasValue )
			writer.Header.Format = diskFormat;
		else
			writer.CalculateFormat();

		var streamingData = offThread ? await Task.Run( writer.GetStreamingData ).ConfigureAwait( false ) : writer.GetStreamingData();
		var vtexData = writer.GetData();

		// Write Source 2 resource container format
		var resource = new ResourceWriter();
		resource.ResourceVersion = 1; // TEXTURE_RESOURCE_VERSION_NUMBER
		resource.SetDataBlock( vtexData );
		resource.SetStreamingData( streamingData );

		return resource.ToArray();
	}

	static unsafe Bitmap GetFaceBitmap( Texture texture, int mip, int sourceFace )
	{
		mip = Math.Clamp( mip, 0, texture.Mips - 1 );
		var d = 1 << mip;

		bool floatingPoint = texture.ImageFormat == ImageFormat.RGBA16161616F;

		var desc = texture.Desc;
		var width = desc.m_nWidth / d;
		var height = desc.m_nHeight / d;
		var outputFormat = floatingPoint ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;

		var bitmap = new Bitmap( width, height, floatingPoint );
		var data = bitmap.GetBuffer();

		texture.GetPixels( (0, 0, width, height), sourceFace, mip, data, outputFormat );

		// Cubemaps rendered for inverted scale sampling need per-axis flips.
		// When the lookup direction is negated, UV coordinates change:
		// - X axis faces: V coordinate inverts
		// - Y axis faces: U coordinate inverts
		// - Z axis faces: V coordinate inverts
		return sourceFace switch
		{
			0 or 1 => bitmap.FlipVertical(),   // X faces: flip V
			2 or 3 => bitmap.FlipHorizontal(), // Y faces: flip U
			4 or 5 => bitmap.FlipVertical(),   // Z faces: flip V
			_ => bitmap
		};
	}
}
