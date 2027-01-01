using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.Graphs;

public partial class GraphCanvas
{
	public const float GridSpacing = 24;
	public bool SnapNodes { get; set; }

	/// <summary>Use the same grid for new placements and drags. Loading a graph preserves exact positions.</summary>
	public Vector2 SnapPosition( Vector2 point ) => SnapNodes ? point.SnapToGrid( GridSpacing ) : point;

	/// <summary>Prefer the pointer. Near an endpoint, leave room for the sockets on both nodes.</summary>
	public Vector2? FindSpace( Vector2 center, Vector2 size, IReadOnlyList<Rect> reserved = null )
	{
		var position = SnapPosition( center - size * 0.5f );
		if ( Fits( position ) ) return position;
		for ( int step = 1; step <= 4; step++ )
		{
			var dx = new Vector2( step * GridSpacing, 0 );
			var dy = new Vector2( 0, step * GridSpacing );
			if ( Fits( position + dx ) ) return position + dx;
			if ( Fits( position - dx ) ) return position - dx;
			if ( Fits( position + dy ) ) return position + dy;
			if ( Fits( position - dy ) ) return position - dy;
		}
		return null;

		bool Fits( Vector2 point )
		{
			var area = new Rect( point, size ).Grow( 18, 6 );
			if ( reserved != null )
				foreach ( var other in reserved )
					if ( area.Overlaps( other ) ) return false;
			foreach ( var node in nodes )
				if ( !node.IsBackdrop && node.PlacementBounds.Overlaps( area ) ) return false;
			return true;
		}
	}

	/// <summary>Find the nearest free row in the same columns, leaving room for sockets and grid snapping.</summary>
	public Vector2 FindOpenRow( Rect area )
	{
		Span<Rect> rows = nodes.Count <= 256 ? stackalloc Rect[nodes.Count] : new Rect[nodes.Count];
		for ( int i = 0; i < nodes.Count; ++i )
		{
			var node = nodes[i];
			rows[i] = node.IsBackdrop && !selected.Contains( node ) ? node.SelectionBounds : node.PlacementBounds;
		}

		return FindOpenRow( area, rows, SnapNodes, ScreenToCanvas( Viewport.TopLeft ).y, ScreenToCanvas( Viewport.BottomRight ).y );
	}

	/// <summary>Find a gap without mounting a canvas. The occupied rectangles are reordered in place.</summary>
	public static Vector2 FindOpenRow( Rect area, Span<Rect> rows, bool snapNodes = false,
		float top = float.NegativeInfinity, float bottomEdge = float.PositiveInfinity )
	{
		if ( snapNodes ) area.Position = area.Position.SnapToGrid( GridSpacing );
		int count = 0;
		foreach ( var row in rows )
			if ( row.Left < area.Right + GridSpacing && row.Right > area.Left - GridSpacing )
				rows[count++] = row;
		rows = rows[..count];

		// Scan gaps in order. Taller nodes can span several rows, so keep the furthest occupied edge.
		rows.Sort( static ( a, b ) => a.Top.CompareTo( b.Top ) );
		var above = float.NegativeInfinity;
		var below = above;
		foreach ( var row in rows )
		{
			var last = row.Top - GridSpacing - area.Height;
			if ( snapNodes ) last = MathF.Floor( last / GridSpacing ) * GridSpacing;
			if ( last >= below )
			{
				if ( last >= area.Top ) break;
				above = last;
			}

			var bottom = row.Bottom + GridSpacing;
			if ( snapNodes ) bottom = MathF.Ceiling( bottom / GridSpacing ) * GridSpacing;
			below = Math.Max( below, bottom );
		}

		if ( below <= area.Top ) return area.Position;

		// Prefer a visible gap when the closest one would take the new nodes outside the viewport.
		if ( below + area.Height > bottomEdge && above >= top ) return new( area.Left, above );
		if ( above < top && below + area.Height <= bottomEdge ) return new( area.Left, below );
		return new( area.Left, below - area.Top <= area.Top - above ? below : above );
	}

