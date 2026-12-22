
namespace Sandbox.UI;

/// <summary>
/// Writes text and images to the system clipboard.
/// </summary>
public static class Clipboard
{
	/// <summary>
	/// Copies the bitmap to the system clipboard as a PNG. The caller can dispose the bitmap after the call.
	/// </summary>
	public static void SetBitmap( Bitmap bitmap )
	{
		if ( !bitmap.IsValid() )
			return;

		ThreadSafe.AssertIsMainThread();

		if ( !Borealis.Sdl.SdlApi.SetClipboardBytes( "image/png", bitmap.ToPng() ) )
		{
			Log.Warning( $"Couldn't copy bitmap to clipboard: {Borealis.Sdl.SdlApi.GetError()}" );
		}
	}

	/// <summary>
	/// Sets the clipboard text
	/// </summary>
	public static void SetText( string text )
	{
		if ( string.IsNullOrEmpty( text ) )
			return;

		Borealis.Sdl.SdlApi.SetClipboardText( text );
	}
}
