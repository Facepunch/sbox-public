namespace Editor;

/// <summary>
/// A few words for where there's nothing to show or it's still coming.
/// </summary>
static class EmptyNote
{
	/// <summary>
	/// Paint it in the middle.
	/// </summary>
	public static void Paint( Rect rect, string text )
	{
		Editor.Paint.ClearBrush();
		Editor.Paint.SetDefaultFont();
		Editor.Paint.SetPen( Theme.TextLight );
		Editor.Paint.DrawText( rect, text, TextFlag.Center | TextFlag.SingleLine );
	}
}
