using Sandbox.Engine;
using Sandbox.UI;
using System;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// The game's input from the widget it's played in, which is only part of a window. The widget passes on its buttons, wheel
/// and motion. What's typed while it has focus, and the mouse while it's captured, never get to widgets: the engine takes
/// them from the window (<see cref="SdlEvents"/>).
/// </summary>
internal sealed class PlayWidgetInput : IHostInputSurface
{
	static PlayWidgetInput current;

	readonly SceneRenderingWidget widget;

	// The window that has the mouse captured, which the widget may have left since
	IntPtr capturedWindow;

	// Fractions of a wheel notch not yet reported as a whole one
	Vector2 wheelNotches;

	PlayWidgetInput( SceneRenderingWidget widget )
	{
		this.widget = widget;
	}

	/// <summary>
	/// The play widget's input when this widget is the play widget, else null.
	/// </summary>
	internal static PlayWidgetInput For( SceneRenderingWidget widget ) => current is not null && current.widget == widget ? current : null;

	/// <summary>
	/// True while the play widget has game focus: its keys belong to the game, not the editor's shortcuts.
	/// </summary>
	internal static bool HasGameFocus => current is not null && WindowInput.HasMouseFocus();

	/// <summary>
	/// A widget became the play widget. Call before it gets focus.
	/// </summary>
	internal static void Attach( SceneRenderingWidget widget )
	{
		current = new PlayWidgetInput( widget );
		widget.MouseMove += current.OnMouseMove;
		widget.Focused += OnFocused;
		WindowInput.SetHostSurface( current );
	}

	/// <summary>
	/// The play widget stopped being it. Call after it lost game focus, which let the mouse go.
	/// </summary>
	internal static void Detach()
	{
		if ( current is null ) return;
		current.widget.MouseMove -= current.OnMouseMove;
		current.widget.Focused -= OnFocused;
		WindowInput.SetHostSurface( null );
		current = null;
	}

	/// <summary>
	/// A window is closing, while it can still let the mouse go.
	/// </summary>
	internal static void OnWindowClosing( WidgetWindow window )
	{
		if ( current is not null && current.capturedWindow != IntPtr.Zero && current.capturedWindow == window.Handle )
			WindowInput.SetRelativeMouseMode( false );
	}

	/// <summary>
	/// The game sets the cursor in this window, not the widgets.
	/// </summary>
	internal static bool OwnsCursor( WidgetWindow window ) => current is not null && WindowInput.HostHasCursor && current.HostWindow == window;

	// Keys held as the game takes over are let go in the game
	static void OnFocused( FocusChangeReason reason ) => WidgetInput.ForgetKeys();

	WidgetWindow HostWindow => widget.IsValid() ? widget.HostWindow : null;

	IntPtr IHostInputSurface.Window => HostWindow?.Handle ?? IntPtr.Zero;

	bool IHostInputSurface.SetMouseCapture( bool capture )
	{
		var window = capturedWindow != IntPtr.Zero ? capturedWindow : capture ? HostWindow?.Handle ?? IntPtr.Zero : IntPtr.Zero;
		if ( window == IntPtr.Zero ) return false;

		var captured = SdlWindow.SetRelativeMouseMode( window, capture );

		// A button held as it's captured is let go in the game
		if ( captured && capturedWindow == IntPtr.Zero ) WidgetInput.ReleaseGrab();

		capturedWindow = captured ? window : IntPtr.Zero;
		return captured;
	}

	void IHostInputSurface.WarpCursor( Vector2 position )
	{
		if ( HostWindow is not { } window ) return;
		position = ToWindow( position );
		Sdl.WarpMouseInWindow( window.Handle, position.x, position.y );
	}

	Vector2 IHostInputSurface.ToWindow( Vector2 position ) => ToWindow( position );

	Vector2 ToWindow( Vector2 position )
	{
		if ( HostWindow is not { } window ) return position;
		return window.PixelsToWindow( widget.WindowOffset * widget.DpiScale + position );
	}

	bool IHostInputSurface.HasCursor
	{
		get
		{
			if ( capturedWindow != IntPtr.Zero ) return true;

			// Something in front of the game that has a cursor of its own keeps it
			for ( var over = WidgetInput.Grabbed ?? WidgetInput.Hovered; over is { IsValid: true, IsWindow: false }; over = over.Parent )
			{
				if ( over == widget ) return true;
				if ( over.Cursor != CursorShape.None ) return false;
			}

			return false;
		}
	}

	// The game's surface is the widget's pixels
	Vector2 ToSurface( Vector2 widgetPosition )
	{
		var pixels = widgetPosition * widget.DpiScale;
		return new Vector2( (int)pixels.x, (int)pixels.y );
	}

	// The cursor's position while the widget has focus; GameMode reports it while it hasn't
	void OnMouseMove( Vector2 position )
	{
		if ( widget.IsFocused ) HostSurfaceInput.OnMousePosition( ToSurface( position ) );
	}

	internal void OnMouseButton( MouseButtons button, Vector2 position, bool down )
	{
		var code = button switch
		{
			MouseButtons.Left => NativeEngine.ButtonCode.MouseLeft,
			MouseButtons.Middle => NativeEngine.ButtonCode.MouseMiddle,
			MouseButtons.Right => NativeEngine.ButtonCode.MouseRight,
			MouseButtons.Back => NativeEngine.ButtonCode.MouseBack,
			MouseButtons.Forward => NativeEngine.ButtonCode.MouseForward,
			_ => NativeEngine.ButtonCode.BUTTON_CODE_INVALID
		};

		// A double click nobody took arrives again as a press
		if ( InputRouter.IsButtonDown( code ) == down ) return;

		HostSurfaceInput.OnMouseButton( code, down, ToSurface( position ), WidgetWindow.Clicks );
	}

	/// <summary>
	/// The wheel turned, 120 a notch.
	/// </summary>
	internal void OnMouseWheel( Vector2 delta )
	{
		var notches = delta / 120f;
		if ( notches == Vector2.Zero ) return;

		wheelNotches += notches;
		var ticksX = (int)wheelNotches.x;
		var ticksY = (int)wheelNotches.y;
		wheelNotches -= new Vector2( ticksX, ticksY );

		HostSurfaceInput.OnMouseWheel( notches, ticksX, ticksY );
	}
}
