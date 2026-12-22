namespace Sandbox;

public static partial class EngineBitmapExtensions
{
	internal static unsafe Bitmap CreateFromHdrBytes( ReadOnlySpan<byte> data, string extension )
	{
		var image = FloatBitMap_t.Create();
		try
		{
			bool loaded = extension switch
			{
				".exr" => image.LoadFromInMemoryEXR( data ),
				".pfm" => image.LoadFromInMemoryPFM( data ),
				_ => false
			};
			if ( !loaded ) return null;

			var bitmap = new Bitmap( image.Width(), image.Height() );
			if ( image.WriteToBuffer( (IntPtr)bitmap.GetPointer(), bitmap.ByteCount, ImageFormat.RGBA8888, false, false, 0 ) )
				return bitmap;

			bitmap.Dispose();
			return null;
		}
		finally
		{
			image.Delete();
		}
	}
}
