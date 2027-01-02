using NativeEngine;

namespace Sandbox;

public partial class Texture
{
	/// <summary>
	/// Made by <see cref="Create(string, bool, TextureBuilder, IntPtr, int, TextureMipSource)"/> as a texture of its own: its description is
	/// what it was made with.
	/// </summary>
	bool describedAtCreation;

	/// <summary>
	/// Its description as Source 2 makes one from a creation config (<c>CRenderDeviceBase::FindOrCreateTexture2</c>): the
	/// config's size, format and flags, with what generating mips needs where it has mips and isn't given all of them.
	/// </summary>
	internal static CTextureDesc DescriptionOf( in TextureCreationConfig_t config, int dataSize, bool hasMipSource = false )
	{
		var desc = new CTextureDesc
		{
			m_nWidth = config.m_nWidth,
			m_nHeight = config.m_nHeight,
			m_nDepth = config.m_nDepth,
			m_nNumMipLevels = config.m_nNumMipLevels,
			m_nDecodeFlags = config.m_nDecodeFlags,
			m_nImageFormat = config.m_nImageFormat,
			m_nFlags = config.m_nFlags,
			m_nDisplayRectWidth = config.m_nDisplayRectWidth,
			m_nDisplayRectHeight = config.m_nDisplayRectHeight,
			m_nMotionVectorsMaxDistanceInPixels = config.m_nMotionVectorsMaxDistanceInPixels,
		};

		// Source 2 only takes a static texture's own mips. Any usage's are taken here: a cube, volume or compressed texture given
		// all of them isn't a render target
		var hasEveryMip = dataSize > 0 && dataSize == MemorySize( desc );
		if ( desc.m_nNumMipLevels > 1 && !hasMipSource && !hasEveryMip )
			desc.m_nFlags |= RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_GEN_MIP_MAPS | RuntimeTextureSpecificationFlags.TSPEC_RENDER_TARGET | RuntimeTextureSpecificationFlags.TSPEC_RENDER_TARGET_SAMPLEABLE;

		return desc;
	}

	/// <summary>Bytes of a texture with every mip and slice, as Source 2 sizes it (<c>ComputeTextureMemorySize</c>).</summary>
	static long MemorySize( in CTextureDesc desc )
		=> (long)desc.ArrayCount * TextureDataSize.GetBytes( desc.m_nWidth, desc.m_nHeight, desc.Depth, desc.m_nNumMipLevels, desc.m_nImageFormat );

	/// <summary>The compiled file's header, read once (null when there's none to read, or it can't be).</summary>
	TextureFileDescription fileDescription;
	bool fileDescriptionRead;

	/// <summary>
	/// The header of the compiled <c>.vtex</c> a loaded texture came from, as the drawing device finds the file: null for one
	/// made at run time, or whose file isn't found.
	/// </summary>
	TextureFileDescription FileDescription
	{
		get
		{
			if ( fileDescriptionRead ) return fileDescription;
			if ( describedAtCreation || destroyed ) return null;

			var path = FilePath();
			TextureFileDescription description = null;
			if ( path is not null )
			{
				try
				{
					description = TextureServices.ReadDescription( path );
				}
				catch ( System.IO.InvalidDataException )
				{
					// Not a texture we can read: undescribed
				}
			}

			fileDescription = description;
			fileDescriptionRead = true;
			return description;
		}
	}

	/// <summary>The average linear color recorded at compile time, if available.</summary>
	public Color? AverageColor => FileDescription?.AverageColor;

	/// <summary>The compiled file a loaded texture came from: its path, else the resource name it was loaded by. A mount's has none.</summary>
	internal string FilePath()
	{
		var path = ResourcePath;
		if ( string.IsNullOrEmpty( path ) || !path.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) )
			path = SourceName;

		if ( string.IsNullOrEmpty( path ) || path.StartsWith( "mount://", StringComparison.OrdinalIgnoreCase ) ) return null;
		if ( path.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ) path = path[..^2];
		return path.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) ? path : null;
	}

}
