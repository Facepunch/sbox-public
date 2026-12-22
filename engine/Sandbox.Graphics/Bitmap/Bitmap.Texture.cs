namespace Sandbox;

public partial class Bitmap
{

	/// <summary>
	/// Try to create a texture from this bitmap
	/// </summary>
	public Texture ToTexture( bool mips = true )
	{
		lock ( Sync )
		{
			var builder = Texture.Create( Width, Height )
						.WithFormat( ImageFormat )
						.WithData( NativeBitmap.GetPixels(), NativeBitmap.BytesPerPixel * Width * Height );

			if ( mips )
			{
				builder = builder.WithMips();
			}

			return builder.Finish();
		}
	}
}
