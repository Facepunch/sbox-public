namespace Editor;

/// <summary>
/// The picture of what's being dragged, that follows the cursor. The mouse goes through it.
/// </summary>
internal sealed class DragImage : Widget
{
	const float Offset = 10;

	readonly Pixmap _image;

	public DragImage( Pixmap image ) : base( null )
	{
		_image = image;

		WindowFlags = WindowFlags.ToolTip | WindowFlags.FramelessWindowHint | WindowFlags.WindowTransparentForInput | WindowFlags.NoDropShadowWindowHint;
		ShowWithoutActivating = true;
		FixedSize = image.Size;
	}

	/// <summary>
	/// Go next to the cursor.
	/// </summary>
	public void Follow( Vector2 screenPosition )
	{
		Position = screenPosition + Offset;
		if ( !Visible ) Show();
	}

	protected override void OnPaint() => Paint.Draw( LocalRect, _image );
}
