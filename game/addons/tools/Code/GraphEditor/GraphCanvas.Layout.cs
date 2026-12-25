using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;

namespace Editor.Graphs;

public partial class GraphCanvas
{
	private const float GridSpacing = 24;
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
		if ( origin != null && hovered == null && Viewport.IsInside( MousePosition ) )
		{
			// Pan faster near the edge, stopping as soon as a socket is under the pointer.
			var margin = Math.Min( 36 * ScaleToScreen, Math.Min( Viewport.Width, Viewport.Height ) * 0.25f );
			var delta = Viewport.Grow( -margin ).ClosestPoint( MousePosition ) - MousePosition;
			if ( delta != Vector2.Zero ) Pan( delta * 18 * Math.Min( RealTime.Delta, 0.05f ) );
		}
		UpdateViews();
	}

	/// <summary>Keep the full graph selectable. Only create controls near the viewport in detailed mode.</summary>
	public void UpdateViews( bool force = false )
	{
		if ( rerouteLabelsDirty ) RefreshRerouteLabels();
		if ( IsEditing && origin == null ) { needsViews = true; return; }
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
			if ( !node.Selectable || node == origin?.Node ) continue;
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
		NodeItem backdrop = null;
		for ( int i = nodes.Count - 1; i >= 0; i-- )
		{
			var node = nodes[i];
			if ( !node.Selectable || !node.SelectionBounds.IsInside( point ) ) continue;
			if ( !node.IsBackdrop ) return node;
			backdrop ??= node;
		}
		return backdrop;
	}

	private void DrawOverview( Painter painter, bool backdrops )
	{
		var highlight = Color.FromBytes( 105, 159, 255 );
		var outline = Stroke.Solid( highlight, 2 * ScaleToScreen ).WithAlignment( Stroke.StrokeAlignment.Inside );
		painter.Stroke = default;
		foreach ( var node in nodes )
		{
			if ( !node.Selectable || node == origin?.Node || node.IsBackdrop != backdrops || !node.Bounds.Overlaps( lastView ) ) continue;
			var rect = Rect.FromPoints( CanvasToScreen( node.Bounds.TopLeft ), CanvasToScreen( node.Bounds.BottomRight ) );
			var header = rect.Height * Math.Min( 1, 28 / node.Size.y );
			bool selected = IsSelected( node );

			// At distant zoom levels a selection outline would cover the whole card.
			if ( !backdrops && header < 1 )
			{
				painter.Fill = selected ? highlight : node.Color;
				painter.Rect( rect );
				continue;
			}

			// The header is the top border, so the painter can draw the card as one box.
			painter.Fill = backdrops ? node.Color.WithAlpha( 0.22f ) : Color.FromBytes( 57, 59, 66 );
			painter.Rect( rect, new Vector4( 0, header, 0, 0 ), default, node.Color, default, default );
			if ( !selected ) continue;

			painter.Fill = default;
			painter.Stroke = outline;
			painter.Rect( rect.Grow( ScaleToScreen ) );
			painter.Stroke = default;
		}
	}
}
