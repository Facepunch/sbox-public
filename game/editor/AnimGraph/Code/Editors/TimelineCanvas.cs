using Sandbox.UI;

namespace Editor.AnimGraph;

internal abstract class TimelineCanvas : Panel
{
	protected Vector2 Pointer => MousePosition * ScaleFromScreen;
	protected float Width => Box.Rect.Width * ScaleFromScreen;
	protected float Height => Box.Rect.Height * ScaleFromScreen;
	protected Rect LocalRect => new( 0, 0, Width, Height );

	protected TimelineCanvas()
	{
		Style.PointerEvents = PointerEvents.All;
		AcceptsFocus = true;
	}

	public sealed override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		painter.Scale( ScaleToScreen );
		painter.Clip( LocalRect );
		painter.TextStyle = new() { FontSize = 12, Alignment = TextFlag.LeftCenter };
		RenderTimeline( painter );
	}

	protected abstract void RenderTimeline( Painter painter );
}
