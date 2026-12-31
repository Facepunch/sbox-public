using System;

namespace Editor;

internal enum WidgetWindowState
{
	Normal,
	Minimized,
	Maximized
}

/// <summary>
/// The operating system's side of a widget that's a window. Positions and sizes are in UI units, of the area inside any
/// title bar.
/// </summary>
internal interface IWidgetWindow : IDisposable
{
	/// <summary>
	/// Where it is. Setting it doesn't report back to the widget.
	/// </summary>
	LayoutRect Geometry { get; set; }

	/// <summary>
	/// How many pixels a unit is.
	/// </summary>
	float Scale { get; }

	string Title { set; }
	float Opacity { set; }
	WidgetWindowState State { get; set; }

	/// <summary>
	/// Whether it has been on screen. It waits until there's something in it.
	/// </summary>
	bool HasAppeared { get; }

	/// <summary>
	/// Whether the operating system is sending the keyboard to this window.
	/// </summary>
	bool IsFocused { get; }

	void SetSizeLimits( LayoutSize min, LayoutSize max );

	/// <summary>
	/// The widget's icon changed.
	/// </summary>
	void UpdateIcon();

	void Show( bool activate );
	void Hide();

	/// <summary>
	/// Ask for the keyboard. It's told when that happens.
	/// </summary>
	void Activate();

	/// <summary>
	/// Keep the mouse coming here while a button is held, wherever it goes.
	/// </summary>
	void CaptureMouse( bool capture );

	void Raise();
	void Lower();
}
