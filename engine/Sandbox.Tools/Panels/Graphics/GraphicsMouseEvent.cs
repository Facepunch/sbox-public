namespace Editor;

/// <summary>
/// Information about a <see cref="GraphicsItem"/>s mouse click event.
/// </summary>
public ref partial struct GraphicsMouseEvent
{
	readonly ref bool _accepted;

	internal GraphicsMouseEvent( ref bool accepted, in ScenePointer pointer, Vector2 localPosition )
	{
		_accepted = ref accepted;
		Widget = pointer.View;
		Buttons = pointer.Buttons;
		Button = pointer.Button;
		LocalPosition = localPosition;
		ScenePosition = pointer.ScenePosition;
		ScreenPosition = pointer.ScreenPosition;
		KeyboardModifiers = pointer.Modifiers;
	}

	/// <summary>
	/// The view the mouse is in.
	/// </summary>
	internal Widget Widget { get; }

	// Button seems to be used for release so check both
	/// <inheritdoc cref="MouseEvent.LeftMouseButton"/>
	public readonly bool LeftMouseButton => (Buttons & MouseButtons.Left) != 0 || (Button == MouseButtons.Left);

	/// <inheritdoc cref="MouseEvent.RightMouseButton"/>
	public readonly bool RightMouseButton => (Buttons & MouseButtons.Right) != 0 || (Button == MouseButtons.Right);

	/// <inheritdoc cref="MouseEvent.MiddleMouseButton"/>
	public readonly bool MiddleMouseButton => (Buttons & MouseButtons.Middle) != 0 || (Button == MouseButtons.Middle);

	/// <inheritdoc cref="MouseEvent.ButtonState"/>
	public readonly MouseButtons Buttons { get; }

	/// <inheritdoc cref="MouseEvent.Button"/>
	public readonly MouseButtons Button { get; }

	/// <inheritdoc cref="MouseEvent.LocalPosition"/>
	public readonly Vector2 LocalPosition { get; }

	/// <summary>
	/// Position of the mouse cursor within the <see cref="GraphicsScene"/>.
	/// </summary>
	public readonly Vector2 ScenePosition { get; }

	/// <inheritdoc cref="MouseEvent.ScreenPosition"/>
	public readonly Vector2 ScreenPosition { get; }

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
		get => _accepted;
		set => _accepted = value;
	}
}

/// <summary>
/// Information about a <see cref="GraphicsItem"/>s mouse hover event.
/// </summary>
public ref struct GraphicsHoverEvent
{
	readonly ref bool _accepted;

	internal GraphicsHoverEvent( ref bool accepted, in ScenePointer pointer, Vector2 localPosition )
	{
		_accepted = ref accepted;
		LocalPosition = localPosition;
		ScenePosition = pointer.ScenePosition;
		ScreenPosition = pointer.ScreenPosition;
	}

	/// <inheritdoc cref="MouseEvent.LocalPosition"/>
	public readonly Vector2 LocalPosition { get; }

	/// <inheritdoc cref="GraphicsMouseEvent.ScenePosition"/>
	public readonly Vector2 ScenePosition { get; }

	/// <inheritdoc cref="MouseEvent.ScreenPosition"/>
	public readonly Vector2 ScreenPosition { get; }

	/// <inheritdoc cref="MouseEvent.Accepted"/>
	public readonly bool Accepted
	{
		get => _accepted;
		set => _accepted = value;
	}
}

/// <summary>
/// Where the mouse is in a scene and what's held down, as an event is sent to its items.
/// </summary>
internal readonly record struct ScenePointer( GraphicsView View, Vector2 ScenePosition, Vector2 ScreenPosition, MouseButtons Button, MouseButtons Buttons, KeyboardModifiers Modifiers );
