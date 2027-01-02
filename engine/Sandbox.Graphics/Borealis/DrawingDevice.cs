using Borealis.Backend;
using Borealis.Content;
using Borealis.Shaders;
using Borealis.Vulkan;
using Sandbox.Rendering;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Num = System.Numerics;
using GpuList = Borealis.Vulkan.CommandList;

namespace Sandbox;

/// <summary>A drawing device for images, buffers and shaders, without scene or engine services.</summary>
internal sealed class DrawingDevice : IBufferDevice, IDisposable
{
	internal Device Gpu { get; }
	internal GraphicsContext Context { get; }
	internal RenderAttributes Attributes { get; } = RenderAttributes.CreateManaged();
	readonly ShaderLibrary shaders;
	readonly ShaderDefaults defaults;
	readonly ShaderDrawer drawer;
	readonly Dictionary<string, ShaderFile> loaded = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<uint, string> names = new();
	readonly ShaderAttributes lowered = new();
	readonly Dictionary<SamplerState, SamplerHandle> samplers = new();
	readonly ConditionalWeakTable<Texture, Backing<TextureHandle>> textures = new();
	readonly ConditionalWeakTable<GpuBuffer, Backing<BufferHandle>> buffers = new();
	readonly HashSet<TextureHandle> ownedTextures = new();
	readonly HashSet<BufferHandle> ownedBuffers = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<TextureHandle> deadTextures = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<BufferHandle> deadBuffers = new();
	GpuList list, uploads;
	internal bool IsDrawing => list is not null;
	internal ulong Frame { get; private set; }

	readonly List<(string Name, Texture Texture, ulong Frame)> targetPool = new();
	internal Texture RentTarget( string name, int width, int height, ImageFormat format, int mips )
	{
		mips = Math.Clamp( mips, 1, 1 + (int)Math.Log2( Math.Max( 1, Math.Min( width, height ) ) ) );
		for ( var i = targetPool.Count - 1; i >= 0; --i )
		{
			var held = targetPool[i];
			var texture = held.Texture;
			if ( held.Name != name || texture.Width != width || texture.Height != height || texture.ImageFormat != format || texture.Mips != mips ) continue;
			targetPool.RemoveAt( i ); return texture;
		}
		return Texture.CreateRenderTarget().WithSize( width, height ).WithFormat( format ).WithMips( mips ).Create();
	}
	internal void ReturnTarget( string name, Texture texture ) => targetPool.Add( (name, texture, Frame) );

	sealed class Backing<T> : IDisposable
	{
		sealed class Shared( T handle, System.Collections.Concurrent.ConcurrentQueue<T> releases )
		{
			internal readonly T Handle = handle;
			internal int References = 1;
			internal void Release() { if ( System.Threading.Interlocked.Decrement( ref References ) == 0 ) releases.Enqueue( Handle ); }
		}
		Shared shared;
		internal T Handle => shared.Handle;
		internal Backing( T handle, System.Collections.Concurrent.ConcurrentQueue<T> releases ) => shared = new( handle, releases );
		internal Backing( Backing<T> other ) { shared = other.shared; System.Threading.Interlocked.Increment( ref shared.References ); }
		~Backing() => System.Threading.Interlocked.Exchange( ref shared, null )?.Release();
		public void Dispose() { System.Threading.Interlocked.Exchange( ref shared, null )?.Release(); GC.SuppressFinalize( this ); }
	}

	internal DrawingDevice( ContentFiles files, string cacheFolder, bool presentation = true )
	{
		Gpu = Device.Create( new DeviceOptions { ApplicationName = "s&box desktop", EngineName = "Borealis", Presentation = presentation, PipelineCacheFolder = cacheFolder } );
		shaders = new ShaderLibrary( Gpu, files );
		shaders.Modules = new global::Borealis.ShaderRuntime.PrecompiledShaderModules( Gpu.Capabilities.VertexWaveOps );
		// Every desktop shader must have the offline runtime tables, including when the archive is stale or damaged.
		shaders.IsSlangCompiled = _ => true;
		defaults = new ShaderDefaults( Gpu );
		drawer = new ShaderDrawer( Gpu, shaders, defaults );
		Context = new GraphicsContext( Gpu, drawer, null ) { Warn = message => Log.Warning( message ) };
		Gpu.SetBindlessBuffer( ShaderAbi.BindlessVertexCache, defaults.Storage );
		Gpu.SetBindlessBuffer( ShaderAbi.BindlessPipelineTextures, defaults.Storage );
	}

