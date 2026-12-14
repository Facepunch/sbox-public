using Borealis.Vulkan;
using System.Buffers.Binary;
using System.Numerics;

namespace Borealis.Source2.Shaders;

/// <summary>
/// Thread-safe, device-owned defaults for unbound shader resources and missing vertex streams.
/// </summary>
public sealed class ShaderDefaults : IDisposable
{
	readonly Device gpu;
	readonly Dictionary<SpirvImageDimension, TextureHandle> textures = new();
	readonly Dictionary<SpirvImageDimension, TextureHandle> storageTextures = new();
	readonly Dictionary<SamplerInfo, SamplerHandle> samplers = new();

	/// <summary>Size of the zero-filled storage buffer in bytes.</summary>
	public const int BufferSize = 64 * 1024;

	/// <summary>Size of the zero-filled uniform buffer in bytes, within the range guaranteed by every device.</summary>
	public const int UniformSize = 16 * 1024;

	/// <summary>A zeroed uniform buffer.</summary>
	public BufferHandle Uniform { get; }

	/// <summary>A zeroed storage buffer.</summary>
	public BufferHandle Storage { get; }

	/// <summary>
	/// A 32-byte vertex stream read with a stride of 0: <c>(0, 0, 0, 1)</c> as floats, then <c>(0, 0, 0, 0)</c> at
	/// <see cref="ZeroDefaultOffset"/> for texture coordinates (<see cref="MapVertices"/>).
	/// </summary>
	public BufferHandle VertexDefaults { get; }

	/// <summary>Defaults on <paramref name="gpu"/>.</summary>
	public ShaderDefaults( Device gpu )
	{
		this.gpu = gpu;
		Uniform = gpu.CreateBuffer( new BufferInfo { Size = UniformSize, Usage = BufferUsage.Uniform, Name = "Default constants" } );
		Storage = gpu.CreateBuffer( new BufferInfo { Size = BufferSize, Usage = BufferUsage.Storage, Name = "Default storage" } );
		VertexDefaults = gpu.CreateBuffer( new BufferInfo { Size = 32, Usage = BufferUsage.Vertex, Name = "Default vertex stream" } );

		var zeros = new byte[BufferSize];
		gpu.WriteBuffer( Uniform, zeros.AsSpan( 0, UniformSize ) );
		gpu.WriteBuffer( Storage, zeros );
		var defaults = new byte[32];
		BinaryPrimitives.WriteSingleLittleEndian( defaults.AsSpan( OneDefaultOffset ), 1 );
		gpu.WriteBuffer( VertexDefaults, defaults );
	}

	static SpirvImageDimension DefaultDimension( SpirvImageDimension dimension ) => dimension switch
	{
		SpirvImageDimension.Texture1D or SpirvImageDimension.Rect or SpirvImageDimension.None => SpirvImageDimension.Texture2D,
		_ => dimension,
	};

	static TextureDimension TextureDimensionOf( SpirvImageDimension dimension ) => dimension switch
	{
		SpirvImageDimension.Texture2DArray => TextureDimension.Texture2DArray,
		SpirvImageDimension.Cube => TextureDimension.TextureCube,
		SpirvImageDimension.CubeArray => TextureDimension.TextureCubeArray,
		SpirvImageDimension.Texture3D => TextureDimension.Texture3D,
		_ => TextureDimension.Texture2D,
	};

