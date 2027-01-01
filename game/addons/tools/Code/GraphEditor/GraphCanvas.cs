using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.Graphs;

/// <summary>
/// Panel graph surface. The host owns the data, validation and undo. Dragging edits only the
/// view until release, so cancelling a gesture never requires a compensating document edit.
/// </summary>
public partial class GraphCanvas : CanvasPanel
{
	private readonly List<NodeItem> nodes = new();
	private readonly HashSet<NodeItem> selected = new();
	private readonly HashSet<GraphSocket> selectedWires = new();
	private readonly HashSet<NodeItem> beforeBox = new();
	private readonly Dictionary<NodeItem, Vector2> moving = new();
	private readonly Dictionary<GraphSocket, GraphSocket> connections = new();
	private bool additive;
	private bool resizing;
	private Handle moveHandle;
	private Vector2? dragStart;
	private Vector2 grabOffset;
	private GraphSocket origin;
	private GraphSocket[] anchors;
	private GraphSocket hovered;
	private (Color Tint, Color? Background)? snap;

	/// <summary>Scopes view preferences to the current file. Leave null for unsaved graphs.</summary>
	public virtual string DocumentPath => null;

	public IReadOnlyCollection<NodeItem> Selection => selected;
	/// <summary>Selected connections, identified by their input sockets.</summary>
	public IReadOnlyCollection<GraphSocket> SelectedWires => selectedWires;
	public event Action SelectionChanged;
	/// <summary>Right-clicking a selected node preserves the whole selection.</summary>
	public event Action<NodeItem> ContextMenuRequested;
	/// <summary>Right-clicked wire, identified by its destination socket and the pointer position on the canvas.</summary>
	public event Action<GraphSocket, Vector2> WireMenuRequested;
	public event Action<IReadOnlyCollection<NodeItem>> NodesMoved;
	public event Action<GraphSocket, GraphSocket> ConnectRequested;
	public event Action<GraphSocket> DisconnectRequested;
	public event Action<GraphSocket, Vector2> CreateRequested;
	/// <summary>Double-clicked endpoint, including unconnected sockets.</summary>
	public event Action<GraphSocket> SocketActivated;
	/// <summary>The drag origin (null for plain hover) and the socket under the pointer.</summary>
	public event Action<GraphSocket, GraphSocket> HoverConnection;

	/// <summary>A selection, node, connection or bend is still being dragged.</summary>
	public bool IsEditing => gesture != null || IsBoxSelecting || origin != null || moving.Count > 0 || resizing || wires.IsDragging;

	/// <summary>Dragging an existing set of links to another socket of the same kind.</summary>
	public bool IsMovingConnections => anchors != null;

	// Wheel zoom preserves the socket's mouse capture. Starting a separate
	// middle-button drag would move focus away from the socket and cancel it.
	protected override bool CanNavigate => minimap?.IsDragging != true && (origin != null || !IsEditing);
	protected override bool IsPanButton( string button ) => origin == null && base.IsPanButton( button );

	// Match the Qt graph editors. Frame All can go wider for a large graph.
	private const float MinZoom = 0.1f;
	private const float MaxZoom = 5f;

	public override void OnMouseWheel( Vector2 value )
	{
		if ( !CanNavigate || IsPanning || IsBoxSelecting || !Viewport.IsInside( MousePosition ) ) return;

		var scale = Viewport.Size * ScaleFromScreen / (ViewMax - ViewMin);
		var zoom = Math.Min( scale.x, scale.y );
		var steps = Math.Clamp( value.y != 0 ? value.y : value.x, -5, 5 );
		var target = zoom / MathF.Pow( 1.15f, steps );

		// If framing or resizing put us outside the limits, allow a smooth return without jumping.
		target = Math.Clamp( target, Math.Min( zoom, MinZoom ), Math.Max( zoom, MaxZoom ) );
		if ( target != zoom ) ZoomAt( MousePosition, zoom / target );
	}

