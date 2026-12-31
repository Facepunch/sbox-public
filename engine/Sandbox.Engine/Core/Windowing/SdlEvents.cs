using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.UI;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sandbox.Engine;

/// <summary>
/// Pumps bounded batches from the process-wide SDL queue on the main thread and routes events to their window.
/// </summary>
[SkipHotload]
internal static class SdlEvents
{
	static bool polling;
	static bool dispatching;
	static bool ignoringInput;
	static bool ignoreNextRelativeMouseMove;
	static long lastInput;

	internal static double SecondsSinceInput => Stopwatch.GetElapsedTime( lastInput ).TotalSeconds;

	// Ignore small stick movements on an idle controller.
	internal static bool IsUserInput( in Sdl.Event e ) =>
		e.Type is Sdl.EventType.KeyDown or Sdl.EventType.KeyUp or Sdl.EventType.TextInput or Sdl.EventType.TextEditing
			or Sdl.EventType.MouseMotion or Sdl.EventType.MouseButtonDown or Sdl.EventType.MouseButtonUp or Sdl.EventType.MouseWheel
			or Sdl.EventType.GamepadButtonDown or Sdl.EventType.GamepadButtonUp
		|| (e.Type == Sdl.EventType.GamepadAxisMotion && Math.Abs( (int)e.GamepadAxis.Value ) > 8192);

	/// <summary>
	/// Pump events on the main thread, stopping after a 5 ms processing budget. Nested polls return immediately.
	/// </summary>
	internal static void Poll()
	{
		ThreadSafe.AssertIsMainThread();
		// Modal window callbacks can run a nested frame while SDL is pumping OS messages.
		if ( polling ) return;
		polling = true;
		try
		{
			var started = Stopwatch.GetTimestamp();
			while ( Sdl.PollEvent( out var e ) )
			{
				try
				{
					dispatching = true;
					Dispatch( e );
				}
				catch ( Exception exception ) { Log.Warning( exception, $"SDL event {e.Type} failed" ); }
				finally { dispatching = false; }
				// Leave time for the frame even if events arrive faster than we can process them.
				if ( e.Type == Sdl.EventType.Quit || Stopwatch.GetElapsedTime( started ).TotalMilliseconds > 5 ) break;
			}
		}
		finally
		{
			polling = false;
			WindowInput.UpdateApplicationState();
		}
	}

	/// <summary>
	/// <see cref="Poll"/> for something that waits inside an event handler, such as a menu opened by a click or a drag. Without
	/// input, nothing can be clicked, typed or closed meanwhile. Does nothing if SDL itself is on the stack.
	/// </summary>
	internal static void PollNested( bool input = true )
	{
		if ( polling && !dispatching ) return;

		var (wasPolling, wasDispatching, wasIgnoring) = (polling, dispatching, ignoringInput);
		(polling, dispatching, ignoringInput) = (false, false, !input);
		try
		{
			Poll();
		}
		finally
		{
			(polling, dispatching, ignoringInput) = (wasPolling, wasDispatching, wasIgnoring);
		}
	}

