using Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace DesktopTests;

/// <summary>
/// The editor's <see cref="Pixmap"/> where it needs no GPU: files, formats and changing pixels.
/// </summary>
[TestClass]
public class EditorPixmapTests
{
	static readonly Color32 Red = new( 255, 0, 0, 255 );
	static readonly Color32 Glass = new( 10, 200, 30, 128 );

	static byte[] Pattern( int width, int height ) => Enumerable.Range( 0, width * height )
		.SelectMany( i => new[] { (byte)(i * 7), (byte)(i * 13), (byte)(i * 29), (byte)255 } ).ToArray();

	static string FindToolImages()
	{
		var root = new DirectoryInfo( AppContext.BaseDirectory );
		while ( root is not null && !Directory.Exists( Path.Combine( root.FullName, "game", "core", "tools", "images" ) ) ) root = root.Parent;
		Assert.IsNotNull( root, "Run from the repository, for its images." );
		return Path.Combine( root.FullName, "game", "core", "tools", "images" );
	}

	[TestMethod]
	public void StartsTransparentAndClears()
	{
		var pixmap = new Pixmap( new Vector2( 5.9f, 3 ) );
		Assert.AreEqual( new Vector2( 5, 3 ), pixmap.Size );
		Assert.IsTrue( pixmap.HasAlpha );
		Assert.AreEqual( 0, pixmap.GetPixel( 4, 2 ).a );

		pixmap.Clear( Color.Red );
		Assert.IsFalse( pixmap.HasAlpha );
		Assert.AreEqual( Red, pixmap.GetPixel( 4, 2 ).ToColor32() );
		pixmap.Clear( Glass );
		Assert.AreEqual( Glass, pixmap.GetPixel( 0, 0 ).ToColor32() );
		Assert.AreEqual( Vector2.Zero, new Pixmap( 0, 4 ).Size );
	}

	[TestMethod]
	public void ReadsEveryPixelFormat()
	{
		var pixmap = new Pixmap( 1, 1 );
		Assert.IsTrue( pixmap.UpdateFromPixels( [1, 2, 3, 4, 5, 6, 7, 8], 2, 1 ) );
		Assert.AreEqual( new Vector2( 2, 1 ), pixmap.Size, "It takes the size of the image." );
		Assert.AreEqual( new Color32( 7, 6, 5, 8 ), pixmap.GetPixel( 1, 0 ).ToColor32() );
		Assert.IsTrue( pixmap.UpdateFromPixels( [1, 2, 3, 4], 1, 1, ImageFormat.RGBA8888 ) );
		Assert.AreEqual( new Color32( 1, 2, 3, 4 ), pixmap.GetPixel( 0, 0 ).ToColor32() );
		Assert.IsTrue( pixmap.UpdateFromPixels( [1, 2, 3], 1, 1, ImageFormat.RGB888 ) );
		Assert.AreEqual( new Color32( 1, 2, 3, 255 ), pixmap.GetPixel( 0, 0 ).ToColor32() );
		Assert.IsTrue( pixmap.UpdateFromPixels( [1, 2, 3], new Vector2( 1, 1 ), ImageFormat.BGR888 ) );
		Assert.AreEqual( new Color32( 3, 2, 1, 255 ), pixmap.GetPixel( 0, 0 ).ToColor32() );
		Assert.ThrowsException<ArgumentException>( () => pixmap.UpdateFromPixels( [1, 2, 3], 2, 2, ImageFormat.RGB888 ), "There isn't enough data." );
		Assert.ThrowsException<Exception>( () => pixmap.UpdateFromPixels( [1, 2], 1, 1, ImageFormat.R16 ) );

		using var hdr = new Bitmap( 2, 2, floatingPoint: true );
		Assert.IsFalse( pixmap.UpdateFromPixels( hdr ) );
	}

	[TestMethod]
	public void FilesRoundTrip()
	{
		var pixmap = new Pixmap( 7, 5 );
		var data = Pattern( 7, 5 );
		data[3] = 128;
		pixmap.UpdateFromPixels( data, 7, 5, ImageFormat.RGBA8888 );

		var folder = Directory.CreateTempSubdirectory( "sbox-pixmap" ).FullName;
		try
		{
			var png = Path.Combine( folder, "test.png" );
			Assert.IsTrue( pixmap.SavePng( png ) );
			AssertSame( pixmap, Pixmap.FromFile( png ) );

			var bmp = Path.Combine( folder, "test.bmp" );
			pixmap.UpdateFromPixels( Pattern( 7, 5 ), 7, 5, ImageFormat.RGBA8888 );
			File.WriteAllBytes( bmp, pixmap.GetBmp( 100 ) );
			AssertSame( pixmap, Pixmap.FromFile( bmp ) );

			var jpg = Path.Combine( folder, "test.jpg" );
			pixmap.Clear( Color.Red );
			Assert.IsTrue( pixmap.SaveJpg( jpg ) );
			var color = Pixmap.FromFile( jpg ).GetPixel( 3, 3 );
			Assert.IsTrue( color.r > 0.98f && color.g < 0.02f, $"{color}" );

			var svg = Path.Combine( folder, "test.svg" );
			File.WriteAllText( svg, "<svg xmlns='http://www.w3.org/2000/svg' width='12' height='8'><rect width='6' height='8' fill='#ff0000'/></svg>" );
			var vector = Pixmap.FromFile( svg );
			Assert.AreEqual( new Vector2( 12, 8 ), vector.Size );
			Assert.AreEqual( Red, vector.GetPixel( 2, 4 ).ToColor32() );
			Assert.AreEqual( 0, vector.GetPixel( 9, 4 ).a );

			Assert.IsFalse( pixmap.SavePng( Path.Combine( folder, "missing", "test.png" ) ) );
			File.WriteAllText( png, "not an image" );
			Assert.AreEqual( Vector2.Zero, Pixmap.FromFile( png ).Size );
		}
		finally
		{
			Directory.Delete( folder, recursive: true );
		}
	}