	public GraphCanvas()
	{
		Style.FlexGrow = 1;
		Style.BackgroundColor = Color.FromBytes( 26, 27, 30 );
		Content.Style.PointerEvents = PointerEvents.None;
		wires = Content.Parent.AddChild( new WireHandle( this ) );
		Content.Parent.SetChildIndex( wires, 0 );
		BoxSelectionEnabled = true;
		BoxSelectionStarted += shift =>
		{
			selectedWires.Clear();
			additive = shift;
			beforeBox.UnionWith( selected );
		};
		BoxSelectionChanged += box =>
		{
			foreach ( var node in nodes )
				if ( node.Selectable ) SetSelected( node, (additive && beforeBox.Contains( node )) || box.Overlaps( node.SelectionBounds ) );
		};
		BoxSelectionFinished += cancelled =>
		{
			if ( cancelled )
				foreach ( var node in nodes ) SetSelected( node, beforeBox.Contains( node ) );
			if ( !selected.SetEquals( beforeBox ) ) SelectionChanged?.Invoke();
			beforeBox.Clear();
		};
	}

	/// <summary>Reserve space for a known graph before adding its nodes and wires.</summary>
	public void EnsureCapacity( int nodeCount, int connectionCount )
	{
		nodes.EnsureCapacity( nodeCount );
		connections.EnsureCapacity( connectionCount );
	}

	public T AddNode<T>( T node, Vector2 position ) where T : NodeItem
	{
		nodes.Add( node );
		InvalidateComments();
		node.Place( position );
		if ( !node.Selectable ) node.Mount( this );
		needsViews = true;
		return node;
	}

	/// <summary>Resize on the canvas. Raise NodesMoved on release unless the host supplies a custom commit.</summary>
	public Handle AddResizeHandle( NodeItem node, Rect limits, Action<Vector2> commit = null )
	{
		var grip = node.Panel.AddChild( new ResizeGrip( this, node, commit ) { Positioned = false, LockAxisWithShift = false, MovementBounds = limits } );
		grip.AddClass( "resize-grip" );
		grip.Add.Icon( "south_east" );
		return grip;
	}

	private sealed class ResizeGrip( GraphCanvas graph, NodeItem node, Action<Vector2> commit ) : Handle
	{
		protected override bool OnDragStart( MousePanelEvent e )
		{
			graph.resizing = true;
			// Layout rounds to display pixels. Start from the authored size so cancellation is exact at any DPI.
			Position = node.Panel.Style.Width is { Unit: LengthUnit.Pixels } w && node.Panel.Style.Height is { Unit: LengthUnit.Pixels } h
				? new Vector2( w.Value, h.Value ) : node.Bounds.Size;
			SnapIncrement = new Vector2( graph.SnapNodes ? GridSpacing : 1 );
			graph.Select( node );
			return true;
		}

		protected override void OnDragMove( Vector2 delta )
		{
			Position = DragOrigin + delta;
			graph.SetBounds( node, new Rect( node.Position, Position ) );
			graph.FitComments();
		}

		protected override void OnDragFinish( bool cancelled )
		{
			graph.resizing = false;
			if ( cancelled ) { OnDragMove( Vector2.Zero ); return; }
			if ( Position == DragOrigin ) return;
			if ( commit != null ) { commit( Position ); return; }

			graph.moving.Add( node, node.Position );
			graph.CommitMovement();
		}
	}

	/// <summary>Inputs have a single source. Pass null to disconnect one without disturbing its siblings.</summary>
	public void SetConnection( GraphSocket input, GraphSocket output )
	{
		wires.Clear();
		selectedWires.Remove( input );
		if ( input.Node.Reroute != null ) InvalidateRerouteLabels();
		if ( output == null ) connections.Remove( input );
		else connections[input] = output;
	}

	private bool rerouteLabelsDirty;
	private readonly List<NodeItem> rerouteChain = new();

	/// <summary>Call after renaming a reroute. Connection changes already invalidate the labels.</summary>
	public void InvalidateRerouteLabels() => rerouteLabelsDirty = true;

