using Sandbox.UI;
using Sandbox.MovieMaker;

namespace Editor.AnimGraph;

internal sealed class ClipEventRuler : TimelineCanvas
{
	private readonly ClipEventLanes _lanes;
	private readonly bool _top;
	private bool _scrubbing;
	private bool _panning;
	private Vector2 _lastMouse;

	public ClipEventRuler( ClipEventLanes lanes, bool top )
	{
		_lanes = lanes;
		_top = top;
		Style.Height = ClipEventLayout.RulerHeight;
		Style.FlexShrink = 0;
		Style.Cursor = "pointer";
		Tooltip = "Drag to scrub. Ctrl+wheel to zoom, Shift+wheel to pan, Alt+wheel to step frames.";
	}

	protected override void RenderTimeline( Painter painter )
	{
		var layout = _lanes.Geometry;
		var header = _lanes.HeaderWidth;
		painter.Stroke = default;
		painter.Fill = GraphColors.Background;
		painter.Rect( LocalRect );
		painter.Fill = ClipEventLayout.RangeBackground;
		painter.Rect( new Rect( header + layout.VisibleLeft, 0, layout.VisibleRight - layout.VisibleLeft, Height ) );

		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.02f ), 1 );
		foreach ( var frame in layout.RulerFrames( true ) )
		{
			var x = header + MathF.Round( layout.FrameToX( frame ) ) + 0.5f;
			if ( x < header ) continue;
			painter.Line( new Vector2( x, _top ? 16 : 0 ), new Vector2( x, _top ? Height : Height - 16 ) );
		}
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.02f ), 2 );
		foreach ( var frame in layout.RulerFrames() )
		{
			var x = header + MathF.Round( layout.FrameToX( frame ) ) + 0.5f;
			if ( x < header ) continue;
			painter.Line( new Vector2( x, _top ? 8 : 0 ), new Vector2( x, _top ? Height : Height - 8 ) );
		}

		painter.Stroke = default;
		painter.Fill = GraphColors.Surface;
		painter.Rect( new Rect( header, _top ? Height - 2 : 0, Width - header, 2 ) );
		painter.Rect( new Rect( header - 2, 0, 2, Height ) );
		var playhead = header + layout.FrameToX( _lanes.Playhead * layout.LastFrame );
		var alpha = 1f - Math.Clamp( _lanes.PlayheadChanged * 4f - 3f, 0f, 1f );
		painter.TextStyle = new() { FontSize = 11, Color = GraphColors.Green.WithAlpha( 0.65f ) };
		foreach ( var frame in layout.RulerFrames() )
		{
			var x = header + layout.FrameToX( frame );
			if ( x < header || x + (_top ? 64 : 38) > Width ) continue;
			if ( alpha > 0 && MathF.Abs( x - playhead ) < 12 ) continue;
			var text = _top ? MovieTime.FromSeconds( frame / layout.FrameRate ).ToString() : $"{frame:0000}";
			painter.Text( text, new Rect( x + 6, _top ? 1 : 9, 95, 14 ) );
		}

		if ( playhead < header || playhead > header + _lanes.LaneWidth )
			return;

		var tip = _top ? Height : 0;
		var direction = _top ? -1 : 1;
		painter.Fill = GraphColors.Yellow;
		painter.Polygon( [new Vector2( playhead, tip ), new Vector2( playhead + 4, tip + direction * 4 ),
			new Vector2( playhead + 4, tip + direction * 12 ), new Vector2( playhead - 4, tip + direction * 12 ),
			new Vector2( playhead - 4, tip + direction * 4 )] );

		if ( alpha <= 0f )
			return;

		var currentFrame = _lanes.Playhead * layout.LastFrame;
		var label = _top
			? MovieTime.FromSeconds( currentFrame / layout.FrameRate ).ToString()
			: MathF.Round( currentFrame ).ToString( "0000" );
		var size = painter.MeasureText( label );
		var width = size.x + 16f;
		var left = playhead + 8f + width <= Width ? playhead + 8f : playhead - 8f - width;
		var rect = new Rect( Math.Max( header, left ), _top ? 2f : Height - 22f, width, 20f );
		painter.Fill = GraphColors.Background.WithAlpha( alpha );
		painter.Rect( rect, 3f );
		painter.Fill = default;
		painter.TextStyle = new() { FontSize = 11, Color = GraphColors.Yellow.WithAlpha( alpha ), Alignment = TextFlag.Center };
		painter.Text( label, rect );
	}

	public override void OnMouseWheel( Vector2 delta ) => _lanes.OnMouseWheel( delta );
	public override void OnButtonTyped( ButtonEvent e ) => _lanes.HandleKey( e );

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( Pointer.x < _lanes.HeaderWidth )
			return;
		Focus();
		_lastMouse = Pointer;
		_panning = e.Button == "mousemiddle";
		_scrubbing = e.Button == "mouseleft" || e.Button == "mouseright";
		if ( _scrubbing )
			Scrub( e );
		else if ( _panning )
			e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( _panning )
		{
			_lanes.Pan( Pointer.x - _lastMouse.x );
			e.StopPropagation();
		}
		else if ( _scrubbing )
		{
			Scrub( e );
		}
		_lastMouse = Pointer;
	}

	protected override void OnMouseUp( MousePanelEvent e ) => _scrubbing = _panning = false;

	public override void Tick()
	{
		base.Tick();
		if ( !_scrubbing )
			return;
		var x = _lastMouse.x - _lanes.HeaderWidth;
		var edge = x.Clamp( 0, _lanes.LaneWidth );
		if ( x == edge )
			return;
		if ( x > edge && _lanes.Geometry.XToFrame( edge ) >= _lanes.Geometry.LastFrame )
			return;
		_lanes.Pan( (edge - x) * 5 * RealTime.Delta );
		_lanes.ScrubAt( edge );
	}

	private void Scrub( MousePanelEvent e )
	{
		_lanes.ScrubAt( (Pointer.x - _lanes.HeaderWidth).Clamp( 0, _lanes.LaneWidth ) );
		e.StopPropagation();
	}
}
