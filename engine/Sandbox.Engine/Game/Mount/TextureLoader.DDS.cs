using System.IO;
using System.Buffers.Binary;

namespace Sandbox.Mounting;

public static partial class TextureLoader
{
	/// <summary>Read a DDS header and reopen the file for requested mip ranges.</summary>
	public static Texture FromDds( BaseFileSystem files, string path )
	{
		ArgumentNullException.ThrowIfNull( files );
		return FromDds( () => files.OpenRead( path ) );
	}

	/// <summary>
	/// Open a fresh readable DDS stream per batch. The engine disposes it. Seeking avoids reading
	/// skipped levels. The factory can run concurrently on workers and must return the same image.
	/// </summary>
	public static Texture FromDds( Func<Stream> open )
	{
		ArgumentNullException.ThrowIfNull( open );
		Span<byte> header = stackalloc byte[148];
		header[128..].Clear();
		using ( var stream = open() ?? throw new FileNotFoundException( "Could not open DDS source." ) )
		{
			stream.ReadExactly( header[..128] );
			if ( header[84..88].SequenceEqual( "DX10"u8 ) ) stream.ReadExactly( header[128..] );
		}

		var reader = new DDSReader( header );
		if ( !reader.Is2D )
			throw new NotSupportedException( "Only 2D DDS texture sources are supported." );
		return Texture.Create( (int)reader.Width, (int)reader.Height, reader.Format )
			.WithMipSource( (int)reader.MipMapCount, request => reader.ReadMips( open, request ) )
			.Finish();
	}

	/// <summary>
	/// Creates a <see cref="Texture"/> from a DDS byte buffer.
	/// </summary>
	/// <param name="bytes">Raw DDS file contents.</param>
	/// <returns>A <see cref="Texture"/> with mips.</returns>
	public static Texture FromDds( ReadOnlySpan<byte> bytes )
	{
		var reader = new DDSReader( bytes );
		return Texture.Create( (int)reader.Width, (int)reader.Height, reader.Format )
			.WithData( reader.GetMipData( bytes ) )
			.WithMips( (int)reader.MipMapCount )
			.WithStaticUsage()
			.Finish();
	}
}