	/// <summary>Shared size limits for manual resizing, automatic fitting and saved comments.</summary>
	public static readonly Rect CommentLimits = Rect.FromPoints( new Vector2( 64 ), new Vector2( 10000 ) );

	// Freeze membership through a gesture so children can move beyond the original border.
	private readonly List<NodeItem> backdrops = new();
	private readonly List<(NodeItem Frame, List<NodeItem> Children)> comments = new();
	private bool commentsDirty;
	private bool commentSizesDirty;

	/// <summary>Enclose the saved frame as well as its contents so nesting survives a reload after Shrink.</summary>
	public Rect CommentSelectionBounds
	{
		get
		{
			var bounds = BoundsOf( selected );
			foreach ( var item in selected )
				if ( item.ShrinkBounds is { } saved ) bounds.Add( saved );
			return WrapComment( bounds );
		}
	}

	private IEnumerable<NodeItem> SelectionWithContents()
	{
		foreach ( var item in selected )
		{
			yield return item;
			if ( !item.IsBackdrop ) continue;
			foreach ( var child in nodes )
				if ( child.Selectable && item.Includes( child ) && item.Bounds.IsInside( child.Bounds, fullyInside: true ) )
					yield return child;
		}
	}

	/// <summary>Exclusions to save in one undo step. A selected frame keeps its own contents.</summary>
	public IEnumerable<(NodeItem Frame, HashSet<string> Excluded)> GetCommentRemovals()
	{
		if ( IsEditing || selected.Count == 0 ) yield break;
		if ( commentsDirty ) RefreshComments();
		if ( backdrops.Count == 0 ) yield break;

		var detached = SelectionWithContents().ToHashSet();
		foreach ( var frame in backdrops )
		{
			if ( detached.Contains( frame ) ) continue;
			HashSet<string> excluded = null;
			foreach ( var node in detached )
			{
				if ( node.NodeId == null || !frame.Includes( node ) || !Encloses( frame, node ) ) continue;
				excluded ??= frame.ExcludedNodes == null ? new() : new( frame.ExcludedNodes );
				excluded.Add( node.NodeId );
			}
			if ( excluded != null ) yield return (frame, excluded);
		}
	}

	/// <summary>Put a new frame behind the comments it wraps.</summary>
	public int CommentSelectionLayer
	{
		get
		{
			int layer = 5;
			foreach ( var item in selected )
				if ( item.IsBackdrop ) layer = Math.Min( layer, item.CommentLayer - 1 );
			return Math.Max( 0, layer );
		}
	}

	private static Rect WrapComment( Rect bounds, float top = NodeItem.CommentPadding ) =>
		bounds.Grow( NodeItem.CommentPadding, top, NodeItem.CommentPadding, NodeItem.CommentPadding );
	internal void InvalidateCommentSizes() => commentSizesDirty = true;

	/// <summary>Call when the host restores positions or switches a comment between manual and automatic sizing.</summary>
	public void InvalidateComments() => commentsDirty = true;

	/// <summary>After undo or redo, restored children may be outside their frame's current bounds.</summary>
	public void RestoreCommentBounds()
	{
		foreach ( var frame in backdrops )
			if ( frame.ShrinkBounds is { } saved ) SetBounds( frame, saved );
		InvalidateComments();
	}

	private void RefreshComments()
	{
		commentsDirty = false;
		comments.Clear();
		backdrops.Clear();
		foreach ( var frame in nodes )
		{
			if ( !frame.IsBackdrop ) continue;
			backdrops.Add( frame );
			if ( !frame.ShrinkBounds.HasValue && frame.ExcludedNodes == null ) continue;
			var children = new List<NodeItem>();
			if ( frame.ShrinkBounds.HasValue )
			{
				foreach ( var node in nodes )
					if ( Encloses( frame, node ) && frame.Includes( node ) ) children.Add( node );
			}

			// Empty Shrink frames still need to exclude nodes they are dragged over.
			comments.Add( (frame, children) );
		}

		backdrops.Sort( static ( a, b ) => a.CommentLayer != b.CommentLayer
			? a.CommentLayer.CompareTo( b.CommentLayer ) : b.Size.x.CompareTo( a.Size.x ) );
		// Strict containment guarantees an inner comment is narrower than its parent.
		comments.Sort( static ( a, b ) => a.Frame.Size.x.CompareTo( b.Frame.Size.x ) );
		FitComments();
	}

