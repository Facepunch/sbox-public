using Sandbox.UI;
using System;
using System.Buffers.Binary;
using System.Globalization;

namespace Editor;

public static partial class Paint
{
	const TextFlag LayoutFlags = TextFlag.SingleLine | TextFlag.WordWrap | TextFlag.WrapAnywhere | TextFlag.Right | TextFlag.CenterHorizontally;

	readonly record struct LayoutKey( string Text, FontInfo Font, float Width, TextFlag Flags );
	readonly record struct ElideKey( string Text, FontInfo Font, int Width, ElideMode Mode );

	/// <summary>
	/// Laid out text, and where it goes relative to the area it covers.
	/// </summary>
	/// <param name="Block">The lines and glyphs.</param>
	/// <param name="Size">Area the text covers, in whole units.</param>
	/// <param name="Origin">The block's zero, from the area's top left.</param>
	/// <param name="Baseline">The first line's baseline, from the area's top left.</param>
	sealed record TextLayout( Topten.RichTextKit.TextBlock Block, Vector2 Size, Vector2 Origin, Vector2 Baseline );

	// Widgets ask for the same few strings every time they paint, and measure them before that
	static readonly RecentCache<LayoutKey, TextLayout> layouts = new( 2048 );
	static readonly RecentCache<ElideKey, string> elided = new( 2048 );
	static int fontVersion;

	/// <summary>
	/// Forget text laid out with fonts that have since been replaced or dropped.
	/// </summary>
	static void CheckFonts()
	{
		var version = FontManager.Instance.Version;
		if ( fontVersion == version ) return;

		fontVersion = version;
		layouts.Clear();
		elided.Clear();
		lineMetrics.Clear();
	}

	static TextLayout GetTextLayout( string text, in FontInfo font, float width, TextFlag flags )
	{
		CheckFonts();
		flags &= LayoutFlags;

		// Without wrapping the width makes no difference
		if ( flags.Contains( TextFlag.WordWrap ) || flags.Contains( TextFlag.WrapAnywhere ) ) width = MathF.Max( width, 0 );
		else width = -1;

		var key = new LayoutKey( text, font, width, flags );
		if ( layouts.TryGet( key, out var layout ) ) return layout;

		return layouts.Add( key, CreateTextLayout( key ) );
	}

	static TextLayout CreateTextLayout( in LayoutKey key )
	{
		var text = key.Text.Replace( '\t', ' ' );
		if ( key.Flags.Contains( TextFlag.SingleLine ) ) text = text.ReplaceLineEndings( " " );

		var block = CreateBlock( text, key.Font );
		if ( key.Width >= 0 )
		{
			block.MaxWidth = key.Width;
			if ( key.Flags.Contains( TextFlag.WrapAnywhere ) ) block.WordBreak = Topten.RichTextKit.WordBreakMode.Character;
		}

		if ( key.Flags.Contains( TextFlag.Right ) ) block.Alignment = Topten.RichTextKit.TextAlignment.Right;
		else if ( key.Flags.Contains( TextFlag.CenterHorizontally ) ) block.Alignment = Topten.RichTextKit.TextAlignment.Center;

		// Sizes are whole, so text measured with a fraction still fits once the width is cut to a whole number to elide it
		var size = new Vector2( MathF.Ceiling( block.MeasuredWidth - 0.01f ), MathF.Ceiling( block.MeasuredHeight - 0.01f ) );
		var ascent = GetLineMetrics( key.Font ).Ascent;
		var origin = new Vector2( -block.MeasuredPadding.Left, block.Lines.Count > 0 ? ascent - block.Lines[0].BaseLine : 0 );
		return new TextLayout( block, size, origin, new Vector2( 0, ascent ) );
	}

	static Topten.RichTextKit.TextBlock CreateBlock( string text, in FontInfo font )
	{
		var block = new Topten.RichTextKit.TextBlock { FontMapper = FontManager.Instance };
		block.AddText( text, CreateStyle( font ) );
		return block;
	}

	static Topten.RichTextKit.Style CreateStyle( in FontInfo font )
	{
		var style = CreateFontStyle( font );
		style.LineHeight = GetLineMetrics( font ).LineHeight;
		return style;
	}

	static Topten.RichTextKit.Style CreateFontStyle( in FontInfo font ) => new()
	{
		FontFamily = font.Name ?? Theme.DefaultFont,
		FontSize = font.Pixels,
		FontWeight = font.DrawnWeight,
		FontItalic = font.Italic
	};

	/// <param name="Ascent">Top of a line to its baseline, in whole units.</param>
	/// <param name="LineHeight">What makes lines a whole number of units high, relative to the font's own height.</param>
	readonly record struct LineMetrics( int Ascent, float LineHeight );

	static readonly Dictionary<FontInfo, LineMetrics> lineMetrics = new();

