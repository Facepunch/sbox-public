using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// Pictures only Windows can give us: what's on screen, and the icons files have in Explorer.
/// </summary>
internal static class WindowsDesktop
{
	/// <summary>
	/// What's on screen in a rectangle of the desktop.
	/// </summary>
	public static Pixmap Capture( Rect desktop )
	{
		var width = (int)desktop.Width;
		var height = (int)desktop.Height;

		var screen = GetDC( IntPtr.Zero );
		var memory = CreateCompatibleDC( screen );
		var bitmap = CreateCompatibleBitmap( screen, width, height );
		var previous = SelectObject( memory, bitmap );

		try
		{
			const uint SourceCopy = 0x00CC0020;
			if ( !BitBlt( memory, 0, 0, width, height, screen, (int)desktop.Left, (int)desktop.Top, SourceCopy ) ) return null;

			SelectObject( memory, previous );
			return ToPixmap( bitmap, opaque: true );
		}
		finally
		{
			SelectObject( memory, previous );
			DeleteObject( bitmap );
			DeleteDC( memory );
			ReleaseDC( IntPtr.Zero, screen );
		}
	}

	/// <summary>
	/// The icon a file or folder has in Explorer, or null if there's nothing there.
	/// </summary>
	public static Pixmap GetFileIcon( string path, int width, int height )
	{
		var factoryId = typeof( IShellItemImageFactory ).GUID;
		if ( SHCreateItemFromParsingName( path, IntPtr.Zero, in factoryId, out var factory ) < 0 || factory is null ) return null;

		try
		{
			const int IconOnly = 0x4;
			if ( factory.GetImage( new Size { Width = width, Height = height }, IconOnly, out var bitmap ) < 0 ) return null;

			try { return ToPixmap( bitmap, opaque: false ); }
			finally { DeleteObject( bitmap ); }
		}
		finally
		{
			Marshal.ReleaseComObject( factory );
		}
	}

	static unsafe Pixmap ToPixmap( IntPtr bitmap, bool opaque )
	{
		var screen = GetDC( IntPtr.Zero );

		try
		{
			var info = new BitmapInfo { Size = 40 };
			if ( GetDIBits( screen, bitmap, 0, 0, null, ref info, 0 ) == 0 || info.Width <= 0 ) return null;

			var (width, height) = (info.Width, Math.Abs( info.Height ));
			var pixels = new byte[width * height * 4];

			// A negative height has the top row first
			info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
			fixed ( byte* data = pixels )
			{
				if ( GetDIBits( screen, bitmap, 0, (uint)height, data, ref info, 0 ) == 0 ) return null;
			}

			for ( var i = 0; i < pixels.Length; i += 4 )
			{
				int alpha = pixels[i + 3];
				if ( opaque ) pixels[i + 3] = 255;
				else if ( alpha is > 0 and < 255 )
				{
					// The colors come multiplied by it
					for ( var c = 0; c < 3; c++ ) pixels[i + c] = (byte)Math.Min( pixels[i + c] * 255 / alpha, 255 );
				}
			}

			var pixmap = new Pixmap( width, height );
			pixmap.UpdateFromPixels( pixels, width, height, ImageFormat.BGRA8888 );
			return pixmap;
		}
		finally
		{
			ReleaseDC( IntPtr.Zero, screen );
		}
	}

	[ComImport, Guid( "bcc18b79-ba16-442f-80c4-8a59c30c463b" ), InterfaceType( ComInterfaceType.InterfaceIsIUnknown )]
	interface IShellItemImageFactory
	{
		[PreserveSig] int GetImage( Size size, int flags, out IntPtr bitmap );
	}

	[StructLayout( LayoutKind.Sequential )]
	struct Size
	{
		public int Width, Height;
	}

	// BITMAPINFO, with room for the masks some bitmaps have
	[StructLayout( LayoutKind.Sequential )]
	unsafe struct BitmapInfo
	{
		public uint Size;
		public int Width, Height;
		public ushort Planes, BitCount;
		public uint Compression, ImageSize;
		public int XPixelsPerMeter, YPixelsPerMeter;
		public uint ColorsUsed, ColorsImportant;
		public fixed uint Colors[256];
	}

	[DllImport( "shell32.dll", CharSet = CharSet.Unicode )]
	static extern int SHCreateItemFromParsingName( string path, IntPtr context, in Guid id, out IShellItemImageFactory item );

	[DllImport( "user32.dll" )] static extern IntPtr GetDC( IntPtr window );
	[DllImport( "user32.dll" )] static extern int ReleaseDC( IntPtr window, IntPtr dc );
	[DllImport( "gdi32.dll" )] static extern IntPtr CreateCompatibleDC( IntPtr dc );
	[DllImport( "gdi32.dll" )] static extern IntPtr CreateCompatibleBitmap( IntPtr dc, int width, int height );
	[DllImport( "gdi32.dll" )] static extern IntPtr SelectObject( IntPtr dc, IntPtr item );
	[DllImport( "gdi32.dll" )] static extern bool DeleteObject( IntPtr item );
	[DllImport( "gdi32.dll" )] static extern bool DeleteDC( IntPtr dc );
	[DllImport( "gdi32.dll" )] static extern bool BitBlt( IntPtr to, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, uint operation );
	[DllImport( "gdi32.dll" )] static extern unsafe int GetDIBits( IntPtr dc, IntPtr bitmap, uint start, uint lines, byte* pixels, ref BitmapInfo info, uint usage );
}
