using System;

namespace Editor;

/// <summary>
/// Drawing text that was laid out by whoever's drawing it, with the same fonts and line heights as the rest.
/// </summary>
public static partial class Paint
{
	static FontInfo ToFontInfo( in TextFont font ) => new( font.Family ?? Theme.DefaultFont, font.Pixels, font.Weight, font.Italic, true );

	internal static int MeasureFont( in TextFont font ) => (int)GetTextLayout( "X", ToFontInfo( font ), 0, TextFlag.LeftTop ).Size.y;

	internal static Vector2 MeasureText( string text, in TextFont font )
		=> string.IsNullOrEmpty( text ) ? default : GetTextLayout( text, ToFontInfo( font ), 0, TextFlag.LeftTop ).Size;

	internal static Topten.RichTextKit.Style CreateTextStyle( in TextFont font ) => CreateStyle( ToFontInfo( font ) );

	/// <summary>
	/// The top of a line in this font to its baseline.
	/// </summary>
	internal static int GetAscent( in TextFont font ) => GetLineMetrics( ToFontInfo( font ) ).Ascent;

	/// <summary>
	/// Draw a laid out block, with part of it selected. Null draws it in its own colours.
	/// </summary>
	internal static void DrawBlock( Topten.RichTextKit.TextBlock block, Vector2 position, float baseline, Color? color, int selectionStart, int selectionEnd, Color selectionColor )
	{
		// Lines start on whole pixels, or their stems blur
		var first = new Vector2( position.x, position.y + baseline );
		first = Snap( new Rect( first, 0 ) ).Position;
		Canvas.TextLayout( block, first - new Vector2( 0, baseline ), color, s.TextAliased, selectionStart, selectionEnd, selectionColor );
	}

	/// <summary>
	/// Draw only inside a rectangle, until <see cref="EndClip"/> is given what this returns.
	/// </summary>
	internal static int BeginClip( in Rect rect )
	{
		var painter = Canvas;
		var clip = _context.State.ClipIndex;
		painter.Clip( Snap( rect ) );
		return clip;
	}

	internal static void EndClip( int clip ) => _context.State.ClipIndex = clip;
}
