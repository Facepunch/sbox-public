using Borealis.Content;
using Borealis.Source2.Materials;
using NativeEngine;
using System.IO;

namespace Sandbox;

internal static partial class EngineTextureServices
{
	internal static TextureFileDescription ReadDescription( string path )
	{
		var prefix = RenderBackend.Default.ReadCompiledPrefix( path, 4096 );
		if ( prefix is not null && TextureHeader.BytesNeeded( prefix ) is var needed && needed > prefix.Length )
			prefix = RenderBackend.Default.ReadCompiledPrefix( path, needed );
		if ( prefix is null ) return null;
		var header = TextureHeader.Read( prefix );
		return new( DescriptionOf( header ), TextureSheetReader.From( header.Sheet ), header.AverageColor is { } rgb ? new Color( rgb.X, rgb.Y, rgb.Z ) : null );
	}

	/// <summary>Create a texture from a compiled Source 2 VTEX, including its mip chain and sprite sheet.</summary>
	internal static Texture FromVtex( byte[] bytes )
	{
		var pixels = TextureFile.ReadMipChain( bytes, out var mips );
		var texture = FromVtex( TextureHeader.Read( bytes ), pixels, mips );
		return texture;
	}

	internal static Texture FromVtex( TextureHeader header, byte[] pixels = null, int? mips = null )
	{
		if ( header.Width is 0 or > short.MaxValue || header.Height is 0 or > short.MaxValue || header.Depth > short.MaxValue )
			throw new InvalidDataException( "Invalid VTEX dimensions" );
		var desc = DescriptionOf( header ) ?? throw new NotSupportedException( $"VTEX format {header.Format} and flags {header.Flags}" );
		if ( mips is { } count ) desc.m_nNumMipLevels = (short)count;
		// The PNG variants decode to RGBA at the original image dimensions.
		if ( header.Format is 16 or 18 )
		{
			desc.m_nImageFormat = ImageFormat.RGBA8888;
			desc.m_nWidth = (short)header.Width;
			desc.m_nHeight = (short)header.Height;
		}

		return Texture.FromCompiled( desc, pixels, TextureSheetReader.From( header.Sheet ), header.AverageColor is { } rgb ? new Color( rgb.X, rgb.Y, rgb.Z ) : null );
	}

	/// <summary>
	/// A loaded texture's description as Source 2 makes it from the file's header (<c>VTEX_InitCreationDescFromHeader</c>),
	/// or null when it can't be made.
	/// </summary>
	internal static CTextureDesc? DescriptionOf( TextureHeader header )
	{
		// VTEX_Flags_t
		const int NoLod = 0x8, Cube = 0x10, Volume = 0x20, Array = 0x40, DilateColor = 0x80, YCoCg = 0x100, Linear = 0x200;

		var format = FormatOf( header.Format );
		if ( format is null ) return null;

		var desc = new CTextureDesc
		{
			m_nWidth = (short)header.Width,
			m_nHeight = (short)header.Height,
			m_nDepth = (short)header.Depth,
			m_nNumMipLevels = (short)header.Mips,
			m_nImageFormat = format.Value,
		};

		var flags = header.Flags;
		if ( (flags & NoLod) != 0 ) desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_NO_LOD;
		if ( (flags & Cube) != 0 ) desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_CUBE_TEXTURE;
		if ( (flags & Volume) != 0 ) desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE;
		if ( (flags & Array) != 0 ) desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_ARRAY;
		if ( (flags & Linear) != 0 ) desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_LINEAR_COLOR_SPACE;

		// A PNG or JPEG in place of the mips is one 2D image, whatever the header says
		var image = header.Format is 15 or 16 or 17 or 18;
		if ( image )
		{
			if ( (desc.m_nFlags & (RuntimeTextureSpecificationFlags.TSPEC_CUBE_TEXTURE | RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE | RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_ARRAY)) != 0 )
				return null;

			desc.m_nNumMipLevels = 1;
			desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_NO_LOD;
		}

		if ( (flags & DilateColor) != 0 ) desc.m_nDecodeFlags |= TextureDecodingFlags.TEXTURE_DECODE_COLOR_DILATION;
		if ( (flags & YCoCg) != 0 ) desc.m_nDecodeFlags |= TextureDecodingFlags.TEXTURE_DECODE_CONVERT_TO_YCOCG_DXT5;

		// A JPEG or PNG made into DXT5: the image's size is what's shown, the texture rounded up to whole blocks
		if ( header.Format is 17 or 18 )
		{
			desc.m_nDisplayRectWidth = (short)header.Width;
			desc.m_nDisplayRectHeight = (short)header.Height;
			desc.m_nWidth = (short)((header.Width + 3) & ~3);
			desc.m_nHeight = (short)((header.Height + 3) & ~3);
		}

		if ( header.HasMetadata )
		{
			if ( header.DisplayWidth != 0 && header.DisplayHeight != 0 )
			{
				desc.m_nDisplayRectWidth = (short)header.DisplayWidth;
				desc.m_nDisplayRectHeight = (short)header.DisplayHeight;
			}

			desc.m_nMotionVectorsMaxDistanceInPixels = (short)header.MotionVectorsMaxDistance;
		}

		return desc;
	}

	/// <summary><c>VTEX_FormatToRuntime</c>; null for one Source 2 doesn't know.</summary>
	static ImageFormat? FormatOf( int format ) => format switch
	{
		1 => ImageFormat.DXT1,
		2 => ImageFormat.DXT5,
		3 => ImageFormat.I8,
		4 => ImageFormat.RGBA8888,
		5 => ImageFormat.R16,
		6 => ImageFormat.RG1616,
		7 => ImageFormat.RGBA16161616,
		8 => ImageFormat.R16F,
		9 => ImageFormat.RG1616F,
		10 => ImageFormat.RGBA16161616F,
		11 => ImageFormat.R32F,
		12 => ImageFormat.RG3232F,
		13 => ImageFormat.RGB323232F,
		14 => ImageFormat.RGBA32323232F,
		15 or 16 => ImageFormat.RGBA8888,
		17 or 18 => ImageFormat.DXT5,
		19 => ImageFormat.BC6H,
		20 => ImageFormat.BC7,
		21 => ImageFormat.ATI2N,
		22 => ImageFormat.IA88,
		23 => ImageFormat.R8G8B8_ETC2,
		24 => ImageFormat.R8G8B8A8_ETC2_EAC,
		25 => ImageFormat.R11_EAC,
		26 => ImageFormat.RG11_EAC,
		27 => ImageFormat.ATI1N,
		28 => ImageFormat.BGRA8888,
		_ => null,
	};
}
