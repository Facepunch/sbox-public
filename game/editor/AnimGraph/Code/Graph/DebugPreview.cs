using Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class DebugPreview : Panel
{
	internal delegate void DrawPreview( Painter painter, Rect area );
	private readonly DrawPreview _draw;

	public DebugPreview( float height, DrawPreview draw, bool square = false )
	{
		_draw = draw;
		Style.FlexShrink = 0;
		Style.MaxHeight = height;
		if ( square ) Style.AspectRatio = 1;
		else Style.Height = height;
	}

	public override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		painter.Scale( ScaleToScreen );
		var area = new Rect( 0, Box.Rect.Size * ScaleFromScreen );
		painter.Clip( area );
		_draw( painter, area );
	}

	internal static void Readout( Painter painter, Rect area, Vector2 marker, string text )
	{
		if ( string.IsNullOrEmpty( text ) ) return;

		painter.TextStyle = new() { FontSize = 11 };
		var size = painter.MeasureText( text );
		var pos = new Vector2(
			MathF.Min( marker.x + 10, area.Right - size.x - 4 ),
			MathF.Min( marker.y - size.y * 0.5f, area.Bottom - size.y - 2 ) );
		var rect = new Rect( Vector2.Max( area.TopLeft + new Vector2( 4, 2 ), pos ), size );
		painter.Stroke = default;
		painter.Fill = GraphColors.Panel.WithAlpha( 0.85f );
		painter.Rect( rect.Grow( 4, 2 ), 3 );
		painter.Text( text, rect );
	}
}
