using Sandbox.UI;
using System;

namespace Editor;

public static partial class Paint
{
	/// <summary>
	/// A font as it was asked for.
	/// </summary>
	readonly record struct FontInfo( string Name, float Size, int Weight, bool Italic, bool SizeInPixels )
	{
		public static FontInfo Default => new( null, 8, 400, false, false );

		/// <summary>
		/// Height of the font in drawing units, always whole. There are 96 pixels to 72 points.
		/// </summary>
		public int Pixels => Math.Max( SizeInPixels ? (int)Size : (int)MathF.Round( (int)Size * 96.0f / 72.0f ), 1 );

		/// <summary>
		/// The weight that's drawn, which is heavier than the one asked for. Qt read weights this way, and the editor was
		/// designed around how that looks: its normal text is really medium.
		/// </summary>
		public int DrawnWeight => Weight switch
		{
			< 225 => 200,
			< 375 => 400,
			< 440 => 500,
			< 530 => 600,
			< 620 => 700,
			< 680 => 800,
			_ => 900
		};
	}

	/// <summary>
	/// Set the font of text.
	/// </summary>
	/// <param name="name">Font family. Null is the editor's font.</param>
	/// <param name="size">Size in points, or in pixels. Fractions are dropped.</param>
	/// <param name="weight">400 is normal, 600 is bold, 700 is black.</param>
	/// <param name="italic">Use the italic face.</param>
	/// <param name="sizeInPixels">Whether the size is in pixels rather than points.</param>
	public static void SetFont( string name, float size = 8, int weight = 400, bool italic = false, bool sizeInPixels = false )
	{
		ThreadSafe.AssertIsMainThread();
		s.Font = new FontInfo( name, size, weight, italic, sizeInPixels );
	}

	/// <summary>
	/// Set the font of text to the editor's font.
	/// </summary>
	public static void SetDefaultFont( float size = 8, int weight = 400, bool italic = false, bool sizeInPixels = false )
	{
		SetFont( Theme.DefaultFont, size, weight, italic, sizeInPixels );
	}

	/// <summary>
	/// Set the font of text to the one headings are in.
	/// </summary>
	public static void SetHeadingFont( float size = 15, int weight = 400, bool italic = false, bool sizeInPixels = false )
	{
		SetFont( Theme.HeadingFont, size, weight, italic, sizeInPixels );
	}

	/// <summary>
	/// Set the pen and font style from a style
	/// </summary>
	public static void SetFont( in Styles style )
	{
		SetBrushAndPen( Color.Transparent, style.FontColor ?? Color.White );
		SetFont( style.FontFamily ?? Theme.DefaultFont, style.FontSize?.GetPixels( 0 ) ?? 8, style.FontWeight ?? 400 );
	}

	/// <summary>
	/// Draw text from its top left.
	/// </summary>
	/// <returns>The area the text covers.</returns>
	public static Rect DrawText( in Vector2 position, string text )
	{
		return DrawText( new Rect( position ) { Width = 1000, Height = 1000 }, text, TextFlag.Left | TextFlag.Top );
	}

	/// <summary>
	/// Draw text aligned in a rectangle, in the pen's colour. Text that doesn't fit is cut off at the rectangle, unless
	/// <see cref="TextFlag.DontClip"/> is set.
	/// </summary>
	/// <returns>The area the text covers, or nothing if there was no text or pen to draw.</returns>
	public static Rect DrawText( in Rect position, string text, TextFlag flags = TextFlag.Center )
	{
		var painter = Canvas;
		if ( string.IsNullOrEmpty( text ) || !HasPen ) return default;

		var layout = GetTextLayout( text, s.Font, position.Width, flags );
		var rect = PlaceText( position, layout.Size, flags );

		var clip = _context.State.ClipIndex;
		if ( !flags.Contains( TextFlag.DontClip ) && Overflows( position, rect ) ) painter.Clip( Snap( position ) );

		// Lines start on whole pixels, or their stems blur
		var origin = Snap( new Rect( rect.Position + layout.Baseline, 0 ) ).Position - layout.Baseline;
		painter.TextLayout( layout.Block, origin + layout.Origin, s.Pen, s.TextAliased );
		_context.State.ClipIndex = clip;
		return rect;
	}

	static bool Overflows( in Rect area, in Rect text )
	{
		const float tolerance = 0.01f;
		return text.Left < area.Left - tolerance || text.Top < area.Top - tolerance
			|| text.Right > area.Right + tolerance || text.Bottom > area.Bottom + tolerance;
	}

	/// <summary>
	/// The area <see cref="DrawText(in Rect, string, TextFlag)"/> would cover. Works outside a paint pass too.
	/// </summary>
	public static Rect MeasureText( in Rect position, string text, TextFlag flags = TextFlag.Center )
	{
		ThreadSafe.AssertIsMainThread();
		if ( string.IsNullOrEmpty( text ) ) return new Rect( position.Position, 0 );

		return PlaceText( position, GetTextLayout( text, s.Font, position.Width, flags ).Size, flags );
	}

	/// <summary>
	/// The size of text in the current font. Works outside a paint pass too.
	/// </summary>
	public static Vector2 MeasureText( string text )
	{
		return MeasureText( new Rect( 0, 4096 ), text, TextFlag.LeftTop ).Size;
	}

	/// <summary>
	/// Draw text over a box that fits it.
	/// </summary>
	/// <returns>The area the text covers, without the padding.</returns>
	public static Rect DrawTextBox( Rect position, string text, Color textColor, Margin padding, float borderRadius, TextFlag flag )
	{
		// invalid
		if ( position.Left >= position.Right )
			return position;

		var textRect = MeasureText( position, text, flag );

		DrawRect( textRect.Grow( padding ), borderRadius );

		SetPen( textColor );
		DrawText( position, text, flag );

		return textRect;
	}

	static Rect PlaceText( in Rect area, Vector2 size, TextFlag flags )
	{
		var position = area.Position;
		if ( flags.Contains( TextFlag.Right ) ) position.x += area.Width - size.x;
		else if ( flags.Contains( TextFlag.CenterHorizontally ) ) position.x += (area.Width - size.x) * 0.5f;

		if ( flags.Contains( TextFlag.Bottom ) ) position.y += area.Height - size.y;
		else if ( flags.Contains( TextFlag.CenterVertically ) ) position.y += (area.Height - size.y) * 0.5f;

		return new Rect( position, size );
	}
}
