using System;
using System.Collections.Generic;
using System.IO;
using Sandbox.UI;
using SkiaSharp;
using Topten.RichTextKit;

namespace EngineTests;

[TestClass]
public class TextEffectsTests
{
	[DataTestMethod]
	[DataRow( 0f )]
	[DataRow( 4f )]
	public void ShadowIsOneTranslatedCopyOfTheGlyphs( float blur )
	{
		var original = BuildShadow( 0, 0, blur );
		var translated = BuildShadow( 12, 7, blur );
		Assert.IsTrue( original.Length > 0 );
		Assert.AreEqual( original.Length, translated.Length );
		for ( int i = 0; i < original.Length; i++ )
		{
			Assert.AreEqual( original[i].Rect + new Vector4( 12, 7, 0, 0 ), translated[i].Rect );
			Assert.AreEqual( original[i].Flags, translated[i].Flags );
			Assert.AreEqual( original[i].Color, translated[i].Color );
		}
	}

	/// <summary>
	/// font-smooth: never thresholds each pixel's coverage, so a glyph's pen has to sit on a whole pixel or every copy of
	/// a letter comes out a different shape and the gaps between letters vary (issue #1764).
	/// </summary>
	[TestMethod]
	public void AliasedGlyphPensSitOnWholePixels()
	{
		var smooth = BuildGlyphs( "Illlillil", false );
		var aliased = BuildGlyphs( "Illlillil", true );

		Assert.IsTrue( smooth.Length > 4 );
		Assert.AreEqual( smooth.Length, aliased.Length );
		Assert.IsTrue( smooth.Any( g => g.BackgroundRect.x != MathF.Floor( g.BackgroundRect.x ) ), "the layout should place some glyphs between pixels" );
		Assert.IsTrue( MathF.Abs( aliased[0].BackgroundRect.x - smooth[0].BackgroundRect.x ) <= 0.5f, "the run starts on the nearest pixel" );

		for ( int i = 0; i < aliased.Length; i++ )
		{
			var pen = new Vector2( aliased[i].BackgroundRect.x, aliased[i].BackgroundRect.y );
			Assert.AreEqual( MathF.Floor( pen.x ), pen.x, $"glyph {i} x" );
			Assert.AreEqual( MathF.Floor( pen.y ), pen.y, $"glyph {i} y" );
			Assert.AreEqual( smooth[i].Flags, aliased[i].Flags );
			Assert.IsTrue( MathF.Abs( pen.x - smooth[i].BackgroundRect.x ) <= 0.5f, $"glyph {i} x {pen.x} is the nearest pixel to {smooth[i].BackgroundRect.x}" );
			Assert.IsTrue( MathF.Abs( pen.y - smooth[i].BackgroundRect.y ) <= 0.5f, $"glyph {i} y {pen.y} is the nearest pixel to {smooth[i].BackgroundRect.y}" );
		}
	}

	/// <summary>
	/// The wrapping, alignment, following runs, decorations and caret all use the unrounded layout, so the whole-pixel pens
	/// of font-smooth: never must not drift from it along a run. Rounding every advance instead of every pen adds about
	/// 0.4px per space at 13px Arial, and a sentence ends pixels past where it was measured.
	/// </summary>
	[TestMethod]
	public void AliasedGlyphPensDoNotDriftFromTheLayout()
	{
		const string text = "i i i i i i i i i i i i i i i i i i i i i i i i";
		var smooth = BuildGlyphs( text, false );
		var aliased = BuildGlyphs( text, true );

		Assert.AreEqual( 24, smooth.Length );
		Assert.AreEqual( smooth.Length, aliased.Length );
		Assert.IsTrue( smooth.Any( g => g.BackgroundRect.x != MathF.Floor( g.BackgroundRect.x ) ), "the layout should place some glyphs between pixels" );

		for ( int i = 0; i < aliased.Length; i++ )
		{
			float x = aliased[i].BackgroundRect.x;
			Assert.AreEqual( MathF.Floor( x ), x, $"glyph {i} x" );
			Assert.IsTrue( MathF.Abs( x - smooth[i].BackgroundRect.x ) <= 0.5f, $"glyph {i} drawn at {x} drifted from its layout pen {smooth[i].BackgroundRect.x}" );
		}
	}