	internal void Install()
	{
		BufferServices.CurrentDevice = BufferServices.DefaultDevice = () => this;
		BufferServices.IsDrawing = () => IsDrawing;
		BufferServices.ReleaseEverywhere = Release;
		BufferServices.SamplerIndex = SamplerIndex;
		TextureServices.ReadPixels = ReadPixels;
		TextureServices.ConvertImageFormat = ConvertImageFormat;
		TextureServices.TextureIndex = t => Gpu.BindlessIndex( TextureOf( t ) );
		TextureServices.ReleaseEverywhere = Release;
		TextureServices.AdoptEverywhere = Adopt;
		TextureServices.ClearEverywhere = Clear;
		TextureServices.UpdateEverywhere = Update;
		TextureServices.FrameCount = () => Frame;
		ComputeServices.Dispatch = Dispatch;
		ComputeServices.DispatchIndirect = ( m, a, b, offset ) => Work( () => Context.DispatchIndirect( Shader( m ), Lower( a ), BufferOf( b ), offset ) );
	}

	internal void BeginFrame()
	{
		Frame++;
		FlushUploads();
		Gpu.BeginFrame();
		for ( var i = targetPool.Count - 1; i >= 0; --i )
		{
			var held = targetPool[i];
			if ( Frame - held.Frame <= 1 ) continue;
			targetPool.RemoveAt( i ); held.Texture.Dispose();
		}
		while ( deadTextures.TryDequeue( out var texture ) )
			if ( ownedTextures.Remove( texture ) ) { Context.Forget( texture ); Gpu.Destroy( texture ); }
		while ( deadBuffers.TryDequeue( out var buffer ) )
			if ( ownedBuffers.Remove( buffer ) ) Gpu.Destroy( buffer );
	}

	internal void Begin()
	{
		if ( list is not null ) throw new InvalidOperationException( "Drawing is already active." );
		FlushUploads();
		list = Gpu.BeginCommandList( name: "Desktop drawing" );
		Context.Begin( list );
		Attributes.Clear();
		Attributes.Set( "UIGammaOutput", true );
		Attributes.Set( "UIFrameGrabEncoded", false );
	}

	internal SyncPoint End( SwapChain swapChain = null )
	{
		Context.Finish();
		var submitted = list;
		list = null;
		return Gpu.Submit( submitted, swapChain: swapChain );
	}

	void Work( Action work )
	{
		var own = !IsDrawing;
		if ( own ) Begin();
		try { work(); }
		finally { if ( own ) End(); }
	}

	internal void Target( Texture texture )
	{
		Context.SetTarget( TextureOf( texture ) );
		Context.Viewport = new Num.Vector4( 0, 0, texture.Width, texture.Height );
	}

	internal TextureHandle TextureOf( Texture texture )
	{
		lock ( textures )
		{
			return textures.TryGetValue( texture, out var backing ) ? backing.Handle : CreateBacking( texture );
		}
	}

	// Apart from TextureOf, so finding a texture doesn't allocate the closure that making one needs
	TextureHandle CreateBacking( Texture texture )
	{
		if ( texture.Depth > 1 || texture.Desc.IsArray || texture.Desc.IsCube ) throw new NotSupportedException( "Desktop drawing requires two-dimensional textures." );
		var format = FormatOf( texture.ImageFormat );
		var info = TextureInfo.RenderTarget( texture.Width, texture.Height, format, name: texture.ResourceName );
		info.Mips = Math.Max( texture.Mips, 1 );
		info.Usage |= TextureUsage.Storage | TextureUsage.CopySource | TextureUsage.CopyDestination;
		var handle = Gpu.CreateTexture( info );
		ownedTextures.Add( handle );
		var created = new Backing<TextureHandle>( handle, deadTextures );
		try
		{
			textures.Add( texture, created );
			created = null; // The weak table owns the backing until release or collection.
		}
		finally
		{
			created?.Dispose();
		}
		Context.Track( handle, ImageLayout.Undefined );
		if ( texture.InitialPixels is { } pixels )
		{
			// Record uploads with the drawing that consumes them instead of waiting on the GPU per image.
			Update( texture, pixels, 0, 0, 0, texture.Width, texture.Height, 1 );
			texture.ForgetInitialPixels( pixels );
		}
		else Work( () => Context.ClearTexture( handle, ToVector( texture.InitialColor ?? Color.Transparent ) ) );
		return handle;
	}

