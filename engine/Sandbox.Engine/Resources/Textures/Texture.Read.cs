using NativeEngine;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

public partial class Texture
{
	/// <summary>
	/// Reads pixel colors from the texture at the specified mip level
	/// </summary>
	[Pure]
	public Color32[] GetPixels( int mip = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		mip = Math.Clamp( mip, 0, Mips - 1 );
		var size = ReadSize( mip );

		if ( Depth == 1 )
		{
			var rect = (X: 0, Y: 0, W: size.Width, H: size.Height);
			var data = new Color32[rect.W * rect.H];

			GetPixels( rect, 0, mip, data.AsSpan(), ImageFormat.RGBA8888 );

			return data;
		}
		else
		{
			var box = (X: 0, Y: 0, Z: 0, Width: size.Width, Height: size.Height, Depth: ReadSlices( mip ));
			var data = new Color32[box.Width * box.Height * box.Depth];

			GetPixels3D( box, mip, data.AsSpan(), ImageFormat.RGBA8888 );

			return data;
		}
	}

	/// <summary>
	/// Reads the texture into an owned Bitmap, blocking until the GPU has finished.
	/// Premultiplied texture pixels are converted to straight alpha.
	/// </summary>
	public unsafe Bitmap GetBitmap( int mip = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !IsValid ) throw new ObjectDisposedException( nameof( Texture ) );
		mip = Math.Clamp( mip, 0, Mips - 1 );

		bool floatingPoint = ImageFormat == ImageFormat.RGBA16161616F;

		var (width, height) = ReadSize( mip );
		var depth = Depth == 1 ? Depth : ReadSlices( mip ); // Cubes have 6 depth even though reports as only 1 in desc
		var outputFormat = floatingPoint ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;
		var targetMemoryRequired = NativeEngine.ImageLoader.GetMemRequired( width, height, depth, 1, outputFormat );

		if ( targetMemoryRequired <= 0 )
		{
			// A size of 0 means there's no GPU device to read the pixels back from
			throw new System.Exception( $"targetMemoryRequired <= 0 ({width}x{height}x{depth} {outputFormat}): reading a texture's pixels needs a GPU device" );
		}

