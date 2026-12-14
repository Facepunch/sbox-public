using Borealis.Source2.Materials;
using System.IO;

namespace Sandbox;

public partial class Texture
{
	/// <summary>Create a texture from a compiled Source 2 VTEX, including its mip chain and sprite sheet.</summary>
	internal static Texture FromVtex( byte[] bytes )
	{
		var texture = FromVtex( TextureHeader.Read( bytes ) );
		texture.InitialPixels = TextureFile.ReadMipChain( bytes, out var mips );
		texture._desc.m_nNumMipLevels = (short)mips;
		return texture;
	}

	internal static Texture FromVtex( TextureHeader header )
	{
		if ( header.Width is 0 or > short.MaxValue || header.Height is 0 or > short.MaxValue || header.Depth > short.MaxValue )
			throw new InvalidDataException( "Invalid VTEX dimensions" );
		var desc = DescriptionOf( header ) ?? throw new NotSupportedException( $"VTEX format {header.Format} and flags {header.Flags}" );
		// The PNG variants decode to RGBA at the original image dimensions.
		if ( header.Format is 16 or 18 )
		{
			desc.m_nImageFormat = ImageFormat.RGBA8888;
			desc.m_nWidth = (short)header.Width;
			desc.m_nHeight = (short)header.Height;
		}

		return new Texture( null )
		{
			_desc = desc,
			gotdesc = true,
			MadeAtRunTime = true,
			fileHeader = header,
			fileHeaderRead = true
		};
	}
}