file class DDSReader
{
	public uint Width { get; private set; }
	public uint Height { get; private set; }
	public uint MipMapCount { get; private set; }
	public bool Is2D { get; }
	public uint Depth { get; private set; }
	public ImageFormat Format { get; private set; }

	readonly string _fourCC;
	readonly bool _isDX10;
	readonly uint _dxgiFormat, _pixelFormatFlags, _rgbBitCount, _rBitMask, _gBitMask, _bBitMask, _aBitMask;
	readonly record struct Level( long Offset, int Size, int RowBytes, int Pitch );
	readonly Level[] levels;

	public unsafe DDSReader( ReadOnlySpan<byte> bytes )
	{
		if ( bytes.Length < 128 ) throw new InvalidDataException( "File too small for DDS header." );

		var offset = 0;
		uint pitch;
		fixed ( byte* p = bytes )
		{
			static uint ReadU32( byte* ptr, ref int off ) { uint v = *(uint*)(ptr + off); off += 4; return v; }

			if ( ReadU32( p, ref offset ) != 0x20534444u ) throw new InvalidDataException( "Not a valid DDS file." );
			if ( ReadU32( p, ref offset ) != 124 ) throw new InvalidDataException( "Invalid DDS header size." );

			var flags = ReadU32( p, ref offset );
			Height = ReadU32( p, ref offset );
			Width = ReadU32( p, ref offset );
			pitch = ReadU32( p, ref offset );
			if ( (flags & 0x8) == 0 ) pitch = 0; // DDSD_PITCH, not DDSD_LINEARSIZE

			Depth = ((flags & 0x800000u) != 0) ? ReadU32( p, ref offset ) : 1u; offset += ((flags & 0x800000u) == 0) ? 4 : 0;
			MipMapCount = ((flags & 0x20000u) != 0) ? ReadU32( p, ref offset ) : 1u; offset += ((flags & 0x20000u) == 0) ? 4 : 0;

			offset += 44;

			if ( ReadU32( p, ref offset ) != 32 ) throw new InvalidDataException( "Invalid pixel format size." );

			_pixelFormatFlags = ReadU32( p, ref offset );
			_fourCC = FourCCToString( ReadU32( p, ref offset ) );
			_rgbBitCount = ReadU32( p, ref offset );
			_rBitMask = ReadU32( p, ref offset );
			_gBitMask = ReadU32( p, ref offset );
			_bBitMask = ReadU32( p, ref offset );
			_aBitMask = ReadU32( p, ref offset );

			offset += 20;

			if ( (_pixelFormatFlags & 0x4) != 0 && _fourCC == "DX10" )
			{
				_isDX10 = true;
				if ( bytes.Length < 148 ) throw new InvalidDataException( "File too small for DX10 header." );
				_dxgiFormat = ReadU32( p, ref offset );
				offset += 16;
			}
		}

		if ( Width is 0 or > (uint)short.MaxValue || Height is 0 or > (uint)short.MaxValue ||
			MipMapCount == 0 || MipMapCount > System.Numerics.BitOperations.Log2( Math.Max( Width, Height ) ) + 1 )
			throw new InvalidDataException( "Invalid DDS dimensions or mip count." );
		Format = GetImageFormat();

		// DDS specifies only the top pitch. Legacy writers pad uncompressed rows to a DWORD
		// throughout the chain when the top row has that padding.
		levels = new Level[MipMapCount];
		long position = offset;
		bool alignRows = false;
		for ( int i = 0; i < levels.Length; ++i )
		{
			int w = Math.Max( (int)Width >> i, 1 ), h = Math.Max( (int)Height >> i, 1 );
			int size = TextureDataSize.GetBytes( w, h, Math.Max( (int)Depth >> i, 1 ), 1, Format );
			int row = TextureDataSize.GetBytes( w, 1, 1, 1, Format );
			int aligned = (row + 3) & ~3;
			int stride = alignRows ? aligned : row;
			if ( i == 0 && pitch != 0 )
			{
				if ( pitch < row || pitch > int.MaxValue ) throw new InvalidDataException( "Invalid DDS row pitch." );
				stride = (int)pitch;
				alignRows = stride != row && stride == aligned;
			}
			levels[i] = new( position, size, row, stride );
			position = checked(position + (long)stride * (size / row));
		}

		const uint cubeMap = 0x200, texture2D = 3, textureCube = 4;
		Is2D = Depth == 1 && (BinaryPrimitives.ReadUInt32LittleEndian( bytes[112..] ) & cubeMap) == 0;
		if ( _isDX10 )
		{
			Is2D = Is2D && BinaryPrimitives.ReadUInt32LittleEndian( bytes[132..] ) == texture2D
				&& (BinaryPrimitives.ReadUInt32LittleEndian( bytes[136..] ) & textureCube) == 0
				&& BinaryPrimitives.ReadUInt32LittleEndian( bytes[140..] ) == 1;
		}
	}

	static string FourCCToString( uint v ) => new( [(char)(v & 0xFF), (char)((v >> 8) & 0xFF), (char)((v >> 16) & 0xFF), (char)((v >> 24) & 0xFF)] );

	ImageFormat GetImageFormat()
	{
		if ( _isDX10 )
		{
			return _dxgiFormat switch
			{
				71u or 72u => ImageFormat.DXT1,
				74u or 75u => ImageFormat.DXT3,
				77u or 78u => ImageFormat.DXT5,
				80u => ImageFormat.ATI1N,
				83u => ImageFormat.ATI2N,
				95u => ImageFormat.BC6H,
				98u or 99u => ImageFormat.BC7,
				10u => ImageFormat.RGBA16161616F,
				11u => ImageFormat.RGBA16161616,
				2u => ImageFormat.RGBA32323232F,
				6u => ImageFormat.RGB323232F,
				16u => ImageFormat.RG3232F,
				34u => ImageFormat.RG1616F,
				41u => ImageFormat.R32F,
				54u => ImageFormat.R16F,
				56u => ImageFormat.R16,
				28u => ImageFormat.RGBA8888,
				87u => ImageFormat.BGRA8888,
				_ => throw new NotSupportedException( $"Unsupported DXGI format: {_dxgiFormat}" )
			};
		}

		if ( (_pixelFormatFlags & 0x4u) != 0 )
		{
			return _fourCC switch
			{
				"DXT1" => ImageFormat.DXT1,
				"DXT2" or "DXT3" => ImageFormat.DXT3,
				"DXT4" or "DXT5" => ImageFormat.DXT5,
				"ATI1" or "BC4U" or "BC4S" => ImageFormat.ATI1N,
				"ATI2" or "BC5U" or "BC5S" => ImageFormat.ATI2N,
				_ => throw new NotSupportedException( $"Unsupported FourCC: {_fourCC}" )
			};
		}

		if ( (_pixelFormatFlags & 0x40u) != 0 )
		{
			var hasAlpha = (_pixelFormatFlags & 0x1u) != 0;

			if ( hasAlpha && _rgbBitCount == 32 )
			{
				if ( _rBitMask == 0x00ff0000u && _gBitMask == 0x0000ff00u && _bBitMask == 0x000000ffu && _aBitMask == 0xff000000u ) return ImageFormat.BGRA8888;
				if ( _rBitMask == 0xff000000u && _gBitMask == 0x00ff0000u && _bBitMask == 0x0000ff00u && _aBitMask == 0x000000ffu ) return ImageFormat.ABGR8888;
				if ( _rBitMask == 0x000000ffu && _gBitMask == 0x0000ff00u && _bBitMask == 0x00ff0000u && _aBitMask == 0xff000000u ) return ImageFormat.RGBA8888;
				if ( _rBitMask == 0x0000ff00u && _gBitMask == 0x00ff0000u && _bBitMask == 0xff000000u && _aBitMask == 0x000000ffu ) return ImageFormat.ARGB8888;
				throw new NotSupportedException( "Unsupported 32-bit RGBA mask configuration." );
			}

			if ( !hasAlpha && _rgbBitCount == 24 )
			{
				if ( _rBitMask == 0x00ff0000u && _gBitMask == 0x0000ff00u && _bBitMask == 0x000000ffu ) return ImageFormat.BGR888;
				if ( _rBitMask == 0x000000ffu && _gBitMask == 0x0000ff00u && _bBitMask == 0x00ff0000u ) return ImageFormat.RGB888;
				throw new NotSupportedException( "Unsupported 24-bit RGB mask configuration." );
			}

			if ( _rgbBitCount == 16 && _rBitMask == 0xf800u && _gBitMask == 0x07e0u && _bBitMask == 0x001fu ) return ImageFormat.RGB565;
		}

		if ( (_pixelFormatFlags & 0x2u) != 0 && _rgbBitCount == 8 ) return ImageFormat.A8;

		if ( (_pixelFormatFlags & 0x20000u) != 0 )
		{
			var hasAlpha = (_pixelFormatFlags & 0x1u) != 0;
			if ( hasAlpha && _rgbBitCount == 16 ) return ImageFormat.IA88;
			if ( !hasAlpha && _rgbBitCount == 8 ) return ImageFormat.I8;
		}

		throw new NotSupportedException( "Unsupported pixel format." );
	}

	public void ReadMips( Func<Stream> open, TextureMipRequest request )
	{
		using var stream = open() ?? throw new FileNotFoundException( "Could not open DDS source." );
		Skip( stream, levels[request[0].Level].Offset );
		foreach ( var mip in request.Mips )
		{
			var level = levels[mip.Level];
			if ( level.Pitch == level.RowBytes )
			{
				stream.ReadExactly( mip.Data );
				continue;
			}

			for ( int i = 0; i < mip.Data.Length; i += level.RowBytes )
			{
				stream.ReadExactly( mip.Data.Slice( i, level.RowBytes ) );
				Skip( stream, level.Pitch - level.RowBytes );
			}
		}
	}

	static void Skip( Stream stream, long count )
	{
		if ( stream.CanSeek )
		{
			stream.Seek( count, SeekOrigin.Current );
			return;
		}
		Span<byte> skip = stackalloc byte[4096];
		while ( count > 0 )
		{
			int n = (int)Math.Min( skip.Length, count );
			stream.ReadExactly( skip[..n] );
			count -= n;
		}
	}

	public byte[] GetMipData( ReadOnlySpan<byte> bytes )
	{
		var last = levels[^1];
		if ( last.Offset + (long)last.Pitch * (last.Size / last.RowBytes) > bytes.Length )
			throw new InvalidDataException( "Truncated DDS mip data." );

		int total = 0;
		foreach ( var level in levels ) total = checked(total + level.Size);
		var result = GC.AllocateUninitializedArray<byte>( total );
		foreach ( var level in levels )
		{
			total -= level.Size;
			int chunk = level.Pitch == level.RowBytes ? level.Size : level.RowBytes;
			int start = (int)level.Offset;
			for ( int i = 0; i < level.Size; i += chunk, start += level.Pitch )
				bytes.Slice( start, chunk ).CopyTo( result.AsSpan( total + i ) );
		}
		return result;
	}
}