	// Resolve each segment once, including branches whose upstream nodes are outside the viewport.
	private void RefreshRerouteLabels()
	{
		rerouteLabelsDirty = false;
		foreach ( var node in nodes )
			if ( node.Reroute is { } reroute )
				node.ResolvedLabel = string.IsNullOrWhiteSpace( reroute.Label ) ? null : reroute.Label;

		foreach ( var node in nodes )
		{
			if ( node.Reroute is not { } reroute ) continue;

			var source = node;
			while ( source?.Reroute is { } link && source.ResolvedLabel == null )
			{
				// An unnamed cycle resolves to an empty label.
				source.ResolvedLabel = "";
				rerouteChain.Add( source );
				source = connections.GetValueOrDefault( link.Input )?.Node;
			}

			foreach ( var item in rerouteChain ) item.ResolvedLabel = source?.ResolvedLabel ?? "";
			rerouteChain.Clear();
			node.ShowRerouteLabel( reroute.Label );
		}
	}

	/// <summary>Inputs wired to this output on the current canvas.</summary>
	public IEnumerable<GraphSocket> ConnectedInputs( GraphSocket output ) =>
		connections.Where( pair => pair.Value == output ).Select( pair => pair.Key );

	/// <summary>Remove a selection and every wire touching it in one pass over each collection.</summary>
	public void RemoveNodes( Predicate<NodeItem> remove )
	{
		wires.Clear();
		if ( origin != null && (remove( origin.Node ) || anchors?.Any( socket => remove( socket.Node ) ) == true) )
			origin.Panel?.FinishDrag( true );
		if ( hovered != null && remove( hovered.Node ) ) Hover( hovered, false );
		foreach ( var (input, output) in connections )
		{
			if ( !remove( input.Node ) && !remove( output.Node ) ) continue;
			if ( input.Node.Reroute != null ) InvalidateRerouteLabels();
			connections.Remove( input );
			selectedWires.Remove( input );
		}

		InvalidateComments();
		nodes.RemoveAll( node =>
		{
			if ( !remove( node ) ) return false;
			node.Panel?.FinishDrag( true );
			selected.Remove( node );
			beforeBox.Remove( node );
			node.Unmount();
			return true;
		} );
		needsViews = true;
	}

	public void ClearGraph()
	{
		minimap?.CancelDrag();
		gesture = null;
		ClearSnap();
		wires.Clear();
		FinishBoxSelection( true );
		origin?.Panel?.FinishDrag( true );
		foreach ( var node in nodes ) node.Panel?.FinishDrag( true );
		hovered = null;
		connections.Clear();
		selectedWires.Clear();
		nodes.Clear();
		backdrops.Clear();
		comments.Clear();
		selected.Clear();
		Content.DeleteChildren( true );
	}

	/// <summary>Check command availability without allocating a selection enumerator.</summary>
	public bool AnySelected( Predicate<NodeItem> match )
	{
		foreach ( var node in selected )
			if ( match( node ) ) return true;
		return false;
	}

	/// <summary>Restore a selection after a rebuild with one inspector update.</summary>
	public void SetSelection( IEnumerable<NodeItem> selection )
	{
		selectedWires.Clear();
		ClearSelection();
		foreach ( var node in selection ) SetSelected( node, true );
		SelectionChanged?.Invoke();
	}

	private void ClearSelection()
	{
		foreach ( var previous in selected ) previous.Panel?.SetSelected( false );
		selected.Clear();
	}

	private void SelectWire( GraphSocket input, bool extend )
	{
		ClearSelection();
		if ( !extend ) selectedWires.Clear();
		if ( !selectedWires.Add( input ) ) selectedWires.Remove( input );
		SelectionChanged?.Invoke();
	}

	public void Select( NodeItem node, bool extend = false )
	{
		selectedWires.Clear();
		if ( !extend )
		{
			if ( selected.Count == 1 && selected.Contains( node ) ) return;
			ClearSelection();
		}
		if ( node != null ) SetSelected( node, !selected.Contains( node ) );
		SelectionChanged?.Invoke();
	}

	private void SetSelected( NodeItem node, bool value )
	{
		if ( value ? selected.Add( node ) : selected.Remove( node ) ) node.Panel?.SetSelected( value );
	}

