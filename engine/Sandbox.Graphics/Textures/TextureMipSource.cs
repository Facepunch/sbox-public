using System.Buffers;

namespace Sandbox;

/// <summary>One tightly packed level of a 2D texture. Valid only during the source callback.</summary>
[Expose]
public readonly ref struct TextureMip
{
	/// <summary>Zero is the full-resolution image.</summary>
	public int Level { get; }
	/// <summary>Width in texels, including a possible partial last block.</summary>
	public int Width { get; }
	/// <summary>Height in texels.</summary>
	public int Height { get; }
	/// <summary>Bytes per row of pixels, or per row of blocks for compressed formats.</summary>
	public int RowPitch { get; }
	/// <summary>Engine-owned destination. Fill the entire span before returning.</summary>
	public Span<byte> Data { get; }

	internal TextureMip( TextureMipSource source, int level, Span<byte> data )
	{
		Level = level;
		Width = Math.Max( source.Width >> level, 1 );
		Height = Math.Max( source.Height >> level, 1 );
		RowPitch = TextureDataSize.GetBytes( Width, 1, 1, 1, source.InputFormat );
		Data = source.InputFormat == source.Format ? data : data[..(RowPitch * Height)];
	}
}

/// <summary>A batch of levels to fill synchronously. Open the source once and iterate <see cref="Mips"/>.</summary>
[Expose]
public readonly ref struct TextureMipRequest
{
	readonly TextureMipSource source;
	readonly Span<byte> data;
	readonly int first, end;

	internal TextureMipRequest( TextureMipSource source, Span<byte> data, int first, int end )
	{
		this.source = source;
		this.data = data;
		this.first = first;
		this.end = end;
	}

	/// <summary>Requested levels in increasing level order. The first need not be level zero.</summary>
	public TextureMipRequest Mips => this;
	/// <summary>Number of consecutive levels requested.</summary>
	public int Count => end - first;
	/// <summary>Access a requested level by zero-based batch index, for formats stored in reverse order.</summary>
	public TextureMip this[int index]
	{
		get
		{
			if ( (uint)index >= Count ) throw new ArgumentOutOfRangeException( nameof( index ) );
			int mip = first + index;
			return new( source, mip, data.Slice( source.Bytes( mip + 1, end ), source.Bytes( mip, mip + 1 ) ) );
		}
	}
	/// <summary>Enumerate the requested levels without allocating.</summary>
	public Enumerator GetEnumerator() => new( this );

	/// <summary>A cursor independent of the request and of other enumerations.</summary>
	[Expose]
	public ref struct Enumerator
	{
		readonly TextureMipRequest request;
		int index;

		internal Enumerator( TextureMipRequest request )
		{
			this.request = request;
			index = -1;
		}

		/// <summary>Advance to the next level.</summary>
		public bool MoveNext() => ++index < request.Count;
		/// <summary>The level to fill.</summary>
		public readonly TextureMip Current => request[index];
	}
}

/// <summary>Immutable layout shared by initial loads, worker reads and CPU readback.</summary>
internal sealed class TextureMipSource
{
	internal readonly int Width, Height, Mips;
	internal readonly ImageFormat InputFormat, Format;
	readonly int authored;
	readonly Action<TextureMipRequest> read;
	readonly int[] offsets;
	LinkedListNode<byte[]> generated;

	internal TextureMipSource( int width, int height, ImageFormat format, int mips, int authored, Action<TextureMipRequest> read )
	{
		Width = width;
		Height = height;
		InputFormat = format;
		Format = format is ImageFormat.RGB888 or ImageFormat.BGR888 ? ImageFormat.RGBA8888 : format;
		Mips = mips;
		this.authored = authored;
		this.read = read;
		offsets = new int[mips + 1];
		for ( int i = mips - 1; i >= 0; --i )
			offsets[i] = checked(offsets[i + 1] + TextureDataSize.GetBytes( Math.Max( width >> i, 1 ), Math.Max( height >> i, 1 ), 1, 1, Format ));
	}

	internal int Bytes( int first, int end ) => offsets[first] - offsets[end];

	internal byte[] Read( int first )
	{
		var data = new byte[Bytes( first, Mips )];
		Read( first, Mips, data );
		return data;
	}

