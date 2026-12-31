using Sandbox;
using Sandbox.UI;
using System;

namespace Editor.Graphs;

[StyleSheet.Inline( "graph-minimap", """
	.graph-minimap { position: absolute; width: 228px; height: 144px; z-index: 100;
		background-color: #111317; border: 1px solid #ffffff30; border-radius: 6px;
		box-shadow: 0 3px 10px #0006; cursor: crosshair; }
	""" )]
public abstract class GraphMinimap : Panel
{
	private readonly GraphMinimapSettings settings;
	private float scale;
	private Vector2 offset, start, end, originalCenter;
	private bool panning;
	public bool IsDragging { get; private set; }

	protected GraphMinimap( GraphMinimapSettings settings )
	{
		this.settings = settings;
		AcceptsFocus = true;
		AddClass( "graph-minimap" );
		settings.Changed += Refresh;
		Refresh( null );
	}

	private void Refresh( float? opacity )
	{
		if ( !settings.Visible ) CancelDrag();
		Style.Display = settings.Visible ? DisplayMode.Flex : DisplayMode.None;
		SetClass( "top", settings.Position is GraphMinimapSettings.Corner.TopLeft or GraphMinimapSettings.Corner.TopRight );
		SetClass( "left", settings.Position is GraphMinimapSettings.Corner.TopLeft or GraphMinimapSettings.Corner.BottomLeft );
		Style.Opacity = Math.Clamp( opacity ?? settings.Opacity, 10, 100 ) / 100f;
	}

	protected virtual float TopInset => 0;

	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		var bounds = Parent.Box.Rect.Grow( -12 * ScaleToScreen );
		var top = HasClass( "top" );
		if ( top ) bounds.Top += TopInset * ScaleToScreen;
		var size = Vector2.Min( rect.Size, Parent.Box.Rect.Size * new Vector2( 0.36f, 0.32f ) );
		size.x = Math.Min( size.x, size.y * 2 );
		rect = new Rect( HasClass( "left" ) ? bounds.Left : bounds.Right - size.x,
			top ? bounds.Top : bounds.Bottom - size.y, size.x, size.y );
	}

	public override void OnDeleted()
	{
		settings.Changed -= Refresh;
		base.OnDeleted();
	}

	protected abstract bool CanNavigate { get; }
	protected abstract Rect VisibleArea { get; }
	protected abstract Rect IncludeGraph( Rect bounds );
	protected abstract void DrawGraph( Painter painter );
	protected abstract void Navigate( Vector2 center, Vector2? size );

	private Vector2 Project( Vector2 point ) => point * scale + offset;
	private Rect Project( Rect rect ) => new( Project( rect.Position ), rect.Size * scale );

	// Keep a usable drag target even on a very large graph at maximum zoom.
	private Rect ViewBox( Rect visible )
	{
		var size = Vector2.Max( visible.Size * scale, new Vector2( 7 * ScaleToScreen ) );
		return new( Project( visible.Center ) - size * 0.5f, size );
	}

	protected void Backdrop( Painter painter, Rect bounds, Color color )
	{
		painter.Fill = color.WithAlpha( 0.55f );
		painter.Rect( Project( bounds ), 2 * ScaleToScreen );
	}

	protected void Link( Painter painter, Vector2 start, Vector2 end )
	{
		var from = Project( start );
		var to = Project( end );
		// At this scale short links only fill the gaps between adjacent cards.
		var minLength = 4 * ScaleToScreen;
		if ( (to - from).LengthSquared < minLength * minLength ) return;
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.23f ), ScaleToScreen );
		painter.Line( from, to );
	}

	protected void Card( Painter painter, Rect bounds, Color color, bool selected )
	{
		var rect = Project( bounds );
		rect.Size = Vector2.Max( rect.Size, new Vector2( 2 * ScaleToScreen ) );
		painter.Stroke = default;
		painter.Fill = selected ? Color.White : Color.Lerp( color, Color.White, 0.24f );
		painter.Rect( rect, rect.Height >= 4 * ScaleToScreen ? ScaleToScreen : 0 );
	}

	public override void OnDraw( Painter painter )
	{
		var size = Box.Rect.Size;
		var padding = 9 * ScaleToScreen;
		if ( size.x <= padding * 2 || size.y <= padding * 2 )
		{
			scale = 0;
			return;
		}

		// Keep the projection fixed under the pointer until the gesture ends.
		var visible = VisibleArea;
		if ( visible.Width <= 0 || visible.Height <= 0 ) return;
		if ( !IsDragging )
		{
			var bounds = IncludeGraph( visible );
			var fit = (size - padding * 2) / bounds.Size;
			scale = Math.Min( fit.x, fit.y );
			offset = size * 0.5f - bounds.Center * scale;
		}

		using var scope = painter.Scope();
		painter.Clip( new Rect( Vector2.Zero, size ).Grow( -2 * ScaleToScreen ) );
		painter.Stroke = default;
		DrawGraph( painter );

		var window = ViewBox( visible );
		painter.Fill = Color.White.WithAlpha( 0.09f );
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.85f ), ScaleToScreen );
		painter.Rect( window, 2 * ScaleToScreen );
		if ( IsDragging && !panning )
		{
			var accent = Color.FromBytes( 105, 159, 255 );
			painter.Fill = accent.WithAlpha( 0.25f );
			painter.Stroke = Stroke.Solid( accent, ScaleToScreen );
			painter.Rect( Rect.FromPoints( start, end ) );
		}
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		e.StopPropagation();
		if ( e.Button != "mouseleft" || IsDragging || scale <= 0 || !CanNavigate ) return;
		Focus();
		originalCenter = VisibleArea.Center;
		start = end = MousePosition;
		panning = !e.HasShift && ViewBox( VisibleArea ).IsInside( start );
		IsDragging = true;
		Style.Cursor = panning ? "grabbing" : "crosshair";
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		e.StopPropagation();
		if ( IsDragging ) MoveDrag();
		else Style.Cursor = ViewBox( VisibleArea ).IsInside( MousePosition ) && !e.HasShift ? "grab" : "crosshair";
	}

	private void MoveDrag()
	{
		end = new Rect( Vector2.Zero, Box.Rect.Size ).ClosestPoint( MousePosition );
		if ( panning && scale > 0 ) Navigate( originalCenter + (end - start) / scale, null );
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		e.StopPropagation();
		if ( e.Button != "mouseleft" || !IsDragging ) return;
		MoveDrag();
		IsDragging = false;
		Style.Cursor = null;
		if ( panning || scale <= 0 ) return;

		var area = Rect.FromPoints( start, end );
		Navigate( (area.Center - offset) / scale, area.Size.Length < 4 * ScaleToScreen ? null : area.Size / scale );
	}

	public void CancelDrag()
	{
		if ( !IsDragging ) return;
		IsDragging = false;
		Style.Cursor = null;
		if ( panning ) Navigate( originalCenter, null );
	}

	public override void Tick()
	{
		base.Tick();
		if ( IsDragging && (!HasActive || !HasFocus || !IsVisible) ) CancelDrag();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( IsDragging && e.Button == "escape" )
		{
			CancelDrag();
			e.StopPropagation = true;
			return;
		}
		base.OnButtonTyped( e );
	}

	protected override void OnRightClick( MousePanelEvent e ) => e.StopPropagation();
	protected override void OnDoubleClick( MousePanelEvent e ) => e.StopPropagation();
}
