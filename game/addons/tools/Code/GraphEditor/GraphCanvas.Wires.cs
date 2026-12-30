using Sandbox;
using Sandbox.UI;
using System;

namespace Editor.Graphs;

/// <summary>The movable middle segment of a forward wire, or the three segments of a returning wire.</summary>
public enum WireBend { Middle, Exit, Across, Entry }

public partial class GraphCanvas
{
	private readonly WireHandle wires;
	/// <summary>Use editable right-angle connections instead of curves.</summary>
	public bool GridWires
	{
		get;
		set
		{
			if ( field == value ) return;
			wires.Clear();
			field = value;
		}
	}

	/// <summary>Commit one offset relative to a socket, or null to restore automatic routing.</summary>
	public event Action<GraphSocket, WireBend, float?> BendMoved;
	/// <summary>Show or clear contextual help for the active bend.</summary>
	public event Action<bool> BendHovered;

	// Offsets are in graph units relative to their socket. Preserve the saved
	// bend when nodes move too close together or change their left/right order.
	private const float Clearance = 12;
	private readonly record struct Route( float FromX, float ToX, float Y );
	private Route RouteWire( GraphSocket input, GraphSocket output, Vector2 start, Vector2 end )
	{
		float left = start.x + Clearance, right = end.x - Clearance;
		if ( left <= right )
		{
			var x = wires.Offset( input, WireBend.Middle ) is float saved
				? Math.Clamp( left + saved, left, right )
				: (left + right) / 2 + Stagger( input.Node.Bounds, start.y, end.y, right - left );
			return new( x, x, start.y );
		}

		// A returning wire needs room to leave and approach the cards from outside.
		var a = left + Math.Max( 0, wires.Offset( input, WireBend.Exit ) ?? 0 );
		var b = right + Math.Min( 0, wires.Offset( input, WireBend.Entry ) ?? 0 );
		var y = wires.Offset( input, WireBend.Across ) is float dy ? start.y + dy : ReturnY( output.Node.Bounds, input.Node.Bounds, start.y, end.y );
		return new( a, b, y );
	}

	// Each input gets its own turn, even when both nodes have identical socket spacing.
	// Reverse the order for upward wires so parallel connections never cross each other.
	private static float Stagger( Rect target, float startY, float endY, float gap )
	{
		var scale = Math.Min( 0.5f, gap * 0.7f / Math.Max( 1, target.Height ) );
		return (target.Center.y - endY) * scale * Math.Sign( endY - startY );
	}

	private static float ReturnY( Rect a, Rect b, float start, float end )
	{
		if ( a.Bottom <= b.Top ) return (a.Bottom + b.Top) / 2;
		if ( b.Bottom <= a.Top ) return (b.Bottom + a.Top) / 2;
		float top = Math.Min( a.Top, b.Top ) - Clearance, bottom = Math.Max( a.Bottom, b.Bottom ) + Clearance;
		return start + end < top + bottom ? top : bottom;
	}

	private void DrawGridWire( Painter painter, GraphSocket input, GraphSocket output, Vector2 start, Vector2 end, Stroke stroke )
	{
		var path = RouteWire( input, output, start, end );
		var a = CanvasToScreen( start );
		var b = CanvasToScreen( end );
		var turn = CanvasToScreen( new Vector2( path.FromX, path.Y ) );
		var first = new Vector2( turn.x, a.y );
		painter.Stroke = stroke with { Join = Stroke.LineJoin.Miter };
		if ( path.FromX == path.ToX )
		{
			var last = new Vector2( first.x, b.y );
			painter.Line( [a, first, last, b] );
			Highlight( painter, first, last, WireBend.Middle );
		}
		else
		{
			var last = CanvasToScreen( new Vector2( path.ToX, end.y ) );
			var corner = new Vector2( last.x, turn.y );
			painter.Line( [a, first, turn, corner, last, b] );
			Highlight( painter, first, turn, WireBend.Exit );
			Highlight( painter, turn, corner, WireBend.Across );
			Highlight( painter, corner, last, WireBend.Entry );
		}

		void Highlight( Painter brush, Vector2 from, Vector2 to, WireBend segment )
		{
			if ( from == to || !wires.IsTarget( input, segment ) ) return;
			brush.Stroke = Stroke.Solid( Color.White, HighlightWidth ).WithCap( Stroke.LineCap.Square );
			brush.Line( from, to );
			brush.Stroke = stroke;
		}
	}

	protected override void OnBlur( PanelEvent e )
	{
		if ( e.Target == this )
		{
			gesture = null;
			wires?.FinishDrag( true );
		}
		base.OnBlur( e );
	}

