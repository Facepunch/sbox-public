using NativeEngine;
using Sandbox.Rendering;
using System.Buffers;

namespace Sandbox;

/// <summary>
/// The device under <see cref="Graphics"/>: what its statics, <see cref="Rendering.CommandList"/>, compute shaders and
/// GPU buffers record with. Each render block (<see cref="Graphics.Scope"/>) draws on one; outside a block, buffer
/// uploads and readbacks go to <see cref="Default"/>: Borealis.Vulkan's (<c>BorealisVulkanRenderBackend</c>), or none
/// (<see cref="HeadlessRenderBackend"/>). Callers validate their arguments before they get here, so a backend only lowers the call.
/// </summary>
internal abstract class RenderBackend : IBufferDevice
{
	/// <summary>
	/// The process's device: a Borealis.Vulkan device's (<see cref="Graphics.Initialize"/>), or none in a process that doesn't draw
	/// (<see cref="HeadlessRenderBackend"/>).
	/// </summary>
	public static RenderBackend Default { get; private set; } = HeadlessRenderBackend.Instance;

	/// <summary>
	/// Make <paramref name="backend"/> the process's device, before anything renders; null goes back to none.
	/// </summary>
	internal static void SetDefault( RenderBackend backend ) => Default = backend ?? HeadlessRenderBackend.Instance;

	//
	// Blocks and resources
	//

	/// <summary>
	/// Start a render block with no view on this device (<see cref="Graphics.Scope.CreateOn"/>): the
	/// attributes it starts with.
	/// </summary>
	public abstract RenderAttributes BeginBlock();

	/// <summary>Submit what the block recorded.</summary>
	public abstract void EndBlock();

	/// <summary>
	/// A block for work the game asks for outside one, which runs at once on Source 2's device (a compute dispatch, a texture
	/// copy, mips, painting into a texture): a block of its own, submitted on disposal, unless the device records it with
	/// what it uploads before the next block (Borealis.Vulkan).
	/// </summary>
	internal virtual Graphics.Scope BeginUpdateWork() => Graphics.Scope.CreateOn( this );

	/// <summary>
	/// Whether update-time work recorded on this thread (painting into a texture) runs later, through
	/// <see cref="DeferUpdateWork"/>: on the main thread while a render thread draws a frame on this device (Borealis.Vulkan).
	/// </summary>
	internal virtual bool DefersUpdateWork => false;

	/// <summary>
	/// Run <paramref name="work"/>, which opens update-time work of its own (<see cref="BeginUpdateWork"/>), once the frame the
	/// render thread draws is drawn, in order with this thread's other writes to the device meanwhile.
	/// </summary>
	internal virtual void DeferUpdateWork( Action work ) => work();

	/// <summary>
	/// On the main thread, before taking a lock the render thread also takes, when what follows under it may wait for the
	/// drawing (a compute dispatch outside a block): wait for the frame the render thread draws now, so nothing waits for it
	/// with the lock held. Only the main thread hands frames over, so none starts before the lock is let go.
	/// </summary>
	internal virtual void FinishDrawing() { }

	/// <summary>A texture's bindless index on this device: its linear view; the sRGB view is the next.</summary>
	public abstract int TextureIndex( Texture texture );

	/// <summary>A sampler state's bindless index on this device.</summary>
	public abstract int SamplerIndex( SamplerState state );

	/// <summary>
	/// What uploads are counted against: copies made under one key are visible to later draws under it.
	/// </summary>
	public abstract IntPtr UploadContext { get; }

	/// <summary>Forget what this device holds for an engine texture or buffer that's being disposed.</summary>
	public virtual void Release( object resource ) { }

	/// <summary>A compiled texture file was written over: forget what this device loaded from it, so the next load reads the new one.</summary>
	public virtual void ForgetFile( string path ) { }

	/// <summary>
	/// A texture is drawn this frame at <paramref name="requiredMipSize"/> texels (<see cref="Texture.MarkUsed"/>): a device
	/// that streams textures keeps the mips that cover it. Any thread.
	/// </summary>
	public virtual void MarkUsed( Texture texture, int requiredMipSize ) { }

