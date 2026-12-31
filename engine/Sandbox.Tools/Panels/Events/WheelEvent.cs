namespace Editor;

/// <summary>
/// Information about a mouse wheel scroll event of a <see cref="Widget"/>.
/// </summary>
public ref struct WheelEvent
{
	readonly ref bool _accepted;

	internal WheelEvent( ref bool accepted, Vector2 delta, Vector2 localPosition, Vector2 screenPosition, KeyboardModifiers modifiers )
	{
		_accepted = ref accepted;
		AngleDelta = delta;
		Position = localPosition;
		GlobalPosition = screenPosition;
		KeyboardModifiers = modifiers;
	}

	/// <summary>
	/// How far the wheel turned: 120 a notch, positive away from the user.
	/// </summary>
	public readonly float Delta => AngleDelta.y;

	/// <summary>
	/// Both axes, 120 a notch.
	/// </summary>
	internal readonly Vector2 AngleDelta { get; }

	/// <inheritdoc cref="MouseEvent.LocalPosition"/>
	public readonly Vector2 Position { get; }

	/// <inheritdoc cref="MouseEvent.ScreenPosition"/>
	public readonly Vector2 GlobalPosition { get; }

	/// <inheritdoc cref="MouseEvent.Accepted"/>
	public bool Accepted
	{
		readonly get => _accepted;
		set => _accepted = value;
	}

	/// <summary>
	/// Keep the event from going on to the parent widget.
	/// </summary>
	public readonly void Accept() => _accepted = true;

	/// <summary>
	/// Let the event go on to the parent widget.
	/// </summary>
	public readonly void Ignore() => _accepted = false;

	/// <inheritdoc cref="MouseEvent.KeyboardModifiers"/>
	public KeyboardModifiers KeyboardModifiers { get; set; }

	/// <inheritdoc cref="MouseEvent.HasShift"/>
	public readonly bool HasShift => KeyboardModifiers.Contains( KeyboardModifiers.Shift );

	/// <inheritdoc cref="MouseEvent.HasCtrl"/>
	public readonly bool HasCtrl => KeyboardModifiers.Contains( KeyboardModifiers.Ctrl );

	/// <inheritdoc cref="MouseEvent.HasAlt"/>
	public readonly bool HasAlt => KeyboardModifiers.Contains( KeyboardModifiers.Alt );
}
