using System;

namespace Editor;

/// <summary>
/// What options look like, wherever they are.
/// </summary>
internal static class OptionPainter
{
	/// <summary>
	/// How big text is when no stylesheet says.
	/// </summary>
	const int DefaultFontSize = 11;

	/// <summary>
	/// Use a stylesheet's font for text.
	/// </summary>
	public static void SetFont( WidgetStyle style, WidgetStyle fallback = null )
	{
		// Paint draws text a step heavier than it's asked to, and stylesheets don't
		var weight = (style.FontWeight ?? fallback?.FontWeight ?? 400) switch
		{
			< 500 => 300,
			< 600 => 500,
			_ => 600
		};

		var size = style.FontSize ?? fallback?.FontSize ?? DefaultFontSize;
		Paint.SetFont( style.FontFamily ?? fallback?.FontFamily ?? Theme.DefaultFont, size, weight, sizeInPixels: true );
	}

	/// <summary>
	/// Draw an option's icon. It's brighter while the option is the one being pointed at.
	/// </summary>
	public static void DrawIcon( Option option, Rect rect, bool active )
	{
		var alpha = !option.Enabled ? 0.5f : active ? 1 : 0.8f;

		if ( option.IconImage is { } image )
		{
			Paint.Draw( rect.Contain( image.Size ), image, option.Enabled ? 1 : 0.5f );
			return;
		}

		if ( string.IsNullOrEmpty( option.Icon ) ) return;

		var isImage = option.Icon.Contains( '.' );
		Paint.SetPen( Color.White.WithAlpha( isImage && option.Enabled ? 1 : alpha ) );
		Paint.DrawIcon( rect, option.Icon, rect.Height );
	}
}
