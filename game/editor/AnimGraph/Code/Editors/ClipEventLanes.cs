using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class ClipEventLanes : TimelineCanvas
{
	public ClipDocument Document { get; private set; }
	public int FrameCount { get; private set; }
	public float Playhead
	{
		get;
		set
		{
			if ( field != value )
				PlayheadChanged = 0f;
			field = value;
		}
	}
	public RealTimeSince PlayheadChanged { get; private set; }
	public ClipDocument.Track SelectedTrack { get; set; }
	public ClipDocument.Event SelectedEvent { get; set; }
	public Action<ClipDocument.Track, ClipDocument.Event> Selected { get; set; }
	public Action Edited { get; set; }
	public Action<ClipDocument.Track, float> AddEvent { get; set; }
	public Action EditEvent { get; set; }
	public Action DeleteEvent { get; set; }
	public Action<ClipDocument.Track, int> MoveTrack { get; set; }
	public Action<ClipDocument.Track, float> ContextMenu { get; set; }
	public Action<float> Scrubbed { get; set; }
	public Action<float> Scrolled { get; set; }
	public float FrameRate { get; set; } = 30;
	public bool SnapToFrames { get; set; } = true;

	private readonly List<Lane> _lanes = [];
	private readonly ClipEventTimeline _timeline;
	public bool ReadOnly => _timeline.ReadOnly;
	private float _pixelsPerSecond = 100;
	private float _targetScale = 100;
	private float _zoomVelocity;
	private float _zoomTime;
	private float _offset = 8;
	private float _lastFitScale;
	private bool _fitted = true;
	private bool _panning;
	private bool _scrubbing;
	private Vector2 _lastMouse;
	public float HeaderWidth { get; private set; } = ClipEventLayout.HeaderWidth;
	public float LaneWidth => MathF.Max( Width - HeaderWidth, 1 );
	public ClipEventLayout Geometry => new( LaneWidth, FrameCount, FrameRate, _pixelsPerSecond, _offset );
	private float FitScale => MathF.Max( LaneWidth - 16, 1 ) * FrameRate / Geometry.LastFrame;
	private float MaxScale => MathF.Max( 1024, FitScale * Geometry.LastFrame );

	private void ClampPan()
	{
		var minimum = MathF.Min( LaneWidth - 8 - Geometry.LastFrame * Geometry.PixelsPerFrame, 8 );
		_offset = _offset.Clamp( minimum, 8 );
	}

	public void Pan( float pixels )
	{
		_offset += pixels;
		ClampPan();
	}

	public void Fit()
	{
		_fitted = true;
		_pixelsPerSecond = _targetScale = FitScale;
		_lastFitScale = FitScale;
		_zoomVelocity = 0;
		_offset = 8;
		UpdateTracks();
	}

	public void Zoom( float amount, float x )
	{
		_zoomTime = (x.Clamp( 0, LaneWidth ) - _offset) / _pixelsPerSecond;
		_targetScale = (_targetScale * MathF.Pow( 2, amount )).Clamp( FitScale, MaxScale );
		_fitted = _targetScale == FitScale;
	}

	public void RevealPlayhead()
	{
		var x = Geometry.FrameToX( Playhead * Geometry.LastFrame );
		var margin = MathF.Min( 128, LaneWidth * 0.25f );
		if ( x < margin )
			Pan( margin - x );
		else if ( x > LaneWidth - margin )
			Pan( LaneWidth - margin - x );
	}

	public override void OnMouseWheel( Vector2 delta )
	{
		if ( delta.x != 0 ) Pan( -delta.x * 60 );
		else if ( WheelModifiers.Contains( KeyboardModifiers.Ctrl ) ) Zoom( -delta.y * 0.5f, Pointer.x - HeaderWidth );
		else if ( WheelModifiers.Contains( KeyboardModifiers.Alt ) )
		{
			Scrubbed?.Invoke( (MathF.Round( Playhead * Geometry.LastFrame ) + MathF.Sign( delta.y )).Clamp( 0, Geometry.LastFrame ) / Geometry.LastFrame );
			RevealPlayhead();
		}
		else base.OnMouseWheel( delta );
	}

	public override void Tick()
	{
		base.Tick();
		if ( Document is null )
			return;
		if ( _lastFitScale != FitScale )
		{
			_lastFitScale = FitScale;
			if ( _fitted )
			{
				Fit();
				return;
			}
			_pixelsPerSecond = _pixelsPerSecond.Clamp( FitScale, MaxScale );
			_targetScale = _targetScale.Clamp( FitScale, MaxScale );
			ClampPan();
			UpdateTracks();
		}
		if ( _pixelsPerSecond == _targetScale )
			return;
		var previous = _pixelsPerSecond;
		_pixelsPerSecond = MathX.SmoothDamp( previous, _targetScale, ref _zoomVelocity, 0.3f, RealTime.Delta );
		if ( MathF.Abs( _pixelsPerSecond - _targetScale ) < 0.001f )
			_pixelsPerSecond = _targetScale;
		_offset += _zoomTime * (previous - _pixelsPerSecond);
		ClampPan();
		foreach ( var lane in _lanes )
			lane.LayoutEvents();
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( Pointer.x < HeaderWidth )
			return;
		_panning = e.Button == "mousemiddle";
		_scrubbing = e.Button == "mouseleft" || e.Button == "mouseright";
		_lastMouse = ((Box.Rect.Position + MousePosition) * ScaleFromScreen);
		Focus();
		if ( _scrubbing )
			ScrubAt( Pointer.x - HeaderWidth );
		if ( _panning || _scrubbing ) e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( _panning )
		{
			var delta = ((Box.Rect.Position + MousePosition) * ScaleFromScreen) - _lastMouse;
			Pan( delta.x );
			Scrolled?.Invoke( -delta.y );
		}
		else if ( _scrubbing )
			ScrubAt( Pointer.x - HeaderWidth );
		else
			return;
		_lastMouse = ((Box.Rect.Position + MousePosition) * ScaleFromScreen);
		e.StopPropagation();
	}

	protected override void OnMouseUp( MousePanelEvent e ) => _panning = _scrubbing = false;
	public override void OnButtonTyped( ButtonEvent e ) => HandleKey( e );

	public void ScrubAt( float x )
	{
		var frame = Geometry.XToFrame( x );
		Scrubbed?.Invoke( (SnapToFrames ? MathF.Round( frame ) : frame) / Geometry.LastFrame );
	}

	public ClipEventLanes( ClipEventTimeline timeline )
	{
		_timeline = timeline;
		Style.FlexDirection = FlexDirection.Column;
		Style.FlexShrink = 0;
		Style.FlexGrow = 1;
		Style.RowGap = 2;
	}

	public void SetClip( ClipDocument document, int frameCount, string emptyHint )
	{
		FinishDrag();
		if ( Document != document )
		{
			_fitted = true;
			_lastFitScale = 0;
		}
		Document = document;
		FrameCount = frameCount;
		if ( document != null && _lanes.Count > 0 && _lanes.Count == document.Tracks.Count )
		{
			for ( int i = 0; i < _lanes.Count; ++i ) _lanes[i].SetTrack( document.Tracks[i] );
			return;
		}

		DeleteChildren( true );
		_lanes.Clear();
		if ( document == null || document.Tracks.Count == 0 )
		{
			Add.Label( document == null ? emptyHint : "Add an event to start editing." ).Style.Margin = 12;
			return;
		}
		foreach ( var track in document.Tracks )
		{
			var row = Add.Panel();
			row.Style.Height = ClipEventLayout.LaneHeight;
			row.Style.FlexShrink = 0;
			var lane = new Lane( this, track );
			lane.Header = row.AddChild( new TrackHeader( this, lane ) );
			row.AddChild( lane );
			_lanes.Add( lane );
		}
	}

	private sealed class TrackHeader : Panel
	{
		private readonly ClipEventLanes _owner;
		private readonly Lane _lane;
		private readonly UI.IconPanel _icon, _sync;
		private readonly UI.Label _name, _count;
		private bool _resizing;
		public override bool WantsDrag => !_resizing && !_owner.ReadOnly;

		public TrackHeader( ClipEventLanes owner, Lane lane )
		{
			_owner = owner;
			_lane = lane;
			Style.Width = owner.HeaderWidth;
			Style.AlignItems = Align.Center;
			Style.FlexShrink = 0;
			Style.PointerEvents = PointerEvents.All;
			Style.ColumnGap = 4;
			Style.Padding = 4;
			_icon = Add.Icon( "" );
			_name = Add.Label( "" );
			_name.Style.FlexGrow = 1;
			_name.Style.Overflow = OverflowMode.Hidden;
			_sync = Add.Icon( "sync" );
			_count = Add.Label( "" );
			_count.Style.Opacity = 0.65f;
			Tooltip = "Drag to reorder. Right-click for track settings.";
		}

		public void Refresh( int index, bool repeated )
		{
			var track = _lane.Track;
			var label = track.EventClass == ClipEventTypes.Generic ? "Events" : $"{ClipEventTypes.Title( track.EventClass )} Events";
			_name.Text = repeated ? $"{label} {index}" : label;
			_icon.Text = ClipEventTypes.Icon( track.EventClass );
			_icon.Style.FontColor = ClipEventTypes.TrackColor( track.EventClass );
			_count.Text = track.Events.Count.ToString();
			_sync.Style.Display = track.IsSyncTrack || track.IsDisabled ? DisplayMode.Flex : DisplayMode.None;
			_sync.Text = track.IsDisabled ? "visibility_off" : "sync";
			Style.BackgroundColor = track == _owner.SelectedTrack ? GraphColors.Primary.WithAlpha( 0.25f ) : GraphColors.Panel;
			Style.Opacity = track.IsDisabled ? 0.5f : 1;
		}

		protected override void OnMouseDown( MousePanelEvent e )
		{
			_resizing = MousePosition.x * ScaleFromScreen > _owner.HeaderWidth - 6;
			e.StopPropagation();
			_owner.Focus();
			if ( _resizing ) { SetMouseCapture( true ); return; }
			_owner.Selected?.Invoke( _lane.Track, null );
			if ( e.Button == "mouseright" ) _owner.ContextMenu?.Invoke( _lane.Track, _owner.Playhead * _owner.Geometry.LastFrame );
		}

		protected override void OnMouseMove( MousePanelEvent e )
		{
			var width = MousePosition.x * ScaleFromScreen;
			Style.Cursor = _resizing || width > _owner.HeaderWidth - 6 ? "ew-resize" : "grab";
			if ( !_resizing ) return;
			_owner.HeaderWidth = width.Clamp( 120, Math.Max( 120, _owner.Width - 80 ) );
			foreach ( var lane in _owner._lanes ) lane.Header.Style.Width = _owner.HeaderWidth;
		}

		protected override void OnMouseUp( MousePanelEvent e )
		{
			_resizing = false;
			SetMouseCapture( false );
		}

		protected override void OnDragEnd( UI.DragEvent e )
		{
			for ( var i = 0; i < _owner._lanes.Count; ++i )
			{
				var target = _owner._lanes[i];
				if ( target == _lane || !target.Parent.Box.Rect.IsInside( e.ScreenPosition ) ) continue;
				_owner.MoveTrack?.Invoke( _lane.Track, i );
				return;
			}
		}
	}

	public void UpdateTracks()
	{
		foreach ( var group in _lanes.GroupBy( lane => lane.Track.EventClass ) )
		{
			int index = 0;
			foreach ( var lane in group )
			{
				lane.Header.Refresh( ++index, group.Count() > 1 );
				lane.LayoutEvents();
			}
		}
	}

	protected override void RenderTimeline( Painter painter )
	{
		painter.Stroke = default;
		painter.Fill = GraphColors.Background;
		painter.Rect( LocalRect );
		if ( Document is null )
			return;

		var layout = Geometry;
		painter.Fill = ClipEventLayout.RangeBackground;
		painter.Rect( new Rect( HeaderWidth + layout.VisibleLeft, 0, layout.VisibleRight - layout.VisibleLeft, Height ) );
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.02f ) );
		foreach ( var frame in layout.RulerFrames( true ) )
		{
			var grid = HeaderWidth + MathF.Round( layout.FrameToX( frame ) ) + 0.5f;
			if ( grid < HeaderWidth ) continue;
			painter.Line( new Vector2( grid, 0 ), new Vector2( grid, Height ) );
		}
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.02f ), 2 );
		foreach ( var frame in layout.RulerFrames() )
		{
			var grid = HeaderWidth + MathF.Round( layout.FrameToX( frame ) ) + 0.5f;
			if ( grid < HeaderWidth ) continue;
			painter.Line( new Vector2( grid, 0 ), new Vector2( grid, Height ) );
		}
		var x = HeaderWidth + MathF.Round( layout.FrameToX( Playhead * layout.LastFrame ) ) + 0.5f;
		painter.Stroke = Stroke.Solid( GraphColors.Yellow.WithAlpha( 0.5f ) );
		if ( x >= HeaderWidth )
			painter.Line( new Vector2( x, 0 ), new Vector2( x, Height ) );
		painter.Stroke = default;
		painter.Fill = GraphColors.Surface;
		painter.Rect( new Rect( HeaderWidth - 2, 0, 2, Height ) );
	}

	public void FinishDrag()
	{
		foreach ( var lane in _lanes )
			lane.FinishDrag();
	}

	public void HandleKey( ButtonEvent e )
	{
		if ( !e.HasCtrl && !e.HasAlt && e.Button == "f" )
		{
			Fit();
		}
		else if ( SelectedEvent is { } item )
		{
			if ( e.Button is "enter" )
				EditEvent?.Invoke();
			else if ( e.Button == "delete" && !ReadOnly )
				DeleteEvent?.Invoke();
			else if ( !ReadOnly && !e.HasCtrl && !e.HasAlt && e.Button is "left" or "right" )
			{
				var last = MathF.Max( FrameCount - 1, 1 );
				var offset = (e.Button == "left" ? -1 : 1) * (e.HasShift ? 10 : 1);
				var frame = (item.StartFrame + offset).Clamp( 0, MathF.Max( last - item.DurationFrames, 0 ) );
				if ( frame != item.StartFrame )
				{
					item.StartFrame = frame;
					Scrubbed?.Invoke( frame / last );
					Edited?.Invoke();
					UpdateTracks();
				}
			}
			else
				return;
		}
		else
			return;
		e.StopPropagation = true;
	}

	private sealed class Lane : TimelineCanvas
	{
		private readonly ClipEventLanes _owner;
		private ClipDocument.Track _track;
		public ClipDocument.Track Track => _track;
		public TrackHeader Header { get; set; }
		private bool ReadOnly => _owner.ReadOnly;
		private ClipDocument.Event _hover;
		private ClipDocument.Event _drag;
		private Vector2 _press;
		private float _pressFrame;
		private float _start;
		private float _end;
		private int _edge;
		private bool _moved;
		private bool _panning;
		private bool _rightScrubbing;
		private bool _rightMoved;
		private bool _leftScrubbing;
		private Vector2 _lastMouse;
		private readonly Dictionary<ClipDocument.Event, Marker> _markers = [];
		private readonly List<float> _ends = [];
		private bool _layoutDirty = true;
		private record struct Marker( string Label, float Width, float Y, bool Invalid );

		public void SetTrack( ClipDocument.Track track )
		{
			_track = track;
			_hover = null;
		}

		private ClipEventLayout Geometry => _owner.Geometry;
		public void LayoutEvents() => _layoutDirty = true;

		private void MeasureEvents( Painter painter )
		{
			_layoutDirty = false;
			_markers.Clear();
			_ends.Clear();
			var layout = Geometry;
			foreach ( var item in _track.Events.OrderBy( item => item.StartFrame ) )
			{
				var text = ClipEventTypes.Summary( item, _track.EventClass ) is { Length: > 0 } summary ? summary : "Event";
				var width = MathF.Ceiling( painter.MeasureText( text ).x ) + 1;
				var pill = layout.PillRect( item );
				var label = layout.LabelRect( item, width );
				var right = MathF.Max( pill.Right, label.Right + (label.Right > pill.Right ? 4 : 0) );
				var row = 0;
				while ( row < _ends.Count && _ends[row] > pill.Left ) ++row;
				if ( row == _ends.Count ) _ends.Add( right );
				else _ends[row] = right;
				bool invalid = ClipEventTypes.IsOutsideClip( item, layout.LastFrame ) || ClipEventTypes.Clashes( _track, item, layout.LastFrame );
				_markers[item] = new Marker( text, width, row * ClipEventLayout.LaneHeight, invalid );
			}
			Parent.Style.Height = Math.Max( _ends.Count, 1 ) * ClipEventLayout.LaneHeight;
		}

		private Rect EventRect( ClipDocument.Event item )
		{
			var marker = _markers.GetValueOrDefault( item );
			var rect = Geometry.EventRect( item, marker.Width );
			rect.Position += new Vector2( 0, marker.Y );
			return rect;
		}

		public Lane( ClipEventLanes owner, ClipDocument.Track track )
		{
			_owner = owner;
			_track = track;
			Style.FlexGrow = 1;
			Style.MinWidth = 0;
		}

		protected override void RenderTimeline( Painter painter )
		{
			if ( _layoutDirty ) MeasureEvents( painter );
			var layout = Geometry;
			painter.Stroke = default;
			painter.Fill = GraphColors.Background;
			painter.Rect( LocalRect );
			painter.Fill = ClipEventLayout.RangeBackground;
			painter.Rect( new Rect( layout.VisibleLeft, 0, layout.VisibleRight - layout.VisibleLeft, Height ) );
			if ( _owner.SelectedTrack == _track )
			{
				painter.Fill = GraphColors.Primary.WithAlpha( 0.06f );
				painter.Rect( LocalRect );
			}
			layout.DrawGrid( painter, Height );
			painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.02f ) );
			painter.Line( new Vector2( 0, Height - 0.5f ), new Vector2( Width, Height - 0.5f ) );

			foreach ( var item in _track.Events )
			{
				if ( item != _owner.SelectedEvent )
					DrawEvent( painter, layout, item );
			}
			if ( _owner.SelectedTrack == _track && _owner.SelectedEvent is { } selected )
				DrawEvent( painter, layout, selected );

			var playhead = MathF.Round( layout.FrameToX( _owner.Playhead * layout.LastFrame ) ) + 0.5f;
			painter.Stroke = Stroke.Solid( GraphColors.Yellow.WithAlpha( 0.5f ), 1 );
			painter.Line( new Vector2( playhead, 0 ), new Vector2( playhead, Height ) );
		}

		private void DrawEvent( Painter painter, ClipEventLayout layout, ClipDocument.Event item )
		{
			var pill = layout.PillRect( item );
			if ( !_markers.TryGetValue( item, out var marker ) || pill.Left > Width || pill.Right + marker.Width + 8 < 0 ) return;
			var offset = new Vector2( 0, marker.Y );
			pill.Position += offset;
			var selected = item == _owner.SelectedEvent;
			var hovered = item == _hover;
			var invalid = marker.Invalid;
			var color = invalid ? GraphColors.Red : ClipEventTypes.TrackColor( _track.EventClass );
			var alpha = _track.IsDisabled ? 0.35f : 1f;
			var start = layout.FrameToX( item.StartFrame ).Clamp( layout.Left, layout.Right );
			var end = layout.FrameToX( item.EndFrame ).Clamp( start, layout.Right );
			painter.Stroke = default;
			if ( item.DurationFrames > 0 )
			{
				painter.Fill = GraphColors.Background.LerpTo( color, selected ? 0.45f : hovered ? 0.35f : 0.22f ).WithAlpha( alpha );
				painter.Stroke = Stroke.Solid( (selected && !invalid ? Color.White : color).WithAlpha( alpha * (selected ? 0.9f : hovered ? 0.75f : 0.4f) ) );
				painter.Rect( pill, 3 );
				if ( (selected || hovered) && pill.Width >= 8 )
				{
					painter.Stroke = Stroke.Solid( Color.White.WithAlpha( alpha * 0.6f ), 2 );
					painter.Line( new Vector2( start + 2, pill.Top + 6 ), new Vector2( start + 2, pill.Bottom - 6 ) );
					painter.Line( new Vector2( end - 2, pill.Top + 6 ), new Vector2( end - 2, pill.Bottom - 6 ) );
				}
			}
			else
			{
				painter.Fill = (selected && !invalid ? Color.White : color).WithAlpha( alpha * (selected || hovered ? 1f : 0.75f) );
				painter.Polygon( [new Vector2( start, pill.Center.y - 5 ), new Vector2( start + 5, pill.Center.y ),
					new Vector2( start, pill.Center.y + 5 ), new Vector2( start - 5, pill.Center.y )] );
			}

			var textRect = layout.LabelRect( item, marker.Width );
			textRect.Position += offset;
			textRect.Width = MathF.Min( textRect.Width, MathF.Max( Width - textRect.Left, 0 ) );
			if ( textRect.Width <= 0 )
				return;
			using var scope = painter.Scope();
			painter.Clip( textRect );
			painter.TextStyle = new() { FontSize = 12, Color = Color.White.WithAlpha( alpha ), Alignment = TextFlag.LeftCenter };
			painter.Text( marker.Label, textRect );
		}

		private ClipDocument.Event HitEvent( Vector2 position ) =>
			_owner.SelectedTrack == _track && _owner.SelectedEvent is { } selected && EventRect( selected ).IsInside( position )
				? selected : _track.Events.LastOrDefault( item => EventRect( item ).IsInside( position ) );

		protected override void OnMouseDown( MousePanelEvent e )
		{
			if ( e.Button == "mousemiddle" )
			{
				_panning = true;
				_lastMouse = ((Box.Rect.Position + MousePosition) * ScaleFromScreen);
				e.StopPropagation();
				return;
			}
			if ( e.Button != "mouseleft" && e.Button != "mouseright" )
				return;
			Focus();
			e.StopPropagation();
			if ( e.Button == "mouseright" )
			{
				_rightScrubbing = true;
				_rightMoved = false;
				_press = Pointer;
				return;
			}
			var item = HitEvent( Pointer );
			_owner.Selected?.Invoke( _track, item );
			if ( item is null )
			{
				_leftScrubbing = true;
				_owner.ScrubAt( Pointer.x );
				return;
			}
			if ( ReadOnly )
				return;
			_drag = item;
			_owner._targetScale = _owner._pixelsPerSecond;
			_owner._zoomVelocity = 0;
			_press = Pointer;
			_pressFrame = (Pointer.x - Geometry.Left) / Geometry.PixelsPerFrame;
			_start = item.StartFrame;
			_end = item.EndFrame;
			_edge = HitEdge( item, Pointer.x );
			_moved = false;
		}

		private int HitEdge( ClipDocument.Event item, float x )
		{
			if ( item.DurationFrames <= 0 )
				return 0;
			if ( MathF.Abs( Geometry.FrameToX( item.EndFrame ) - x ) < 5 )
				return 1;
			return MathF.Abs( Geometry.FrameToX( item.StartFrame ) - x ) < 5 ? -1 : 0;
		}

		protected override void OnMouseMove( MousePanelEvent e )
		{
			if ( _leftScrubbing )
			{
				_owner.ScrubAt( Pointer.x );
				e.StopPropagation();
				return;
			}
			if ( _panning )
			{
				var movement = ((Box.Rect.Position + MousePosition) * ScaleFromScreen) - _lastMouse;
				_owner.Pan( movement.x );
				_owner.Scrolled?.Invoke( -movement.y );
				_lastMouse = ((Box.Rect.Position + MousePosition) * ScaleFromScreen);
				e.StopPropagation();
				return;
			}
			if ( _rightScrubbing )
			{
				_rightMoved |= MathF.Abs( Pointer.x - _press.x ) >= 3;
				if ( _rightMoved )
					_owner.ScrubAt( Pointer.x );
				e.StopPropagation();
				return;
			}
			if ( _drag is null )
			{
				_hover = HitEvent( Pointer );
				Style.Cursor = _hover is null || ReadOnly ? "default" : HitEdge( _hover, Pointer.x ) != 0 ? "ew-resize" : "pointer";
				Tooltip = _hover is null ? "Double-click to add an event" : $"{ClipEventTypes.Summary( _hover, _track.EventClass )}\nFrames {_hover.StartFrame:0.##} - {_hover.EndFrame:0.##}\nDouble-click to edit";
				return;
			}
			if ( !_moved && MathF.Abs( Pointer.x - _press.x ) < 3 )
				return;
			_moved = true;
			var layout = Geometry;
			var delta = (Pointer.x - layout.Left) / layout.PixelsPerFrame - _pressFrame;
			var frame = (_edge > 0 ? _end : _start) + delta;
			if ( _owner.SnapToFrames && !e.HasCtrl )
				frame = MathF.Round( frame );
			if ( _edge > 0 )
				_drag.DurationFrames = frame.Clamp( _start, layout.LastFrame ) - _start;
			else if ( _edge < 0 )
			{
				_drag.StartFrame = frame.Clamp( 0, _end );
				_drag.DurationFrames = _end - _drag.StartFrame;
			}
			else
				_drag.StartFrame = frame.Clamp( 0, MathF.Max( layout.LastFrame - (_end - _start), 0 ) );
			_owner.Scrubbed?.Invoke( (_edge > 0 ? _drag.EndFrame : _drag.StartFrame) / layout.LastFrame );
			e.StopPropagation();
		}

		public void FinishDrag()
		{
			var changed = _drag is not null && (_drag.StartFrame != _start || _drag.EndFrame != _end);
			_drag = null;
			_moved = false;
			if ( changed )
				_owner.Edited?.Invoke();
		}

		protected override void OnMouseUp( MousePanelEvent e )
		{
			_panning = false;
			_leftScrubbing = false;
			if ( e.Button == "mouseright" && _rightScrubbing )
			{
				_rightScrubbing = false;
				if ( !_rightMoved )
				{
					_owner.Selected?.Invoke( _track, HitEvent( Pointer ) );
					_owner.ContextMenu?.Invoke( _track, Geometry.XToFrame( Pointer.x ) );
				}
				e.StopPropagation();
				return;
			}
			FinishDrag();
		}

		protected override void OnMouseOut( MousePanelEvent e )
		{
			_hover = null;
		}

		protected override void OnDoubleClick( MousePanelEvent e )
		{
			if ( e.Button != "mouseleft" )
				return;
			FinishDrag();
			var item = HitEvent( Pointer );
			_owner.Selected?.Invoke( _track, item );
			if ( item is not null )
				_owner.EditEvent?.Invoke();
			else if ( !ReadOnly )
				_owner.AddEvent?.Invoke( _track, Geometry.XToFrame( Pointer.x ) );
			e.StopPropagation();
		}

		public override void OnButtonTyped( ButtonEvent e )
		{
			if ( e.Button == "escape" && _drag is { } item )
			{
				item.StartFrame = _start;
				item.DurationFrames = _end - _start;
				_drag = null;
				e.StopPropagation = true;
				return;
			}
			base.OnButtonTyped( e );
		}
	}
}