	static void AssertSame( Pixmap expected, Pixmap actual )
	{
		Assert.AreEqual( expected.Size, actual.Size );
		for ( int y = 0; y < expected.Height; y++ )
			for ( int x = 0; x < expected.Width; x++ )
				Assert.AreEqual( expected.GetPixel( x, y ).ToColor32(), actual.GetPixel( x, y ).ToColor32(), $"{x},{y}" );
	}

	[TestMethod]
	public void FindsToolImages()
	{
		ToolImages.AddFolder( FindToolImages() );
		var bare = Pixmap.FromFile( "cursors/eyedropper_centered.png" );
		var prefixed = Pixmap.FromFile( "toolimages:cursors/eyedropper_centered.png" );
		Assert.IsTrue( bare.HasAlpha );
		AssertSame( bare, prefixed );

		Assert.IsNotNull( Pixmap.FromFile( "animgraph_editor/appicon.ico" ) );
		Assert.AreEqual( Vector2.Zero, Pixmap.FromFile( "toolimages:nothing/here.png" ).Resize( 16, 16 ).Size );
		Assert.AreEqual( Vector2.Zero, Pixmap.FromFile( "C:/nothing/here.png" ).Size );
	}

	/// <summary>
	/// A project's own images, such as its thumbnail, are found in its folder and not outside it.
	/// </summary>
	[TestMethod]
	public void FindsProjectImages()
	{
		var folder = FindToolImages();
		ToolImages.FindProjectFolder = ident => ident == "local.game" ? Path.Combine( folder, "cursors" ) : null;

		try
		{
			var image = Pixmap.FromFile( "project:local.game/eyedropper_centered.png" );
			AssertSame( Pixmap.FromFile( Path.Combine( folder, "cursors", "eyedropper_centered.png" ) ), image );
			Assert.AreNotEqual( Vector2.Zero, image.Size );

			Assert.AreEqual( Vector2.Zero, Pixmap.FromFile( "project:local.game/nothing.png" ).Size );
			Assert.AreEqual( Vector2.Zero, Pixmap.FromFile( "project:local.other/eyedropper_centered.png" ).Size );
			Assert.AreEqual( Vector2.Zero, Pixmap.FromFile( "project:local.game/../cursors/eyedropper_centered.png" ).Size );
		}
		finally
		{
			ToolImages.FindProjectFolder = null;
		}
	}

	/// <summary>
	/// Every image the tools ship loads.
	/// </summary>
	[TestMethod]
	public void LoadsEveryToolImage()
	{
		var files = Directory.EnumerateFiles( FindToolImages(), "*", SearchOption.AllDirectories )
			.Where( x => Path.GetExtension( x ).ToLowerInvariant() is ".png" or ".tga" or ".ico" or ".svg" or ".jpg" or ".bmp" ).ToArray();
		var failed = files.AsParallel().Where( x => Pixmap.FromFile( x ) is not { Width: > 0 } ).ToArray();
		Assert.IsTrue( files.Length > 500 );
		Assert.AreEqual( 0, failed.Length, string.Join( "\n", failed ) );
	}

	[TestMethod]
	public void ResizingCoversTheSize()
	{
		var pixmap = new Pixmap( 40, 20 );
		pixmap.UpdateFromPixels( Pattern( 40, 20 ), 40, 20, ImageFormat.RGBA8888 );
		Assert.AreEqual( new Vector2( 20, 10 ), pixmap.Resize( 10, 10 ).Size );
		Assert.AreEqual( new Vector2( 80, 40 ), pixmap.Resize( 80, 10 ).Size );
		Assert.AreEqual( Vector2.Zero, pixmap.Resize( 0, 10 ).Size );

		var same = pixmap.Resize( 40, 20 );
		AssertSame( pixmap, same );
		same.Clear( Color.Red );
		Assert.AreNotEqual( Red, pixmap.GetPixel( 1, 1 ).ToColor32(), "The copy has its own pixels." );
	}

	[TestMethod]
	[DataRow( 2, 1 )]
	[DataRow( -2, -1 )]
	[DataRow( 0, 3 )]
	[DataRow( -1, 2 )]
	[DataRow( 20, 0 )]
	public void ScrollingMovesPixelsInsideTheArea( int x, int y )
	{
		var before = new Pixmap( 9, 8 );
		before.UpdateFromPixels( Pattern( 9, 8 ), 9, 8, ImageFormat.RGBA8888 );
		var after = before.Resize( 9, 8 );
		var area = new Rect( 1, 1, 7, 6 );
		after.Scroll( x, y, area );

		for ( int py = 0; py < 8; py++ )
		{
			for ( int px = 0; px < 9; px++ )
			{
				bool moved = Inside( px, py ) && Inside( px - x, py - y );
				var expected = moved ? before.GetPixel( px - x, py - y ) : before.GetPixel( px, py );
				Assert.AreEqual( expected.ToColor32(), after.GetPixel( px, py ).ToColor32(), $"{px},{py}" );
			}
		}

		static bool Inside( int x, int y ) => x is >= 1 and < 8 && y is >= 1 and < 7;
	}
}
