namespace Sandbox;

public partial class RenderAttributes
{
	// The textures set on a native set, by name: the native set holds none (Source 2 has no texture of a managed one), so
	// GetTexture reads them here first, and this keeps them alive as long as the set (SceneObject.Attributes and the like).
	private Dictionary<StringToken, Texture> usedTextures; // lazy allocated

	// Shared attributes like SceneObject.Attributes get textures set from views rendering in parallel
	private readonly System.Threading.Lock usedTexturesLock = new();

	private void SetUsedTexture( StringToken k, Texture texture )
	{
		if ( texture is null )
		{
			usedTextures?.Remove( k );
			return;
		}

		usedTextures ??= [];
		usedTextures[k] = texture;
	}

	private Texture GetUsedTexture( StringToken k )
	{
		lock ( usedTexturesLock )
		{
			return usedTextures is not null && usedTextures.TryGetValue( k, out var texture ) ? texture : null;
		}
	}

	// The native merge copies only the native set's own values: the textures go across here
	private void MergeUsedTexturesTo( RenderAttributes target )
	{
		if ( target == this || usedTextures is null )
			return;

		foreach ( var (k, texture) in usedTextures )
		{
			target.usedTextures ??= [];
			target.usedTextures[k] = texture;
		}
	}

	/// <summary>
	/// Forget the textures set on this native set.
	/// </summary>
	private void ClearUsedTextures()
	{
		lock ( usedTexturesLock )
		{
			usedTextures?.Clear();
		}
	}
}