	// Keep forward controls between their endpoints, even when zoomed out.
	private static Vector2 CurveOffset( Vector2 a, Vector2 b ) =>
		new( Math.Clamp( Math.Abs( b.x - a.x ) * 0.5f, b.x > a.x ? 0 : 28, MaxCurveOffset ), 0 );

	/// <summary>Find the input of the wire under the pointer, including during a node drop.</summary>
	public GraphSocket PickWire()
	{
		if ( GridWires ) return wires.PickWire();
		var mouse = MousePosition;
		var radius = 6 * ScaleToScreen;
		var best = radius * radius;
		GraphSocket hit = null;
		foreach ( var (input, output) in connections )
		{
			if ( !input.Node.Selectable || !output.Node.Selectable ) continue;
			var a = CanvasToScreen( output.Center );
			var b = CanvasToScreen( input.Center );
			// Only returning wires can bend outside the endpoints.
			var offset = CurveOffset( a, b );
			var extra = b.x <= a.x ? offset.x : 0;
			if ( !Rect.FromPoints( a, b ).Grow( extra + radius, radius ).IsInside( mouse ) ) continue;
			if ( a.y == b.y && a.x <= b.x )
			{
				var distance = (mouse - Vector2.Clamp( mouse, a, b )).LengthSquared;
				if ( distance < best ) (hit, best) = (input, distance);
				continue;
			}
			var start = a;
			for ( int i = 1; i <= 24; i++ )
			{
				var end = Vector2.CubicBezier( a, b, a + offset, b - offset, i / 24f );
				Vector2 closest = new Line( start, end ).ClosestPoint( mouse );
				var distance = (mouse - closest).LengthSquared;
				if ( distance < best ) (hit, best) = (input, distance);
				start = end;
			}
		}
		return hit;
	}

	private sealed class WireHandle : Handle
	{
		private readonly GraphCanvas graph;
		private readonly record struct Bend( GraphSocket Input, WireBend? Segment, float Start, float Min, float Max );
		private Bend target;
		private float offset;

		public WireHandle( GraphCanvas graph )
		{
			this.graph = graph;
			LockAxisWithShift = false;
			// This handle covers the background and the overview. Keep focus on the canvas
			// so a press in empty space cannot blur it and cancel its selection.
			AcceptsFocus = false;
			Positioned = false;
			Style.Position = PositionMode.Absolute;
			Style.Left = Style.Top = Style.Right = Style.Bottom = 0;
		}

		public GraphSocket HoveredWire { get; private set; }
		public bool IsTarget( GraphSocket input, WireBend segment ) => input == target.Input && segment == target.Segment;
		public float? Offset( GraphSocket input, WireBend segment ) =>
			IsDragging && IsTarget( input, segment ) ? offset : input.GetBendOffset( segment );

		public void Clear()
		{
			FinishDrag( true );
			UpdateHover( false );
		}

		// Hit-test the same segments we draw. The grab radius stays constant through zoom.
		public GraphSocket PickWire() => Pick( includeEnds: true ).Input;

		private Bend Pick( bool includeEnds = false )
		{
			if ( !graph.GridWires ) return default;
			var mouse = graph.ScreenToCanvas( graph.MousePosition );
			var radius = graph.ScreenToCanvas( graph.MousePosition + new Vector2( 6 * ScaleToScreen, 0 ) ).x - mouse.x;
			var best = radius * radius;
			Bend hit = default;
			foreach ( var (input, output) in graph.connections )
			{
				if ( !input.Node.Selectable || !output.Node.Selectable ) continue;
				var start = output.Center;
				var end = input.Center;
				if ( end.x - start.x >= Clearance * 2 &&
					(mouse.x < start.x - radius || mouse.x > end.x + radius ||
					mouse.y < Math.Min( start.y, end.y ) - radius || mouse.y > Math.Max( start.y, end.y ) + radius) ) continue;
				var path = graph.RouteWire( input, output, start, end );
				if ( includeEnds )
				{
					var wire = new Bend( input, default, 0, 0, 0 );
					Test( start, new( path.FromX, start.y ), wire );
					Test( new( path.ToX, end.y ), end, wire );
				}
				var x = path.FromX - (start.x + Clearance);
				if ( path.FromX == path.ToX )
				{
					Test( new( path.FromX, start.y ), new( path.ToX, end.y ), new( input, WireBend.Middle, x, 0, (end.x - Clearance) - (start.x + Clearance) ) );
					continue;
				}
				var a = new Vector2( path.FromX, path.Y );
				var b = new Vector2( path.ToX, path.Y );
				Test( new( path.FromX, start.y ), a, new( input, WireBend.Exit, x, 0, float.MaxValue ) );
				Test( a, b, new( input, WireBend.Across, path.Y - start.y, float.MinValue, float.MaxValue ) );
				Test( b, new( path.ToX, end.y ), new( input, WireBend.Entry, path.ToX - (end.x - Clearance), float.MinValue, 0 ) );
			}
			return hit;

			void Test( Vector2 a, Vector2 b, Bend bend )
			{
				if ( a == b ) return;
				var closest = Vector2.Clamp( mouse, Vector2.Min( a, b ), Vector2.Max( a, b ) );
				var distance = (mouse - closest).LengthSquared;
				if ( distance >= best ) return;
				hit = bend;
				best = distance;
			}
		}

