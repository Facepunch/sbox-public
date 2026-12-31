using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;
using System;
using System.IO;
using System.Linq;
using Topten.RichTextKit;

namespace TextTests;

/// <summary>
/// The editor's font draws -&gt; as one arrow, where a line could otherwise break after the dash.
/// </summary>
[TestClass]
public class LigatureTests
{
	sealed class Inter : FontMapper
	{
		static readonly SKTypeface typeface = SKTypeface.FromFile( Find() );

		public override SKTypeface TypefaceFromStyle( IStyle style, bool ignoreFontVariants ) => typeface;

		static string Find()
		{
			var folder = new DirectoryInfo( AppContext.BaseDirectory );
			while ( folder is not null && !File.Exists( Path.Combine( folder.FullName, "game/core/fonts/Inter-Medium.ttf" ) ) ) folder = folder.Parent;
			return Path.Combine( folder.FullName, "game/core/fonts/Inter-Medium.ttf" );
		}
	}

	static TextBlock Block( string text )
	{
		var block = new TextBlock { FontMapper = new Inter() };
		block.AddText( text, new Style { FontFamily = "Inter", FontSize = 11 } );
		return block;
	}

	[TestMethod]
	public void ArrowIsOneGlyph()
	{
		Assert.AreEqual( 1, Block( "->" ).FontRuns.Sum( x => x.Glyphs.Length ), "or the other tests don't test anything" );
	}

	[TestMethod]
	public void LinesDontBreakInsideALigature()
	{
		var block = Block( "empty stretch cell ->" );
		var arrow = Block( "->" ).MeasuredWidth;
		block.MaxWidth = block.MeasuredWidth - 1;

		Assert.AreEqual( 2, block.Lines.Count );
		Assert.AreEqual( 19, block.Lines[1].Start );
		Assert.AreEqual( arrow, block.Lines[1].Width, 0.01f );
		Assert.AreEqual( 1, block.Lines[1].Runs.Sum( x => x.Glyphs.Length ) );
		Assert.IsTrue( block.MeasuredWidth <= block.MaxWidth );
	}

	[TestMethod]
	public void NarrowestWidthKeepsALigatureWhole()
	{
		Assert.AreEqual( Block( "a->b" ).MeasuredWidth, Block( "a->b c" ).MeasureMinContent().Width, 0.01f );
	}
}
