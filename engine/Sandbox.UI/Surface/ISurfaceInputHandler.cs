using NativeEngine;

namespace Sandbox.UI;

/// <summary>
/// Hears a window's input before its panels do, and can keep it from them. For a toolkit with its own idea of focus,
/// mouse capture and event order. Positions are in surface pixels.
/// </summary>
internal interface ISurfaceInputHandler
{
	/// <summary>
	/// The mouse moved. While a button is held it can be outside the window.
	/// </summary>
	void MouseMoved( Vector2 position );

	/// <summary>
	/// The mouse went somewhere else.
	/// </summary>
	void MouseLeft();

	/// <summary>
	/// A mouse button went down or up. True keeps it from the panels.
	/// </summary>
	bool MouseButton( ButtonCode button, bool down, int clicks, KeyboardModifiers modifiers );

	/// <summary>
	/// The wheel turned, in notches. True keeps it from the panels.
	/// </summary>
	bool MouseWheel( Vector2 delta, KeyboardModifiers modifiers );

	/// <summary>
	/// A key went down or up. True keeps it from the panels.
	/// </summary>
	bool Key( in SurfaceKey key );

	/// <summary>
	/// Text was typed, after the key that typed it. True keeps it from the panels.
	/// </summary>
	bool Text( string text );

	/// <summary>
	/// What an input method is composing changed. Empty when it's done. True keeps it from the panels.
	/// </summary>
	bool Composition( string text ) => false;

	/// <summary>
	/// Where text is being typed, for an input method to open beside. Null leaves it to the panels.
	/// </summary>
	Rect? CaretRect => null;

	/// <summary>
	/// Something else has to be dealt with first, so the window can't be moved or resized by its frame either.
	/// </summary>
	bool IsBlocked { get; }

	/// <summary>
	/// The window took or lost the keyboard.
	/// </summary>
	void FocusChanged( bool focused );

	/// <summary>
	/// The system is dragging files or text in over the window. True keeps it from the panels.
	/// </summary>
	bool DragEnter( IReadOnlyList<string> files, string text ) => false;

	/// <summary>
	/// The drag moved. Returns what dropping it there would do, or null if the panels have it.
	/// </summary>
	DropAction? DragOver( Vector2 position ) => null;

	/// <summary>
	/// The drag left without dropping.
	/// </summary>
	void DragLeave() { }

	/// <summary>
	/// It was dropped. Returns what was done with it, or null if the panels have it.
	/// </summary>
	DropAction? Drop( Vector2 position ) => null;

	/// <summary>
	/// Something else is setting the cursor over the window, so the panels' isn't used.
	/// </summary>
	bool OwnsCursor => false;
}

/// <summary>
/// A key a window reported.
/// </summary>
/// <param name="Button">Where it is on the keyboard.</param>
/// <param name="Down">It went down.</param>
/// <param name="Modifiers">What was held with it.</param>
/// <param name="Repeat">It's being held down.</param>
/// <param name="ScanCode">The scan code, as the platform numbers them.</param>
internal readonly record struct SurfaceKey( ButtonCode Button, bool Down, KeyboardModifiers Modifiers, bool Repeat = false, uint ScanCode = 0 );
