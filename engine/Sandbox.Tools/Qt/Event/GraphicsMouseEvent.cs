namespace Editor;

/// <summary>
/// Information about a <see cref="GraphicsItem"/>s mouse click event.
/// </summary>
public ref struct GraphicsMouseEvent
{
	internal QGraphicsSceneMouseEvent ptr;

	internal GraphicsMouseEvent( QGraphicsSceneMouseEvent ptr )
	{
		this.ptr = ptr;
		KeyboardModifiers = QtHelpers.Translate( ptr.modifiers() );
	}

	// Button seems to be used for release so check both
	/// <inheritdoc cref="MouseEvent.LeftMouseButton"/>
	public readonly bool LeftMouseButton => (Buttons & MouseButtons.Left) != 0 || (Button == MouseButtons.Left);

	/// <inheritdoc cref="MouseEvent.RightMouseButton"/>
	public readonly bool RightMouseButton => (Buttons & MouseButtons.Right) != 0 || (Button == MouseButtons.Right);

	/// <inheritdoc cref="MouseEvent.MiddleMouseButton"/>
	public readonly bool MiddleMouseButton => (Buttons & MouseButtons.Middle) != 0 || (Button == MouseButtons.Middle);

	/// <inheritdoc cref="MouseEvent.ButtonState"/>
	public readonly MouseButtons Buttons => ptr.buttons();

	/// <inheritdoc cref="MouseEvent.Button"/>
	public readonly MouseButtons Button => ptr.button();

	/// <inheritdoc cref="MouseEvent.LocalPosition"/>
	public readonly Vector2 LocalPosition => (Vector2)ptr.pos();

	/// <summary>
	/// Position of the mouse cursor within the <see cref="GraphicsScene"/>.
	/// </summary>
	public readonly Vector2 ScenePosition => (Vector2)ptr.scenePos();

	/// <inheritdoc cref="MouseEvent.ScreenPosition"/>
	public readonly Vector2 ScreenPosition => (Vector2)ptr.screenPos();

	/// <inheritdoc cref="MouseEvent.KeyboardModifiers"/>
	public KeyboardModifiers KeyboardModifiers { get; set; }

	/// <inheritdoc cref="MouseEvent.HasShift"/>
	public readonly bool HasShift => KeyboardModifiers.Contains( KeyboardModifiers.Shift );

	/// <inheritdoc cref="MouseEvent.HasCtrl"/>
	public readonly bool HasCtrl => KeyboardModifiers.Contains( KeyboardModifiers.Ctrl );

	/// <inheritdoc cref="MouseEvent.HasAlt"/>
	public readonly bool HasAlt => KeyboardModifiers.Contains( KeyboardModifiers.Alt );

	/// <inheritdoc cref="MouseEvent.Accepted"/>
	public readonly bool Accepted
	{
		get => ptr.isAccepted();
		set => ptr.setAccepted( value );
	}
}

/// <summary>
/// Information about a <see cref="GraphicsItem"/>s mouse hover event.
/// </summary>
public ref struct GraphicsHoverEvent
{
	internal QGraphicsSceneHoverEvent ptr;

	/// <inheritdoc cref="MouseEvent.LocalPosition"/>
	public readonly Vector2 LocalPosition => (Vector2)ptr.pos();

	/// <inheritdoc cref="GraphicsMouseEvent.ScenePosition"/>
	public readonly Vector2 ScenePosition => (Vector2)ptr.scenePos();

	/// <inheritdoc cref="MouseEvent.ScreenPosition"/>
	public readonly Vector2 ScreenPosition => (Vector2)ptr.screenPos();

	/// <inheritdoc cref="MouseEvent.Accepted"/>
	public readonly bool Accepted
	{
		get => ptr.isAccepted();
		set => ptr.setAccepted( value );
	}
}
