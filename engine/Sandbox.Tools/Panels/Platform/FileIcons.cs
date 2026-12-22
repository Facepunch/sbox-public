using System;

namespace Editor;

/// <summary>
/// The icon the system shows for a file.
/// </summary>
internal static class FileIcons
{
	/// <summary>
	/// One that fits in the size. Where the system can't say, it's a plain file or folder.
	/// </summary>
	public static Pixmap Get( string path, int width, int height )
	{
		if ( width <= 0 || height <= 0 ) return null;

		if ( OperatingSystem.IsWindows() )
		{
			var icon = WindowsDesktop.GetFileIcon( System.IO.Path.GetFullPath( path ), width, height );
			if ( icon is not null ) return icon;
		}

		var pixmap = new Pixmap( width, height );
		using ( Paint.ToPixmap( pixmap ) )
		{
			Paint.SetPen( Theme.Text );
			Paint.DrawIcon( new Rect( 0, 0, width, height ), System.IO.Directory.Exists( path ) ? "folder" : "description", Math.Min( width, height ) );
		}

		return pixmap;
	}
}