	/// <summary>
	/// With font-smooth: never a skip-ink underline has to break around the descenders where the aliased glyphs are drawn,
	/// not where the unrounded layout put them, or it cuts through them where the whole-pixel pens differ from the layout.
	/// </summary>
	[TestMethod]
	public void AliasedUnderlineGapsFollowTheDrawnGlyphs()
	{
		const string text = "a g g g g g g g g a";
		var smooth = BuildText( text, false, 20, UnderlineStyle.Gapped ).Where( x => x.Mode == 4 ).ToArray();
		var built = BuildText( text, true, 20, UnderlineStyle.Gapped );
		var aliased = built.Where( x => x.Mode == 4 ).ToArray();
		var lines = built.Where( x => x.Mode == 5 ).ToArray();

		Assert.AreEqual( 10, aliased.Length );
		Assert.AreEqual( smooth.Length, aliased.Length );

		var pens = aliased.Select( g => g.BackgroundRect.x ).ToArray();
		for ( int i = 0; i < pens.Length; i++ )
			Assert.AreEqual( MathF.Floor( pens[i] ), pens[i], $"glyph {i} x" );

		Assert.IsTrue( Enumerable.Range( 1, pens.Length - 1 ).Any( i => MathF.Abs( (pens[i] - pens[0]) - (smooth[i].BackgroundRect.x - smooth[0].BackgroundRect.x) ) > 0.25f ),
			"the whole-pixel pens should sit at different offsets from the layout along the run" );

		// Every break in the underline, relative to the pen of the glyph it goes around
		var gaps = pens.Select( _ => new List<Vector2>() ).ToArray();
		for ( int k = 1; k < lines.Length; k++ )
		{
			float start = lines[k - 1].BackgroundRect.y;
			float end = lines[k].BackgroundRect.x;
			Assert.IsTrue( end > start, $"break {k}" );

			int j = Array.FindLastIndex( pens, p => p <= (start + end) / 2 );
			Assert.IsTrue( j >= 0, $"break {k} is under a glyph" );
			gaps[j].Add( new Vector2( start - pens[j], end - pens[j] ) );
		}

		Assert.AreEqual( 0, gaps[0].Count, "no break under the first a" );
		Assert.AreEqual( 0, gaps[^1].Count, "no break under the last a" );
		Assert.IsTrue( gaps[1].Count > 0, "the underline should break under the g descender" );

		for ( int j = 2; j < gaps.Length - 1; j++ )
		{
			Assert.AreEqual( gaps[1].Count, gaps[j].Count, $"breaks under g {j}" );
			for ( int s = 0; s < gaps[j].Count; s++ )
			{
				Assert.IsTrue( MathF.Abs( gaps[j][s].x - gaps[1][s].x ) < 0.01f && MathF.Abs( gaps[j][s].y - gaps[1][s].y ) < 0.01f,
					$"break {s} under g {j} at {gaps[j][s]} should sit where it does under the first g, {gaps[1][s]}" );
			}
		}
	}

	static GPUBoxInstance[] BuildGlyphs( string text, bool aliased )
	{
		return BuildText( text, aliased, 13, UnderlineStyle.None ).Where( x => x.Mode == 4 ).ToArray();
	}

	/// <summary>
	/// Every platform lays this out with the shipped Roboto. Asking for Arial gets another font where it isn't installed,
	/// and whether an underline touches a letter depends on the font's metrics.
	/// </summary>
	sealed class ShippedFont : FontMapper
	{
		public static readonly ShippedFont Instance = new();

		readonly SKTypeface _roboto = SKTypeface.FromFile( Path.Combine( Environment.CurrentDirectory, "core", "fonts", "Roboto-Regular.ttf" ) );

		public override SKTypeface TypefaceFromStyle( IStyle style, bool ignoreFontVariants ) => _roboto;
	}

	static GPUBoxInstance[] BuildText( string text, bool aliased, float fontSize, UnderlineStyle underline )
	{
		var block = new Topten.RichTextKit.TextBlock { FontMapper = ShippedFont.Instance };
		try
		{
			block.AddText( text, new Style { FontFamily = "Roboto", FontSize = fontSize, TextColor = SKColors.White, Underline = underline } );
			var options = GpuFontText.Options.Default;
			options.Aliased = aliased;
			var instances = new List<GPUBoxInstance>();
			GpuFontText.Build( block, new Vector2( 40, 30 ), options, instances );
			return instances.ToArray();
		}
		finally { block.Clear(); }
	}

	static GPUBoxInstance[] BuildShadow( float x, float y, float blur )
	{
		var block = new Topten.RichTextKit.TextBlock { FontMapper = FontManager.Instance };
		try
		{
			var style = new Style { FontFamily = "Arial", FontSize = 32, TextColor = SKColors.Transparent };
			style.AddEffect( TextEffect.DropShadow( SKColors.White, x, y, blur ) );
			block.AddText( "Hi", style );
			var glyphs = new List<GPUBoxInstance>();
			GpuFontText.Build( block, new Vector2( 40, 30 ), GpuFontText.Options.Default, glyphs );
			return glyphs.Where( x => x.Color.a > 0 ).ToArray();
		}
		finally { block.Clear(); }
	}
}