	internal void Read( int first, int end, Span<byte> data )
	{
		// A pooled slice must never expose a previous user's data, even on a short write.
		data.Clear();
		// When making a tail from pixels, keep the work above it available for an imminent
		// promotion, without pinning a decoded copy for the lifetime of every texture.
		int seed = authored - 1;
		if ( first >= seed && GeneratedMipCache.Get( generated, first == seed ) is { } cached )
		{
			cached.AsSpan( offsets[end], data.Length ).CopyTo( data );
			return;
		}

		if ( end <= authored )
		{
			ReadAuthored( first, end, data );
			return;
		}

		if ( first <= seed )
		{
			Generate( first, end, data );
			return;
		}

		var size = Bytes( seed, Mips );
		if ( size <= GeneratedMipCache.MaxChainBytes && end == Mips )
		{
			var chain = new byte[size];
			Generate( seed, end, chain );
			generated = GeneratedMipCache.Store( chain );
			chain.AsSpan( 0, data.Length ).CopyTo( data );
			return;
		}

		// A large decode only needs its base level as scratch. Halve in place down to the first requested mip.
		var rented = ArrayPool<byte>.Shared.Rent( Bytes( seed, authored ) );
		try
		{
			var pixels = rented.AsSpan( 0, Bytes( seed, authored ) );
			pixels.Clear();
			ReadAuthored( seed, authored, pixels );
			for ( int mip = authored; mip < end; mip++ )
			{
				var into = mip < first ? pixels[..Bytes( mip, mip + 1 )] : Level( data, mip, end );
				Downsample( pixels, into, mip );
				pixels = into;
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( rented );
		}
	}

	Span<byte> Level( Span<byte> data, int mip, int end ) => data.Slice( Bytes( mip + 1, end ), Bytes( mip, mip + 1 ) );

	void ReadAuthored( int first, int end, Span<byte> data )
	{
		read( new( this, data, first, end ) );
		if ( InputFormat == Format ) return;

		// Vulkan needs four channels. Expand each tightly packed 24-bit level backwards
		// in its own destination, before filtering or caching any generated levels.
		int red = InputFormat == ImageFormat.RGB888 ? 0 : 2;
		for ( int mip = first; mip < end; mip++ )
		{
			var pixels = Level( data, mip, end );
			for ( int i = pixels.Length / 4 - 1; i >= 0; --i )
			{
				byte r = pixels[i * 3 + red], g = pixels[i * 3 + 1], b = pixels[i * 3 + 2 - red];
				pixels[i * 4] = r;
				pixels[i * 4 + 1] = g;
				pixels[i * 4 + 2] = b;
				pixels[i * 4 + 3] = 255;
			}
		}
	}

	void Generate( int first, int end, Span<byte> data )
	{
		ReadAuthored( first, authored, data[Bytes( authored, end )..] );
		for ( int mip = authored; mip < end; mip++ )
			Downsample( Level( data, mip - 1, end ), Level( data, mip, end ), mip );
	}

	void Downsample( ReadOnlySpan<byte> src, Span<byte> dst, int mip ) =>
		TextureMipGenerator.Downsample( src, dst, Math.Max( Width >> (mip - 1), 1 ), Math.Max( Height >> (mip - 1), 1 ) );
}

/// <summary>Bound the decoded work kept between initial tail generation and promotion.
/// Entries contain only pixels, never a mount callback or a texture.</summary>
file static class GeneratedMipCache
{
	internal const int MaxChainBytes = 4 << 20;
	const int Budget = 16 << 20;
	static readonly LinkedList<byte[]> chains = new();
	static int bytes;

	internal static LinkedListNode<byte[]> Store( byte[] data )
	{
		lock ( chains )
		{
			while ( bytes + data.Length > Budget ) Remove( chains.First );
			bytes += data.Length;
			return chains.AddLast( data );
		}
	}

	internal static byte[] Get( LinkedListNode<byte[]> node, bool consume )
	{
		if ( node is null ) return null;
		lock ( chains )
		{
			var pixels = node.Value;
			if ( consume && pixels is not null ) Remove( node );
			return pixels;
		}
	}

	static void Remove( LinkedListNode<byte[]> node )
	{
		chains.Remove( node );
		bytes -= node.Value.Length;
		node.Value = null;
	}
}

file static class TextureMipGenerator
{
	internal static void Downsample( ReadOnlySpan<byte> src, Span<byte> dst, int w, int h )
	{
		int width = Math.Max( w / 2, 1 ), height = Math.Max( h / 2, 1 );
		int channels = src.Length / (w * h);
		for ( int y = 0; y < height; y++ )
			for ( int x = 0; x < width; x++ )
			{
				// Include the outermost texels of odd-sized images in the last box.
				if ( (w > 1 && w % 2 != 0 && x == width - 1) || (h > 1 && h % 2 != 0 && y == height - 1) )
				{
					int cols = x == width - 1 ? w - x * 2 : 2;
					int rows = y == height - 1 ? h - y * 2 : 2;
					for ( int c = 0; c < channels; c++ )
					{
						int sum = 0;
						for ( int j = 0; j < rows; j++ )
							for ( int i = 0; i < cols; i++ )
								sum += src[((2 * y + j) * w + 2 * x + i) * channels + c];
						dst[(y * width + x) * channels + c] = (byte)((sum + cols * rows / 2) / (cols * rows));
					}
					continue;
				}

				int a = (2 * y * w + 2 * x) * channels;
				int b = w == 1 ? a : a + channels;
				int row = h == 1 ? 0 : w * channels;
				for ( int c = 0; c < channels; c++ )
					dst[(y * width + x) * channels + c] = (byte)((src[a + c] + src[b + c] + src[a + row + c] + src[b + row + c] + 2) / 4);
			}
	}
}