	static Num.Vector4 ToVector( Color color ) => new( color.r, color.g, color.b, color.a );
	internal static Format FormatOf( ImageFormat format ) => format switch
	{
		ImageFormat.RGBA8888 or ImageFormat.RGBA8888_LINEAR or ImageFormat.LINEAR_RGBA8888 => Format.RGBA8Unorm,
		ImageFormat.BGRA8888 or ImageFormat.BGRA8888_LINEAR or ImageFormat.LINEAR_BGRA8888 => Format.BGRA8Unorm,
		ImageFormat.A8 or ImageFormat.I8 => Format.R8Unorm,
		ImageFormat.RGBA16161616F => Format.RGBA16Float,
		ImageFormat.RG1616F => Format.RG16Float,
		ImageFormat.R16F => Format.R16Float,
		ImageFormat.R32F => Format.R32Float,
		ImageFormat.RG3232F => Format.RG32Float,
		ImageFormat.RGBA32323232F => Format.RGBA32Float,
		_ => throw new NotSupportedException( $"Desktop drawing doesn't support {format}." )
	};

	void Adopt( Texture source, Texture destination )
	{
		if ( ReferenceEquals( source, destination ) ) return;
		lock ( textures )
		{
			Release( destination );
			if ( !textures.TryGetValue( source, out var backing ) ) return;
			var created = new Backing<TextureHandle>( backing );
			try
			{
				textures.Add( destination, created );
				created = null; // The destination now owns this reference to the shared backing.
			}
			finally
			{
				created?.Dispose();
			}
		}
	}

	void Release( Texture texture )
	{
		lock ( textures ) if ( textures.Remove( texture, out var backing ) ) { backing.Dispose(); }
	}
	void Release( GpuBuffer buffer )
	{
		lock ( buffers ) if ( buffers.Remove( buffer, out var backing ) ) { backing.Dispose(); }
	}
	void Clear( Texture texture, Color color )
	{
		lock ( textures ) if ( textures.TryGetValue( texture, out var backing ) ) Work( () => Context.ClearTexture( backing.Handle, ToVector( color ) ) );
	}
	void Update( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth )
	{
		if ( z != 0 || depth != 1 ) throw new NotSupportedException( "Desktop textures are two-dimensional." );
		var handle = TextureOf( texture );
		var own = !IsDrawing;
		if ( own ) Begin();
		try
		{
			Context.PrepareNative( handle, ImageLayout.CopyDestination, true );
			list.UpdateTexture( handle, data, 0, 0, width, height, x, y );
			Context.PrepareNative( handle, ImageLayout.ShaderRead, false );
			var info = Gpu.InfoOf( handle );
			if ( info.Mips > 1 ) ImageMipmaps.Generate( list, handle, info, ImageLayout.ShaderRead );
		}
		finally { if ( own ) End(); }
	}

	internal BufferHandle BufferOf( GpuBuffer buffer )
	{
		lock ( buffers )
		{
			if ( buffers.TryGetValue( buffer, out var backing ) ) return backing.Handle;
			var usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination;
			if ( buffer.Usage.HasFlag( GpuBuffer.UsageFlags.Index ) ) usage |= BufferUsage.Index;
			var handle = Gpu.CreateBuffer( new BufferInfo { Size = (long)buffer.ElementCount * buffer.ElementSize, Usage = usage, Name = buffer.DebugName } );
			ownedBuffers.Add( handle );
			var created = new Backing<BufferHandle>( handle, deadBuffers );
			try
			{
				buffers.Add( buffer, created );
				created = null; // The weak table owns the backing until release or collection.
			}
			finally
			{
				created?.Dispose();
			}
			return handle;
		}
	}

