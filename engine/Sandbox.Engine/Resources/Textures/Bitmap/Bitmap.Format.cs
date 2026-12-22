using Sandbox.Utility;

namespace Sandbox;

public static partial class EngineBitmapExtensions
{
	/// <summary>Converts a CPU bitmap to an engine image format.</summary>
	public static byte[] ToFormat( this Bitmap bitmap, ImageFormat format )
	{
		lock ( bitmap.Sync )
		{
			using var converted = new FloatBitmap( bitmap.Width, bitmap.Height, bitmap.ImageFormat,
				bitmap.NativeBitmap.GetPixels(), bitmap.ByteCount, srgb: false );
			return converted.EncodeTo( format );
		}
	}
}