	// Cards can be off screen and unmeasured. Frames must be strictly nested to avoid cycles.
	private static bool Encloses( NodeItem frame, NodeItem node ) => node.Selectable &&
		(node.IsBackdrop ? frame.Bounds.IsInside( node.Bounds, fullyInside: true ) : frame.Bounds.IsInside( node.Position ));

	private readonly Dictionary<NodeItem, HashSet<string>> overlaps = new();

	/// <summary>Exceptions to spatial membership to save with a move, in the same undo step.</summary>
	public HashSet<string> CommentExclusions( NodeItem frame ) => overlaps.GetValueOrDefault( frame, frame.ExcludedNodes );

	private void RecordCommentOverlaps()
	{
		if ( comments.Count == 0 ) return;
		// A free card can be dropped into a stationary frame. A frame growing over a card,
		// or carrying its own children across a sibling, must not change their ownership.
		var carried = new HashSet<NodeItem>();
		foreach ( var (frame, children) in comments )
		{
			if ( moving.ContainsKey( frame ) ) carried.Add( frame );
			foreach ( var child in children )
			{
				if ( !moving.ContainsKey( child ) ) continue;
				carried.Add( child );
				carried.Add( frame );
			}
		}

		var members = new HashSet<NodeItem>();
		foreach ( var (frame, children) in comments )
		{
			// Persist any outstanding refit, but only the gesture above determines which nodes moved.
			if ( frame.ShrinkBounds is { } saved && frame.Bounds != saved ) moving.TryAdd( frame, frame.Position );
			members.Clear();
			members.UnionWith( children );
			HashSet<string> excluded = null;
			foreach ( var node in nodes )
			{
				if ( members.Contains( node ) || !Encloses( frame, node ) || node.NodeId == null ) continue;
				if ( frame.Includes( node ) && (!frame.ShrinkBounds.HasValue || !carried.Contains( frame ) && !carried.Contains( node )) ) continue;
				(excluded ??= new()).Add( node.NodeId );
			}
			if ( excluded == null ? frame.ExcludedNodes == null : frame.ExcludedNodes?.SetEquals( excluded ) == true ) continue;
			overlaps[frame] = excluded;
			moving.TryAdd( frame, frame.Position );
		}
	}

	private void FitComments()
	{
		commentSizesDirty = false;
		foreach ( var (frame, children) in comments )
		{
			if ( children.Count == 0 ) continue;
			var bounds = children[0].Bounds;
			for ( int i = 1; i < children.Count; i++ ) bounds.Add( children[i].Bounds );
			var area = WrapComment( bounds, frame.HeadingHeight );
			area.Size = CommentLimits.ClosestPoint( area.Size );
			SetBounds( frame, area );
		}
	}

	private void SetBounds( NodeItem frame, Rect bounds )
	{
		if ( frame.Bounds == bounds ) return;
		frame.Place( bounds.Position );
		frame.SetSize( bounds.Size );
		frame.Panel?.ResizeTo( bounds.Size );
		needsViews = true;
	}

	public Rect SelectionBounds => BoundsOf( selected, forPlacement: true );

	private static Rect BoundsOf( IEnumerable<NodeItem> items, bool forPlacement = false )
	{
		Rect? area = null;
		foreach ( var item in items )
		{
			// Fit the visible cards. The extra width reserved for placing unmeasured
			// nodes can otherwise push a small graph into overview before its first layout.
			var bounds = forPlacement ? item.PlacementBounds : item.Bounds;
			if ( area.HasValue ) bounds.Add( area.Value );
			area = bounds;
		}
		return area ?? default;
	}

	/// <summary>Pan just enough to reveal the selection without changing zoom.</summary>
	public void RevealSelection()
	{
		if ( selected.Count == 0 ) return;
		var area = SelectionBounds.Grow( GridSpacing );
		var start = Viewport.TopLeft - CanvasToScreen( area.TopLeft );
		var end = Viewport.BottomRight - CanvasToScreen( area.BottomRight );
		var delta = Vector2.Max( start, Vector2.Min( end, Vector2.Zero ) );
		if ( delta != Vector2.Zero ) Pan( delta );
	}

