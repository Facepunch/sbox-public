using Sandbox.Resources;

namespace Sandbox;

public partial class Texture
{
	/// <summary>
	/// Creates a VTEX file from this texture.
	/// </summary>
	/// <remarks>
	/// For cubemaps, this assumes the texture was rendered for use with inverted scale sampling
	/// (like EnvmapProbe's dynamic rendering). Face pairs are swapped and flipped to compensate
	/// so the saved texture can be sampled normally.
	/// </remarks>
	/// <param name="formatOverride">Optional format override. If null, the format is automatically determined based on texture properties.</param>
	public byte[] SaveToVtex( ImageFormat? formatOverride = null )
	{
		var desc = Desc;

		if ( desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_ARRAY ) )
		{
			throw new System.NotSupportedException( "SaveToVtex does not yet support texture arrays" );
		}

		bool isCubemap = desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_CUBE_TEXTURE );
		bool isVolume = desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE );

		int numFaces = isCubemap ? 6 : 1;

		int width = Desc.m_nWidth;
		int height = Desc.m_nHeight;
		int depth = Desc.m_nDepth; // For vtex format, depth is slice count for volumes or 1 for cubemaps
		int mipCount = Desc.m_nNumMipLevels;

		VTexWriter.VTEX_Format_t diskFormat;
		if ( formatOverride.HasValue )
			diskFormat = VTexWriter.RuntimeToVTEX_Format( formatOverride.Value ) ?? VTexWriter.VTEX_Format_t.VTEX_FORMAT_RGBA8888;
		else
			diskFormat = default; // will be calculated after SetTexture

		// PNG format only supports a single mip level
		bool isPngFormat = diskFormat == VTexWriter.VTEX_Format_t.VTEX_FORMAT_PNG_RGBA8888
						|| diskFormat == VTexWriter.VTEX_Format_t.VTEX_FORMAT_PNG_DXT5;

		if ( isPngFormat )
			mipCount = 1;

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
					var faceBitmap = GetFaceBitmap( mip, cubemapFaceRemap[face] );
					writer.SetTexture( faceBitmap, mip, face );
				}
			}
			else if ( isVolume )
			{
				// Store slices in Z order. Stacking an entire volume in one bitmap can exceed its height limit.
				var sliceWidth = Math.Max( 1, width >> mip );
				var sliceHeight = Math.Max( 1, height >> mip );
				var sliceCount = Math.Max( 1, depth >> mip );
				var hdr = ImageFormat == ImageFormat.RGBA16161616F;
				var readFormat = hdr ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;
				var premultiplied = Flags.HasFlag( TextureFlags.PremultipliedAlpha );
				var sliceBytes = GetImageFormatSize( readFormat, sliceWidth, sliceHeight );
				var scratch = premultiplied ? new byte[sliceBytes] : null;

				// One read of the volume's mip. A read a slice copies the whole volume each time
				var volume = new byte[(long)sliceBytes * sliceCount];
				GetPixels3D( (0, 0, 0, sliceWidth, sliceHeight, sliceCount), mip, volume.AsSpan(), readFormat );

				for ( int z = 0; z < sliceCount; z++ )
				{
					var slice = new Bitmap( sliceWidth, sliceHeight, hdr );
					var pixels = scratch is null ? slice.GetBuffer() : scratch.AsSpan();
					volume.AsSpan( z * sliceBytes, sliceBytes ).CopyTo( pixels );
					if ( premultiplied ) slice.SetPixelData( pixels, premultiplied: true );
					writer.SetTexture( slice, mip, z );
				}
			}
			else
			{
				var bitmap = GetBitmap( mip );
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

		if ( desc.m_nFlags.HasFlag( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_NO_LOD ) || isPngFormat )
			flags |= VTexWriter.VTEX_Flags_t.VTEX_FLAG_NO_LOD;

		writer.Header.Flags = flags;

		if ( formatOverride.HasValue )
			writer.Header.Format = diskFormat;
		else
			writer.CalculateFormat();

		var vtexData = writer.GetData();
		var streamingData = writer.GetStreamingData();

		// Calculate expected size for validation (cubemaps need size * 6)
		var outputFormat = VTexWriter.VTEX_FormatToRuntime( writer.Header.Format );

		if ( !VTexWriter.IsCompressedOnDisk( writer.Header.Format ) )
		{
			var expectedSize = NativeEngine.ImageLoader.GetMemRequired( width, height, depth, mipCount, outputFormat ) * numFaces;

			if ( streamingData.Length != expectedSize )
			{
				Log.Warning( $"SaveToVtex: Size mismatch for {width}x{height}x{depth} {writer.Header.Format}! Got {streamingData.Length} bytes but expected {expectedSize}" );
			}
		}

		// Write Source 2 resource container format
		var resource = new ResourceWriter();
		resource.ResourceVersion = 1; // TEXTURE_RESOURCE_VERSION_NUMBER
		resource.SetDataBlock( vtexData );
		resource.SetStreamingData( streamingData );

		return resource.ToArray();
	}

	/// <summary>
	/// Gets a single face from a cubemap texture as a bitmap, applying the necessary
	/// flip transformation for cubemaps rendered with inverted scale sampling.
	/// </summary>
	private unsafe Bitmap GetFaceBitmap( int mip, int sourceFace )
	{
		mip = Math.Clamp( mip, 0, Mips - 1 );
		var d = 1 << mip;

		bool floatingPoint = ImageFormat == ImageFormat.RGBA16161616F;

		var desc = Desc;
		var width = desc.m_nWidth / d;
		var height = desc.m_nHeight / d;
		var outputFormat = floatingPoint ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;

		var bitmap = new Bitmap( width, height, floatingPoint );
		var data = bitmap.GetBuffer();

		GetPixels( (0, 0, width, height), sourceFace, mip, data, outputFormat );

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

	/// <summary>
	/// Asynchronously saves the current data to the VTEX platform and returns the resulting byte array.
	/// </summary>
	/// <param name="format">Optional format override. If null, the format is automatically determined based on texture properties.</param>
	public Task<byte[]> SaveToVtexAsync( ImageFormat? format = null )
	{
		// The device reads its textures back through its own recording context, on the calling (main) thread
		return Task.FromResult( SaveToVtex( format ) );
	}
}