	/// <summary>
	/// Read a rectangle of one mip and slice of a texture, as this device holds it, into <paramref name="data"/> as
	/// <paramref name="format"/> at <paramref name="destination"/>, rows <paramref name="stride"/> bytes apart (0 packs
	/// them). Waits for the GPU. False when it can't.
	/// </summary>
	public abstract bool ReadPixels( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int stride );

	/// <summary>
	/// Read a box of one mip of a volume texture, as this device holds it, into <paramref name="data"/> as
	/// <paramref name="format"/>: a slice after another, each <paramref name="destination"/> texels. Waits for the GPU.
	/// False when it can't. A device that copies a whole volume to read a slice should read the box in one copy.
	/// </summary>
	public virtual bool ReadPixels3D( Texture texture, (int X, int Y, int Z, int Width, int Height, int Depth) source, int mip, (int Width, int Height) destination, IntPtr data, ImageFormat format )
	{
		var sliceBytes = (long)TextureDataSize.GetBytes( destination.Width, destination.Height, 1, 1, format );
		if ( sliceBytes <= 0 ) return false;

		for ( int z = 0; z < source.Depth; z++ )
		{
			var from = new NativeRect { x = source.X, y = source.Y, w = source.Width, h = source.Height };
			var to = new NativeRect { x = 0, y = 0, w = destination.Width, h = destination.Height };
			if ( !ReadPixels( texture, from, source.Z + z, mip, to, data + (nint)(sliceBytes * z), format, 0 ) ) return false;
		}

		return true;
	}

	/// <summary>Copy a rectangle from one mip's bytes, converting a block-rounded mip only when necessary.</summary>
	protected static unsafe bool CopyPixels( ReadOnlySpan<byte> bytes, ImageFormat stored, bool compressed, int width, int height,
		NativeRect source, NativeRect destination, IntPtr data, ImageFormat format, int pixel, int stride )
	{
		if ( source.x < 0 || source.y < 0 || source.x + source.w > width || source.y + source.h > height ) return false;

		// A block-compressed destination has no size per texel, the row copy below would run past the caller's buffer
		if ( TextureDataSize.GetBytes( 4, 4, 1, 1, format ) != 16 * pixel ) return false;

		int decodedWidth = compressed ? (width + 3) & ~3 : width;
		byte[] converted = null, decoded = null;
		try
		{
			if ( stored != format || compressed )
			{
				int decodedHeight = compressed ? (height + 3) & ~3 : height;
				// The image loader doesn't decode BC4 and BC5: decoded here to RGBA (red, and red and green), then converted
				if ( stored is ImageFormat.ATI1N or ImageFormat.ATI2N )
				{
					decoded = ArrayPool<byte>.Shared.Rent( decodedWidth * decodedHeight * 4 );
					DecodeRedGreenBlocks( bytes, stored == ImageFormat.ATI2N, decodedWidth, decodedHeight, decoded );
					bytes = decoded;
					stored = ImageFormat.RGBA8888;
				}

				// BC2 and BC3 store identical colour blocks. The image loader handles BC3, so
				// decode the colour that way and replace its alpha with BC2's explicit nibbles.
				if ( stored == ImageFormat.DXT3 )
				{
					decoded = ArrayPool<byte>.Shared.Rent( decodedWidth * decodedHeight * 4 );
					fixed ( byte* src = bytes )
					fixed ( byte* dst = decoded )
					{
						if ( !ImageLoader.ConvertImageFormat( (IntPtr)src, ImageFormat.DXT5, (IntPtr)dst, ImageFormat.RGBA8888, decodedWidth, decodedHeight, 0, decodedWidth * 4 ) ) return false;
					}

					for ( int y = 0; y < decodedHeight; y++ )
						for ( int x = 0; x < decodedWidth; x++ )
						{
							int block = ((y / 4) * (decodedWidth / 4) + x / 4) * 16;
							int alpha = bytes[block + (y % 4) * 2 + (x % 4) / 2] >> ((x % 2) * 4);
							decoded[(y * decodedWidth + x) * 4 + 3] = (byte)((alpha & 15) * 17);
						}
					bytes = decoded;
					stored = ImageFormat.RGBA8888;
				}

				if ( stored != format )
				{
					converted = ArrayPool<byte>.Shared.Rent( decodedWidth * decodedHeight * pixel );
					fixed ( byte* src = bytes )
					fixed ( byte* dst = converted )
					{
						if ( !ImageLoader.ConvertImageFormat( (IntPtr)src, stored, (IntPtr)dst, format, decodedWidth, decodedHeight, 0, decodedWidth * pixel ) ) return false;
					}
					bytes = converted;
				}
			}

			var row = source.w * pixel;
			for ( int y = 0; y < source.h; y++ )
			{
				var line = bytes.Slice( ((source.y + y) * decodedWidth + source.x) * pixel, row );
				line.CopyTo( new Span<byte>( (byte*)data + (long)(destination.y + y) * stride + (long)destination.x * pixel, row ) );
			}

			return true;
		}
		finally
		{
			if ( converted is not null ) ArrayPool<byte>.Shared.Return( converted );
			if ( decoded is not null ) ArrayPool<byte>.Shared.Return( decoded );
		}
	}