	public void Frame( bool selectionOnly = false )
	{
		if ( nodes.Count == 0 ) return;
		var bounds = selectionOnly && selected.Count > 0 ? SelectionBounds : BoundsOf( nodes );
		var half = Vector2.Max( bounds.Size * 0.5f + new Vector2( 48 ), Viewport.Size * ScaleFromScreen * 0.45f );
		SetView( bounds.Center - half, bounds.Center + half );
		UpdateViews();
	}

	private const string DotGridKey = "GraphCanvas.DotGrid";
	private static bool? dotGrid;

	/// <summary>Draw dots in place of grid lines in all graph editors.</summary>
	public static bool DotGrid
	{
		get => dotGrid ??= EditorCookie.Get( DotGridKey, false );
		set
		{
			dotGrid = value;
			EditorCookie.Set( DotGridKey, value );
		}
	}

	private const string SimplifyNodesKey = "GraphCanvas.SimplifyNodes";
	private static bool? simplifyNodes;

	/// <summary>Show compact cards at low zoom in all graph editors.</summary>
	public static bool SimplifyNodes
	{
		get => simplifyNodes ??= EditorCookie.Get( SimplifyNodesKey, false );
		set
		{
			simplifyNodes = value;
			EditorCookie.Set( SimplifyNodesKey, value );
		}
	}

	private bool needsViews;
	public bool IsOverview { get; private set; }
	public event Action OverviewChanged;
	private Rect lastView, lastDetail;

	internal bool IsSelected( NodeItem node ) => selected.Contains( node );

	public override void Tick()
	{
		base.Tick();
		if ( moveHandle != null || (origin != null && hovered == null) ) ScrollDrag();
		UpdateViews();
	}

	private void ScrollDrag()
	{
		// A press near the edge is still a click until the pointer moves.
		var mouse = MousePosition;
		if ( dragStart is { } start && (mouse - start).Length < 4 * ScaleToScreen ) return;
		dragStart = null;

		// Crossing the edge keeps scrolling at the maximum speed, even with a stationary pointer.
		var margin = Math.Min( 48 * ScaleToScreen, Math.Min( Viewport.Width, Viewport.Height ) * 0.25f );
		var delta = Viewport.Grow( -margin ).ClosestPoint( mouse ) - Viewport.ClosestPoint( mouse );
		if ( delta == Vector2.Zero ) return;

		Pan( delta * 18 * Math.Min( RealTime.Delta, 0.05f ) );
		if ( moveHandle == null ) return;

		// Handle normally updates on mouse movement. Panning changes the point beneath it too.
		MoveSelection( SnapPosition( ScreenToCanvas( mouse ) + grabOffset ) - moveHandle.DragOrigin );
	}

	/// <summary>Keep the full graph selectable. Only create controls near the viewport in detailed mode.</summary>
	public void UpdateViews( bool force = false )
	{
		if ( rerouteLabelsDirty ) RefreshRerouteLabels();
		if ( IsEditing && origin == null && moveHandle == null ) { needsViews = true; return; }
		if ( commentsDirty ) RefreshComments();
		else if ( commentSizesDirty ) FitComments();
		var screen = Viewport;
		if ( screen.Width <= 0 || screen.Height <= 0 ) return;
		var visible = Rect.FromPoints( ScreenToCanvas( screen.TopLeft ), ScreenToCanvas( screen.BottomRight ) );
		// Resizing can change the scale without changing the visible graph coordinates.
		bool overview = SimplifyNodes && screen.Width * ScaleFromScreen < visible.Width * 0.38f;
		if ( !force && !needsViews && lastView == visible && IsOverview == overview ) return;
		bool refresh = needsViews;
		needsViews = false;
		lastView = visible;

		// At less than five pixels per line, draw selectable cards instead of controls.
		bool wasOverview = IsOverview;
		IsOverview = overview;
		if ( IsOverview && wasOverview && !refresh ) return;

		// Keep controls from the previous detailed view for a return trip. A wider
		// eviction margin prevents churn when a card straddles the edge while panning.
		var margin = visible.Grow( 96 );
		foreach ( var node in nodes )
		{
			// Keep the handle receiving the drag alive while mounting new destinations.
			if ( !node.Selectable || node == origin?.Node || node.Panel?.IsDragging == true ) continue;
			var bounds = node.MaximumBounds;
			bool show = !IsOverview && margin.Overlaps( bounds );
			if ( node.Panel == null )
			{
				if ( show ) node.Mount( this );
				continue;
			}

			if ( !show && hovered?.Node == node ) Hover( hovered, false );
			if ( !show && !IsOverview && !lastDetail.Overlaps( bounds ) ) node.Unmount();
			else node.Panel.Style.Display = show ? null : DisplayMode.None;
		}
		if ( !IsOverview ) lastDetail = visible.Grow( 192 );
		if ( wasOverview != IsOverview ) OverviewChanged?.Invoke();
	}