		private void UpdateHover( bool active )
		{
			var bend = active ? Pick( includeEnds: true ) : default;
			HoveredWire = active && !graph.GridWires ? graph.PickWire() : bend.Input;

			// Straight ends highlight the wire but aren't draggable bends.
			if ( bend.Segment == null ) bend = default;
			if ( target == bend ) return;
			target = bend;
			graph.BendHovered?.Invoke( bend.Input != null );
		}

		// Real cards get their own events. On the canvas, overview cards cover wires and wires cover frames.
		private NodeItem PickNode( MousePanelEvent e )
		{
			var node = graph.PickOverview();
			UpdateHover( node == null && graph.CanNavigate && !graph.IsPanning );
			// Keep Shift-drag available for box selection inside a frame.
			if ( node != null || HoveredWire != null || e.HasShift ) return node;
			return graph.PickComment();
		}

		protected override void OnMouseMove( MousePanelEvent e )
		{
			if ( !IsDragging )
			{
				var node = PickNode( e );
				Tooltip = node is { IsBackdrop: true } ? node.CommentText : node?.Title;
				Style.Cursor = target.Segment switch
				{
					WireBend.Across => "ns-resize",
					null => node == null ? "default" : "move",
					_ => "ew-resize"
				};
			}
			base.OnMouseMove( e );
		}

		protected override void OnMouseOut( MousePanelEvent e )
		{
			if ( !IsDragging ) UpdateHover( false );
		}

		protected override bool OnDragStart( MousePanelEvent e )
		{
			if ( PickNode( e ) is { } node )
			{
				graph.Focus();
				MovementAxis = Axis.Both;
				return graph.StartMove( node, this, e );
			}
			SnapIncrement = Vector2.Zero;
			// Preserve Shift-drag to extend an existing node selection across wires.
			if ( HoveredWire is { } input && (!e.HasShift || graph.Selection.Count == 0) )
			{
				graph.Focus();
				graph.SelectWire( input, e.HasShift || e.HasCtrl );
				// A grid bend can still be dragged. A plain wire must not start a box selection.
				if ( target.Input == null ) return false;
			}
			if ( target.Input == null )
			{
				graph.BeginBoxSelection( e.HasShift );
				return false;
			}
			offset = target.Start;
			MovementAxis = target.Segment == WireBend.Across ? Axis.Vertical : Axis.Horizontal;
			return true;
		}

		protected override void OnDragMove( Vector2 delta )
		{
			if ( graph.moving.Count != 0 ) { graph.MoveSelection( delta ); return; }
			offset = Math.Clamp( target.Start + (MovementAxis == Axis.Vertical ? delta.y : delta.x), target.Min, target.Max );
		}

		protected override void OnDragFinish( bool cancelled )
		{
			if ( graph.moving.Count != 0 ) { graph.EndMove( cancelled ); return; }
			if ( !cancelled && offset != target.Start && target.Segment is { } segment )
				graph.BendMoved?.Invoke( target.Input, segment, offset );
			UpdateHover( !cancelled && HasHovered );
		}

		protected override void OnDoubleClick( MousePanelEvent e )
		{
			if ( e.Button == "mouseleft" && graph.PickOverview() is { } node )
			{
				graph.Select( node );
				graph.Frame( true );
				e.StopPropagation();
				return;
			}
			if ( e.Button != "mouseleft" ) return;
			if ( Pick() is { Segment: { } segment } bend )
				graph.BendMoved?.Invoke( bend.Input, segment, null );
			else if ( graph.PickWire() == null && graph.PickComment( headingOnly: true ) == null )
				graph.BackgroundDoubleClicked?.Invoke();
			e.StopPropagation();
		}
	}
}
