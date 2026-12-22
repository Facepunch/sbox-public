using NativeEngine;
using System.Runtime.InteropServices;

namespace Sandbox
{
	/// <summary>
	/// Configures and creates a two-dimensional texture.
	/// </summary>
	[Expose]
	public partial struct Texture2DBuilder
	{
		internal TextureBuilder config = new();
		internal int Width { set => config._config.m_nWidth = (short)value; }
		internal int Height { set => config._config.m_nHeight = (short)value; }
		internal int Depth { set => config._config.m_nDepth = (short)value; }
		internal ImageFormat Format { set => config.WithFormat( value ); }


		internal string _name = null;
		internal byte[] _data = null;
		internal int _dataLength = 0;
		internal IntPtr _dataPtr = IntPtr.Zero;
		internal bool _asAnonymous = true;
		private Sequence[] _sequences;
		Action<TextureMipRequest> _source;
		int _authored;
		int? _requestedMips;
		bool _fullChain;

		internal bool HasData
		{
			get
			{
				return (_data != null || _dataPtr != IntPtr.Zero) && _dataLength > 0;
			}
		}

		public Texture2DBuilder()
		{
			config._config.m_nDepth = 1;
		}

		#region Common methods

		/// <inheritdoc cref="TextureBuilder.WithStaticUsage"/>
		public Texture2DBuilder WithStaticUsage()
		{
			config.WithStaticUsage();
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithSemiStaticUsage"/>
		public Texture2DBuilder WithSemiStaticUsage()
		{
			config.WithStaticUsage();
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithDynamicUsage"/>
		public Texture2DBuilder WithDynamicUsage()
		{
			config.WithDynamicUsage();
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithGPUOnlyUsage"/>
		public Texture2DBuilder WithGPUOnlyUsage()
		{
			config.WithGPUOnlyUsage();
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithUAVBinding( bool )"/>
		public Texture2DBuilder WithUAVBinding()
		{
			config.WithUAVBinding();
			return this;
		}

		/// <summary>
		/// Generate mipmaps. For a reloadable source, complete the chain from the last supplied level down to 1×1.
		/// </summary>
		public Texture2DBuilder WithMips()
		{
			_fullChain = true;
			_requestedMips = null;
			int numMips = (int)Math.Log2( Math.Min( config._config.m_nWidth, config._config.m_nHeight ) ) + 1;
			config.WithMips( numMips );
			return this;
		}

		/// <summary>Set the total mip count, including any levels supplied by a reloadable source.</summary>
		public Texture2DBuilder WithMips( int mips )
		{
			_fullChain = false;
			_requestedMips = mips;
			config.WithMips( mips );
			return this;
		}

		/// <summary>
		/// Supply immutable, reloadable levels, starting at full resolution. Fill every requested span or throw.
		/// The engine chooses the batch. Finish, pixel reads and updates may call synchronously on their caller,
		/// streaming and missing-level copies call on workers. Reads can overlap across copies and may finish
		/// after disposal. Throw IOException for a transient read failure or ObjectDisposedException to close
		/// the shared source permanently.
		/// Keep the source reopenable and thread-safe. Never retain the request or its memory.
		/// The callback supplies CPU data only. GPU copies can become visible in a later frame.
		/// RGB888 and BGR888 callbacks fill three bytes per pixel. The resulting texture is opaque RGBA8888.
		/// Use WithMips() to complete a partial chain of 8-bit colour or intensity levels.
		/// </summary>
		public Texture2DBuilder WithMipSource( int mipCount, Action<TextureMipRequest> read )
		{
			ArgumentNullException.ThrowIfNull( read );
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero( mipCount );
			if ( _source is not null ) throw new InvalidOperationException( "Only one texture source may be specified." );
			_source = read;
			_authored = mipCount;
			return this;
		}

		/// <summary>
		/// Fill the full-resolution pixels synchronously on demand. Add WithMips() to generate smaller levels.
		/// The threading, lifetime and ownership rules of <see cref="WithMipSource"/> apply.
		/// </summary>
		public Texture2DBuilder WithPixelSource( Action<Span<byte>> read )
		{
			ArgumentNullException.ThrowIfNull( read );
			return WithMipSource( 1, request => read( request[0].Data ) );
		}

		private Texture FinishSource()
		{
			ref var spec = ref config._config;
			if ( _data is not null || _dataPtr != IntPtr.Zero || _sequences is not null || config._initialColor.HasValue ||
				spec.m_nFlags != 0 || spec.m_nMultisampleType != RenderMultisampleType.RENDER_MULTISAMPLE_NONE ||
				spec.m_nUsage == TextureUsage.TEXTURE_USAGE_DYNAMIC || spec.m_nImageFormat.IsDepthFormat() )
				throw new InvalidOperationException( "A texture source requires a sampled 2D texture without data, sequences, depth, UAV, dynamic usage or multisampling." );

			if ( spec.m_nWidth <= 0 || spec.m_nHeight <= 0 ) throw new ArgumentException( "Invalid texture source dimensions." );
			int max = System.Numerics.BitOperations.Log2( (uint)Math.Max( spec.m_nWidth, spec.m_nHeight ) ) + 1;
			int count = _fullChain ? max : _requestedMips ?? _authored;
			if ( count < _authored || count > max ) throw new ArgumentException( $"Expected {_authored} to {max} mip levels, got {count}." );
			var format = spec.m_nImageFormat == ImageFormat.Default ? ImageFormat.RGBA8888 : spec.m_nImageFormat;
			if ( count > _authored && format is not (ImageFormat.RGBA8888 or ImageFormat.RGBA8888_LINEAR or ImageFormat.LINEAR_RGBA8888
				or ImageFormat.BGRA8888 or ImageFormat.BGRA8888_LINEAR or ImageFormat.LINEAR_BGRA8888 or ImageFormat.RGB888 or ImageFormat.BGR888
				or ImageFormat.A8 or ImageFormat.I8 or ImageFormat.IA88) )
				throw new NotSupportedException( $"Cannot generate mip levels for {format}. Supply authored levels instead." );

			spec.m_nNumMipLevels = (short)count;
			spec.m_nUsage = TextureUsage.TEXTURE_USAGE_GPU_ONLY;
			if ( TextureServices.IsShuttingDown() ) return null;
			var source = new TextureMipSource( spec.m_nWidth, spec.m_nHeight, format, count, _authored, _source );
			spec.m_nImageFormat = source.Format;
			return Texture.Create( _name, _asAnonymous, config, IntPtr.Zero, 0, source );
		}

		/// <inheritdoc cref="TextureBuilder.WithFormat"/>
		public Texture2DBuilder WithFormat( ImageFormat format )
		{
			config.WithFormat( format );
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithScreenFormat"/>
		public Texture2DBuilder WithScreenFormat()
		{
			config.WithScreenFormat();
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithDepthFormat"/>
		public Texture2DBuilder WithDepthFormat()
		{
			config.WithDepthFormat();
			return this;
		}

		/// <inheritdoc cref="TextureBuilder.WithMultiSample2X"/>
		public Texture2DBuilder WithMultiSample2X()
		{
			return WithMultisample( MultisampleAmount.Multisample2x );
		}

		/// <inheritdoc cref="TextureBuilder.WithMultiSample4X"/>
		public Texture2DBuilder WithMultiSample4X()
		{
			return WithMultisample( MultisampleAmount.Multisample4x );
		}

		/// <inheritdoc cref="TextureBuilder.WithMultiSample6X"/>
		public Texture2DBuilder WithMultiSample6X()
		{
			return WithMultisample( MultisampleAmount.Multisample6x );
		}

		/// <inheritdoc cref="TextureBuilder.WithMultiSample8X"/>
		public Texture2DBuilder WithMultiSample8X()
		{
			return WithMultisample( MultisampleAmount.Multisample8x );
		}

		/// <inheritdoc cref="TextureBuilder.WithMultiSample16X"/>
		public Texture2DBuilder WithMultiSample16X()
		{
			return WithMultisample( MultisampleAmount.Multisample16x );
		}

		/// <inheritdoc cref="TextureBuilder.WithScreenMultiSample"/>
		public Texture2DBuilder WithScreenMultiSample()
		{
			return WithMultisample( MultisampleAmount.MultisampleScreen );
		}

		#endregion


		/// <summary>
		/// Provide a name to identify the texture by, allowing it to be retrieved with <see cref="Texture.Load(string, bool)"/>.
		/// WithAnonymous(false) reuses an existing named texture without replacing its pixels or source.
		/// </summary>
		/// <param name="name">Desired texture name</param>
		public Texture2DBuilder WithName( string name )
		{
			_name = name;
			return this;
		}

		/// <inheritdoc cref="WithData(byte[], int)"/>
		public Texture2DBuilder WithData( byte[] data )
		{
			return WithData( data, data.Length );
		}

		/// <summary>
		/// Initialize texture with pre-existing texture data.
		/// </summary>
		/// <param name="data">Texture data.</param>
		/// <param name="dataLength">How big our texture data is.</param>
		public Texture2DBuilder WithData( byte[] data, int dataLength )
		{
			if ( dataLength > data.Length )
			{
				throw new System.Exception( "Data length exceeds the data" );
			}
			if ( dataLength < 0 )
			{
				throw new System.Exception( "Data length is less than zero" );
			}

			_data = data;
			_dataLength = dataLength;
			return this;
		}

		/// <summary>
		/// Initialize texture with pre-existing texture data.
		/// </summary>
		/// <typeparam name="T">Texture data type</typeparam>
		/// <param name="data">Texture data</param>
		/// <returns></returns>
		public Texture2DBuilder WithData<T>( ReadOnlySpan<T> data ) where T : struct
		{
			ReadOnlySpan<byte> byteSpan = MemoryMarshal.Cast<T, byte>( data );

			_data = byteSpan.ToArray();
			_dataLength = byteSpan.Length;
			return this;
		}

		/// <summary>
		/// Create a texture with data using an UNSAFE intptr
		/// </summary>
		/// <param name="data">Pointer to the data</param>
		/// <param name="dataLength">Length of the data</param>
		internal Texture2DBuilder WithData( IntPtr data, int dataLength )
		{
			_dataPtr = data;
			_dataLength = dataLength;
			return this;
		}

		/// <summary>
		/// Use Multi-Sample Anti Aliasing (MSAA) of given sample count.
		/// </summary>
		public Texture2DBuilder WithMultisample( MultisampleAmount amount )
		{
			config.WithMSAA( amount );
			return this;
		}

		/// <summary>
		/// Set whether the texture is an anonymous texture or not
		/// </summary>
		/// <param name="isAnonymous">Set if it's anonymous or not</param>
		public Texture2DBuilder WithAnonymous( bool isAnonymous )
		{
			_asAnonymous = isAnonymous;
			return this;
		}

		/// <summary>
		/// Build and create the actual texture
		/// </summary>
		public Texture Finish()
		{
			if ( _source is not null ) return FinishSource();
			config._config.m_nNumMipLevels = Math.Max( config._config.m_nNumMipLevels, (short)1 );
			config._config.m_nWidth = Math.Max( config._config.m_nWidth, (short)1 );
			config._config.m_nHeight = Math.Max( config._config.m_nHeight, (short)1 );
			config._config.m_nDepth = 1;

			if ( config._config.m_nImageFormat == ImageFormat.Default )
				config._config.m_nImageFormat = ImageFormat.RGBA8888;

			if ( HasData )
			{
				int memoryRequiredForTextureWithMips = TextureDataSize.GetBytes( config._config.m_nWidth, config._config.m_nHeight, config._config.m_nDepth, (config._config.m_nNumMipLevels == 0) ? 1 : config._config.m_nNumMipLevels, config._config.m_nImageFormat );
				int memoryRequiredForTexture = TextureDataSize.GetBytes( config._config.m_nWidth, config._config.m_nHeight, config._config.m_nDepth, 1, config._config.m_nImageFormat );

				if ( _dataLength != memoryRequiredForTexture && _dataLength != memoryRequiredForTextureWithMips )
				{
					throw new Exception( $"{_dataLength} is wrong for this texture! {memoryRequiredForTexture:n0} bytes are required (or {memoryRequiredForTextureWithMips:n0} with mips)! You sent {_dataLength:n0} bytes!" );
				}
			}

			if ( _sequences is not null )
				return FinishWithSequences();

			return FinishTexture();
		}

		private Texture FinishTexture()
		{
			if ( _dataPtr != IntPtr.Zero )
			{
				return Texture.Create( _name, _asAnonymous, config, _dataPtr, _dataLength );
			}

			return config.Create( _name, _asAnonymous, _data, _dataLength );
		}

		/// Custom methods


		/// <summary>
		/// Create texture with a predefined size.
		/// </summary>
		/// <param name="width">Width in pixel.</param>
		/// <param name="height">Height in pixels.</param>
		public Texture2DBuilder WithSize( int width, int height )
		{
			Width = width;
			Height = height;
			return this;
		}

		/// <summary>
		/// Create texture with a predefined size
		/// </summary>
		/// <param name="size">Width and Height in pixels</param>
		public Texture2DBuilder WithSize( Vector2 size )
		{
			Width = size.x.CeilToInt();
			Height = size.y.CeilToInt();
			return this;
		}
	}
}