	/// <summary>
	/// BC4 (one channel) or BC5 (two) blocks to RGBA8: red, and green for BC5, else 0, alpha 255. The size is the blocks'
	/// (a multiple of 4).
	/// </summary>
	internal static void DecodeRedGreenBlocks( ReadOnlySpan<byte> blocks, bool twoChannels, int width, int height, Span<byte> rgba )
	{
		var blockBytes = twoChannels ? 16 : 8;
		int across = width / 4, down = height / 4;
		Span<byte> palette = stackalloc byte[8];
		for ( int by = 0; by < down; by++ )
		{
			for ( int bx = 0; bx < across; bx++ )
			{
				var block = blocks.Slice( (by * across + bx) * blockBytes, blockBytes );
				for ( int channel = 0; channel < (twoChannels ? 2 : 1); channel++ )
				{
					var part = block.Slice( channel * 8, 8 );
					int a = part[0], b = part[1];
					palette[0] = (byte)a;
					palette[1] = (byte)b;
					for ( int i = 1; i < 7; i++ )
					{
						if ( a > b ) palette[i + 1] = (byte)(((7 - i) * a + i * b + 3) / 7);
						else if ( i < 5 ) palette[i + 1] = (byte)(((5 - i) * a + i * b + 2) / 5);
					}
					if ( a <= b )
					{
						palette[6] = 0;
						palette[7] = 255;
					}

					ulong bits = 0;
					for ( int i = 0; i < 6; i++ ) bits |= (ulong)part[2 + i] << (8 * i);
					for ( int t = 0; t < 16; t++ )
						rgba[(((by * 4 + t / 4) * width) + bx * 4 + t % 4) * 4 + channel] = palette[(int)(bits >> (3 * t)) & 7];
				}

				for ( int t = 0; t < 16; t++ )
				{
					var at = (((by * 4 + t / 4) * width) + bx * 4 + t % 4) * 4;
					if ( !twoChannels ) rgba[at + 1] = 0;
					rgba[at + 2] = 0;
					rgba[at + 3] = 255;
				}
			}
		}
	}

	/// <summary>
	/// Read bytes of a buffer from a byte offset, once the GPU has written them. Waits for the GPU.
	/// </summary>
	public virtual void ReadBuffer( GpuBuffer buffer, Span<byte> data, long offset ) => throw new NotSupportedException( $"{GetType().Name} can't read buffers back." );

	/// <summary>
	/// The first <paramref name="most"/> bytes of a compiled resource (<c>_c</c> appended unless it's there) as this
	/// device finds its content, or null.
	/// </summary>
	public virtual byte[] ReadCompiledPrefix( string path, long most ) => null;

	/// <summary>Where this device's sheet cache places sprite sheets (<see cref="SheetData"/>).</summary>
	protected readonly SheetCache Sheets = new();

	/// <summary>The generation of the placements returned by <see cref="SheetData"/>.</summary>
	public int SheetGeneration => Sheets.Generation;

