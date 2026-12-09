using Sandbox.Rendering;

[AssetType( Name = "Sandbox Line", Extension = "ldef", Category = "Sandbox", Flags = AssetTypeFlags.NoEmbedding | AssetTypeFlags.IncludeThumbnails )]
public class LineDefinition : GameResource, IDefinitionResource
{
	[Property]
	public string Title { get; set; }

	[Property]
	public string Description { get; set; }

	[Property, Group( "Material" )]
	public Material Material { get; set; }

	[Property, Group( "Material" )]
	public bool WorldSpace { get; set; } = true;

	[Property, Range( 1, 128 ), Group( "Material" )]
	public float UnitsPerTexture { get; set; } = 32.0f;

	[Property, Group( "Material" )]
	public bool Opaque { get; set; } = true;

	[Property, Group( "Material" )]
	public BlendMode BlendMode { get; set; }

	/// <summary>
	/// Renders the line's color texture, or a white thumbnail for a line without a material.
	/// Returns null when the material has no readable color texture.
	/// </summary>
	public override Bitmap RenderThumbnail( ThumbnailOptions options )
	{
		if ( !Material.IsValid() )
		{
			// No material, but return a blank white texture instead of nothing.
			var blank = new Bitmap( options.Width, options.Height );
			blank.Clear( Color.White );
			return blank;
		}

		var texture = Material.GetTexture( "g_tColor" );
		using var source = texture?.GetBitmap();
		if ( source is null ) return null;

		var bitmap = new Bitmap( texture.Width, texture.Height );
		bitmap.Clear( Color.Transparent );
		bitmap.DrawBitmap( source, bitmap.Rect );

		return bitmap;
	}

	protected override Bitmap CreateAssetTypeIcon( int width, int height )
	{
		return CreateSimpleAssetTypeIcon( "✨", width, height, "#48c0f5" );
	}
}
