using System;

namespace Editor;

/// <summary>
/// Information about a <see cref="Widget"/>s mouse event.
/// </summary>
public ref struct MouseEvent
{
	readonly ref bool _accepted;

	internal MouseEvent( ref bool accepted, in PointerState pointer, MouseButtons button, Vector2 localPosition )
	{
		_accepted = ref accepted;
		Button = button;
		ButtonState = pointer.Buttons;
		LocalPosition = localPosition;
		WindowPosition = pointer.WindowPosition;
		ScreenPosition = pointer.ScreenPosition;
		KeyboardModifiers = pointer.Modifiers;
	}

	/// <summary>
	/// Whether the event was triggered by the left mouse button.
	/// </summary>
	public readonly bool LeftMouseButton => (Button == MouseButtons.Left);

	/// <summary>
	/// Whether the event was triggered by the right mouse button.
	/// </summary>
	public readonly bool RightMouseButton => (Button == MouseButtons.Right);

	/// <summary>
	/// Whether the event was triggered by the middle mouse button.
	/// </summary>
	public readonly bool MiddleMouseButton => (Button == MouseButtons.Middle);

	/// <summary>
	/// The current mouse button state.
	/// </summary>
	public readonly MouseButtons ButtonState { get; }

	/// <summary>
	/// The mouse button that triggered the event.
	/// </summary>
	public readonly MouseButtons Button { get; }

	/// <summary>
	/// Position of the mouse cursor relative to the widgets top left corner.
	/// </summary>
	public readonly Vector2 LocalPosition { get; }

	/// <summary>
	/// Position of the mouse cursor relative to the top left corner of the window the widget belongs to.
	/// </summary>
	public readonly Vector2 WindowPosition { get; }

	/// <summary>
	/// Absolute position of the mouse cursor on the screen.
	/// </summary>
	public readonly Vector2 ScreenPosition { get; }

	/// <summary>
	/// The keyboard modifier keys that were held down at the moment the event triggered.
	/// </summary>
	public KeyboardModifiers KeyboardModifiers { get; set; }

	/// <summary>
	/// Whether <c>Shift</c> key was being held down at the time of the event.
	/// </summary>
	public readonly bool HasShift => KeyboardModifiers.Contains( KeyboardModifiers.Shift );

	/// <summary>
	/// Whether <c>Control</c> key was being held down at the time of the event.
	/// </summary>
	public readonly bool HasCtrl => KeyboardModifiers.Contains( KeyboardModifiers.Ctrl );

	/// <summary>
	/// Whether <c>Alt</c> key was being held down at the time of the event.
	/// </summary>
	public readonly bool HasAlt => KeyboardModifiers.Contains( KeyboardModifiers.Alt );

	/// <summary>
	/// Whether this event should be propagated to parent widgets (<see langword="false"/>) or not (<see langword="true"/>).
	/// </summary>
	public readonly bool Accepted
	{
		get => _accepted;
		set => _accepted = value;
	}

	/// <summary>
	/// Whether this mouse event was a double click.
	/// </summary>
	public bool IsDoubleClick { get; internal set; }
}

/// <summary>
/// Information about a <see cref="Widget"/>s context menu event.
/// </summary>
public ref struct ContextMenuEvent
{
	readonly ref bool _accepted;

	internal ContextMenuEvent( ref bool accepted, Vector2 localPosition, Vector2 screenPosition )
	{
		_accepted = ref accepted;
		LocalPosition = localPosition;
		ScreenPosition = screenPosition;
	}

	/// <inheritdoc cref="MouseEvent.LocalPosition"/>
	public readonly Vector2 LocalPosition { get; }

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
/// Where the mouse is and what's held down, as an event is sent.
/// </summary>
internal readonly record struct PointerState( Vector2 WindowPosition, Vector2 ScreenPosition, MouseButtons Buttons, KeyboardModifiers Modifiers );