	/// <summary>
	/// <paramref name="texture"/>'s sheet data (<see cref="Texture.SequenceData"/>): where its sheet is in this device's sheet
	/// cache, placed there the first time it's asked for. Zero for a texture with no sheet. Any thread.
	/// </summary>
	public virtual Vector4 SheetData( Texture texture ) => Sheets.SheetData( texture );

	// The devices that hold backings, replaced whole when one comes or goes (under the lock): what's called for each of them
	// is called on a copy taken without the lock, so no thread holds it while a device waits (the main thread waits for the
	// render thread's drawing in a device's Update; the render thread releases textures through ReleaseEverywhere)
	static readonly System.Threading.Lock othersLock = new();
	static volatile RenderBackend[] others = [];

	/// <summary>Devices other than <see cref="Default"/> that hold backings, to release them from.</summary>
	protected static void Register( RenderBackend backend )
	{
		lock ( othersLock ) others = [.. others, backend];
	}

	protected static void Unregister( RenderBackend backend )
	{
		lock ( othersLock ) others = Array.FindAll( others, b => b != backend );
	}

	/// <summary>Whether any device other than <see cref="Default"/> exists, which might make copies of engine resources.</summary>
	internal static bool OthersExist => others.Length > 0;

	/// <summary>
	/// Whether <paramref name="backend"/> is the process's device (<see cref="Default"/>) and the only one that makes copies of
	/// engine resources: nothing else will make one from the data a resource was made with, so it may let that data go.
	/// </summary>
	internal static bool IsOnlyDevice( RenderBackend backend )
	{
		var all = others;
		return Default == backend && all.Length == 1 && all[0] == backend;
	}

	/// <summary>
	/// A shader was compiled while running (<see cref="Shader.CompileAsync(string, string, System.Threading.CancellationToken)"/>,
	/// a hotloaded <c>.shader</c>): take its compiled file under the path its materials name, replacing what this device had
	/// for it.
	/// </summary>
	public virtual void ShaderCompiled( string path, byte[] compiled ) { }

	/// <summary>
	/// A package with shaders an older engine compiled is mounting (<paramref name="files"/>: its compiled shaders and
	/// materials on disk, <see cref="PackageShaderWarmup"/>): start compiling what its materials draw first for this device, on
	/// workers, without waiting. True when this device draws them that way (from the source embedded in each), so nothing
	/// needs to recompile the files themselves.
	/// </summary>
	public virtual bool CompilePackageShaders( string package, IReadOnlyList<string> files ) => false;

	/// <summary>
	/// Hand a mounting package's outdated shaders to <see cref="Default"/> (<see cref="CompilePackageShaders"/>); true when it
	/// compiles them itself.
	/// </summary>
	internal static bool CompilePackageShadersOnDefault( string package, IReadOnlyList<string> files ) => Default.CompilePackageShaders( package, files );

	/// <summary>Whether any device needs <see cref="ShaderCompiled"/>: a Borealis.Vulkan one.</summary>
	internal static bool TakesCompiledShaders => Default is BorealisVulkanRenderBackend || others.Length > 0;

	/// <summary>Give a shader compiled while running to every device (<see cref="ShaderCompiled"/>).</summary>
	internal static void ShaderCompiledEverywhere( string path, byte[] compiled )
	{
		Default.ShaderCompiled( path, compiled );
		foreach ( var backend in others )
		{
			if ( backend != Default ) backend.ShaderCompiled( path, compiled );
		}
	}

	/// <summary>
	/// An engine texture's pixels changed (<c>Texture.Update</c>): take the same bytes into this device's copy, if it has one.
	/// False when it can't, and the copy is released instead (made again from the texture when next used).
	/// </summary>
	public virtual bool Update( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth ) => false;

	/// <summary>Update an engine texture's copies on every other device, releasing those that can't take the bytes.</summary>
	internal static void UpdateEverywhere( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth )
	{
		foreach ( var backend in others )
		{
			if ( !backend.Update( texture, data, x, y, z, width, height, depth ) ) backend.Release( texture );
		}
	}

