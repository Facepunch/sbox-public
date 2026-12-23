using NativeEngine;
using SkiaSharp;

namespace Sandbox.TextureLoader;

internal static class Image
{
	internal static readonly HashSet<string> Extensions = new( System.StringComparer.OrdinalIgnoreCase )
	{
		".png",
		".jpg",
		".jpeg",
		".gif",
		".webp",
		".tga",
		".exr",
		".pfm",
		".ies",
	};

	internal static bool IsAppropriate( string url )
	{
		var split = url.Split( '?' )[0];
		var extension = System.IO.Path.GetExtension( split );

		return Extensions.Contains( extension );
	}

	/// <param name="stream">The image file.</param>
	/// <param name="debugName">Its name, for warnings.</param>
	/// <param name="compress">Keep a still image to <see cref="MostPixels"/>, and an opaque one as BC7, a quarter of the video memory. For pictures nothing reads back or writes to.</param>
	public static Texture Load( System.IO.Stream stream, string debugName, bool compress = false )
	{
		System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();

		using var data = SKData.Create( stream );
		SKCodec codec = null;
		try
		{
			codec = SKCodec.Create( data );

			if ( codec == null )
			{
				Log.Warning( $"Error loading image: {debugName}" );
				return default;
			}

			var frameCount = codec.FrameCount;
			if ( frameCount > 1 )
			{
				var animation = new Texture.Animation( codec );
				codec = null; // ownership transferred to Animation

				var texture = CreateTexture( animation.Bitmap );
				texture.IsAnimated = true;
				animation.Texture = new System.WeakReference<Texture>( texture );
				Texture.Animations.Add( animation );

				return texture;
			}
			else
			{
				// Decode straight from the codec asking for straight (unpremultiplied) alpha, the same as
				// Bitmap.Loading does. Going via SKImage.FromEncodedData / SKBitmap.FromImage silently
				// gives premultiplied pixels, which nothing downstream expects.
				var size = compress ? Limited( codec.Info.Size ) : codec.Info.Size;
				var info = new SKImageInfo( codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul );
				using var decoded = SKBitmap.Decode( codec, info.WithSize( DecodedSize( codec, size ) ) );
				using var resized = decoded is not null && decoded.Info.Size != size ? decoded.Resize( size, new SKSamplingOptions( SKFilterMode.Linear, SKMipmapMode.Linear ) ) : null;
				var bitmap = resized ?? decoded;

				if ( bitmap is null )
				{
					Log.Warning( $"Error decoding image: {debugName}" );
					return default;
				}

				return compress && WorthCompressing( bitmap ) && (codec.Info.AlphaType == SKAlphaType.Opaque || IsOpaque( bitmap )) ? CreateCompressed( bitmap ) : CreateTexture( bitmap );
			}
		}
		finally
		{
			codec?.Dispose();
		}
	}

	private static unsafe Texture LoadNativeFile( BaseFileSystem filesystem, string filename )
	{
		if ( !filesystem.FileExists( filename ) )
			return null;

		var bm = FloatBitMap_t.Create();

		try
		{
			if ( !bm.LoadFromFile( filename, FBMGammaType_t.FBM_GAMMA_LINEAR ) )
			{
				return null;
			}

			int width = bm.Width();
			int height = bm.Height();
			int numMips = (int)Math.Log2( Math.Min( width, height ) ) + 1;
			var format = ImageFormat.RGBA8888;
			var dataSize = TextureDataSize.GetBytes( width, height, 1, 1, format );
			var data = new byte[dataSize];

			fixed ( byte* pData = data )
			{
				uint FLOAT_BITMAP_PREFER_RUNTIME_FRIENDLY_DXT_ENCODER = 1;

				if ( !bm.WriteToBuffer( (IntPtr)pData, data.Length, format, false, false, FLOAT_BITMAP_PREFER_RUNTIME_FRIENDLY_DXT_ENCODER ) )
				{
					return default;
				}
			}

			var texture = Texture.Create( width, height, format )
				.WithData( data, dataSize )
				.WithMips( numMips )
				.Finish();

			return texture;
		}
		finally
		{
			bm.Delete();
		}
	}

