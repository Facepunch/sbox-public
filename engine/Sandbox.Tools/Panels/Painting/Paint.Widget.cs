using System;

namespace Editor;

public static partial class Paint
{
	/// <summary>
	/// Paint a widget with its panel's painter. Call around OnPaint, and dispose the result after it.
	/// </summary>
	internal static IDisposable Begin( Painter painter, Widget widget )
	{
		var flags = StateFlag.None;
		if ( widget.Enabled ) flags |= StateFlag.Enabled;
		if ( widget.IsUnderMouse ) flags |= StateFlag.MouseOver;
		if ( widget.IsPressed ) flags |= StateFlag.Sunken;
		if ( widget.IsFocused ) flags |= StateFlag.HasFocus;

		return Begin( painter, widget.LocalRect, flags, widget.DpiScale, Theme.Text, widget );
	}

	/// <summary>
	/// Draw the background and border a stylesheet gives a part of a widget.
	/// </summary>
	internal static void DrawBox( in Rect rect, WidgetStyle style ) => style.DrawBox( Canvas, rect, 1 );
}
