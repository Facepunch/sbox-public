using Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox.UI;
using System;
using System.IO;
using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace DesktopTests;

/// <summary>
/// Measuring and eliding text with the editor's <see cref="Paint"/>, outside a paint pass and without a GPU.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EditorTextTests
{
	static LocalFileSystem fonts;

	[ClassInitialize]
	public static void LoadFonts( TestContext context )
	{
		var root = new DirectoryInfo( AppContext.BaseDirectory );
		while ( root is not null && !Directory.Exists( Path.Combine( root.FullName, "game", "core", "fonts" ) ) ) root = root.Parent;
		Assert.IsNotNull( root, "Run from the repository, for its fonts." );
		fonts = new LocalFileSystem( Path.Combine( root.FullName, "game", "core" ), makereadonly: true );
	}

	[ClassCleanup]
	public static void DropFonts()
	{
		FontManager.Instance.Clear( true );
		fonts.Dispose();
	}

	[TestInitialize]
	public void Initialize()
	{
		ThreadSafe.MarkMainThread();
		if ( !FontManager.Instance.FontFamilies.Contains( "Inter" ) ) FontManager.Instance.LoadAll( fonts, isMenu: true );
		Paint.SetDefaultFont();
	}

	[TestMethod]
	public void SizesFollowTheFont()
	{
		var normal = Paint.MeasureText( "Hello there" );
		Assert.IsTrue( normal.x > 30 && normal.y > 8, $"{normal}" );

		Paint.SetDefaultFont( 22, sizeInPixels: true );
		var twice = Paint.MeasureText( "Hello there" );
		Assert.AreEqual( normal.x * 2, twice.x, 3, "8 points are 11 pixels." );

		Paint.SetDefaultFont( 8, 700 );
		Assert.IsTrue( Paint.MeasureText( "Hello there" ).x > normal.x, "Bold is wider." );
		Assert.AreEqual( Vector2.Zero, Paint.MeasureText( "" ) );
		Assert.AreEqual( Vector2.Zero, Paint.MeasureText( null ) );
	}

	/// <summary>
	/// Heights the Qt editor measured, which its layouts were made for.
	/// </summary>
	[TestMethod]
	[DataRow( "Inter", new[] { 9, 11, 14, 15, 16, 19, 19, 24, 28, 34 } )]
	[DataRow( "Roboto", new[] { 0, 0, 13, 14, 15, 18, 19, 24, 0, 34 } )]
	[DataRow( "Poppins", new[] { 0, 0, 19, 22, 23, 26, 28, 36, 0, 50 } )]
	[DataRow( "Roboto Mono", new[] { 0, 0, 15, 16, 18, 20, 21, 26, 0, 37 } )]
	[DataRow( "Material Symbols Outlined", new[] { 0, 0, 13, 14, 15, 18, 20, 24, 0, 34 } )]
	public void LinesAreAsHighAsInQt( string font, int[] heights )
	{
		int[] sizes = [7, 9, 11, 12, 13, 15, 16, 20, 23, 28];
		for ( int i = 0; i < sizes.Length; i++ )
		{
			if ( font != "Inter" && sizes[i] is 7 or 9 or 23 ) continue;
			Paint.SetFont( font, sizes[i], sizeInPixels: true );
			Assert.AreEqual( heights[i], Paint.MeasureText( "X" ).y, $"{font} {sizes[i]}" );
			Assert.AreEqual( heights[i] * 2, Paint.MeasureText( "X\nX" ).y, $"{font} {sizes[i]}, two lines" );
		}
	}

	/// <summary>
	/// Widths the Qt editor measured in large text, where its rounding of each letter hardly shows.
	/// </summary>
	[TestMethod]
	[DataRow( 200, 2307 )]
	[DataRow( 300, 2383 )]
	[DataRow( 400, 2433 )]
	[DataRow( 450, 2482 )]
	[DataRow( 500, 2482 )]
	[DataRow( 600, 2531 )]
	[DataRow( 700, 2634 )]
	[DataRow( 800, 2634 )]
	public void WeightsAreTheOnesQtDrew( int weight, int width )
	{
		Paint.SetDefaultFont( 200, weight, sizeInPixels: true );
		Assert.AreEqual( width, Paint.MeasureText( "HamburgefonstivWWWW" ).x, 15 );
	}

	[TestMethod]
	public void SizesAreWholePointsOrPixels()
	{
		Paint.SetDefaultFont( 9 );
		var points = Paint.MeasureText( "Hello there" );
		Paint.SetDefaultFont( 12, sizeInPixels: true );
		Assert.AreEqual( points, Paint.MeasureText( "Hello there" ), "9 points are 12 pixels." );
		Paint.SetDefaultFont( 9.9f );
		Assert.AreEqual( points, Paint.MeasureText( "Hello there" ), "Fractions are dropped." );
		Paint.SetFont( null, 9 );
		Assert.AreEqual( points, Paint.MeasureText( "Hello there" ), "No font is the default one." );
	}

	[TestMethod]
	[DataRow( TextFlag.LeftTop, 0f, 0f )]
	[DataRow( TextFlag.Center, 0.5f, 0.5f )]
	[DataRow( TextFlag.RightBottom, 1f, 1f )]
	[DataRow( TextFlag.LeftCenter, 0f, 0.5f )]
	[DataRow( TextFlag.None, 0f, 0f )]
	public void RectanglesFollowTheFlags( TextFlag flags, float x, float y )
	{
		var area = new Rect( 10, 20, 300, 100 );
		var size = Paint.MeasureText( "Hello" );
		var rect = Paint.MeasureText( area, "Hello", flags );
		Assert.AreEqual( size, rect.Size );
		Assert.AreEqual( 10 + (300 - size.x) * x, rect.Left, 0.001f );
		Assert.AreEqual( 20 + (100 - size.y) * y, rect.Top, 0.001f );
		Assert.AreEqual( new Rect( 10, 20, 0, 0 ), Paint.MeasureText( area, "", flags ) );
	}

	[TestMethod]
	public void LinesBreakOnlyWhenAsked()
	{
		const string text = "one two three four five six";
		var narrow = new Rect( 0, 0, 60, 500 );
		var line = Paint.MeasureText( text );

		Assert.AreEqual( line, Paint.MeasureText( narrow, text, TextFlag.LeftTop ).Size );
		var wrapped = Paint.MeasureText( narrow, text, TextFlag.LeftTop | TextFlag.WordWrap );
		Assert.IsTrue( wrapped.Width <= 60 && wrapped.Height >= line.y * 2 - 2, $"{wrapped}" );

		var two = Paint.MeasureText( narrow, "one\ntwo", TextFlag.LeftTop );
		Assert.AreEqual( line.y * 2, two.Height, 2 );
		Assert.AreEqual( line.y, Paint.MeasureText( narrow, "one\ntwo", TextFlag.LeftTop | TextFlag.SingleLine ).Height );
	}

	[TestMethod]
	public void ElidesWhereAsked()
	{
		const string text = "materials/dev/reflectivity_30.vmat";
		var full = Paint.MeasureText( text ).x;

		Assert.AreSame( text, Paint.GetElidedText( text, full ), "Text fits in its own width." );
		Assert.AreSame( text, Paint.GetElidedText( text, 10, ElideMode.None ) );
		Assert.AreEqual( "", Paint.GetElidedText( text, 2 ), "There's no room for the ellipsis." );

		var right = Paint.GetElidedText( text, 100 );
		Assert.IsTrue( right.EndsWith( '\u2026' ) && text.StartsWith( right[..^1] ), right );
		var left = Paint.GetElidedText( text, 100, ElideMode.Left );
		Assert.IsTrue( left.StartsWith( '\u2026' ) && text.EndsWith( left[1..] ), left );
		var middle = Paint.GetElidedText( text, 100, ElideMode.Middle );
		var parts = middle.Split( '\u2026' );
		Assert.IsTrue( parts.Length == 2 && text.StartsWith( parts[0] ) && text.EndsWith( parts[1] ), middle );
		Assert.IsTrue( parts[0].Length - parts[1].Length is 0 or 1, middle );

		foreach ( var elided in new[] { right, left, middle } )
		{
			var width = Paint.MeasureText( elided ).x;
			Assert.IsTrue( width <= 100 && width > 85, $"{elided} is {width} wide" );
		}
	}

	[TestMethod]
	public void EliderKeepsCharactersWhole()
	{
		// A surrogate pair, and a letter with a combining accent
		const string text = "\U0001F600\U0001F600\U0001F600e\u0301e\u0301e\u0301e\u0301e\u0301";
		for ( int width = 10; width < 120; width++ )
		{
			var elided = Paint.GetElidedText( text, width );
			if ( elided.Length < 2 ) continue;
			var kept = elided.TrimEnd( '\u2026' );
			Assert.IsFalse( char.IsHighSurrogate( kept[^1] ), $"Split at {width}" );
			Assert.IsFalse( kept[^1] == 'e', $"Split at {width}" );
		}
	}

	[TestMethod]
	public void FontsDroppedWhileTextIsCached()
	{
		var size = Paint.MeasureText( "Hello there" );
		FontManager.Instance.Clear( true );
		Paint.MeasureText( "Hello there" );
		FontManager.Instance.LoadAll( fonts, isMenu: true );
		Assert.AreEqual( size, Paint.MeasureText( "Hello there" ) );
	}

	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void MeasuringAgainDoesNotAllocate()
	{
		Allocations.AssertSettles( "Measuring text", () =>
		{
			for ( int i = 0; i < 10; i++ )
			{
				Paint.SetDefaultFont( 8, 600 );
				Paint.MeasureText( new Rect( 0, 0, 50 + i, 100 ), "Hello there", TextFlag.LeftTop );
				Paint.GetElidedText( "materials/dev/reflectivity_30.vmat", 100 + i, ElideMode.Middle );
			}
		} );
	}
}