	private static Texture CreateTexture( SKBitmap bitmap )
	{
		var format = bitmap.ColorType switch
		{
			SKColorType.Rgba8888 => ImageFormat.RGBA8888,
			SKColorType.Bgra8888 => ImageFormat.BGRA8888,
			SKColorType.Gray8 => ImageFormat.I8,
			_ => throw new System.Exception( $"bitmap.ColorType is {bitmap.ColorType} - unsupported" ),
		};

		int numMips = MipsOf( bitmap );

		var texture = Texture.Create( bitmap.Width, bitmap.Height, format )
			.WithData( bitmap.GetPixels(), bitmap.ByteCount )
			.WithMips( numMips )
			.Finish();

		return texture;
	}

	/// <summary>The most a picture that's only drawn keeps: a full screen at 1080p.</summary>
	const int MostPixels = 1920 * 1080;

	static SKSizeI Limited( SKSizeI size )
	{
		var scale = Math.Sqrt( MostPixels / ((double)size.Width * size.Height) );
		if ( scale >= 1 ) return size;

		return new SKSizeI( Math.Max( 1, (int)Math.Round( size.Width * scale ) ), Math.Max( 1, (int)Math.Round( size.Height * scale ) ) );
	}

	// JPEG and WebP can decode straight to a smaller size, which is quicker than shrinking the whole picture
	static SKSizeI DecodedSize( SKCodec codec, SKSizeI wanted )
	{
		var full = codec.Info.Size;
		if ( wanted == full ) return full;

		var scaled = codec.GetScaledDimensions( (float)wanted.Width / full.Width );
		return scaled.Width >= wanted.Width && scaled.Height >= wanted.Height ? scaled : full;
	}

	// An icon saves next to nothing, and is mostly hard edges
	static bool WorthCompressing( SKBitmap bitmap ) => Math.Min( bitmap.Width, bitmap.Height ) >= 64;

	// Many pictures are saved with an alpha channel that holds nothing
	static bool IsOpaque( SKBitmap bitmap )
	{
		foreach ( var pixel in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( bitmap.GetPixelSpan() ) )
		{
			if ( pixel < 0xFF000000 ) return false;
		}

		return true;
	}

	static Texture CreateCompressed( SKBitmap bitmap )
	{
		var mips = MipsOf( bitmap );
		var blocks = Borealis.Source2.Compression.Bc7Encoder.EncodeChain( bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, mips );
		return Texture.Create( bitmap.Width, bitmap.Height, ImageFormat.BC7 )
			.WithData( blocks )
			.WithMips( mips )
			.Finish();
	}

	static int MipsOf( SKBitmap bitmap ) => (int)Math.Log2( Math.Min( bitmap.Width, bitmap.Height ) ) + 1;

	public static Texture Load( BaseFileSystem filesystem, string filename, bool warnOnMissing = true, bool compress = false )
	{
		filename = filename.Normalize();

		try
		{
			Texture tex = default;

			var extension = System.IO.Path.GetExtension( filename );
			if ( extension is ".exr" or ".pfm" )
			{
				using var bitmap = EngineBitmapExtensions.CreateFromHdrBytes( filesystem.ReadAllBytes( filename ), extension );
				return bitmap?.ToTexture();
			}

			if ( extension == ".tga" )
			{
				tex = LoadNativeFile( filesystem, filename );
			}
			else if ( extension == ".ies" )
			{
				var bytes = filesystem.ReadAllBytes( filename ).ToArray();
				using var iesBitmap = Bitmap.CreateFromIesBytes( bytes );

				if ( iesBitmap is not null )
					return iesBitmap.ToTexture();
			}
			else
			{
				using var stream = filesystem.OpenRead( filename );
				tex = Load( stream, filename, compress );
			}

			return tex;
		}
		catch ( System.IO.FileNotFoundException e )
		{
			if ( warnOnMissing )
			{
				Log.Warning( $"Image.Load: {filename} not found ({e.Message})" );
			}
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Image.Load: {filename}: {e.Message}" );
		}

		return null;
	}
}
