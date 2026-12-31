using Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>
/// Base for pannable, zoomable graph-space canvases. Owns the view transform,
/// smooth cursor-anchored zooming, panning and fit framing so every canvas
/// looks and feels the same. Derived classes implement <see cref="Fit"/> and
/// <see cref="PaintCanvas"/> and work in graph units.
/// </summary>
internal abstract class GraphViewport : Panel
{
	/// <summary>Selection pink used across all node editors.</summary>
	protected static readonly Color SelectionColor = Color.Parse( "#ff99c8" ) ?? default;

	protected readonly Window Editor;

	/// <summary>View centre in graph units.</summary>
	protected internal Vector2 ViewCenter { get; private set; }

	/// <summary>Pixels per graph unit. Zero until the first fit.</summary>
	protected internal float Zoom { get; private set; }

	private Vector2 _centerTarget;
	private float _zoomTarget;
	private Vector2? _zoomAnchor;
	private Vector2 _zoomAnchorGraph;
	private bool _panning;
	private Vector2 _lastMouse;

	/// <summary>Graph-space y grows up the screen instead of down.</summary>
	protected virtual bool FlipY => false;

	/// <summary>Locks the view to the x axis for one-dimensional canvases.</summary>
	protected virtual bool LockY => false;

	protected virtual float MinZoom => 0.2f;
	protected virtual float MaxZoom => 2.5f;

	// Limits may adapt to content, so never let a shifting floor shove the
	// current view — it only stops you zooming further out from where you are.
	private float ClampZoom( float zoom ) => Math.Clamp( zoom, MathF.Max( 0.000001f, MathF.Min( MinZoom, _zoomTarget ) ), MaxZoom );

	protected GraphViewport( Window window )
	{
		Editor = window;
		AcceptsFocus = true;
		Style.FlexGrow = 1;
		Style.MinHeight = 0;
		Style.MinWidth = 0;
		Style.PointerEvents = PointerEvents.All;
		Style.Overflow = OverflowMode.Hidden;
	}

	protected Rect LocalRect => new( Vector2.Zero, Box.Rect.Size * ScaleFromScreen );
	protected float Width => LocalRect.Width;
	protected float Height => LocalRect.Height;
	protected Vector2 Pointer => MousePosition * ScaleFromScreen;

	protected Vector2 ToCanvas( Vector2 p )
	{
		var d = (p - ViewCenter) * Zoom;
		return LocalRect.Size * 0.5f + (FlipY ? new Vector2( d.x, -d.y ) : d);
	}

	protected Vector2 FromCanvas( Vector2 s )
	{
		var d = (s - LocalRect.Size * 0.5f) / Zoom;
		return ViewCenter + (FlipY ? new Vector2( d.x, -d.y ) : d);
	}

	protected Rect ToCanvas( Rect r ) => new( ToCanvas( r.TopLeft ), r.Size * Zoom );

	/// <summary>Frame everything - called on F, Fit View and before the first paint.</summary>
	protected abstract void Fit();

	internal void FitView() => Fit();

	protected abstract void PaintCanvas( Painter painter );

	/// <summary>Smoothly bring the view to the given centre and zoom.</summary>
	protected void FrameView( Vector2 center, float zoom )
	{
		_centerTarget = LockY ? center.WithY( 0 ) : center;
		_zoomTarget = ClampZoom( zoom );
		_zoomAnchor = null;

		if ( Zoom <= 0 )
		{
			ViewCenter = _centerTarget;
			Zoom = _zoomTarget;
		}
	}

	protected void PanTo( Vector2 center )
	{
		_centerTarget = ViewCenter = center;
		_zoomTarget = Zoom;
		_zoomAnchor = null;
	}

	/// <summary>Snap straight to a remembered view - used when a page reopens.</summary>
	internal void RestoreView( Vector2 center, float zoom ) => FrameView( center, zoom );

	private float _lastHeight;

	// The secondary pane takes space from the bottom. Keep the top edge fixed
	// when a selection opens or closes it, including during a smooth zoom.
	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		var height = rect.Height * ScaleFromScreen;
		if ( height <= 0 || height == _lastHeight ) return;
		if ( _lastHeight > 0 && Zoom > 0 && !LockY )
		{
			var delta = (height - _lastHeight) * (FlipY ? -0.5f : 0.5f);
			ViewCenter += new Vector2( 0, delta / Zoom );
			_centerTarget += new Vector2( 0, delta / _zoomTarget );
		}
		_lastHeight = height;
	}

	public override void Tick()
	{
		base.Tick();
		if ( _panning && !HasActive ) EndPan();
		if ( Zoom <= 0 )
			return;

		if ( ViewCenter.Distance( _centerTarget ) * Zoom < 0.5f && MathF.Abs( MathF.Log( _zoomTarget / Zoom ) ) < 0.002f )
		{
			_zoomAnchor = null;
			return;
		}

		var t = 1f - MathF.Exp( -RealTime.Delta * 20f );
		Zoom = MathF.Exp( MathX.Lerp( MathF.Log( Zoom ), MathF.Log( _zoomTarget ), t ) );

		if ( _zoomAnchor is { } anchor )
		{
			// Keep the graph point under the cursor pinned while the zoom eases in
			var d = (anchor - LocalRect.Size * 0.5f) / Zoom;
			ViewCenter = _zoomAnchorGraph - (FlipY ? new Vector2( d.x, -d.y ) : d);
			if ( LockY ) ViewCenter = ViewCenter.WithY( 0 );
			_centerTarget = ViewCenter;
		}
		else
		{
			ViewCenter = Vector2.Lerp( ViewCenter, _centerTarget, t );
		}
	}

	protected bool IsPanning => _panning;

	protected void StartPan( Vector2 position )
	{
		_panning = true;
		_lastMouse = position;
		Style.Cursor = "grabbing";
	}

	private void EndPan()
	{
		_panning = false;
		Style.Cursor = "default";
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button != "mousemiddle" ) return;
		Focus();
		StartPan( Pointer );
		e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( !_panning || Zoom <= 0 ) return;

		var delta = (Pointer - _lastMouse) / Zoom;
		_lastMouse = Pointer;
		if ( FlipY ) delta.y = -delta.y;
		if ( LockY ) delta.y = 0;

		PanTo( ViewCenter - delta );
		e.StopPropagation();
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( _panning ) EndPan();
	}

	public override void OnMouseWheel( Vector2 value )
	{
		if ( Zoom <= 0 || _panning ) return;
		_zoomTarget = ClampZoom( _zoomTarget * MathF.Pow( 1.15f, Math.Clamp( -value.y, -5, 5 ) ) );
		_zoomAnchor = Pointer;
		_zoomAnchorGraph = FromCanvas( Pointer );
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button != "f" )
		{
			base.OnButtonTyped( e );
			return;
		}

		Fit();
		e.StopPropagation = true;
	}

	public sealed override void OnDraw( Painter painter )
	{
		if ( Width <= 0 || Height <= 0 ) return;
		if ( Zoom <= 0 ) Fit();

		using var scope = painter.Scope();
		painter.Scale( ScaleToScreen );
		painter.Clip( LocalRect );
		painter.Fill = GraphColors.Background;
		painter.Rect( LocalRect );
		PaintCanvas( painter );
	}
}
