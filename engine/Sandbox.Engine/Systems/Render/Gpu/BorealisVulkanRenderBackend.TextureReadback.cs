using Borealis.Gpu;
using Borealis.Vulkan;
using System.Collections.Concurrent;
using GpuFormat = Borealis.Vulkan.Format;

namespace Sandbox;

/// <summary>
/// Texture readbacks: ones that wait (<see cref="Texture.GetPixels(int)"/> and the rest), and ones that don't, for recording
/// the screen.
/// </summary>
internal sealed partial class BorealisVulkanRenderBackend
{
	// The readback buffer reads that wait share, kept up to KeptPixelReadback bytes; larger reads make one of their own
	BufferHandle pixelReadback;
	long pixelReadbackSize;
	const long KeptPixelReadback = 4 << 20;

	/// <summary>
	/// Wait for drawing and apply deferred texture replacements before looking up the image to read.
	/// </summary>
	void ReadFromMain()
	{
		FromMain();
		if ( !drawing && ThreadSafe.IsMainThread ) ReleaseDeferred();
	}

	/// <summary>
	/// Waits for submitted GPU work and reads a rectangle from one mip and slice, converting to the requested engine format
	/// on the CPU. Requires a matching size and a closed render block.
	/// </summary>
	public override unsafe bool ReadPixels( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int stride )
	{
		ReadFromMain();
		if ( list is not null ) return false;
		if ( source.w != destination.w || source.h != destination.h || source.w <= 0 || source.h <= 0 ) return false;

		var (handle, viewLayout) = ReadSourceOf( texture );
		var info = gpu.InfoOf( handle );
		if ( mip < 0 ) return false;

		var pixel = TextureDataSize.GetBytes( 1, 1, 1, 1, format );
		if ( pixel <= 0 ) return false;
		stride = stride > 0 ? stride : destination.w * pixel;

		// Streamed images can start at a coarser mip. Read missing detail from the file or, if unavailable, upscale the
		// finest resident mip.
		var missing = MipsShort( Math.Max( texture.Width, texture.Height ), Math.Max( info.Width, info.Height ) );
		if ( mip < missing )
		{
			if ( info.Dimension != TextureDimension.Texture2D || info.Samples > 1 || slice < 0 || slice >= ArrayLayersOf( info ) ) return false;
			return ReadStreamedFromFile( texture, source, slice, mip, destination, data, format, pixel, stride )
				|| ReadScaledUp( handle, info, source, slice, Math.Max( texture.Width >> mip, 1 ), Math.Max( texture.Height >> mip, 1 ), destination, data, format, pixel, stride );
		}

		mip -= missing;
		var volume = info.Dimension == TextureDimension.Texture3D;
		var slices = volume ? Math.Max( info.Depth >> mip, 1 ) : ArrayLayersOf( info );
		if ( mip >= info.Mips || slice < 0 || slice >= slices || info.Samples > 1 ) return false;
		if ( ReadFormatOf( info.Format ) is not { } read ) return false;

		int width = Math.Max( info.Width >> mip, 1 ), height = Math.Max( info.Height >> mip, 1 );
		if ( source.x < 0 || source.y < 0 || source.x + source.w > width || source.y + source.h > height ) return false;

		// Even a single slice read copies the entire volume mip. Check the buffer size before allocating or submitting.
		if ( ReadbackBytes( info, mip ) is not { } size ) return false;
		var sliceBytes = size / (volume ? slices : 1);

		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			var bytes = ReadTextureToBuffer( handle, readback, mip, volume ? 0 : slice, viewLayout )
				.Slice( (int)(volume ? sliceBytes * slice : 0), (int)sliceBytes );
			return CopyPixels( bytes, read.Format, info.Format.IsCompressed(), width, height, source, destination, data, format, pixel, stride );
		}
		finally
		{
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	/// <summary>
	/// A box of a volume's mip from one copy of it. Reading a slice at a time copies the whole volume for each, which for a
	/// big one is gigabytes of readback and a GPU wait apiece.
	/// </summary>
	public override unsafe bool ReadPixels3D( Texture texture, (int X, int Y, int Z, int Width, int Height, int Depth) source, int mip, (int Width, int Height) destination, IntPtr data, ImageFormat format )
	{
		ReadFromMain();
		var handle = TextureOf( texture );
		var info = gpu.InfoOf( handle );

		// A streamed volume with mips missing, or anything that isn't a plain volume, goes a slice at a time
		if ( info.Dimension != TextureDimension.Texture3D || info.Samples > 1 || MipsShort( texture.Width, info.Width ) != 0 )
			return base.ReadPixels3D( texture, source, mip, destination, data, format );

		if ( list is not null ) return false;
		if ( source.Width != destination.Width || source.Height != destination.Height ) return false;

		var pixel = TextureDataSize.GetBytes( 1, 1, 1, 1, format );
		var slices = Math.Max( info.Depth >> mip, 1 );
		int width = Math.Max( info.Width >> mip, 1 ), height = Math.Max( info.Height >> mip, 1 );
		if ( pixel <= 0 || mip < 0 || mip >= info.Mips || ReadFormatOf( info.Format ) is not { } read ) return false;
		if ( source.X < 0 || source.Y < 0 || source.Z < 0 || source.X + source.Width > width || source.Y + source.Height > height || source.Z + source.Depth > slices ) return false;
		if ( ReadbackBytes( info, mip ) is not { } size ) return false;

		var sliceBytes = size / slices;
		var from = new NativeRect { x = source.X, y = source.Y, w = source.Width, h = source.Height };
		var to = new NativeRect { x = 0, y = 0, w = destination.Width, h = destination.Height };
		var stride = destination.Width * pixel;

		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			var bytes = ReadTextureToBuffer( handle, readback, mip, 0 );
			for ( int z = 0; z < source.Depth; z++ )
			{
				var slice = bytes.Slice( sliceBytes * (source.Z + z), sliceBytes );
				if ( !CopyPixels( slice, read.Format, info.Format.IsCompressed(), width, height, from, to, data + (nint)((long)stride * destination.Height * z), format, pixel, stride ) ) return false;
			}

			return true;
		}
		finally
		{
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	/// <summary>
	/// How many mips finer than its image's finest a texture has: a streamed material texture's image holds only the mips
	/// drawn so far. 0 for an image the texture's size.
	/// </summary>
	internal static int MipsShort( int textureWidth, int imageWidth )
	{
		var shift = 0;
		while ( shift < 16 && Math.Max( textureWidth >> shift, 1 ) > imageWidth ) shift++;
		return shift;
	}

	/// <summary>Reads a missing mip from the compiled texture if the file contains it.</summary>
	unsafe bool ReadStreamedFromFile( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int pixel, int stride )
	{
		if ( MaterialTextureOf( texture )?.Stream is not { } stream ) return false;

		Borealis.Source2.Materials.TextureFile file = null;
		try
		{
			file = stream.ReadMip( mip );
			if ( file is null || mip >= file.Mips || mip < file.TopMip || slice >= file.Slices ) return false;
			if ( ImageFormatOf( file.Format ) is not { } stored ) return false;

			int width = Math.Max( file.Width >> mip, 1 ), height = Math.Max( file.Height >> mip, 1 );
			var sliceBytes = file.Format.RowPitch( width ) * file.Format.Rows( height );
			return CopyPixels( file.Mip( mip ).Slice( sliceBytes * slice, sliceBytes ), stored, file.Format.IsCompressed(), width, height, source, destination, data, format, pixel, stride );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or System.IO.InvalidDataException or ObjectDisposedException )
		{
			return false;
		}
		finally
		{
			file?.Release();
		}
	}

	/// <summary>
	/// Samples the finest resident mip at the requested level's logical dimensions, including odd edges.
	/// </summary>
	unsafe bool ReadScaledUp( TextureHandle handle, in TextureInfo info, NativeRect source, int slice, int width, int height, NativeRect destination, IntPtr data, ImageFormat format, int pixel, int stride )
	{
		if ( ReadFormatOf( info.Format ) is not { } read || ReadbackBytes( info ) is not { } size ) return false;

		if ( source.x < 0 || source.y < 0 || source.x + source.w > width || source.y + source.h > height ) return false;
		var finest = new NativeRect { x = 0, y = 0, w = info.Width, h = info.Height };
		var bytes = info.Width * info.Height * pixel;
		var whole = System.Buffers.ArrayPool<byte>.Shared.Rent( bytes );
		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			fixed ( byte* into = whole )
			{
				if ( !CopyPixels( ReadTextureToBuffer( handle, readback, 0, slice ).Slice( 0, size ), read.Format, info.Format.IsCompressed(), info.Width, info.Height, finest, finest, (IntPtr)into, format, pixel, info.Width * pixel ) ) return false;
			}

			for ( int y = 0; y < source.h; y++ )
			{
				var row = new Span<byte>( (byte*)data + (long)(destination.y + y) * stride + (long)destination.x * pixel, source.w * pixel );
				var from = ((source.y + y) * info.Height / height) * info.Width;
				for ( int x = 0; x < source.w; x++ )
					whole.AsSpan( (from + (source.x + x) * info.Width / width) * pixel, pixel ).CopyTo( row.Slice( x * pixel, pixel ) );
			}

			return true;
		}
		finally
		{
			System.Buffers.ArrayPool<byte>.Shared.Return( whole );
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	BufferHandle AcquirePixelReadback( long size, out bool kept )
	{
		kept = size <= KeptPixelReadback;
		if ( !kept ) return gpu.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "Pixel readback" } );

		if ( pixelReadbackSize < size )
		{
			var capacity = Math.Min( Math.Max( size, 64 << 10 ), KeptPixelReadback );
			var buffer = gpu.CreateBuffer( new BufferInfo { Size = capacity, Memory = MemoryLocation.Readback, Name = "Pixel readback" } );
			if ( pixelReadback.IsValid ) gpu.Destroy( pixelReadback );
			pixelReadback = buffer;
			pixelReadbackSize = capacity;
		}

		return pixelReadback;
	}

	/// <summary>
	/// Copies a mip and layer of <paramref name="handle"/> into <paramref name="readback"/> and waits for it. A texture a view
	/// drew (<paramref name="viewLayout"/>) is left in that view's layout, where Borealis's frames expect it.
	/// </summary>
	Span<byte> ReadTextureToBuffer( TextureHandle handle, BufferHandle readback, int mip = 0, int layer = 0, ImageLayout? viewLayout = null )
	{
		// The streamer copies resident levels independently of this graphics context.
		// Leave the image in the layout it expects, even after a CPU readback.
		if ( streamedImages.TryGetValue( handle, out var streamed ) ) viewLayout ??= streamed.Layout;
		SubmitUploads();
		var copy = gpu.BeginCommandList( QueueType.Graphics, "Readback" );
		context.Begin( copy );
		if ( viewLayout is { } layout ) context.Track( handle, layout );
		// The window can present its last frame again immediately after a screenshot.
		var restore = context.LayoutOf( handle );
		context.CopyToBuffer( handle, readback, mip, layer );
		if ( restore != ImageLayout.Undefined ) context.PrepareNative( handle, restore, false );
		context.Finish();
		using ( Sandbox.Rendering.RenderSync.Readback( "Texture.GetPixels" ) ) gpu.Wait( gpu.Submit( copy ) );
		return gpu.Map( readback );
	}

	/// <summary>
	/// The engine form of what a backing's copy to a buffer holds, for converting it, and its bytes a texel (per block when
	/// compressed); null for formats with none. A depth backing copies its depth alone: a float, or 16 bits.
	/// </summary>
	static (ImageFormat Format, int Texel)? ReadFormatOf( GpuFormat format ) => format switch
	{
		GpuFormat.D32Float or GpuFormat.D32FloatS8Uint => (ImageFormat.R32F, 4),
		GpuFormat.D16Unorm => (ImageFormat.R16, 2),
		_ => ImageFormatOf( format ) is { } engine ? (engine, format.BytesPerBlock()) : null,
	};

	// Callbacks return buffers here regardless of the capture size at completion.
	readonly ConcurrentQueue<BufferHandle> returnedTextureReadBuffers = new();
	readonly Queue<BufferHandle> textureReadBuffers = new();
	int textureReadSize;

	void RecycleTextureReadBuffers()
	{
		while ( returnedTextureReadBuffers.TryDequeue( out var buffer ) )
		{
			if ( gpu.SizeOf( buffer ) == textureReadSize ) textureReadBuffers.Enqueue( buffer );
			else gpu.Destroy( buffer );
		}
	}

	void DestroyTextureReadBuffers()
	{
		while ( textureReadBuffers.TryDequeue( out var buffer ) ) gpu.Destroy( buffer );
		while ( returnedTextureReadBuffers.TryDequeue( out var returned ) ) gpu.Destroy( returned );
	}

	/// <summary>
	/// Returns the tightly packed byte count for one mip of one layer, including all volume slices.
	/// The count includes whole compression blocks and only the depth aspect of depth-stencil formats.
	/// </summary>
	internal static long CopyBytes( in TextureInfo info, int mip = 0 )
	{
		int width = Math.Max( info.Width >> mip, 1 ), height = Math.Max( info.Height >> mip, 1 );
		var slice = info.Format.IsDepth()
			? (long)width * height * (ReadFormatOf( info.Format )?.Texel ?? info.Format.BytesPerBlock())
			: (long)info.Format.RowPitch( width ) * info.Format.Rows( height );
		return slice * (info.Dimension == TextureDimension.Texture3D ? Math.Max( info.Depth >> mip, 1 ) : 1);
	}

	/// <summary>The bytes of a readback of one mip (<see cref="CopyBytes"/>), or null past what one buffer read back here can hold.</summary>
	internal static int? ReadbackBytes( in TextureInfo info, int mip = 0 ) => CopyBytes( info, mip ) is var bytes && bytes <= int.MaxValue ? (int)bytes : null;

	/// <summary>
	/// Copies mip zero at this point in the block and delivers tightly packed texture data on a worker after GPU completion.
	/// Returns false if the texture exceeds what a single readback buffer can hold. Optional <paramref name="onDrop"/> runs
	/// if the backend is disposed before the readback completes.
	/// </summary>
	internal bool ReadTextureAsync( Texture texture, BufferReadCallback callback, Action onDrop = null )
	{
		_ = Recording;
		var handle = TextureOf( texture );
		var info = gpu.InfoOf( handle );
		if ( ReadbackBytes( info ) is not { } size )
		{
			Log.Warning( $"Can't read back {texture.ResourceName ?? "a texture"}: {info.Width}x{info.Height}x{info.Depth} {info.Format} is past what one readback holds" );
			return false;
		}

		if ( size != textureReadSize )
		{
			while ( textureReadBuffers.TryDequeue( out var old ) ) gpu.Destroy( old );
			textureReadSize = size;
		}
		if ( textureReadBuffers.Count == 0 ) RecycleTextureReadBuffers();

		var readback = new Readback
		{
			Buffer = textureReadBuffers.TryDequeue( out var free ) ? free : gpu.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "Texture readback" } ),
			Size = size,
			Callback = callback,
			OnDrop = onDrop,
			Frame = gpu.FrameNumber,
			ReturnTo = returnedTextureReadBuffers,
		};

		context.CopyToBuffer( handle, readback.Buffer );
		blockReadbacks.Add( readback );
		return true;
	}
}
