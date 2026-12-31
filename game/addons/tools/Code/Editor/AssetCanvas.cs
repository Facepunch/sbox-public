namespace Editor;

/// <summary>
/// Track a press with the visible cursor. Stop the parent scroll panel from taking the drag.
/// Panel input sends movement and release to the active panel, even outside its bounds.
/// </summary>
public abstract class AssetDragPanel : Panel
{
	private string button;
	protected bool Tracking => button != null;

	protected void TrackPointer( MousePanelEvent e )
	{
		button = e.Button;
		e.StopPropagation();
	}

	protected sealed override void OnMouseUp( MousePanelEvent e )
	{
		if ( button != e.Button ) return;
		button = null;
		PointerReleased( e );
	}

	protected virtual void PointerReleased( MousePanelEvent e ) { }
	protected virtual void PointerCancelled() { }

	protected void CancelPointer()
	{
		if ( !Tracking ) return;
		button = null;
		PointerCancelled();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( Tracking && e.Button == "escape" )
		{
			CancelPointer();
			e.StopPropagation = true;
			return;
		}
		base.OnButtonTyped( e );
	}

	public override void Tick()
	{
		base.Tick();
		if ( Tracking && !HasActive ) CancelPointer();
	}
}

/// <summary>Draw and hit-test in logical pixels, including in floating high-DPI windows.</summary>
public abstract class AssetCanvas : AssetDragPanel
{
	protected Vector2 Pointer => MousePosition * ScaleFromScreen;
	protected Vector2 Size => Box.Rect.Size * ScaleFromScreen;
	protected Rect Bounds => new( Vector2.Zero, Size );

	protected AssetCanvas()
	{
		AddClass( "asset-canvas" );
		AcceptsFocus = true;
	}

	public sealed override void OnDraw( Painter painter )
	{
		using var scope = painter.Scope();
		painter.Scale( ScaleToScreen );
		painter.Clip( Bounds );
		DrawCanvas( painter );
	}

	protected abstract void DrawCanvas( Painter painter );
}
