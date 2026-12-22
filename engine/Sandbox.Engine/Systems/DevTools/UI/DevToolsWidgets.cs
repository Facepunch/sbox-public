using Sandbox.UI;

namespace Sandbox.Diagnostics;

/// <summary>
/// One of the <see cref="DebugOverlay"/> drawers, hosted in a panel. The drawers lay themselves out from a position and say
/// how far down they got, so the panel takes that as its height for the next frame.
/// </summary>
internal sealed class DevToolsOverlayView : Panel
{
	internal delegate void DrawOverlay( Painter painter, ref Vector2 position );

	readonly DrawOverlay _draw;
	float _height = 40f;

	public DevToolsOverlayView( DrawOverlay draw )
	{
		_draw = draw;
		AddClass( "overlay-view" );
		Style.Height = _height;
	}

	public override void OnDraw( Painter painter )
	{
		var pos = Vector2.Zero;

		// The drawers lay out unscaled and the painter scale covers their text, so text mustn't take ScaleToScreen again
		var context = painter.RecordingContext;
		var textScale = context.ScaleToScreen;
		context.ScaleToScreen = 1;

		try
		{
			using var state = painter.Scope();
			painter.Scale( ScaleToScreen );
			_draw( painter, ref pos );
		}
		finally
		{
			context.ScaleToScreen = textScale;
		}

		var height = MathF.Max( pos.y, 20f );
		if ( MathF.Abs( height - _height ) > 0.5f )
		{
			_height = height;
			Style.Height = _height;
		}
	}
}