	/// <summary>
	/// Lines are as high as Windows makes them: the font's Windows ascent and descent, each rounded.
	/// </summary>
	static LineMetrics GetLineMetrics( in FontInfo font )
	{
		if ( lineMetrics.TryGetValue( font, out var metrics ) ) return metrics;

		var typeface = FontManager.Instance.TypefaceFromStyle( CreateFontStyle( font ), false );
		using var skiaFont = new SkiaSharp.SKFont( typeface, font.Pixels );
		var natural = skiaFont.Metrics;
		var ascent = -natural.Ascent;
		var descent = natural.Descent;

		const uint os2 = 0x4F532F32;
		const int winAscent = 74;
		if ( typeface.TryGetTableData( os2, out var table ) && table.Length >= winAscent + 4 )
		{
			var scale = (float)font.Pixels / typeface.UnitsPerEm;
			ascent = BinaryPrimitives.ReadUInt16BigEndian( table.AsSpan( winAscent ) ) * scale;
			descent = BinaryPrimitives.ReadUInt16BigEndian( table.AsSpan( winAscent + 2 ) ) * scale;
		}

		var wholeAscent = (int)MathF.Ceiling( ascent - 0.5f );
		var height = Math.Max( wholeAscent + (int)MathF.Floor( descent + 0.5f ), 1 );
		var naturalHeight = natural.Descent - natural.Ascent;
		metrics = new LineMetrics( wholeAscent, naturalHeight > 0 ? (height - natural.Leading) / naturalHeight : 1 );
		return lineMetrics[font] = metrics;
	}

	/// <summary>
	/// Adds required ellipses to a string if it doesn't fit within the width
	/// </summary>
	public static string GetElidedText( string text, float width, ElideMode mode = ElideMode.Right, TextFlag flags = TextFlag.Center )
	{
		ThreadSafe.AssertIsMainThread();
		if ( string.IsNullOrEmpty( text ) || mode == ElideMode.None ) return text;

		CheckFonts();
		var key = new ElideKey( text, s.Font, (int)width, mode );
		if ( elided.TryGet( key, out var result ) ) return result;

		return elided.Add( key, Elide( key ) );
	}

	const string Ellipsis = "\u2026";

	static string Elide( in ElideKey key )
	{
		var block = CreateBlock( key.Text, key.Font );
		if ( Fits( block, key.Width ) ) return key.Text;

		var style = CreateStyle( key.Font );
		if ( !Fits( Ellipsis, block, style, key.Width ) ) return string.Empty;

		// Only cut between whole characters, however many code points they take
		var starts = StringInfo.ParseCombiningCharacters( key.Text );

		// Find the most characters that fit beside the ellipsis
		int fits = 0;
		int tooMany = starts.Length;
		while ( tooMany - fits > 1 )
		{
			var middle = (fits + tooMany) / 2;
			if ( Fits( Keep( key.Text, starts, middle, key.Mode ), block, style, key.Width ) ) fits = middle;
			else tooMany = middle;
		}

		return Keep( key.Text, starts, fits, key.Mode );
	}

	static bool Fits( string text, Topten.RichTextKit.TextBlock block, Topten.RichTextKit.Style style, int width )
	{
		block.Clear();
		block.AddText( text, style );
		return Fits( block, width );
	}

	static bool Fits( Topten.RichTextKit.TextBlock block, int width ) => MathF.Ceiling( block.MeasuredWidth - 0.01f ) <= width;

	/// <summary>
	/// Keep some of a string's characters, with an ellipsis where the rest were.
	/// </summary>
	static string Keep( string text, int[] starts, int count, ElideMode mode )
	{
		var left = mode switch
		{
			ElideMode.Left => 0,
			ElideMode.Middle => (count + 1) / 2,
			_ => count
		};
		var right = count - left;

		var head = text.AsSpan( 0, left < starts.Length ? starts[left] : text.Length );
		var tail = right > 0 ? text.AsSpan( starts[^right] ) : default;
		return string.Concat( head, Ellipsis, tail );
	}

	/// <summary>
	/// Keeps what's been used lately. Holds two generations: when the newest fills up the older one goes, and anything used
	/// from it before then has moved on to the newest. Looking up what's already there doesn't allocate.
	/// </summary>
	sealed class RecentCache<TKey, TValue>( int size ) where TKey : IEquatable<TKey>
	{
		Dictionary<TKey, TValue> _newest = new( size );
		Dictionary<TKey, TValue> _older = new( size );

		public bool TryGet( in TKey key, out TValue value )
		{
			if ( _newest.TryGetValue( key, out value ) ) return true;
			if ( !_older.Remove( key, out value ) ) return false;

			Add( key, value );
			return true;
		}

		public TValue Add( in TKey key, TValue value )
		{
			if ( _newest.Count >= size )
			{
				(_newest, _older) = (_older, _newest);
				_newest.Clear();
			}

			_newest[key] = value;
			return value;
		}

		public void Clear()
		{
			_newest.Clear();
			_older.Clear();
		}
	}
}
