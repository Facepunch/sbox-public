using Editor;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox.Engine;
using Sandbox.Rendering;
using System;
using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace DesktopTests;

/// <summary>
/// Pixels drawn by the editor's <see cref="Paint"/> into a <see cref="Pixmap"/>.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EditorPaintTests : DrawingTestBase
{
	static readonly Color32 Black = Color.Black.ToColor32();
	static readonly Color32 White = Color.White.ToColor32();
	static readonly Color32 Red = Color.Red.ToColor32();
	static readonly Color32 Blue = Color.Blue.ToColor32();

	[TestCleanup]
	public void DisposeRetired() => EngineLoop.EndFrame();

	static Pixmap Draw( int width, int height, Action draw )
	{
		var pixmap = new Pixmap( width, height );
		pixmap.Clear( Color.Black );
		using ( Paint.ToPixmap( pixmap ) ) draw();
		return pixmap;
	}

	static Color32 At( Pixmap pixmap, int x, int y ) => pixmap.GetPixel( x, y ).ToColor32();

	/// <summary>
	/// Every pixel is the colour the area it's in should be: '#' is drawn, '.' isn't.
	/// </summary>
	static void AssertPixels( Pixmap pixmap, Color32 drawn, params string[] rows )
	{
		var actual = Enumerable.Range( 0, pixmap.Height ).Select( y => string.Concat( Enumerable.Range( 0, pixmap.Width )
			.Select( x => At( pixmap, x, y ) == drawn ? '#' : At( pixmap, x, y ) == Black ? '.' : '?' ) ) );
		Assert.AreEqual( string.Join( "\n", rows ), string.Join( "\n", actual ) );
	}

	[TestMethod]
	public void FillsCoverWholePixels()
	{
		AssertPixels( Draw( 6, 5, () =>
		{
			Paint.SetBrushAndPen( Color.White );
			Paint.DrawRect( new Rect( 1.4f, 0.6f, 3, 3 ) );
		} ), White, "......", ".###..", ".###..", ".###..", "......" );
	}

	[TestMethod]
	public void ThinOutlinesGoOnePixelPastTheFill()
	{
		AssertPixels( Draw( 6, 6, () =>
		{
			Paint.SetPen( Color.White );
			Paint.DrawRect( new Rect( 1, 1, 3, 3 ) );
		} ), White, "......", ".####.", ".#..#.", ".#..#.", ".####.", "......" );
	}

	[TestMethod]
	public void ThickOutlinesStraddleTheEdge()
	{
		AssertPixels( Draw( 8, 8, () =>
		{
			Paint.SetPen( Color.White, 2.9f );
			Paint.DrawRect( new Rect( 2, 2, 4, 4 ) );
		} ), White, "........", ".######.", ".######.", ".##..##.", ".##..##.", ".######.", ".######.", "........" );
	}

	[TestMethod]
	public void LinesIncludeBothEnds()
	{
		AssertPixels( Draw( 6, 4, () =>
		{
			Paint.SetPen( Color.White );
			Paint.DrawLine( new Vector2( 1, 1 ), new Vector2( 4, 1 ) );
			Paint.DrawPoints( [new Vector2( 0, 3 ), new Vector2( 5, 3 )] );
		} ), White, "......", ".####.", "......", "#....#" );
	}

	[TestMethod]
	public void AntialiasedLinesStraddleTheirCoordinates()
	{
		var pixmap = Draw( 8, 6, () =>
		{
			Paint.Antialiasing = true;
			Paint.SetPen( Color.White, 1 );
			Paint.DrawLine( new Vector2( 1, 2 ), new Vector2( 7, 2 ) );
		} );
		Assert.AreEqual( 128, At( pixmap, 4, 1 ).r, 3 );
		Assert.AreEqual( 128, At( pixmap, 4, 2 ).r, 3 );
		Assert.AreEqual( Black, At( pixmap, 4, 3 ) );
	}

	[TestMethod]
	public void SeeThroughOutlinesShowTheFillUnderThem()
	{
		var pixmap = Draw( 20, 20, () =>
		{
			Paint.SetBrushAndPen( Color.Red, Color.Blue.WithAlpha( 0.5f ), 4 );
			Paint.DrawRect( new Rect( 5, 5, 10, 10 ) );
		} );
		Assert.AreEqual( new Color32( 0, 0, 128, 255 ), At( pixmap, 4, 10 ), "Outside the edge it's over the background." );
		Assert.AreEqual( new Color32( 128, 0, 128, 255 ), At( pixmap, 6, 10 ), "Inside it's over the fill." );
		Assert.AreEqual( Red, At( pixmap, 10, 10 ) );
	}

	[TestMethod]
	public void PenWidthStaysOnePixelWhenScaled()
	{
		AssertPixels( Draw( 8, 8, () =>
		{
			Paint.Scale( 2, 2 );
			Paint.SetPen( Color.White );
			Paint.DrawRect( new Rect( 1, 1, 2, 2 ) );
		} ), White, "........", "........", "..#####.", "..#...#.", "..#...#.", "..#...#.", "..#####.", "........" );
	}

	[TestMethod]
	public void TransparentPenAndBrushDrawNothing()
	{
		var pixmap = Draw( 8, 8, () =>
		{
			Paint.SetBrush( Color.Red );
			Paint.SetBrush( Color.Transparent );
			Paint.SetPen( Color.White );
			Paint.SetPen( Color.Transparent );
			Paint.DrawRect( new Rect( 1, 1, 6, 6 ) );
			Paint.DrawLine( new Vector2( 0, 0 ), new Vector2( 8, 8 ) );
			Assert.AreEqual( new Rect( 0, 0, 0, 0 ), Paint.DrawText( new Rect( 0, 0, 8, 8 ), "Hello" ) );
		} );
		for ( int i = 0; i < 64; i++ ) Assert.AreEqual( Black, At( pixmap, i % 8, i / 8 ) );
	}

	[TestMethod]
	public void EllipsesAndCorners()
	{
		var pixmap = Draw( 60, 30, () =>
		{
			Paint.Antialiasing = true;
			Paint.SetBrushAndPen( Color.White );
			Paint.DrawCircle( new Rect( 0, 0, 30, 20 ) );
			Paint.DrawRect( new Rect( 30, 0, 30, 10 ), 8 );
		} );
		Assert.AreEqual( White, At( pixmap, 15, 1 ) );
		Assert.AreEqual( White, At( pixmap, 1, 10 ) );
		Assert.AreEqual( Black, At( pixmap, 3, 2 ) );
		Assert.AreEqual( Black, At( pixmap, 15, 21 ) );
		Assert.AreEqual( Black, At( pixmap, 30, 0 ), "The corner is cut." );
		Assert.AreEqual( White, At( pixmap, 38, 0 ), "Its width is the radius asked for." );
		Assert.IsTrue( At( pixmap, 34, 0 ).r < 200, "Its height is limited by the rectangle, not its width." );
	}

	[TestMethod]
	public void ArcsAndPiesAreCenteredClockwiseFromNorth()
	{
		var pixmap = Draw( 80, 40, () =>
		{
			Paint.Antialiasing = true;
			Paint.SetPen( Color.White, 4 );
			Paint.DrawArc( new Vector2( 20, 20 ), 15, 90, 90 );
			Paint.SetBrushAndPen( Color.Red );
			Paint.DrawPie( new Vector2( 60, 20 ), new Vector2( 18, 10 ), 0, 90 );
		} );
		Assert.AreEqual( White, At( pixmap, 35, 20 ), "The arc is on the right." );
		Assert.AreEqual( Black, At( pixmap, 20, 5 ) );
		Assert.AreEqual( Black, At( pixmap, 5, 20 ) );
		Assert.AreEqual( Red, At( pixmap, 60, 13 ), "The pie points up." );
		Assert.AreEqual( Black, At( pixmap, 60, 8 ) );
		Assert.AreEqual( Black, At( pixmap, 60, 24 ) );
		Assert.AreEqual( Black, At( pixmap, 74, 20 ) );
	}

	[TestMethod]
	public void GradientsUseDrawingCoordinates()
	{
		var pixmap = Draw( 100, 60, () =>
		{
			Paint.ClearPen();
			Paint.SetBrushLinear( new Vector2( 20, 0 ), new Vector2( 80, 0 ), Color.Black, Color.White );
			Paint.DrawRect( new Rect( 0, 0, 100, 10 ) );
			Paint.DrawRect( new Rect( 40, 10, 20, 10 ) );
			Paint.SetBrushRadial( new Vector2( 50, 40 ), 20, 0.5f, Color.Red, 1, Color.Blue );
			Paint.DrawRect( new Rect( 20, 20, 60, 40 ) );
		} );
		Assert.AreEqual( Black, At( pixmap, 10, 5 ) );
		Assert.AreEqual( White, At( pixmap, 90, 5 ) );
		Assert.AreEqual( 128, At( pixmap, 50, 5 ).r, 4 );
		Assert.AreEqual( At( pixmap, 45, 5 ).r, At( pixmap, 45, 15 ).r, 1, "A smaller shape shows the same part of the gradient." );
		Assert.AreEqual( Red, At( pixmap, 55, 40 ) );
		Assert.AreEqual( Blue, At( pixmap, 25, 40 ) );
		Assert.AreEqual( 115, At( pixmap, 64, 40 ).b, 3 );
	}

	[TestMethod]
	public void ImageBrushesTileFromTheOrigin()
	{
		var tile = new Pixmap( 2, 2 );
		tile.UpdateFromPixels( [255, 0, 0, 255, 0, 0, 255, 255, 0, 0, 255, 255, 255, 0, 0, 255], 2, 2, ImageFormat.RGBA8888 );
		var pixmap = Draw( 9, 9, () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( tile );
			Paint.DrawRect( new Rect( 0, 0, 9, 4 ) );
			Paint.DrawRect( new Rect( 1, 4, 8, 2 ) );
			Paint.Translate( new Vector2( 1, 6 ) );
			Paint.DrawRect( new Rect( 0, 0, 8, 3 ) );
		} );
		for ( int y = 0; y < 9; y++ )
			for ( int x = y >= 4 ? 1 : 0; x < 9; x++ )
				Assert.AreEqual( ((x + y) & 1) == (y >= 6 ? 1 : 0) ? Red : Blue, At( pixmap, x, y ), $"{x},{y}" );
	}

	[TestMethod]
	public void ImagesStretchWithoutBlendingUnlessAsked()
	{
		var image = new Pixmap( 2, 1 );
		image.UpdateFromPixels( [255, 0, 0, 255, 0, 0, 255, 255], 2, 1, ImageFormat.RGBA8888 );
		var pixmap = Draw( 20, 24, () =>
		{
			Paint.Draw( new Rect( 0, 0, 20, 8 ), image );
			Paint.BilinearFiltering = true;
			Paint.Draw( new Rect( 0, 8, 20, 8 ), image );
			Paint.Draw( new Rect( 0, 16, 20, 8 ), image, 0.5f, 4 );
		} );
		Assert.AreEqual( Red, At( pixmap, 9, 4 ) );
		Assert.AreEqual( Blue, At( pixmap, 10, 4 ) );
		Assert.IsTrue( At( pixmap, 10, 12 ).r > 50 && At( pixmap, 10, 12 ).b > 50 );
		Assert.AreEqual( Black, At( pixmap, 0, 16 ), "The corner is cut." );
		Assert.AreEqual( 128, At( pixmap, 2, 20 ).r, 2 );
	}

	[TestMethod]
	public void TransformsNestAndReset()
	{
		var pixmap = Draw( 40, 40, () =>
		{
			Paint.SetBrushAndPen( Color.White );
			Paint.Translate( new Vector2( 10, 0 ) );
			Paint.Scale( 2, 2 );
			Paint.DrawRect( new Rect( 0, 0, 4, 4 ) );
			Paint.ResetTransform();
			Paint.Rotate( 90, new Vector2( 20, 20 ) );
			Paint.SetBrush( Color.Red );
			Paint.DrawRect( new Rect( 20, 0, 20, 5 ) );
		} );
		Assert.AreEqual( White, At( pixmap, 17, 7 ) );
		Assert.AreEqual( Black, At( pixmap, 18, 8 ) );
		Assert.AreEqual( Red, At( pixmap, 37, 30 ), "The top right goes to the bottom right." );
		Assert.AreEqual( Black, At( pixmap, 37, 10 ) );
	}

	[TestMethod]
	public void DashesStartOnThePixelLinesDo()
	{
		var pixmap = Draw( 20, 10, () =>
		{
			foreach ( var (y, style) in new[] { (0, PenStyle.Solid), (1, PenStyle.Dash), (2, PenStyle.Dot), (3, PenStyle.DashDot) } )
			{
				Paint.SetPen( Color.White, 1, style );
				Paint.DrawLine( new Vector2( 1, y ), new Vector2( 18, y ) );
			}
			Paint.SetPen( Color.White, 2, PenStyle.Dash );
			Paint.DrawLine( new Vector2( 2, 5 ), new Vector2( 18, 5 ) );
			Paint.SetPen( Color.White, 1, PenStyle.Dash );
			Paint.DrawLine( new Vector2( 1, 8 ), new Vector2( 1, 9 ) );
		} );
		AssertPixels( pixmap, White,
			".##################.",
			".####..####..####...",
			".#..#..#..#..#..#...",
			".####..#..####..#...",
			".##########..######.",
			".##########..######.",
			"....................",
			"....................",
			".#..................",
			".#.................." );
	}

	[TestMethod]
	public void MultiplyKeepsToTheShapeAndItsAlpha()
	{
		var pixmap = Draw( 12, 10, () =>
		{
			Paint.SetBrushAndPen( new Color( 0.8f, 0.8f, 0.8f ) );
			Paint.DrawRect( new Rect( 0, 0, 12, 10 ) );
			Paint.RenderMode = RenderMode.Multiply;
			Paint.SetBrush( Color.Black.WithAlpha( 0.5f ) );
			Paint.DrawRect( new Rect( 2, 2, 4, 4 ) );
			Paint.RenderMode = RenderMode.Normal;
			Paint.SetBrush( Color.White );
			Paint.DrawRect( new Rect( 8, 2, 2, 2 ) );
		} );
		Assert.AreEqual( new Color32( 204, 204, 204, 255 ), At( pixmap, 1, 3 ) );
		Assert.AreEqual( new Color32( 204, 204, 204, 255 ), At( pixmap, 6, 6 ) );
		Assert.AreEqual( 102, At( pixmap, 3, 3 ).r, 1 );
		Assert.AreEqual( 255, At( pixmap, 3, 3 ).a );
		Assert.AreEqual( White, At( pixmap, 8, 2 ), "It's switched off again." );
	}

	[TestMethod]
	public void MultiplyDarkensAndPlusAdds()
	{
		var pixmap = Draw( 20, 10, () =>
		{
			Paint.SetBrushAndPen( new Color( 0.5f, 0.5f, 0.5f ) );
			Paint.DrawRect( new Rect( 0, 0, 20, 10 ) );
			Paint.SetBrush( new Color( 0.5f, 0, 0 ) );
			Paint.RenderMode = RenderMode.Multiply;
			Paint.DrawRect( new Rect( 0, 0, 10, 10 ) );
			Paint.RenderMode = RenderMode.Plus;
			Paint.DrawRect( new Rect( 10, 0, 10, 10 ) );
		} );
		Assert.AreEqual( 64, At( pixmap, 5, 5 ).r, 2 );
		Assert.AreEqual( 0, At( pixmap, 5, 5 ).g, 1 );
		Assert.AreEqual( 255, At( pixmap, 15, 5 ).r, 2 );
		Assert.AreEqual( 128, At( pixmap, 15, 5 ).g, 2 );
	}

	[TestMethod]
	public void TextStaysInTheRectangle()
	{
		LoadFonts();
		var pixmap = Draw( 200, 40, () =>
		{
			Paint.SetPen( Color.White );
			Paint.SetDefaultFont( 12 );
			var measured = Paint.MeasureText( new Rect( 0, 0, 100, 40 ), "Hello there", TextFlag.Center );
			Assert.AreEqual( measured, Paint.DrawText( new Rect( 0, 0, 100, 40 ), "Hello there", TextFlag.Center ) );
			Paint.DrawText( new Rect( 120, 0, 30, 40 ), "Much too long to fit", TextFlag.LeftCenter );
		} );
		int Lit( int left, int right ) => Enumerable.Range( left, right - left ).Sum( x => Enumerable.Range( 0, 40 ).Count( y => At( pixmap, x, y ).r > 100 ) );
		Assert.IsTrue( Lit( 0, 100 ) > 100 );
		Assert.AreEqual( 0, Lit( 100, 120 ) );
		Assert.IsTrue( Lit( 120, 150 ) > 30 );
		Assert.AreEqual( 0, Lit( 150, 200 ), "Text is cut off at the rectangle." );
	}

	[TestMethod]
	public void IconsKeepTheFont()
	{
		LoadFonts();
		var pixmap = Draw( 40, 40, () =>
		{
			Paint.SetPen( Color.White );
			Paint.SetDefaultFont( 11, 600, italic: true, sizeInPixels: true );
			var size = Paint.MeasureText( "Hello" );
			var rect = Paint.DrawIcon( new Rect( 0, 0, 40, 40 ), "HOME", 32 );
			Assert.AreEqual( 32, rect.Width, 1, "The name is one icon, not letters." );
			Assert.AreEqual( size, Paint.MeasureText( "Hello" ) );
		} );
		Assert.IsTrue( Enumerable.Range( 0, 1600 ).Count( i => At( pixmap, i % 40, i / 40 ) == White ) > 100 );
	}

	[TestMethod]
	public void ScopesPutEverythingBack()
	{
		using var target = Texture.CreateRenderTarget().WithSize( 64, 64 ).Create();
		using ( var painter = Painter.Begin( target ) )
		{
			painter.Clear( Color.Black );
			using ( Paint.Begin( painter, new Rect( 0, 0, 20, 20 ), StateFlag.Enabled | StateFlag.MouseOver, 2, Color.White ) )
			{
				Assert.AreEqual( new Rect( 0, 0, 20, 20 ), Paint.LocalRect );
				Assert.IsTrue( Paint.HasEnabled && Paint.HasMouseOver && !Paint.HasPressed && !Paint.HasSelected && !Paint.HasFocus );
				Paint.SetPen( Color.Red, 3, PenStyle.Dash );
				Paint.SetBrush( Color.Blue );
				Paint.Translate( 5 );

				var pixmap = new Pixmap( 8, 8 );
				using ( Paint.ToPixmap( pixmap ) )
				{
					Assert.AreEqual( new Rect( 0, 0, 8, 8 ), Paint.LocalRect );
					Assert.AreEqual( Color.Black, Paint.Pen );
					Paint.SetBrushAndPen( Color.White );
					Paint.DrawRect( new Rect( 0, 0, 4, 8 ) );
				}
				Assert.AreEqual( White, At( pixmap, 1, 1 ) );
				Assert.AreEqual( 0, At( pixmap, 5, 5 ).a );

				using ( Paint.BeginItem( new Rect( 0, 0, 5, 5 ), StateFlag.Selected ) )
				{
					Assert.IsTrue( Paint.HasSelected && !Paint.HasEnabled );
					Paint.ClearPen();
					Paint.Translate( 100 );
				}

				Assert.AreEqual( Color.Red, Paint.Pen );
				Assert.AreEqual( 3, Paint.PenSize );
				Assert.AreEqual( PenStyle.Dash, Paint.PenStyle );
				Assert.IsTrue( Paint.HasEnabled && !Paint.HasSelected );
				Paint.ClearPen();
				Paint.DrawRect( new Rect( 0, 0, 100, 100 ) );
			}

			Assert.AreEqual( Matrix.Identity, painter.Transform );
			painter.Fill = Color.Red;
			painter.Rect( new Rect( 60, 60, 4, 4 ) );
		}
		var pixels = target.GetPixels();
		Assert.AreEqual( Black, pixels[9 * 64 + 9] );
		Assert.AreEqual( Blue, pixels[10 * 64 + 10], "Two pixels to a unit." );
		Assert.AreEqual( Blue, pixels[39 * 64 + 39] );
		Assert.AreEqual( Black, pixels[40 * 64 + 20], "Nothing is drawn outside the widget." );
		Assert.AreEqual( Red, pixels[62 * 64 + 62] );
		Assert.ThrowsException<InvalidOperationException>( () => Paint.DrawRect( new Rect( 0, 0, 1, 1 ) ) );
	}

	[TestMethod]
	public void PaintingKeepsWhatWasThere()
	{
		var pixmap = new Pixmap( 4, 1 );
		pixmap.UpdateFromPixels( [255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 0, 0, 0, 0, 255, 255], 4, 1, ImageFormat.RGBA8888 );
		for ( int i = 0; i < 3; i++ )
		{
			using ( Paint.ToPixmap( pixmap ) )
			{
				Paint.SetBrushAndPen( Color.White );
				Paint.DrawRect( new Rect( 3, 0, 1, 1 ) );
			}
		}
		Assert.AreEqual( Red, At( pixmap, 0, 0 ) );
		Assert.AreEqual( new Color32( 0, 255, 0, 128 ), At( pixmap, 1, 0 ) );
		Assert.AreEqual( 0, At( pixmap, 2, 0 ).a );
		Assert.AreEqual( White, At( pixmap, 3, 0 ) );

		pixmap.Clear( Color.Red.WithAlpha( 0.5f ) );
		using ( Paint.ToPixmap( pixmap ) ) { }
		Assert.AreEqual( 255, At( pixmap, 0, 0 ).r, 2 );
		Assert.AreEqual( 128, At( pixmap, 0, 0 ).a, 1 );
	}

	[TestMethod]
	public void ScrollingWhatWasPaintedMatchesScrollingPixels()
	{
		foreach ( var (x, y) in new[] { (2, 1), (-2, -1), (0, 3), (-1, 0) } )
		{
			var painted = Draw( 12, 10, () =>
			{
				Paint.SetBrushLinear( new Vector2( 0, 0 ), new Vector2( 12, 10 ), Color.Red, Color.Blue.WithAlpha( 0.4f ) );
				Paint.ClearPen();
				Paint.DrawRect( new Rect( 0, 0, 12, 10 ) );
			} );
			var pixels = painted.Resize( 12, 10 );
			using ( Paint.ToPixmap( painted ) ) { }

			painted.Scroll( x, y, new Rect( 1, 1, 10, 8 ) );
			pixels.Scroll( x, y, new Rect( 1, 1, 10, 8 ) );
			for ( int i = 0; i < 120; i++ ) Assert.AreEqual( At( pixels, i % 12, i / 12 ), At( painted, i % 12, i / 12 ), $"{x},{y}: {i % 12},{i / 12}" );
		}
	}

	[TestMethod]
	public void ChangingADrawnPixmapLeavesTheFrameAlone()
	{
		var image = new Pixmap( 4, 4 );
		image.Clear( Color.Red );
		var pixmap = Draw( 8, 4, () =>
		{
			Paint.Draw( new Rect( 0, 0, 4, 4 ), image );
			image.Clear( Color.Blue );
			Paint.Draw( new Rect( 4, 0, 4, 4 ), image );
			using ( Paint.ToPixmap( image ) )
			{
				Paint.SetBrushAndPen( Color.White );
				Paint.DrawRect( new Rect( 0, 0, 4, 4 ) );
			}
		} );
		Assert.AreEqual( Red, At( pixmap, 2, 2 ) );
		Assert.AreEqual( Blue, At( pixmap, 6, 2 ) );
		Assert.AreEqual( White, At( image, 2, 2 ) );
	}

	[TestMethod]
	public void ReplacedTexturesGoAtTheEndOfTheFrame()
	{
		var image = new Pixmap( 4, 4 );
		image.Clear( Color.Red );
		var first = image.GetTexture();
		image.Clear( Color.Blue );
		var second = image.GetTexture();
		Assert.AreNotSame( first, second );
		Assert.IsTrue( first.IsValid, "It may be in commands that haven't run." );
		EngineLoop.EndFrame();
		Assert.IsFalse( first.IsValid );

		image.Dispose();
		Assert.AreEqual( Vector2.Zero, image.Size );
		EngineLoop.EndFrame();
		Assert.IsFalse( second.IsValid );
	}

	static void DrawWidget( Pixmap image )
	{
		Paint.SetBrushAndPen( Color.Red );
		Paint.DrawRect( new Rect( 0, 0, 100, 20 ) );
		Paint.Antialiasing = true;
		Paint.SetBrushAndPen( Color.Red, Color.White, 1 );
		Paint.DrawRect( new Rect( 0, 0, 100, 20 ), 4 );
		Paint.DrawCircle( new Rect( 50, 0, 20, 20 ) );
		Paint.SetBrushLinear( 0, new Vector2( 0, 20 ), Color.Red, Color.Blue );
		Paint.DrawRect( new Rect( 0, 0, 100, 20 ), 4 );
		Paint.SetPen( Color.White );
		Paint.DrawLine( new Vector2( 0, 10 ), new Vector2( 100, 10 ) );
		Paint.DrawLine( new Vector2( 0, 10 ), new Vector2( 100, 20 ) );
		Paint.SetPen( Color.White, 1, PenStyle.Dot );
		Paint.DrawLine( new Vector2( 0, 12 ), new Vector2( 100, 12 ) );
		Paint.DrawArc( new Vector2( 50, 50 ), 10, 0, 90 );
		Paint.DrawPie( new Vector2( 50, 50 ), 10, 0, 90 );
		Paint.DrawArrow( new Vector2( 50, 50 ), new Vector2( 60, 50 ), 4 );
		Paint.SetDefaultFont( 8, 600 );
		Paint.DrawText( new Rect( 0, 0, 100, 20 ), "Hello there", TextFlag.LeftCenter );
		Paint.DrawIcon( new Rect( 0, 0, 100, 20 ), "home", 16 );
		Paint.Draw( new Rect( 80, 0, 16, 16 ), image );
		Paint.Draw( new Rect( 80, 0, 16, 16 ), image, 1, 4 );
	}

	/// <summary>
	/// A widget that repaints the same thing each frame costs no garbage, and one draw however much is in it.
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void RepaintingBatchesAndDoesNotAllocate()
	{
		LoadFonts();
		var image = new Pixmap( 16, 16 );
		image.Clear( Color.Red );
		var commands = new BorealisPaintCommandList( device );

		void Draw()
		{
			commands.Reset();
			using var painter = Painter.Begin( commands, new Rect( 0, 0, 200, 200 ) );
			for ( int i = 0; i < 4; i++ )
			{
				using ( Paint.Begin( painter, new Rect( 0, 0, 100, 60 ), StateFlag.Enabled, 1, Color.White ) ) DrawWidget( image );
			}
		}

		void Begin()
		{
			commands.Reset();
			using var painter = Painter.Begin( commands, new Rect( 0, 0, 200, 200 ) );
		}

		static long Measure( Action pass )
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			pass();
			return GC.GetAllocatedBytesForCurrentThread() - before;
		}

		// Starting to record into an emptied list has its own cost
		Allocations.AssertBytesSettle( "Painting widgets", () => Measure( Draw ) - Measure( Begin ) );

		using ( var painter = Painter.Begin( commands, new Rect( 0, 0, 200, 200 ) ) )
		{
			var before = painter.DrawCount;
			for ( int i = 0; i < 4; i++ )
			{
				using ( Paint.Begin( painter, new Rect( 0, 0, 100, 60 ), StateFlag.Enabled, 1, Color.White ) ) DrawWidget( image );
			}
			painter.Flush();
			Assert.AreEqual( before + 1, painter.DrawCount );
		}
		commands.Reset();
	}
}
