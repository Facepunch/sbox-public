namespace Sandbox;

public partial class Bitmap
{
	/// <summary>
	/// Returns null because PSD decoding is no longer supported.
	/// </summary>
	[Obsolete( "Export the PSD to PNG or TGA and load it with Bitmap.CreateFromBytes." )]
	public static Bitmap CreateFromPsdBytes( byte[] data ) => null;

	/// <summary>
	/// Checks whether the data starts with the Photoshop signature and is long enough to contain a PSD header.
	/// </summary>
	[Obsolete( "PSD import is no longer supported." )]
	public static bool IsPsd( byte[] data )
	{
		return data is { Length: >= 26 } && data.AsSpan().StartsWith( "8BPS"u8 );
	}
}