	/// <summary>
	/// An engine texture was cleared to one colour (<see cref="Texture.Clear"/>): clear this device's copy, if it has one.
	/// False when it can't, and the copy is released instead (made again from the colour when next used).
	/// </summary>
	public virtual bool Cleared( Texture texture, Color color ) => false;

	/// <summary>Clear an engine texture's copies on every other device, releasing those that can't be cleared.</summary>
	internal static void ClearEverywhere( Texture texture, Color color )
	{
		foreach ( var backend in others )
		{
			if ( !backend.Cleared( texture, color ) ) backend.Release( texture );
		}
	}

	/// <summary>Release an engine resource's backings on every other device.</summary>
	internal static void ReleaseEverywhere( object resource )
	{
		foreach ( var backend in others ) backend.Release( resource );
	}

	/// <summary>
	/// An engine texture took another's place (<see cref="Texture.CopyFrom"/>) when the pixels the other was made with are gone:
	/// this device's copy of <paramref name="from"/>, if it has one, becomes <paramref name="to"/>'s, which can't be made again.
	/// </summary>
	public virtual void Adopt( Texture from, Texture to ) { }

	/// <summary>Give an engine texture's copies on every device to the texture that took its place.</summary>
	internal static void AdoptEverywhere( Texture from, Texture to )
	{
		foreach ( var backend in others ) backend.Adopt( from, to );
	}

	//
	// Targets and viewport
	//

	/// <summary>Where draws land, in the bound target's pixels, with the depth range. Set as a rect, it keeps the range.</summary>
	public abstract RenderViewport GetViewport();
	public abstract void SetViewport( in RenderViewport viewport );
	public abstract void SetViewport( Rect rect );

	/// <summary>Bind a render target's colour in a block with no view (<see cref="Graphics.RenderTarget"/>).</summary>
	public abstract void BindRenderTarget( RenderTarget target );

	/// <summary>Clear what's bound.</summary>
	public abstract void Clear( Color color, bool clearColor, bool clearDepth, bool clearStencil );

	/// <summary>Fill a whole texture with one colour.</summary>
	public abstract void ClearTexture( Texture texture, Color color );

	//
	// Draws
	//

	/// <summary>
	/// Draw vertices of <paramref name="vertexType"/> from the CPU, with optional 16-bit indices
	/// (<see cref="Graphics.Draw(Span{Vertex}, int, Material, RenderAttributes, Graphics.PrimitiveType)"/>).
	/// </summary>
	public abstract void DrawVertices( Type vertexType, int vertexSize, IntPtr vertices, int vertexCount, IntPtr indices, int indexCount, Material material, RenderAttributes attributes, Graphics.PrimitiveType primitiveType );

	/// <summary>
	/// Set up a material and attributes for the buffer draws after it, reading vertices of
	/// <paramref name="vertexType"/> (null for none). False when the material can't draw here, and nothing should.
	/// </summary>
	public abstract bool SetRenderState( Material material, RenderAttributes attributes, Type vertexType );

	/// <summary>Buffer draws, after <see cref="SetRenderState"/>.</summary>
	public abstract void Draw( GpuBuffer vertexBuffer, Graphics.PrimitiveType primitiveType, int startVertex, int vertexCount );
	public abstract void DrawIndexed( GpuBuffer vertexBuffer, GpuBuffer indexBuffer, Graphics.PrimitiveType primitiveType, int startIndex, int indexCount );
	public abstract void DrawIndexedInstanced( GpuBuffer indexBuffer, Graphics.PrimitiveType primitiveType, int instanceCount );

	/// <summary>Indirect buffer draws, after <see cref="SetRenderState"/>. <paramref name="vertexBuffer"/> may be null.</summary>
	public abstract void DrawInstancedIndirect( GpuBuffer vertexBuffer, Graphics.PrimitiveType primitiveType, GpuBuffer indirectBuffer, uint bufferOffset, uint drawCount, uint stride );
	public abstract void DrawIndexedInstancedIndirect( GpuBuffer vertexBuffer, GpuBuffer indexBuffer, Graphics.PrimitiveType primitiveType, GpuBuffer indirectBuffer, uint bufferOffset, uint drawCount, uint stride );

	//
	// Models
	//