		var bitmap = new Bitmap( width, height * depth, floatingPoint );
		byte[] scratch = null;
		try
		{
			if ( bitmap.ByteCount != targetMemoryRequired )
				throw new InvalidOperationException( $"Buffer isn't big enough {bitmap.ByteCount} != {targetMemoryRequired}" );

			bool premultiplied = Flags.HasFlag( TextureFlags.PremultipliedAlpha );
			if ( premultiplied )
			{
				scratch = RentCleared( bitmap.ByteCount );
			}
			var data = scratch is null ? bitmap.GetBuffer() : scratch.AsSpan( 0, bitmap.ByteCount );
			fixed ( byte* pData = data )
			{
				if ( depth > 1 )
				{
					GetPixels3D( (0, 0, 0, width, height, depth), mip, data, outputFormat );
				}
				else
				{
					var rect = new NativeRect( 0, 0, width, height );
					if ( !RenderBackend.Default.ReadPixels( this, rect, 0, mip, rect, (IntPtr)pData, outputFormat, 0 ) )
					{
						bitmap.Dispose();
						return null;
					}
				}
			}
			if ( premultiplied ) bitmap.SetPixelData( data, premultiplied: true );
			return bitmap;
		}
		catch
		{
			bitmap.Dispose();
			throw;
		}
		finally
		{
			if ( scratch is not null ) ArrayPool<byte>.Shared.Return( scratch );
		}
	}

	/// <summary>
	/// A mip's size as it reads back: the texture's own, which is what the drawing device holds.
	/// </summary>
	internal (int Width, int Height) ReadSize( int mip ) => (Math.Max( Width >> mip, 1 ), Math.Max( Height >> mip, 1 ));

	/// <summary>Slices a whole read of a mip takes: a volume's shrink with its mips, an array's layers and a cube's faces don't.</summary>
	int ReadSlices( int mip ) => GetSliceCount( mip );

	private static int GetImageFormatSize( ImageFormat format )
	{
		switch ( format )
		{
			case ImageFormat.RGBA16161616F:
				return 8;
			case ImageFormat.RGBA8888:
			case ImageFormat.BGRA8888:
			case ImageFormat.ARGB8888:
			case ImageFormat.ABGR8888:
			case ImageFormat.R32F:
			case ImageFormat.R32_UINT:
				return 4;

			case ImageFormat.RGB888:
			case ImageFormat.BGR888:
				return 3;

			case ImageFormat.R16:
			case ImageFormat.R16F:
				return 2;

			case ImageFormat.I8:
				return 1;

			default:
				throw new NotImplementedException( $"Reading pixels with format {format} not yet implemented." );
		}
	}

	private int GetSliceCount( int mip )
	{
		var desc = Desc;
		if ( desc.m_nFlags.HasFlag( RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE ) )
			return Math.Max( 1, desc.m_nDepth >> mip );

		return Math.Max( 1, desc.ArrayCount );
	}

	private void ThrowIfSliceOutOfRange( int slice, int mip )
	{
		if ( slice < 0 || slice >= GetSliceCount( mip ) )
			throw new ArgumentOutOfRangeException( nameof( slice ) );
	}

	private void ThrowIfMipOutOfRange( int mip )
	{
		if ( mip < 0 || mip >= Mips )
			throw new ArgumentOutOfRangeException( nameof( mip ) );
	}

	// Block-compressed sizes count blocks while the copy writes texels, so the size check would let it run past the destination
	private static bool HasTexelSize( ImageFormat format ) => ImageLoader.GetMemRequired( 4, 4, 1, 1, format ) == 16 * GetBlockSize( format );

	private static void ThrowIfNoTexelSize( ImageFormat format )
	{
		if ( !HasTexelSize( format ) )
			throw new ArgumentException( $"Can't read pixels as block-compressed format {format}", "dstFormat" );
	}

	// Native image sizes are signed 32-bit. Validate each product before using it as a stride.
	internal static (int Stride, int Size) GetReadbackSize( int width, int height, int depth, int bytesPerBlock, bool compressed = false )
	{
		if ( width <= 0 || height <= 0 || depth <= 0 || bytesPerBlock <= 0 )
			throw new ArgumentException( "Invalid texture readback size" );

		// Same-format async reads can return raw 4x4 blocks, including partial edge blocks.
		if ( compressed )
		{
			width = (width - 1) / 4 + 1;
			height = (height - 1) / 4 + 1;
		}

		long stride = (long)width * bytesPerBlock;
		if ( stride > int.MaxValue / height / depth )
			throw new ArgumentException( "Invalid texture readback size" );

		return ((int)stride, (int)(stride * height * depth));
	}

	private static int GetBlockSize( ImageFormat format ) => ImageLoader.GetMemRequired( 1, 1, 1, 1, format );

	private static int GetImageFormatSize( ImageFormat format, int width, int height, int depth = 1 )
		=> GetReadbackSize( width, height, depth, GetBlockSize( format ), !HasTexelSize( format ) ).Size;

	/// <summary>
	/// Reads a 2D range of pixel values from the texture at the specified mip level, writing to <paramref name="dstData"/>.
	/// This reads one slice from a 2D texture array or 3D texture volume.
	/// </summary>
	/// <typeparam name="T">Pixel value type (e.g., <see cref="Color32"/>, <see cref="float"/>, <see cref="uint"/> or <see cref="byte"/>)</typeparam>
	/// <param name="srcRect">Pixel region to read.</param>
	/// <param name="slice">For 2D texture arrays or 3D texture volumes, which slice to read from.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <param name="dstData">Array to write to, starting at index 0 for the first read pixel.</param>
	/// <param name="dstFormat">Pixel format to use when writing to <paramref name="dstData"/>. We only support some common formats for now.</param>
	/// <param name="dstSize">Dimensions of destination pixel array. Matches <paramref name="srcRect"/> by default.</param>
	[Pure]
	public unsafe void GetPixels<T>( (int X, int Y, int Width, int Height) srcRect, int slice, int mip, Span<T> dstData, ImageFormat dstFormat, (int X, int Y) dstSize = default )
		where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		var pixelSize = Unsafe.SizeOf<T>();

		if ( dstSize.X < 0 || dstSize.Y < 0 )
			throw new ArgumentException( $"{nameof( dstSize )} can't be negative" );

		if ( dstSize.X == 0 )
			dstSize.X = srcRect.Width;

		if ( dstSize.Y == 0 )
			dstSize.Y = srcRect.Height;

		if ( srcRect.X < 0 || srcRect.Y < 0 ||
			srcRect.Width <= 0 || srcRect.Height <= 0 ||
			((long)srcRect.X + srcRect.Width) > Width ||
			((long)srcRect.Y + srcRect.Height) > Height )
		{
			throw new ArgumentException( $"{nameof( srcRect )} out of range" );
		}

		ThrowIfSliceOutOfRange( slice, mip );

		if ( dstSize.X > srcRect.Width || dstSize.Y > srcRect.Height )
			throw new ArgumentException( $"{nameof( dstSize )} can't be larger than {nameof( srcRect )}" );

		ThrowIfNoTexelSize( dstFormat );

		var (dstStrideBytes, sliceSize) = GetReadbackSize( dstSize.X, dstSize.Y, 1, GetBlockSize( dstFormat ) );

		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		var dataSize = (long)dstData.Length * pixelSize;

		if ( dataSize < sliceSize )
		{
			throw new ArgumentException( "Output array is too small to fit the given pixel range.",
				nameof( dstData ) );
		}

		var nativeSrcRect = new NativeRect { x = srcRect.X, y = srcRect.Y, w = srcRect.Width, h = srcRect.Height };
		var nativeDstRect = new NativeRect { x = 0, y = 0, w = dstSize.X, h = dstSize.Y };

		fixed ( T* dataPtr = dstData )
		{
			if ( !RenderBackend.Default.ReadPixels( this, nativeSrcRect, slice, mip, nativeDstRect, (IntPtr)dataPtr, dstFormat, dstStrideBytes ) )
				throw new Exception( "Unable to read texture pixels" );
		}
	}

	/// <summary>
	/// Reads a 2D range of pixel values from the texture at the specified mip level, writing to <paramref name="dstData"/>.
	/// This reads one slice from a 2D texture array or 3D texture volume.
	/// </summary>
	/// <typeparam name="T">Pixel value type (e.g., <see cref="Color32"/>, <see cref="float"/>, <see cref="uint"/> or <see cref="byte"/>)</typeparam>
	/// <param name="srcRect">Pixel region to read.</param>
	/// <param name="slice">For 2D texture arrays or 3D texture volumes, which slice to read from.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <param name="dstData">Array to write to, starting at index 0 for the first read pixel.</param>
	/// <param name="dstFormat">Pixel format to use when writing to <paramref name="dstData"/>. We only support some common formats for now.</param>
	/// <param name="dstRect">Dimensions of destination pixel array. Matches <paramref name="srcRect"/> by default.</param>
	/// <param name="dstStride">Stride of the destination array, this is likely your width in pixels.</param>
	[Pure]
	public unsafe void GetPixels<T>( (int X, int Y, int Width, int Height) srcRect, int slice, int mip, Span<T> dstData, ImageFormat dstFormat, (int X, int Y, int W, int H) dstRect, int dstStride )
		where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		var pixelByteSize = Unsafe.SizeOf<T>();

		if ( dstRect.X < 0 || dstRect.Y < 0 || dstRect.W < 0 || dstRect.H < 0 )
			throw new ArgumentException( $"{nameof( dstRect )} can't be negative" );

		if ( dstRect.W == 0 )
			dstRect.W = srcRect.Width;

		if ( dstRect.H == 0 )
			dstRect.H = srcRect.Height;

		if ( srcRect.X < 0 || srcRect.Y < 0 ||
			srcRect.Width <= 0 || srcRect.Height <= 0 ||
			((long)srcRect.X + srcRect.Width) > Width ||
			((long)srcRect.Y + srcRect.Height) > Height )
		{
			throw new ArgumentException( $"{nameof( srcRect )} out of range" );
		}

		ThrowIfSliceOutOfRange( slice, mip );

		if ( dstRect.W > srcRect.Width || dstRect.H > srcRect.Height )
			throw new ArgumentException( $"{nameof( dstRect )} can't be larger than {nameof( srcRect )}" );

		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		ThrowIfNoTexelSize( dstFormat );

		long formatSize = GetImageFormatSize( dstFormat );
		long strideBytes = (long)dstStride * pixelByteSize;
		long rowEndBytes = ((long)dstRect.X + dstRect.W) * formatSize;

		if ( strideBytes > int.MaxValue || rowEndBytes > strideBytes )
			throw new ArgumentException( $"{nameof( dstStride )} ({dstStride}) is too small for {nameof( dstRect )}" );

		var requiredBytes = ((long)dstRect.Y + dstRect.H - 1) * strideBytes + rowEndBytes;
		var dataSize = (long)dstData.Length * pixelByteSize;

		if ( requiredBytes > dataSize || requiredBytes > int.MaxValue )
		{
			throw new ArgumentException( $"Output rect size ({requiredBytes} bytes) exceeds destination array size ({dataSize} bytes)",
				nameof( dstData ) );
		}

		var nativeSrcRect = new NativeRect { x = srcRect.X, y = srcRect.Y, w = srcRect.Width, h = srcRect.Height };
		var nativeDstRect = new NativeRect { x = dstRect.X, y = dstRect.Y, w = dstRect.W, h = dstRect.H };

		fixed ( T* dataPtr = dstData )
		{
			if ( !RenderBackend.Default.ReadPixels( this, nativeSrcRect, slice, mip, nativeDstRect, (IntPtr)dataPtr, dstFormat, (int)strideBytes ) )
				throw new Exception( "Unable to read texture pixels" );
		}
	}

	/// <summary>
	/// Reads a 3D range of pixel values from the texture at the specified mip level, writing to <paramref name="dstData"/>.
	/// This can be used with a 2D texture array, or a 3D volume texture.
	/// </summary>
	/// <typeparam name="T">Pixel value type (e.g., <see cref="Color32"/>, <see cref="float"/>, <see cref="uint"/> or <see cref="byte"/>)</typeparam>
	/// <param name="srcBox">Pixel region to read.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <param name="dstData">Array to write to, starting at index 0 for the first read pixel.</param>
	/// <param name="dstFormat">Pixel format to use when writing to <paramref name="dstData"/>. We only support some common formats for now.</param>
	/// <param name="dstSize">Dimensions of destination pixel array. Matches <paramref name="srcBox"/> by default.</param>
	[Pure]
	public unsafe void GetPixels3D<T>( (int X, int Y, int Z, int Width, int Height, int Depth) srcBox, int mip, Span<T> dstData, ImageFormat dstFormat, (int X, int Y, int Z) dstSize = default ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		if ( dstSize.X < 0 || dstSize.Y < 0 || dstSize.Z < 0 )
			throw new ArgumentException( $"{nameof( dstSize )} can't be negative" );

		if ( dstSize.X == 0 )
			dstSize.X = srcBox.Width;

		if ( dstSize.Y == 0 )
			dstSize.Y = srcBox.Height;

		if ( dstSize.Z == 0 )
			dstSize.Z = srcBox.Depth;

		if ( srcBox.X < 0 || srcBox.Y < 0 || srcBox.Z < 0 ||
			srcBox.Width <= 0 || srcBox.Height <= 0 || srcBox.Depth <= 0 ||
			((long)srcBox.X + srcBox.Width) > Width ||
			((long)srcBox.Y + srcBox.Height) > Height ||
			((long)srcBox.Z + srcBox.Depth) > Depth )
		{
			throw new ArgumentException( $"{nameof( srcBox )} out of range" );
		}

		if ( dstSize.X > srcBox.Width || dstSize.Y > srcBox.Height )
			throw new ArgumentException( $"{nameof( dstSize )} can't be larger than {nameof( srcBox )}" );

		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		ThrowIfNoTexelSize( dstFormat );

		var (_, requiredBytes) = GetReadbackSize( dstSize.X, dstSize.Y, srcBox.Depth, GetBlockSize( dstFormat ) );
		if ( requiredBytes > (long)dstData.Length * Unsafe.SizeOf<T>() )
			throw new ArgumentException( "Output size exceeds destination array size", nameof( dstData ) );

		fixed ( T* dataPtr = dstData )
		{
			if ( !RenderBackend.Default.ReadPixels3D( this, srcBox, mip, (dstSize.X, dstSize.Y), (IntPtr)dataPtr, dstFormat ) )
				throw new Exception( "Unable to read texture pixels" );
		}
	}

	/// <summary>
	/// Reads a single pixel color.
	/// </summary>
	[Pure]
	public unsafe Color32 GetPixel( float x, float y, int mip = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		x = x.FloorToInt();
		y = y.FloorToInt();

		if ( x < 0 ) return Color.Green;
		if ( y < 0 ) return Color.Green;
		if ( x > Width - 1 ) return Color.Green;
		if ( y > Height - 1 ) return Color.Green;

		mip = Math.Clamp( mip, 0, Mips - 1 );

		int d = (int)Math.Pow( 2, mip );

		var data = new Color32[1];
		var source = new NativeRect { x = (int)x, y = (int)y, w = 1, h = 1 };
		var dest = new NativeRect { x = 0, y = 0, w = 1, h = 1 };

		fixed ( Color32* dataPtr = data )
		{
			if ( !RenderBackend.Default.ReadPixels( this, source, 0, mip, dest, (IntPtr)dataPtr, ImageFormat.RGBA8888, 0 ) )
				return Color.Red;
		}

		return data[0];
	}

	/// <summary>
	/// Reads a single pixel color from a volume or array texture.
	/// </summary>
	[Pure]
	public unsafe Color32 GetPixel3D( float x, float y, float z, int mip = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		x = x.FloorToInt();
		y = y.FloorToInt();
		z = z.FloorToInt();

		if ( x < 0 ) return Color.Green;
		if ( y < 0 ) return Color.Green;
		if ( z < 0 ) return Color.Green;
		if ( x > Width - 1 ) return Color.Green;
		if ( y > Height - 1 ) return Color.Green;
		if ( z > Depth - 1 ) return Color.Green;

		mip = Math.Clamp( mip, 0, Mips - 1 );

		var data = new Color32[1];
		var source = new NativeRect { x = (int)x, y = (int)y, w = 1, h = 1 };
		var dest = new NativeRect { x = 0, y = 0, w = 1, h = 1 };

		fixed ( Color32* dataPtr = data )
		{
			if ( !RenderBackend.Default.ReadPixels( this, source, (int)z, mip, dest, (IntPtr)dataPtr, ImageFormat.RGBA8888, 0 ) )
				return Color.Red;
		}

		return data[0];
	}

	/// <summary>
	/// Asynchronously reads all pixel colors from the texture at the specified mip level.
	/// </summary>
	/// <param name="callback">Callback function that receives the pixel data when ready.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// The data provided to the callback is only valid for the duration of the callback execution.
	/// Storing references to the Span beyond the callback's scope will result in undefined behavior.
	/// </remarks>
	public void GetPixelsAsync( Action<ReadOnlySpan<Color32>> callback, int mip = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		mip = Math.Clamp( mip, 0, Mips - 1 );
		var (width, height) = ReadSize( mip );

		if ( Depth == 1 )
		{
			var rect = (X: 0, Y: 0, Width: width, Height: height);

			GetPixelsAsync( callback, ImageFormat.RGBA8888, rect, 0, mip );
		}
		else
		{
			var box = (X: 0, Y: 0, Z: 0, Width: width, Height: height, Depth: ReadSlices( mip ));

			GetPixelsAsync3D( callback, ImageFormat.RGBA8888, box, mip );
		}
	}

	/// <summary>
	/// Asynchronously reads a 2D range of pixel values from the texture at the specified mip level.
	/// </summary>
	/// <typeparam name="T">Pixel value type (e.g., <see cref="Color32"/>, <see cref="float"/>, <see cref="uint"/> or <see cref="byte"/>)</typeparam>
	/// <param name="callback">Callback function that receives the pixel data when ready.</param>
	/// <param name="dstFormat">Pixel format to use when writing to the destination buffer.</param>
	/// <param name="srcRect">Pixel region to read. If omitted full texture will be read.</param>
	/// <param name="slice">For 2D texture arrays or 3D texture volumes, which slice to read from.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// The data provided to the callback is only valid for the duration of the callback execution.
	/// Storing references to the Span beyond the callback's scope will result in undefined behavior.
	/// </remarks>
	public void GetPixelsAsync<T>( Action<ReadOnlySpan<T>> callback, ImageFormat dstFormat = ImageFormat.Default, (int X, int Y, int Width, int Height) srcRect = default, int slice = 0, int mip = 0 ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		ThrowIfMipOutOfRange( mip );

		if ( srcRect.X < 0 || srcRect.Y < 0 ||
			srcRect.Width <= 0 || srcRect.Height <= 0 ||
			((long)srcRect.X + srcRect.Width) > Math.Max( 1, Width >> mip ) ||
			((long)srcRect.Y + srcRect.Height) > Math.Max( 1, Height >> mip ) )
		{
			throw new ArgumentException( $"{nameof( srcRect )} out of range" );
		}

		ThrowIfSliceOutOfRange( slice, mip );

		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		if ( dstFormat == ImageFormat.Default ) dstFormat = ImageFormat;
		if ( dstFormat != ImageFormat ) ThrowIfNoTexelSize( dstFormat );

		AsyncGPUReadback.ReadTextureAsync( this, ( readData, readFormat, readMip, readWidth, readHeight, doneWithData ) =>
		{
			if ( dstFormat != readFormat )
			{
				int dstSize = GetImageFormatSize( dstFormat, readWidth, readHeight );
				byte[] dstBuffer = RentCleared( dstSize );
				try
				{
					ConvertImageDataTo( readData, readFormat, dstBuffer.AsSpan(), dstFormat, readWidth, readHeight );
					doneWithData();
					var typedResult = MemoryMarshal.Cast<byte, T>( dstBuffer.AsSpan( 0, dstSize ) );
					callback( typedResult );

				}
				finally
				{
					ArrayPool<byte>.Shared.Return( dstBuffer );
				}
			}
			else
			{
				var typedResult = MemoryMarshal.Cast<byte, T>( readData );
				callback( typedResult );
			}
		}, slice, mip, srcRect );
	}

	/// <summary>
	/// Asynchronously reads a 3D range of pixel values from the texture at the specified mip level.
	/// </summary>
	/// <typeparam name="T">Pixel value type (e.g., <see cref="Color32"/>, <see cref="float"/>, <see cref="uint"/> or <see cref="byte"/>)</typeparam>
	/// <param name="callback">Callback function that receives the pixel data when ready.</param>
	/// <param name="dstFormat">Pixel format to use when writing to the destination buffer.</param>
	/// <param name="srcBox">Pixel region to read. If omitted full texture will be read.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// The data provided to the callback is only valid for the duration of the callback execution.
	/// Storing references to the Span beyond the callback's scope will result in undefined behavior.
	/// </remarks>
	public void GetPixelsAsync3D<T>( Action<ReadOnlySpan<T>> callback, ImageFormat dstFormat = ImageFormat.Default, (int X, int Y, int Z, int Width, int Height, int Depth) srcBox = default, int mip = 0 ) where T : unmanaged
	{
		ThreadSafe.AssertIsMainThread();
		// Default to full texture if not specified
		if ( srcBox.Depth == 0 )
			srcBox.Depth = Depth;

		ThrowIfMipOutOfRange( mip );

		if ( srcBox.X < 0 || srcBox.Y < 0 || srcBox.Z < 0 ||
			srcBox.Width <= 0 || srcBox.Height <= 0 || srcBox.Depth <= 0 ||
			((long)srcBox.X + srcBox.Width) > Math.Max( 1, Width >> mip ) ||
			((long)srcBox.Y + srcBox.Height) > Math.Max( 1, Height >> mip ) ||
			((long)srcBox.Z + srcBox.Depth) > GetSliceCount( mip ) )
		{
			throw new ArgumentException( $"{nameof( srcBox )} out of range" );
		}

		if ( !SandboxedUnsafe.IsAcceptablePod<T>() )
			throw new ArgumentException( $"{nameof( T )} must be a POD type" );

		if ( dstFormat == ImageFormat.Default ) dstFormat = ImageFormat;
		if ( dstFormat != ImageFormat ) ThrowIfNoTexelSize( dstFormat );

		var totalBytes = GetImageFormatSize( dstFormat, srcBox.Width, srcBox.Height, srcBox.Depth );
		var sliceSize = totalBytes / srcBox.Depth;

		// Create final buffer to hold all slices
		byte[] resultBuffer = RentCleared( totalBytes );

		var completedSlices = 0;
		// Process each slice asynchronously
		for ( var z = 0; z < srcBox.Depth; z++ )
		{
			var currentZ = z;
			var srcRect = (srcBox.X, srcBox.Y, srcBox.Width, srcBox.Height);
			var sliceIndex = srcBox.Z + currentZ;

			AsyncGPUReadback.ReadTextureAsync( this, ( readData, readFormat, readMip, readWidth, readHeight, doneWithData ) =>
			{
				var sliceOffset = currentZ * sliceSize;

				if ( dstFormat != readFormat )
				{
					ConvertImageDataTo( readData, readFormat, resultBuffer.AsSpan( sliceOffset, sliceSize ), dstFormat, readWidth, readHeight );
				}
				else
				{
					readData.CopyTo( resultBuffer.AsSpan( sliceOffset, sliceSize ) );
				}
				doneWithData();

				// Check if this was the last slice
				if ( Interlocked.Increment( ref completedSlices ) == srcBox.Depth )
				{
					try
					{
						var typedResult = MemoryMarshal.Cast<byte, T>( resultBuffer.AsSpan( 0, totalBytes ) );
						// All slices are ready, call the callback with the final buffer
						callback( typedResult );
					}
					finally
					{
						ArrayPool<byte>.Shared.Return( resultBuffer );
					}
				}
			}, sliceIndex, mip, srcRect );
		}
	}

	/// <summary>
	/// Asynchronously reads the texture into a bitmap at the specified mip level.
	/// </summary>
	/// <param name="callback">Callback function that receives the bitmap when ready.</param>
	/// <param name="mip">Mip level to read from.</param>
	/// <remarks>
	/// This operation is asynchronous and won't block the calling thread while data is downloaded from the GPU.
	/// Unlike the other async methods, the Bitmap provided to the callback is valid beyond the callback's scope
	/// as it owns its memory. Premultiplied textures are converted to the bitmap's straight-alpha format during readback.
	/// </remarks>
	public void GetBitmapAsync( Action<Bitmap> callback, int mip = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		mip = Math.Clamp( mip, 0, Mips - 1 );

		bool floatingPoint = ImageFormat == ImageFormat.RGBA16161616F;
		var (width, height) = ReadSize( mip );
		var dstFormat = floatingPoint ? ImageFormat.RGBA16161616F : ImageFormat.RGBA8888;
		var premultiplied = Flags.HasFlag( TextureFlags.PremultipliedAlpha );

		AsyncGPUReadback.ReadTextureAsync( this, ( readData, readFormat, readMip, readWidth, readHeight, doneWithData ) =>
		{
			var bitmap = new Bitmap( width, height, floatingPoint );
			byte[] converted = null;
			try
			{
				if ( dstFormat != readFormat )
				{
					converted = RentCleared( bitmap.ByteCount );
					var pixels = converted.AsSpan( 0, bitmap.ByteCount );
					ConvertImageDataTo( readData, readFormat, pixels, dstFormat, width, height );
					bitmap.SetPixelData( pixels, premultiplied );
				}
				else
				{
					bitmap.SetPixelData( readData, premultiplied );
				}
			}
			catch
			{
				bitmap.Dispose();
				throw;
			}
			finally
			{
				if ( converted is not null ) ArrayPool<byte>.Shared.Return( converted );
			}
			doneWithData();

			callback( bitmap );
		}, 0, mip, (0, 0, width, height) );
	}

	// Its own class, so warning doesn't run Texture's static constructor
	static class Unconvertible
	{
		internal static readonly System.Collections.Concurrent.ConcurrentDictionary<(ImageFormat, ImageFormat), bool> Warned = new();
	}

	/// <summary>
	/// Converts image data from one format to another and writes to an existing buffer.
	/// </summary>
	// The process-wide pool hands back old data, and any part a readback doesn't fill reaches game code
	internal static byte[] RentCleared( int size )
	{
		var buffer = ArrayPool<byte>.Shared.Rent( size );
		buffer.AsSpan( 0, size ).Clear();
		return buffer;
	}

	internal static unsafe void ConvertImageDataTo(
		ReadOnlySpan<byte> srcData,
		ImageFormat srcFormat,
		Span<byte> dstBuffer,
		ImageFormat dstFormat,
		int width,
		int height )
	{
		if ( dstBuffer.Length < GetImageFormatSize( dstFormat, width, height ) )
			throw new ArgumentException( "Destination buffer is too small for the converted image.", nameof( dstBuffer ) );

		fixed ( byte* srcPtr = srcData )
		fixed ( byte* dstPtr = dstBuffer )
		{
			// The conversion writes rows of texels, which a block-compressed destination doesn't have
			if ( !HasTexelSize( dstFormat ) || !ImageLoader.ConvertImageFormat(
				(IntPtr)srcPtr, srcFormat,
				(IntPtr)dstPtr, dstFormat,
				width, height,
				0, width * GetImageFormatSize( dstFormat ) ) )
			{
				// Blank rather than throw, so the readback callback still runs
				dstBuffer.Clear();
				if ( Unconvertible.Warned.TryAdd( (srcFormat, dstFormat), true ) )
					Log.Warning( $"Can't convert texture readback from {srcFormat} to {dstFormat}" );
			}
		}
	}
}