	internal static unsafe void Dispatch( Sdl.Event e )
	{
		if ( IsUserInput( e ) ) lastInput = Stopwatch.GetTimestamp();

		if ( ignoringInput && (IsUserInput( e ) || e.Type == Sdl.EventType.WindowCloseRequested) ) return;

		var window = Sdl.GetWindowFromEvent( (IntPtr)(&e) );
		if ( e.Type is Sdl.EventType.WindowFocusGained or Sdl.EventType.WindowFocusLost )
			WindowInput.UpdateApplicationState( lostFocusWindow: e.Type == Sdl.EventType.WindowFocusLost ? window : IntPtr.Zero );

		if ( window != IntPtr.Zero && PanelWindowInput.IsPanelWindow( window ) && !HostTakes( window, in e ) )
		{
			PanelWindowInput.OnEvent( window, in e );
			if ( window == WindowInput.HostWindow ) AfterHostEvent( in e );
			return;
		}

		// Relative motion isn't scaled: it's how far the mouse moved, not a position
		var toPixels = GameWindow.PixelsPerCoordinate( window );

		switch ( e.Type )
		{
			case Sdl.EventType.WindowResized:
			case Sdl.EventType.WindowPixelSizeChanged:
			case Sdl.EventType.WindowMaximized:
			case Sdl.EventType.WindowRestored:
				if ( GameWindow.Current is { } game && game.Handle == window ) game.InvalidateWindowMode();
				break;
			case Sdl.EventType.KeyDown:
			case Sdl.EventType.KeyUp:
				if ( !WindowInput.HasMouseFocus() ) break;
				var scanCode = Sandbox.Engine.KeyTranslation.ScanCodeToButtonCode( e.Key.Scancode );
				var repeat = e.Key.Repeat != 0 && scanCode is not (ButtonCode.KEY_LSHIFT or ButtonCode.KEY_RSHIFT);
				InputRouter.OnKey( scanCode, Sandbox.Engine.KeyTranslation.KeyCodeToButtonCode( e.Key.Key ), e.Type == Sdl.EventType.KeyDown, repeat );
				break;
			case Sdl.EventType.TextInput: InputRouter.OnText( Marshal.PtrToStringUTF8( e.Text.Text ) ); break;
			case Sdl.EventType.TextEditing: InputRouter.OnImeComposition( Marshal.PtrToStringUTF8( e.Edit.Text ) ); break;
			case Sdl.EventType.DropFile: InputRouter.OnDropFile( Marshal.PtrToStringUTF8( e.Drop.Data ) ); break;
			case Sdl.EventType.DropText: InputRouter.OnDropText( Marshal.PtrToStringUTF8( e.Drop.Data ) ); break;
			case Sdl.EventType.DropComplete: InputRouter.OnDropComplete( e.Drop.X * toPixels, e.Drop.Y * toPixels ); break;
			case Sdl.EventType.MouseMotion:
				if ( WindowInput.GetRelativeMouseMode() )
				{
					if ( !ignoreNextRelativeMouseMove ) HostSurfaceInput.OnMouseMotion( new Vector2( e.Motion.XRel, e.Motion.YRel ) );
					ignoreNextRelativeMouseMove = false;
				}
				else if ( WindowInput.HasMouseFocus() )
				{
					ignoreNextRelativeMouseMove = false;
					InputRouter.OnMousePositionChange( e.Motion.X * toPixels, e.Motion.Y * toPixels, e.Motion.XRel * toPixels, e.Motion.YRel * toPixels );
				}
				break;
			case Sdl.EventType.MouseButtonDown:
			case Sdl.EventType.MouseButtonUp:
				// Motion is dropped while unfocused and SDL won't resend an unchanged position on refocus,
				// so the click that activates the window would land wherever the cursor last was.
				var clickPosition = new Vector2( e.Button.X, e.Button.Y ) * toPixels;
				if ( !WindowInput.GetRelativeMouseMode() && InputRouter.MouseCursorPosition != clickPosition )
					InputRouter.OnMousePositionChange( clickPosition.x, clickPosition.y, 0, 0 );
				var button = MouseButton( e.Button.Button );
				if ( button != ButtonCode.BUTTON_CODE_INVALID ) InputRouter.OnMouseButton( button, e.Type == Sdl.EventType.MouseButtonDown, e.Button.Clicks );
				break;
			case Sdl.EventType.MouseWheel:
				var wheel = WheelDelta( e.Wheel );
				if ( wheel != Vector2.Zero ) InputRouter.OnMouseWheel( wheel.x, wheel.y, WheelFlip( e.Wheel ) * e.Wheel.IntegerX, WheelFlip( e.Wheel ) * e.Wheel.IntegerY );
				break;
			case Sdl.EventType.Quit: InputRouter.CloseApplication(); break;
			case Sdl.EventType.WindowCloseRequested:
				if ( GameWindow.Current is { } closingGame && closingGame.Handle == window ) InputRouter.CloseApplication();
				break;
			case Sdl.EventType.WindowFocusGained:
				// Avoid a jump from the first captured motion after switching windows.
				ignoreNextRelativeMouseMove = true;
				break;
			case Sdl.EventType.GamepadAdded: SdlGamepads.Connect( e.GamepadDevice.Which ); break;
			case Sdl.EventType.GamepadRemoved: SdlGamepads.Disconnect( e.GamepadDevice.Which ); break;
			case Sdl.EventType.AudioDeviceAdded:
			case Sdl.EventType.AudioDeviceRemoved:
				VoiceManager.OnAudioDevicesChanged();
				break;
			case Sdl.EventType.GamepadButtonDown:
			case Sdl.EventType.GamepadButtonUp:
				InputRouter.OnGameControllerButton( (int)e.GamepadButton.Which, (GameControllerCode)e.GamepadButton.Button, e.Type == Sdl.EventType.GamepadButtonDown );
				break;
			case Sdl.EventType.GamepadAxisMotion:
				InputRouter.OnGameControllerAxis( (int)e.GamepadAxis.Which, (GameControllerAxis)e.GamepadAxis.Axis, e.GamepadAxis.Value );
				break;
		}
	}

