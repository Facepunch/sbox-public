using Sandbox.UI;
using Easing = Sandbox.Utility.Easing;

namespace Editor.AnimGraph;

[CustomEditor( typeof( GraphBuilder.Easing ) )]
sealed class EasingControl : BaseControl
{
	private const float PreviewSize = 152;

	public override bool IsWideMode => true;
	public override bool SupportsMultiEdit => true;

	public override void Rebuild()
	{
		DeleteChildren( true );
		Style.FlexDirection = FlexDirection.Column;
		Style.Width = PreviewSize;
		Style.MaxWidth = Length.Percent( 100 );
		AddChild( new EnumControl { Property = Property } );
		AddChild( new DebugPreview( PreviewSize, DrawCurve, square: true ) );
	}

	private void DrawCurve( Painter painter, Rect area )
	{
		if ( Property.IsMultipleDifferentValues ) return;
		var plot = area.Shrink( 12 );
		painter.Stroke = Stroke.Solid( GraphColors.Muted.WithAlpha( 0.12f ), 1 );
		for ( var i = 0; i <= 4; i++ )
		{
			var x = plot.Left + plot.Width * i / 4;
			var y = plot.Top + plot.Height * i / 4;
			painter.Line( new Vector2( x, plot.Top ), new Vector2( x, plot.Bottom ) );
			painter.Line( new Vector2( plot.Left, y ), new Vector2( plot.Right, y ) );
		}

		painter.Line( plot.BottomLeft, plot.TopRight );
		var easing = Property.GetValue<GraphBuilder.Easing>();
		painter.Stroke = Stroke.Solid( GraphColors.Blue, 2 );
		Vector2 previous = plot.BottomLeft;
		for ( int i = 1; i <= 64; ++i )
		{
			var t = i / 64f;
			var next = new Vector2( plot.Left + plot.Width * t, plot.Bottom - plot.Height * Evaluate( easing, t ) );
			painter.Line( previous, next );
			previous = next;
		}
	}

	private static float Evaluate( GraphBuilder.Easing easing, float t )
	{
		Easing.Function easeIn = easing switch
		{
			GraphBuilder.Easing.Linear or GraphBuilder.Easing.None => Easing.Linear,
			GraphBuilder.Easing.InQuad or GraphBuilder.Easing.OutQuad or GraphBuilder.Easing.InOutQuad => Easing.QuadraticIn,
			GraphBuilder.Easing.InCubic or GraphBuilder.Easing.OutCubic or GraphBuilder.Easing.InOutCubic => Easing.CubicIn,
			GraphBuilder.Easing.InQuart or GraphBuilder.Easing.OutQuart or GraphBuilder.Easing.InOutQuart => static value => value * value * value * value,
			GraphBuilder.Easing.InQuint or GraphBuilder.Easing.OutQuint or GraphBuilder.Easing.InOutQuint => static value => value * value * value * value * value,
			GraphBuilder.Easing.InSine or GraphBuilder.Easing.OutSine or GraphBuilder.Easing.InOutSine => Easing.SineEaseIn,
			// Match animationsystem2/easing.h, including its exponential offset.
			GraphBuilder.Easing.InExpo or GraphBuilder.Easing.OutExpo or GraphBuilder.Easing.InOutExpo => static value => MathF.Pow( 2, 10 * (value - 1) ) - 0.001f,
			GraphBuilder.Easing.InCirc or GraphBuilder.Easing.OutCirc or GraphBuilder.Easing.InOutCirc => static value => 1 - MathF.Sqrt( 1 - value * value ),
			_ => throw new ArgumentOutOfRangeException( nameof( easing ), easing, null )
		};

		return easing switch
		{
			GraphBuilder.Easing.OutQuad or GraphBuilder.Easing.OutCubic or GraphBuilder.Easing.OutQuart
				or GraphBuilder.Easing.OutQuint or GraphBuilder.Easing.OutSine or GraphBuilder.Easing.OutExpo
				or GraphBuilder.Easing.OutCirc => 1 - easeIn( 1 - t ),
			GraphBuilder.Easing.InOutQuad or GraphBuilder.Easing.InOutCubic or GraphBuilder.Easing.InOutQuart
				or GraphBuilder.Easing.InOutQuint or GraphBuilder.Easing.InOutSine or GraphBuilder.Easing.InOutExpo
				or GraphBuilder.Easing.InOutCirc => t < 0.5f ? easeIn( 2 * t ) * 0.5f : 1 - easeIn( 2 - 2 * t ) * 0.5f,
			_ => easeIn( t )
		};
	}
}
