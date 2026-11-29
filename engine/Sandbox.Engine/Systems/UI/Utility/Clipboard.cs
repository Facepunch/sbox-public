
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
		if ( bitmap is null || !bitmap.IsValid )
			return;

		ThreadSafe.AssertIsMainThread();

		if ( !NativeEngine.Sdl.SetClipboardBytes( "image/png", bitmap.ToPng() ) )
		{
			Log.Warning( $"Couldn't copy bitmap to clipboard: {NativeEngine.Sdl.GetError()}" );
		}
	}

	/// <summary>
	/// Sets the clipboard text
	/// </summary>
	public static void SetText( string text )
	{
		if ( string.IsNullOrEmpty( text ) )
			return;

		NativeEngine.Sdl.SetClipboardText( text );
	}
}