	/// <summary>Instances of a model at transforms from the CPU; <paramref name="lodLevel"/> null draws native's default.</summary>
	public abstract void DrawModel( Model model, ReadOnlySpan<Transform> transforms, int? lodLevel, RenderAttributes attributes );

	/// <summary><paramref name="count"/> instances of a model, which find their own transforms.</summary>
	public abstract void DrawModel( Model model, int count, RenderAttributes attributes );

	/// <summary>Instances of a model counted by indirect arguments, optionally with transforms from a buffer.</summary>
	public abstract void DrawModelIndirect( Model model, GpuBuffer arguments, int argumentsOffset, RenderAttributes attributes );
	public abstract void DrawModelIndirect( Model model, GpuBuffer transforms, GpuBuffer arguments, int argumentsOffset, int lodLevel, RenderAttributes attributes );

	//
	// Copies, grabs and mips
	//

	/// <summary>Copy one mip and slice of a texture into another of the same size and format.</summary>
	public abstract void CopyTexture( Texture source, Texture destination, int sourceMip, int sourceSlice, int destinationMip, int destinationSlice );

	/// <summary>Copy (resolving) what's bound inside <paramref name="viewport"/> into a texture (<see cref="Graphics.GrabFrameTexture(string, RenderAttributes, Graphics.DownsampleMethod, int)"/>).</summary>
	public abstract void ResolveColor( Texture destination, Rect viewport );
	public abstract void ResolveDepth( Texture destination, Rect viewport );

	/// <summary>The format to make <see cref="ResolveDepth"/>'s destination in, for the depth it would grab now.</summary>
	public virtual ImageFormat GrabDepthFormat => ImageFormat.Default;

	/// <summary>Fill a texture's mips after <paramref name="initialMip"/> from it (<see cref="Graphics.GenerateMipMaps"/>).</summary>
	public abstract void GenerateMipMaps( Texture texture, Graphics.DownsampleMethod method, int initialMip );

	//
	// Compute
	//

	/// <summary>Run a compute shader over a number of threads, or over the groups an indirect buffer holds at a byte offset.</summary>
	public abstract void Dispatch( Material computeMaterial, RenderAttributes attributes, int threadsX, int threadsY, int threadsZ );
	public abstract void DispatchIndirect( Material computeMaterial, RenderAttributes attributes, GpuBuffer indirectBuffer, uint bufferOffset );

	//
	// Barriers
	//

	/// <summary>Move a texture (or one mip, -1 for all) to a state.</summary>
	public abstract void ResourceBarrierTransition( Texture texture, ResourceState state, int mip );

	/// <summary>Move a buffer to a state, from an unknown one or from a known one.</summary>
	public abstract void ResourceBarrierTransition( GpuBuffer buffer, ResourceState state );
	public abstract void ResourceBarrierTransition( GpuBuffer buffer, ResourceState before, ResourceState after );

	/// <summary>Make shader writes visible to later shader reads and writes, keeping the layout.</summary>
	public abstract void UavBarrier( Texture texture );
	public abstract void UavBarrier( GpuBuffer buffer );

	//
	// Buffers
	//

	/// <summary>Write bytes into a buffer at a byte offset.</summary>
	public abstract void SetBufferData( GpuBuffer buffer, IntPtr data, int size, int offset );

	/// <summary>Read bytes from a buffer once the GPU has written them.</summary>
	public abstract void ReadBufferAsync( GpuBuffer buffer, BufferReadCallback callback, int offset, int size );

	/// <summary>Copy bytes from one buffer to another.</summary>
	public abstract void CopyBuffer( GpuBuffer source, GpuBuffer destination, uint sourceOffset, uint destinationOffset, uint size );

	/// <summary>Fill a buffer with one 32-bit value.</summary>
	public abstract void FillBuffer( GpuBuffer buffer, uint value );

	/// <summary>An append or counter buffer's hidden count: copied into another buffer, or set.</summary>
	public abstract void CopyStructureCount( GpuBuffer source, GpuBuffer destination, uint destinationOffset );
	public abstract void SetStructureCount( GpuBuffer buffer, uint value );
}
