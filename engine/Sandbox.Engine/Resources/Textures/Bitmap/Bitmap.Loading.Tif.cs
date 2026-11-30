namespace Sandbox;

public partial class Bitmap
{
	/// <summary>
	/// Returns null because TIFF decoding is no longer supported.
	/// </summary>
	[Obsolete( "Convert the TIFF to PNG or EXR before importing it." )]
	public static Bitmap CreateFromTifBytes( byte[] data ) => null;

	/// <summary>
	/// Checks whether the data starts with a little-endian or big-endian TIFF header.
	/// </summary>
	[Obsolete( "TIFF import is no longer supported." )]
	public static bool IsTif( ReadOnlySpan<byte> data )
	{
		return data.Length >= 8 && (data[..4].SequenceEqual( "II*\0"u8 ) || data[..4].SequenceEqual( "MM\0*"u8 ));
	}
}