	/// <summary>
	/// Whether an event of a panel window is for the game played inside it (<see cref="IHostInputSurface.Window"/>): what's
	/// typed while it has focus, and the mouse too while that's captured.
	/// </summary>
	static bool HostTakes( IntPtr window, in Sdl.Event e )
	{
		if ( window != WindowInput.HostWindow || !WindowInput.HasMouseFocus() ) return false;

		return e.Type switch
		{
			Sdl.EventType.KeyDown or Sdl.EventType.KeyUp or Sdl.EventType.TextInput or Sdl.EventType.TextEditing => true,
			Sdl.EventType.MouseMotion or Sdl.EventType.MouseButtonDown or Sdl.EventType.MouseButtonUp or Sdl.EventType.MouseWheel => WindowInput.GetRelativeMouseMode(),
			_ => false
		};
	}

	/// <summary>
	/// What the game has to know about an event the window it's in was given.
	/// </summary>
	static void AfterHostEvent( in Sdl.Event e )
	{
		// Avoid a jump from the first captured motion after switching windows.
		if ( e.Type == Sdl.EventType.WindowFocusGained ) ignoreNextRelativeMouseMove = true;

		// Pressed while the mouse was captured and let go after: the window never knew it was down
		if ( e.Type != Sdl.EventType.MouseButtonUp ) return;
		var button = MouseButton( e.Button.Button );
		if ( InputRouter.IsButtonDown( button ) ) InputRouter.OnMouseButton( button, false, e.Button.Clicks );
	}

	internal static ButtonCode MouseButton( byte button ) => button switch
	{
		1 => ButtonCode.MouseLeft,
		2 => ButtonCode.MouseMiddle,
		3 => ButtonCode.MouseRight,
		4 => ButtonCode.MouseBack,
		5 => ButtonCode.MouseForward,
		_ => ButtonCode.BUTTON_CODE_INVALID
	};

	internal static KeyboardModifiers Modifiers( uint mod ) =>
		((mod & 0x0003) != 0 ? KeyboardModifiers.Shift : KeyboardModifiers.None) |
		((mod & 0x00c0) != 0 ? KeyboardModifiers.Ctrl : KeyboardModifiers.None) |
		((mod & 0x0300) != 0 ? KeyboardModifiers.Alt : KeyboardModifiers.None);

	internal static Vector2 WheelDelta( Sdl.MouseWheelEvent wheel ) => new Vector2( wheel.X, wheel.Y ) * WheelFlip( wheel );

	/// <summary>
	/// SDL reports natural/flipped scrolling as inverted values, integer notches included - this turns them back.
	/// </summary>
	static int WheelFlip( Sdl.MouseWheelEvent wheel ) => wheel.Direction == 1 ? -1 : 1;
}
