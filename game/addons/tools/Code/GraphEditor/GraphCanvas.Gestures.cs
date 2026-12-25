using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;

namespace Editor.Graphs;

public partial class GraphCanvas
{
	public event Action BackgroundDoubleClicked;
	/// <summary>Destination sockets and their first crossing in canvas coordinates. Shift reroutes, Ctrl disconnects.</summary>
	public event Action<IReadOnlyDictionary<GraphSocket, Vector2>, bool> WiresCrossed;

	private WireGesture gesture;
	private bool suppressMenu;

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button == "mouseright" )
		{
			// The panel sends right-click after mouse-up, including for a drag ending on its starting panel.
			suppressMenu = WiresCrossed != null && (e.HasCtrl || e.HasShift) && !IsEditing && !IsPanning;
			if ( suppressMenu )
			{
				Focus();
				gesture = new( MousePosition, !e.HasCtrl );
				e.StopPropagation();
				return;
			}
		}
		base.OnMouseDown( e );
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( gesture == null ) { base.OnMouseMove( e ); return; }
		gesture.Extend( this, MousePosition );
		e.StopPropagation();
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( gesture == null || e.Button != "mouseright" ) { base.OnMouseUp( e ); return; }
		e.StopPropagation();
		var finished = gesture;
		gesture = null;
		finished.Extend( this, MousePosition );
		if ( finished.Hits.Count > 0 ) WiresCrossed?.Invoke( finished.Hits, finished.Reroute );
	}

	private sealed class WireGesture( Vector2 start, bool reroute )
	{
		private readonly List<Vector2> points = [start];
		public bool Reroute => reroute;
		public Color Color => reroute ? Color.FromBytes( 94, 207, 255 ) : Color.FromBytes( 255, 105, 95 );
		public Dictionary<GraphSocket, Vector2> Hits { get; } = new();

		public void Draw( Painter painter, float scale )
		{
			painter.Stroke = Stroke.Solid( Color, 2 * scale );
			for ( int i = 1; i < points.Count; ++i ) painter.Line( points[i - 1], points[i] );
		}

		public void Extend( GraphCanvas graph, Vector2 point )
		{
			var from = points[^1];
			if ( (point - from).LengthSquared < (points.Count == 1 ? 16 : 1) ) return;
			points.Add( point );
			foreach ( var (input, output) in graph.connections )
			{
				if ( !input.Node.Selectable || !output.Node.Selectable || Hits.ContainsKey( input ) ) continue;
				if ( graph.Crossing( input, output, from, point ) is { } hit )
					Hits.Add( input, graph.ScreenToCanvas( hit ) );
			}
		}
	}

	private Vector2? Crossing( GraphSocket input, GraphSocket output, Vector2 from, Vector2 to )
	{
		var a = CanvasToScreen( output.Center );
		var b = CanvasToScreen( input.Center );
		if ( GridWires )
		{
			var route = RouteWire( input, output, output.Center, input.Center );
			var left = CanvasToScreen( new( route.FromX, route.Y ) );
			var right = CanvasToScreen( new( route.ToX, route.Y ) );
			var first = new Vector2( left.x, a.y );
			var last = new Vector2( right.x, b.y );
			return Hit( a, first ) ?? Hit( first, left ) ?? Hit( left, right ) ?? Hit( right, last ) ?? Hit( last, b );
		}

		var offset = CurveOffset( a, b );
		if ( !Rect.FromPoints( a, b ).Grow( b.x <= a.x ? offset.x + 1 : 1, 1 ).Overlaps( Rect.FromPoints( from, to ) ) ) return null;
		var previous = a;
		for ( int i = 1; i <= 24; i++ )
		{
			var next = Vector2.CubicBezier( a, b, a + offset, b - offset, i / 24f );
			if ( Hit( previous, next ) is { } hit ) return hit;
			previous = next;
		}
		return null;

		Vector2? Hit( Vector2 p, Vector2 q )
		{
			static float Cross( Vector2 x, Vector2 y ) => x.x * y.y - x.y * y.x;
			var denominator = Cross( to - from, q - p );
			if ( denominator == 0 ) return null;
			var t = Cross( p - from, q - p ) / denominator;
			var u = Cross( p - from, to - from ) / denominator;
			return t is >= 0 and <= 1 && u is >= 0 and <= 1 ? from + t * (to - from) : null;
		}
	}
}
