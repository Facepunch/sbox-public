using System;

namespace Editor;

/// <summary>
/// A popup widget that automatically deletes itself once it stops being visible
/// </summary>
public class PopupWidget : Widget
{
	public bool PreventDestruction = false;

	public Action OnLostFocus { get; set; }

	public PopupWidget( Widget widget ) : base( widget )
	{
		WindowFlags = WindowFlags.Popup;
		DeleteOnClose = true;
		MouseTracking = true;
	}

	protected override void OnVisibilityChanged( bool visible )
	{
		base.OnVisibilityChanged( visible );

		if ( !visible && !PreventDestruction )
		{
			OnLostFocus?.Invoke();
			Destroy();
		}
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;

		Theme.DrawPopup( LocalRect );
	}

	public void OpenAtCursor( bool animate = true, Vector2? offset = null )
	{
		var offsetActual = Vector2.Zero;
		if ( offset.HasValue ) offsetActual = offset.Value;

		var pos = Application.CursorPosition + offsetActual;

		OpenAt( pos, animate );
	}

	public void OpenAt( Vector2 position, bool animate = true, Vector2? animateOffset = null )
	{
		FadesIn = animate;
		Position = position;

		Show();

		ConstrainToScreen();

		if ( animate )
		{
			var offset = animateOffset ?? new Vector2( 0, -6 );
			Animate.Add( this, 0.14f, Position.y + offset.y, Position.y, y => { Position = Position.WithY( y ); OnMoved(); }, "ease-out" );
			Animate.Add( this, 0.14f, Position.x + offset.x, Position.x, x => { Position = Position.WithX( x ); OnMoved(); }, "ease-out" );
		}
	}

	/// <summary>
	/// Open the window this many pixels below the cursor.
	/// </summary>
	public void OpenBelowCursor( float distance, float centering = 0.5f )
	{
		Show();
		Position = Application.CursorPosition - Size * new Vector2( centering, 0.0f ) + new Vector2( 0, distance );
		ConstrainToScreen();
	}
}



