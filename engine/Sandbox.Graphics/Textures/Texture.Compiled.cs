using Borealis.Content;
using NativeEngine;

namespace Sandbox;

/// <summary>Format-independent description supplied by a compiled texture reader.</summary>
internal sealed record TextureFileDescription( CTextureDesc? Description, TextureSheet Sheet, Color? AverageColor = null );

public partial class Texture
{
	/// <summary>Create a texture from decoded image data, including its mip chain and sprite sheet.</summary>
	internal static Texture FromCompiled( CTextureDesc description, byte[] pixels, TextureSheet sheet, Color? averageColor = null ) => new( null )
	{
		_desc = description,
		gotdesc = true,
		MadeAtRunTime = true,
		fileDescription = new( description, sheet, averageColor ),
		fileDescriptionRead = true,
		InitialPixels = pixels
	};
}