	internal bool StartMove( NodeItem node, Handle handle, MousePanelEvent e )
	{
		if ( !node.Selectable ) return false;
		if ( e.HasCtrl || e.HasShift || !selected.Contains( node ) ) Select( node, e.HasCtrl || e.HasShift );
		if ( !selected.Contains( node ) ) return false;
		// Snap only the grabbed handle. Its delta preserves the spacing of the whole selection.
		moveHandle = handle;
		dragStart = MousePosition;
		grabOffset = node.Position - ScreenToCanvas( MousePosition );
		handle.Position = node.Position;
		handle.SnapIncrement = SnapNodes ? new Vector2( GridSpacing ) : Vector2.Zero;
		foreach ( var item in SelectionWithContents() )
			moving.TryAdd( item, item.Position );
		return true;
	}

	internal void MoveSelection( Vector2 delta )
	{
		foreach ( var (node, start) in moving ) node.Place( start + delta );
		FitComments();
	}

	internal void EndMove( bool cancelled )
	{
		moveHandle = null;
		if ( cancelled ) MoveSelection( Vector2.Zero );
		if ( !cancelled && moving.Any( pair => pair.Key.Position != pair.Value ) ) CommitMovement();
		else moving.Clear();
		needsViews = true;
	}

	// Save affected parents with their children, so a single undo restores the whole gesture.
	private void CommitMovement()
	{
		RecordCommentOverlaps();

		var moved = moving.Keys.ToArray();
		moving.Clear();
		InvalidateComments();
		try { NodesMoved?.Invoke( moved ); }
		finally { overlaps.Clear(); }
	}

	internal void ActivateSocket( GraphSocket socket ) => SocketActivated?.Invoke( socket );
	internal void Disconnect( GraphSocket socket ) => DisconnectRequested?.Invoke( socket );

	// Moving connections targets the same end of the wire. A new wire targets the opposite end.
	internal bool SeekingInput => origin != null && origin.IsOutput != IsMovingConnections;

	internal void BeginWire( GraphSocket socket, bool move )
	{
		dragStart = MousePosition;
		origin = socket;
		if ( !move ) return;

		// Ctrl moves the grabbed end. The opposite ends stay fixed until the whole edit is accepted.
		if ( socket.IsOutput )
		{
			var inputs = ConnectedInputs( socket ).ToArray();
			if ( inputs.Length > 0 ) anchors = inputs;
		}
		else if ( connections.TryGetValue( socket, out var output ) )
			anchors = [output];

		if ( IsMovingConnections ) HoverConnection?.Invoke( origin, null );
	}

	/// <summary>A move always has one resulting output, even when dragging several links together.</summary>
	protected readonly record struct ConnectionMove( GraphSocket From, GraphSocket To, IReadOnlyList<GraphSocket> Anchors )
	{
		public GraphSocket Output => To.IsOutput ? To : Anchors[0];
		public int Count => Anchors.Count;
		public GraphSocket Input( int index ) => To.IsOutput ? Anchors[index] : To;
	}

	/// <summary>Every link must be valid before highlighting the target or committing the move.</summary>
	protected virtual bool CanMoveConnections( ConnectionMove move ) => false;
	protected virtual void MoveConnections( ConnectionMove move ) { }

	internal void Hover( GraphSocket socket, bool over )
	{
		ClearSnap();
		if ( over ) hovered = socket;
		else if ( hovered == socket ) hovered = null;
		if ( anchors == null )
			HoverConnection?.Invoke( origin, hovered );
		else if ( hovered != null && hovered != origin && hovered.IsOutput == origin.IsOutput &&
			!connections.ContainsKey( hovered ) && CanMoveConnections( new( origin, hovered, anchors ) ) )
			SnapToHoveredSocket();
	}

	/// <summary>Call from HoverConnection to highlight a valid target until the pointer leaves or the drag ends.</summary>
	public void SnapToHoveredSocket() => SnapToHoveredSocket( Color.FromBytes( 78, 242, 191 ) );

	public void SnapToHoveredSocket( Color tint )
	{
		if ( snap.HasValue || origin == null || hovered?.Panel == null || (anchors == null && origin.IsOutput == hovered.IsOutput) ) return;
		// Empty group pins use a transparent background even though their wire has a tint.
		snap = (tint, hovered.Panel.Style.BackgroundColor);
		hovered.Panel.Style.BackgroundColor = tint;
	}

	private void ClearSnap()
	{
		if ( snap == null ) return;
		if ( hovered?.Panel != null ) hovered.Panel.Style.BackgroundColor = snap.Value.Background;
		snap = null;
	}