	/// <summary>A black (zero) texture of a dimension, made on first use.</summary>
	public TextureHandle Texture( SpirvImageDimension dimension )
	{
		dimension = DefaultDimension( dimension );

		lock ( textures )
		{
			if ( textures.TryGetValue( dimension, out var texture ) ) return texture;
			if ( dimension == SpirvImageDimension.Texture2DMS ) return textures[dimension] = MultisampledTexture();

			var info = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: $"Default {dimension}" );
			info.Usage |= TextureUsage.Storage;
			if ( !gpu.Supports( Format.RGBA8Unorm, info.Usage ) ) info.Usage &= ~TextureUsage.Storage;
			info.Dimension = TextureDimensionOf( dimension );

			texture = gpu.CreateTexture( info );
			var layers = info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray ? 6 : 1;
			for ( int layer = 0; layer < layers; layer++ ) gpu.WriteTexture( texture, new byte[4], 0, layer );
			textures[dimension] = texture;
			return texture;
		}
	}

	/// <summary>
	/// A multisampled binding requires a multisampled image. Clear it and transition it for sampling.
	/// </summary>
	TextureHandle MultisampledTexture()
	{
		var info = TextureInfo.RenderTarget( 1, 1, Format.RGBA8Unorm, samples: 4, name: "Default Texture2DMS" );
		info.Usage |= TextureUsage.Sampled;
		var texture = gpu.CreateTexture( info );
		var list = gpu.BeginCommandList( QueueType.Graphics, "Default multisampled texture" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.ClearTexture( texture );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
		gpu.Wait( gpu.Submit( list ) );
		return texture;
	}

	/// <summary>
	/// Get a writable default texture in <see cref="ImageLayout.General"/>. Storage bindings have their own textures
	/// so writes leave the black sampled defaults intact.
	/// </summary>
	public TextureHandle StorageTexture( SpirvImageDimension dimension )
	{
		dimension = DefaultDimension( dimension );

		lock ( storageTextures )
		{
			if ( storageTextures.TryGetValue( dimension, out var texture ) ) return texture;

			var info = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: $"Default storage {dimension}" );
			info.Usage |= TextureUsage.Storage;
			info.Dimension = TextureDimensionOf( dimension );

			texture = gpu.CreateTexture( info );
			var list = gpu.BeginCommandList( QueueType.Graphics, "Default storage texture" );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			list.ClearTexture( texture );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, ImageLayout.General, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite ) );
			gpu.Wait( gpu.Submit( list ) );
			storageTextures[dimension] = texture;
			return texture;
		}
	}

	/// <summary>A sampler, made once per distinct description.</summary>
	public SamplerHandle Sampler( in SamplerInfo info )
	{
		lock ( samplers )
		{
			if ( samplers.TryGetValue( info, out var sampler ) ) return sampler;
			sampler = gpu.CreateSampler( info );
			samplers[info] = sampler;
			return sampler;
		}
	}

	/// <summary>
	/// A placeholder binding for a resource nothing else fills: zeros, black, or its sampler.
	/// </summary>
	public Binding For( in ShaderResource resource ) => resource.Type switch
	{
		BindingType.UniformBuffer => Binding.Uniform( resource.Binding, Uniform, 0, UniformSize ),
		BindingType.StorageBuffer => Binding.Storage( resource.Binding, Storage ),
		BindingType.Sampler => Binding.SamplerState( resource.Binding, Sampler( resource.Sampler ) ),
		BindingType.StorageTexture => Binding.StorageTexture( resource.Binding, StorageTexture( resource.Dimension ) ),
		_ => Binding.Sampled( resource.Binding, Texture( resource.Dimension ) ),
	};

	/// <summary>Where <see cref="VertexDefaults"/> holds zeros, which texture coordinates a mesh lacks read.</summary>
	public const int ZeroDefaultOffset = 16;

	/// <summary>Offset of the constant 1.0 in the default vertex stream.</summary>
	internal const int OneDefaultOffset = 3 * sizeof( float );

	/// <summary>
	/// Map shader inputs to mesh streams, using <see cref="VertexDefaults"/> at <paramref name="defaultBuffer"/> with stride zero for missing inputs.
	/// Missing inputs read zero bits except for the fourth component of non-texture-coordinate inputs, which holds the bits of <c>1.0f</c>.
	/// </summary>
	public static VertexAttribute[] MapVertices( IReadOnlyList<VertexInput> inputs, Func<VertexInput, VertexAttribute?> streams, int defaultBuffer )
	{
		var attributes = new VertexAttribute[inputs.Count];
		for ( int i = 0; i < inputs.Count; i++ )
		{
			var input = inputs[i];
			attributes[i] = streams( input ) is { } attribute
				? attribute with { Location = input.Location }
				: DefaultAttribute( input, defaultBuffer );
		}

		return attributes;
	}

	/// <summary>The constant attribute used when a mesh lacks an input.</summary>
	internal static VertexAttribute DefaultAttribute( VertexInput input, int defaultBuffer ) =>
		new VertexAttribute( input.Location, defaultBuffer, input.Kind == SpirvScalar.Float ? VertexFormat.Float4 : VertexFormat.UInt4, input.Semantic == VertexSemantic.TexCoord ? ZeroDefaultOffset : 0 );

	/// <summary>
	/// Write <paramref name="value"/> into a constant buffer laid out as <paramref name="layout"/> says, at the member
	/// named <paramref name="member"/>; false if there's no such member.
	/// </summary>
	public static bool Write( ConstantBufferLayout layout, Span<byte> buffer, string member, ReadOnlySpan<float> value )
	{
		foreach ( var m in layout.Members )
		{
			if ( !string.Equals( m.Name, member, StringComparison.Ordinal ) ) continue;
			for ( int i = 0; i < value.Length && m.Offset + i * 4 + 4 <= buffer.Length; i++ ) BinaryPrimitives.WriteSingleLittleEndian( buffer[(m.Offset + i * 4)..], value[i] );
			return true;
		}

		return false;
	}

	/// <summary>A matrix as the 16 floats a constant buffer member takes (row-major, as Borealis's mirrors write them).</summary>
	public static float[] Floats( in Matrix4x4 m ) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

	/// <summary>Release the textures, samplers and buffers owned by this instance.</summary>
	public void Dispose()
	{
		lock ( textures )
		{
			foreach ( var texture in textures.Values ) gpu.Destroy( texture );
			textures.Clear();
		}

		lock ( storageTextures )
		{
			foreach ( var texture in storageTextures.Values ) gpu.Destroy( texture );
			storageTextures.Clear();
		}

		lock ( samplers )
		{
			foreach ( var sampler in samplers.Values ) gpu.Destroy( sampler );
			samplers.Clear();
		}

		gpu.Destroy( Uniform );
		gpu.Destroy( Storage );
		gpu.Destroy( VertexDefaults );
	}
}
