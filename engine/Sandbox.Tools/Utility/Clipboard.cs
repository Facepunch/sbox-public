using Sdl = Borealis.Sdl.SdlApi;
#if !PANEL_WIDGETS
using Native;
#endif
using NativeEngine;
using System.Runtime.InteropServices;

namespace Editor;

public partial class EditorUtility
{
	public static partial class Clipboard
	{
		static readonly string[] imageFormats = ["image/png", "image/bmp", "image/jpeg", "image/webp"];

		/// <summary>
		/// Whether the system clipboard currently offers a supported image. Read on the main thread.
		/// </summary>
		public static bool HasImage
		{
			get
			{
				ThreadSafe.AssertIsMainThread();
				return imageFormats.Any( Sdl.HasClipboardData );
			}
		}

		/// <summary>
		/// Decodes an image from the system clipboard on the main thread, or returns null if none is available.
		/// The caller owns the returned bitmap and must dispose it.
		/// </summary>
		public static Bitmap GetBitmap()
		{
			ThreadSafe.AssertIsMainThread();

			foreach ( var format in imageFormats )
			{
				if ( !Sdl.HasClipboardData( format ) ) continue;

				var data = Sdl.GetClipboardData( format, out var length );
				if ( data == System.IntPtr.Zero ) continue;

				byte[] bytes;
				try
				{
					bytes = new byte[checked((int)length)];
					Marshal.Copy( data, bytes, 0, bytes.Length );
				}
				finally
				{
					Sdl.Free( data );
				}

				var bitmap = Bitmap.CreateFromBytes( bytes );
				if ( bitmap is not null ) return bitmap;
			}

			return null;
		}

		public static void Copy( string text )
		{
#if PANEL_WIDGETS
			SetText( text ?? "" );
#else
			QApp.SetClipboardText( text );
#endif
		}

		public static string Paste()
		{
#if PANEL_WIDGETS
			return GetText();
#else
			return QApp.GetClipboardText();
#endif
		}

#if PANEL_WIDGETS
		// Tests have a clipboard of their own
		internal static System.Action<string> SetText = text => Sdl.SetClipboardText( text );
		internal static System.Func<string> GetText = Sdl.GetClipboardText;
#endif
	}
}