	internal void EndWire( bool cancelled )
	{
		var start = origin;
		var fixedEnds = anchors;
		var snapped = snap.HasValue;
		ClearSnap();
		origin = null;
		anchors = null;
		needsViews = true;
		HoverConnection?.Invoke( null, null );
		if ( cancelled || start == null ) return;
		if ( fixedEnds != null )
		{
			if ( !snapped ) return;
			var move = new ConnectionMove( start, hovered, fixedEnds );
			if ( !CanMoveConnections( move ) ) return;

			// The edit may replace the focused socket. Keep shortcuts working on the canvas.
			Focus();
			MoveConnections( move );
		}
		else if ( hovered == null ) CreateRequested?.Invoke( start, ScreenToCanvas( MousePosition ) );
		else if ( hovered.IsOutput != start.IsOutput )
			ConnectRequested?.Invoke( start.IsOutput ? start : hovered, start.IsOutput ? hovered : start );
	}

	// A drag owns its selection until release. Shortcuts must not replace it mid-move.
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( gesture != null && e.Button == "escape" )
		{
			gesture = null;
			e.StopPropagation = true;
		}
		else if ( IsEditing && e.Button != "escape" ) e.StopPropagation = true;
		else if ( wires.IsDragging ) wires.OnButtonTyped( e );
		else base.OnButtonTyped( e );
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		if ( suppressMenu || IsEditing ) { e.StopPropagation(); return; }
		var node = e.Target.AncestorsAndSelf.OfType<NodePanel>().FirstOrDefault()?.Item ?? PickOverview();
		if ( node == null && WireMenuRequested != null && PickWire() is { } input )
		{
			WireMenuRequested( input, ScreenToCanvas( MousePosition ) );
		}
		else if ( ContextMenuRequested != null && (node ??= PickComment( headingOnly: true )) != null )
		{
			if ( !node.Selectable ) { e.StopPropagation(); return; }
			if ( !selected.Contains( node ) ) Select( node );
			ContextMenuRequested( node );
		}
		else CreateRequested?.Invoke( null, ScreenToCanvas( MousePosition ) );
		e.StopPropagation();
	}

	private const float MaxCurveOffset = 180;

	private void DrawGrid( Painter painter )
	{
		var zero = CanvasToScreen( Vector2.Zero );
		var step = Math.Max( 1, CanvasToScreen( new Vector2( GridSpacing ) ).x - zero.x );
		if ( DotGrid )
		{
			// Fade in the subdivisions between successive powers of two.
			var minimum = 12 * ScaleToScreen;
			while ( step < minimum ) step *= 2;
			while ( step >= minimum * 2 ) step *= 0.5f;
			var fade = step / minimum - 1;
			DrawDots( painter, zero, step * 2, 1 - fade );
			DrawDots( painter, zero, step, fade );
			return;
		}

		while ( step < 12 ) step *= 4;
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.035f ), 1 );
		for ( float x = zero.x % step; x < Viewport.Width; x += step ) painter.Line( new( x, 0 ), new( x, Viewport.Height ) );
		for ( float y = zero.y % step; y < Viewport.Height; y += step ) painter.Line( new( 0, y ), new( Viewport.Width, y ) );
	}

	private void DrawDots( Painter painter, Vector2 origin, float step, float opacity )
	{
		if ( opacity <= 0 ) return;
		var diameter = 2 * ScaleToScreen;
		painter.Stroke = Stroke.Dotted( Color.White.WithAlpha( 0.18f * opacity ), diameter, step - diameter );
		var x = origin.x % step - step;
		for ( float y = origin.y % step; y < Viewport.Height; y += step )
			painter.Line( new( x, y ), new( Viewport.Width + step, y ) );
	}

	private float WireWidth { get; set; }
	protected float HighlightWidth => WireWidth * 1.5f;

	public override void OnDraw( Painter painter )
	{
		// Match the card scale, keeping distant wires legible and close ones within the pick radius.
		WireWidth = Math.Clamp( 4 * Viewport.Width / (ViewMax.x - ViewMin.x), ScaleToScreen, 6 * ScaleToScreen );
		base.OnDraw( painter );
		using var scope = painter.Scope();
		painter.Clip( Viewport );
		DrawGrid( painter );
		DrawBackdrops( painter );
		// Painter clips after flattening curves. Reject whole wires in graph space first.
		// Include the stroke and the furthest possible horizontal control points.
		var clip = Viewport.Grow( HighlightWidth );
		if ( !GridWires ) clip = clip.Grow( MaxCurveOffset, 0 );
		var visible = Rect.FromPoints( ScreenToCanvas( clip.TopLeft ), ScreenToCanvas( clip.BottomRight ) );
		foreach ( var (input, output) in connections )
		{
			if ( anchors == null && (input == origin || (snap.HasValue && input == hovered)) ) continue;
			var start = output.Center;
			var end = input.Center;
			// Returning grid wires can reach the viewport via a user-placed bend.
			var returning = GridWires && end.x - start.x < Clearance * 2;
			if ( !returning && !visible.Overlaps( Rect.FromPoints( start, end ) ) ) continue;
			var trace = origin == null && (hovered == input || hovered == output || wires.HoveredWire == input);
			var stroke = anchors != null && (origin == input || origin == output)
				? Stroke.Dotted( output.Tint, WireWidth, WireWidth )
				: gesture?.Hits.ContainsKey( input ) == true ? Stroke.Solid( gesture.Color, HighlightWidth ) : selectedWires.Contains( input )
				? Stroke.Solid( Color.White, trace ? HighlightWidth : WireWidth )
				: WireStroke( input, output, trace );
			DrawConnection( painter, input, output, start, end, stroke );
		}
		if ( IsOverview ) DrawOverview( painter );
		gesture?.Draw( painter, ScaleToScreen );
		if ( origin == null ) return;
		if ( anchors == null ) DrawPendingWire( painter, origin );
		else
			foreach ( var socket in anchors ) DrawPendingWire( painter, socket );
	}

	private void DrawPendingWire( Painter painter, GraphSocket socket )
	{
		if ( snap is { } highlight )
		{
			var output = socket.IsOutput ? socket : hovered;
			var input = socket.IsOutput ? hovered : socket;
			var stroke = Stroke.Solid( highlight.Tint, HighlightWidth );
			DrawConnection( painter, input, output, output.Center, input.Center, stroke );
			return;
		}
		var anchor = CanvasToScreen( socket.Center );
		DrawWire( painter, socket.IsOutput ? anchor : MousePosition, socket.IsOutput ? MousePosition : anchor, Stroke.Solid( socket.Tint, WireWidth ) );
	}

	private void DrawConnection( Painter painter, GraphSocket input, GraphSocket output, Vector2 start, Vector2 end, Stroke stroke )
	{
		if ( GridWires && (start.y != end.y || end.x - start.x < Clearance * 2) )
			DrawGridWire( painter, input, output, start, end, stroke );
		else DrawWire( painter, CanvasToScreen( start ), CanvasToScreen( end ), stroke );
	}

	/// <summary>Style a connection for both curved and grid routing.</summary>
	protected virtual Stroke WireStroke( GraphSocket input, GraphSocket output, bool hovered )
	{
		if ( hovered ) return Stroke.Solid( output.Tint.LerpTo( Color.White, 0.65f ), HighlightWidth );
		if ( input.Tint == output.Tint ) return Stroke.Solid( output.Tint, WireWidth );

		var start = CanvasToScreen( output.Center );
		var end = CanvasToScreen( input.Center );
		return Stroke.Solid( input.WireFill( start, end, output.Tint ), WireWidth );
	}

	protected virtual void DrawWire( Painter painter, Vector2 a, Vector2 b, Stroke stroke )
	{
		painter.Stroke = stroke;
		if ( a.y == b.y && a.x <= b.x )
		{
			painter.Line( a, b );
			return;
		}
		if ( GridWires )
		{
			var x = (a.x + b.x) * 0.5f;
			painter.Line( a, new( x, a.y ) );
			painter.Line( new( x, a.y ), new( x, b.y ) );
			painter.Line( new( x, b.y ), b );
			return;
		}
		var offset = CurveOffset( a, b );
		painter.Bezier( a, a + offset, b - offset, b );
	}
}