	public unsafe void SetBufferData( GpuBuffer buffer, IntPtr data, int size, int offset )
	{
		var handle = BufferOf( buffer );
		var span = new ReadOnlySpan<byte>( (void*)data, size );
		if ( IsDrawing ) Context.UpdateBuffer( handle, span, offset );
		else
		{
			uploads ??= Gpu.BeginCommandList( name: "Desktop buffer uploads" );
			uploads.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite | MemoryAccess.MemoryRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			uploads.UpdateBuffer( handle, span, offset );
		}
	}
	void FlushUploads()
	{
		if ( uploads is null ) return;
		uploads.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
		Gpu.SubmitLater( uploads );
		uploads = null;
	}

	public void ReadBuffer( GpuBuffer buffer, Span<byte> data, long offset )
	{
		if ( IsDrawing ) throw new InvalidOperationException( "Read buffers between frames." );
		var readback = Gpu.CreateBuffer( new BufferInfo { Size = data.Length, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback } );
		try
		{
			Begin(); Context.CopyToReadback( BufferOf( buffer ), offset, readback, data.Length ); Gpu.Wait( End() );
			Gpu.Map( readback ).CopyTo( data );
		}
		finally { Gpu.Destroy( readback ); }
	}
	public void ReadBufferAsync( GpuBuffer buffer, BufferReadCallback callback, int offset, int size )
	{
		var data = new byte[size]; ReadBuffer( buffer, data, offset ); callback( data );
	}
	public void CopyBuffer( GpuBuffer source, GpuBuffer destination, uint sourceOffset, uint destinationOffset, uint size )
		=> Work( () => Context.CopyBuffer( BufferOf( source ), sourceOffset, BufferOf( destination ), destinationOffset, size ) );
	public void FillBuffer( GpuBuffer buffer, uint value ) => Work( () => Context.FillBuffer( BufferOf( buffer ), value, 0, (long)buffer.ElementCount * buffer.ElementSize ) );
	public void CopyStructureCount( GpuBuffer source, GpuBuffer destination, uint destinationOffset ) => throw new NotSupportedException( "Desktop drawing doesn't use append buffers." );
	public void SetStructureCount( GpuBuffer buffer, uint value ) => throw new NotSupportedException( "Desktop drawing doesn't use append buffers." );