	private NodeItem PickOverview()
	{
		if ( !IsOverview ) return null;
		var point = ScreenToCanvas( MousePosition );
		for ( int i = nodes.Count - 1; i >= 0; i-- )
		{
			var node = nodes[i];
			if ( node.Selectable && !node.IsBackdrop && node.Bounds.IsInside( point ) ) return node;
		}
		return null;
	}

	// Hit-test in reverse paint order so nested frames win even if the outer frame was added last.
	private NodeItem PickComment( bool headingOnly = false )
	{
		var point = ScreenToCanvas( MousePosition );
		for ( int i = backdrops.Count - 1; i >= 0; i-- )
		{
			var frame = backdrops[i];
			if ( !frame.Selectable || !frame.Bounds.IsInside( point ) ) continue;
			// The body accepts drags but leaves context clicks and double-clicks to the canvas.
			return headingOnly && !frame.SelectionBounds.IsInside( point ) ? null : frame;
		}
		return null;
	}

	// Paint the fill before the wires. Stacking translucent panels over them would hide links in nested frames.
	private void DrawBackdrops( Painter painter )
	{
		foreach ( var frame in backdrops )
		{
			if ( !frame.Bounds.Overlaps( lastView ) ) continue;
			var rect = Rect.FromPoints( CanvasToScreen( frame.Bounds.TopLeft ), CanvasToScreen( frame.Bounds.BottomRight ) );
			painter.Fill = frame.Color.WithAlpha( 0.65f );
			painter.Stroke = IsOverview && IsSelected( frame ) ? Stroke.Solid( Color.White, ScaleToScreen ) : default;
			painter.Rect( rect, 4 * rect.Width / frame.Size.x );
		}
		painter.Fill = default;
		painter.Stroke = default;
	}

	private void DrawOverview( Painter painter )
	{
		var highlight = Color.FromBytes( 105, 159, 255 );
		var outline = Stroke.Solid( highlight, 2 * ScaleToScreen ).WithAlignment( Stroke.StrokeAlignment.Inside );
		painter.Stroke = default;
		foreach ( var node in nodes )
		{
			if ( !node.Selectable || node == origin?.Node || node.IsBackdrop || !node.Bounds.Overlaps( lastView ) ) continue;
			var rect = Rect.FromPoints( CanvasToScreen( node.Bounds.TopLeft ), CanvasToScreen( node.Bounds.BottomRight ) );
			var header = rect.Height * Math.Min( 1, 28 / node.Size.y );
			bool selected = IsSelected( node );

			// At distant zoom levels a selection outline would cover the whole card.
			if ( header < 1 )
			{
				painter.Fill = selected ? highlight : node.Color;
				painter.Rect( rect );
				continue;
			}

			// The header is the top border, so the painter can draw the card as one box.
			painter.Fill = Color.FromBytes( 57, 59, 66 );
			painter.Rect( rect, new Vector4( 0, header, 0, 0 ), default, node.Color, default, default );
			if ( !selected ) continue;

			painter.Fill = default;
			painter.Stroke = outline;
			painter.Rect( rect.Grow( ScaleToScreen ) );
			painter.Stroke = default;
		}
	}
}
