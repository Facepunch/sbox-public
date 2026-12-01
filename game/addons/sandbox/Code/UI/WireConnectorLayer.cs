using Sandbox.UI;

namespace Sandbox;

public sealed class WireConnectorLayer : Panel
{
	[Parameter] public IReadOnlyList<SignalsOverlay.Connector> Connectors { get; set; } = [];

	public override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		var scale = ScaleToScreen;
		var outline = Stroke.Solid( new Color( 0.025f, 0.07f, 0.1f, 0.8f ), 4f * scale );
		var blue = new Color( 0f, 0.62f, 1f );

		foreach ( var connector in Connectors )
		{
			var layout = connector.Layout;
			if ( !layout.Visible ) continue;

			var points = layout.Points;
			var length = layout.Distances[^1];
			var width = MathF.Min( 48f, length * 0.45f );
			var head = (RealTime.Now * 140f) % (length + width);
			var tail = head - width;
			var pulseStart = PointAt( layout, tail );
			var pulseEnd = PointAt( layout, head );
			Fill gradient = blue;
			if ( (pulseEnd - pulseStart).Length > 0.01f )
				gradient = Fill.LinearGradient( pulseStart, pulseEnd, [new( 0, blue ), new( 0.65f, Color.White ), new( 1, blue )] );

			painter.Stroke = outline;
			painter.LineSmooth( points );
			painter.Stroke = Stroke.Solid( gradient, 2f * scale );
			painter.LineSmooth( points );

			painter.Fill = gradient;
			painter.Stroke = Stroke.Solid( new Color( 0.025f, 0.07f, 0.1f ), scale );
			painter.Circle( points[0], 3.5f * scale );
			painter.Circle( points[^1], 3.5f * scale );
		}
	}

	private static Vector2 PointAt( SignalsOverlay.ConnectorProjection layout, float distance )
	{
		var distances = layout.Distances;
		int i = 0;
		while ( i < distances.Length - 2 && distances[i + 1] < distance ) i++;
		var t = (distance - distances[i]) / MathF.Max( 0.0001f, distances[i + 1] - distances[i] );
		return layout.Points[i] + (layout.Points[i + 1] - layout.Points[i]) * t;
	}
}