	internal ShaderFile Shader( Material material ) => Shader( material.ShaderNameFromCode ?? throw new NotSupportedException( "Desktop drawing requires a shader material." ) );
	internal ShaderFile Shader( string path )
	{
		if ( loaded.TryGetValue( path, out var shader ) ) return shader;
		var file = path.Replace( '\\', '/' );
		if ( !file.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ) file += ".shader";
		if ( !file.StartsWith( "shaders/", StringComparison.OrdinalIgnoreCase ) ) file = "shaders/" + file;
		shader = shaders.Load( file ) ?? throw new InvalidOperationException( $"Couldn't load drawing shader {file}." );
		foreach ( var type in new[] { ShaderProgramType.Features, ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute } )
		{
			if ( shader[type] is not { } program ) continue;
			foreach ( var variable in program.Variables ) { Remember( variable.Name ); Remember( variable.Attribute ); }
			foreach ( var combo in program.DynamicCombos ) Remember( combo.Name );
		}
		if ( shaders.Modules is { } modules ) foreach ( var name in modules.BindingNames( shader ) ) Remember( name );
		return loaded[path] = shader;
	}
	void Remember( string name ) { if ( !string.IsNullOrEmpty( name ) ) names.TryAdd( new StringToken( name ).Value, name ); }
	internal ShaderAttributes Lower( RenderAttributes attributes )
	{
		lowered.Clear();
		foreach ( var (token, value) in attributes.Managed.Values )
		{
			var name = names.GetValueOrDefault( token ) ?? StringToken.GetValue( token );
			if ( name is null || value is null ) continue;
			switch ( value )
			{
				case float[] values: lowered.Set( name, values ); break;
				case byte[] bytes: lowered.SetData( name, bytes ); break;
				case GpuBuffer buffer: lowered.Set( name, BufferOf( buffer ) ); break;
				case ManagedRenderAttributes.TextureValue texture:
					var handle = TextureOf( texture.Texture );
					if ( texture.Mip < 0 ) lowered.Set( name, handle );
					else lowered.Set( name, Context.View( handle, texture.Mip ) );
					break;
			}
		}
		foreach ( var (token, value) in attributes.Managed.Combos )
			if ( (names.GetValueOrDefault( token ) ?? StringToken.GetValue( token )) is { } name ) lowered.SetCombo( name, value );
		return lowered;
	}
	internal void DrawQuad( Rect rect, Material material, Color color, RenderAttributes attributes, float angle = 0 )
	{
		var shader = Shader( material );
		if ( angle == 0 )
		{
			Context.DrawQuad( shader, Lower( attributes ), new Num.Vector4( rect.Left, rect.Top, rect.Width, rect.Height ), color.ToColor32().RawInt );
			return;
		}
		var radians = angle.DegreeToRadian();
		var x = new Vector2( MathF.Cos( radians ), MathF.Sin( radians ) ) * rect.Width * 0.5f;
		var y = new Vector2( -MathF.Sin( radians ), MathF.Cos( radians ) ) * rect.Height * 0.5f;
		var origin = rect.Center;
		DrawVertex Vertex( Vector2 point, float u, float v ) => new( new Num.Vector3( point.x, point.y, 0 ), color.ToColor32().RawInt, new Num.Vector4( u, v, 0, 0 ) );
		ReadOnlySpan<DrawVertex> vertices = [Vertex( origin - x - y, 0, 0 ), Vertex( origin + x - y, 1, 0 ), Vertex( origin - x + y, 0, 1 ), Vertex( origin + x + y, 1, 1 )];
		Context.DrawVertices( shader, Lower( attributes ), MemoryMarshal.AsBytes( vertices ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip );
	}
	// VertexStreamLayout.EngineVertex: position, packed RGBA, normal, two UVs and tangent.
	[StructLayout( LayoutKind.Sequential )]
	readonly struct DrawVertex( Num.Vector3 position, uint color, Num.Vector4 uv )
	{
		readonly Num.Vector3 position = position;
		readonly uint color = color;
		readonly Num.Vector3 normal = default;
		readonly Num.Vector4 uv0 = uv, uv1 = default, tangent = default;
	}
	internal void DrawIndexed( GpuBuffer indices, Material material, int count, RenderAttributes attributes )
	{
		var shader = Shader( material );
		Context.DrawIndexedInstanced( shader, Lower( attributes ), BufferOf( indices ), indices.ElementCount, count );
	}
	void Dispatch( Material material, RenderAttributes attributes, int x, int y, int z )
		=> Work( () => { var shader = Shader( material ); Context.Dispatch( shader, Lower( attributes ), x, y, z ); } );

	int SamplerIndex( SamplerState state )
	{
		lock ( samplers )
		{
			if ( samplers.TryGetValue( state, out var sampler ) ) return Gpu.SamplerIndex( sampler );
			var info = state.Filter switch
			{
				FilterMode.Point => SamplerInfo.Point(),
				FilterMode.Bilinear => SamplerInfo.Linear() with { MipFilter = Filter.Nearest },
				FilterMode.Anisotropic => SamplerInfo.Linear( anisotropy: state.MaxAnisotropy ),
				_ => SamplerInfo.Linear(),
			};
			info.AddressU = Address( state.AddressModeU ); info.AddressV = Address( state.AddressModeV ); info.AddressW = Address( state.AddressModeW );
			info.MaxLod = 15; info.MipBias = state.MipLodBias; info.FixedMipBias = true;
			sampler = Gpu.CreateSampler( info ); samplers.Add( state, sampler ); return Gpu.SamplerIndex( sampler );
		}
	}
	static AddressMode Address( TextureAddressMode mode ) => mode switch { TextureAddressMode.Clamp => AddressMode.Clamp, TextureAddressMode.Border => AddressMode.Border, TextureAddressMode.Mirror => AddressMode.Mirror, TextureAddressMode.MirrorOnce => AddressMode.MirrorOnce, _ => AddressMode.Wrap };

	internal unsafe Color32[] ReadPixels( Texture texture )
	{
		var pixels = new Color32[checked(texture.Width * texture.Height)];
		fixed ( Color32* data = pixels )
		{
			var rectangle = new NativeRect( 0, 0, texture.Width, texture.Height );
			if ( !ReadPixels( texture, rectangle, 0, 0, rectangle, (IntPtr)data, ImageFormat.RGBA8888, 0 ) ) throw new InvalidOperationException( "Couldn't read the drawing target." );
		}
		return pixels;
	}

	unsafe bool ReadPixels( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int stride )
	{
		if ( IsDrawing || slice != 0 || mip < 0 || mip >= texture.Mips ) return false;
		if ( source.w <= 0 || source.h <= 0 || source.w != destination.w || source.h != destination.h ) return false;
		var width = Math.Max( texture.Width >> mip, 1 );
		var height = Math.Max( texture.Height >> mip, 1 );
		if ( source.x < 0 || source.y < 0 || source.x + source.w > width || source.y + source.h > height || destination.x < 0 || destination.y < 0 ) return false;
		var stored = ColorType( texture.ImageFormat );
		var wanted = ColorType( format );
		if ( stored == SkiaSharp.SKColorType.Unknown || wanted == SkiaSharp.SKColorType.Unknown ) return false;
		var from = new SkiaSharp.SKImageInfo( width, height, stored, SkiaSharp.SKAlphaType.Unpremul );
		var to = new SkiaSharp.SKImageInfo( source.w, source.h, wanted, SkiaSharp.SKAlphaType.Unpremul );
		stride = stride > 0 ? stride : (destination.x + destination.w) * to.BytesPerPixel;
		if ( stride < (destination.x + destination.w) * to.BytesPerPixel ) return false;
		var readback = Gpu.CreateBuffer( new BufferInfo { Size = from.BytesSize, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback } );
		try
		{
			Begin(); Context.CopyToBuffer( TextureOf( texture ), readback, mip ); Gpu.Wait( End() );
			fixed ( byte* bytes = Gpu.Map( readback ) )
			{
				using var pixels = new SkiaSharp.SKPixmap( from, (IntPtr)bytes, from.RowBytes );
				return pixels.ReadPixels( to, data + destination.y * stride + destination.x * to.BytesPerPixel, stride, source.x, source.y );
			}
		}
		finally { Gpu.Destroy( readback ); }
	}

	static SkiaSharp.SKColorType ColorType( ImageFormat format ) => format switch
	{
		ImageFormat.RGBA8888 or ImageFormat.RGBA8888_LINEAR or ImageFormat.LINEAR_RGBA8888 => SkiaSharp.SKColorType.Rgba8888,
		ImageFormat.BGRA8888 or ImageFormat.BGRA8888_LINEAR or ImageFormat.LINEAR_BGRA8888 => SkiaSharp.SKColorType.Bgra8888,
		ImageFormat.RGBA16161616F => SkiaSharp.SKColorType.RgbaF16,
		ImageFormat.RGBA32323232F => SkiaSharp.SKColorType.RgbaF32,
		ImageFormat.A8 => SkiaSharp.SKColorType.Alpha8,
		ImageFormat.I8 => SkiaSharp.SKColorType.Gray8,
		_ => SkiaSharp.SKColorType.Unknown
	};

	static bool ConvertImageFormat( IntPtr source, ImageFormat sourceFormat, IntPtr destination, ImageFormat destinationFormat, int width, int height, int sourceStride, int destinationStride )
	{
		var from = new SkiaSharp.SKImageInfo( width, height, ColorType( sourceFormat ), SkiaSharp.SKAlphaType.Unpremul );
		var to = new SkiaSharp.SKImageInfo( width, height, ColorType( destinationFormat ), SkiaSharp.SKAlphaType.Unpremul );
		if ( from.ColorType == SkiaSharp.SKColorType.Unknown || to.ColorType == SkiaSharp.SKColorType.Unknown ) return false;
		using var pixels = new SkiaSharp.SKPixmap( from, source, sourceStride > 0 ? sourceStride : from.RowBytes );
		return pixels.ReadPixels( to, destination, destinationStride > 0 ? destinationStride : to.RowBytes );
	}

	public void Dispose()
	{
		if ( IsDrawing ) End();
		if ( uploads is not null ) { Gpu.Submit( uploads ); uploads = null; }
		Gpu.WaitIdle();
		foreach ( var held in targetPool ) held.Texture.Dispose();
		targetPool.Clear();
		Context.Release();
		drawer.Dispose(); shaders.Dispose(); defaults.Dispose();
		foreach ( var sampler in samplers.Values ) Gpu.Destroy( sampler );
		foreach ( var texture in ownedTextures ) Gpu.Destroy( texture );
		foreach ( var buffer in ownedBuffers ) Gpu.Destroy( buffer );
		ownedTextures.Clear(); ownedBuffers.Clear();
		Gpu.Dispose();
	}
}
