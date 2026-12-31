using NativeEngine;

namespace Sandbox.UI;

/// <summary>
/// Routes SDL events for panel windows before the game input system sees them.
/// <para>
/// This is also where the routing decisions live - the mouse goes to the window it's over, the
/// keyboard to the window that's focused.
/// </para>
/// </summary>
internal static partial class PanelWindowInput
{
	/// <summary>
	/// The cursor moved. SDL gives the position relative to the window it happened in, which is
	/// the only frame it means anything in.
	/// </summary>
	internal static void OnMouseMove( IntPtr window, float x, float y, float dx, float dy )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;

		// A pinned cursor doesn't go anywhere; the movement is the delta, and the first one after
		// pinning is the warp that pinned it
		if ( PanelWindows.CaptureWindow == target )
		{
			if ( PanelWindows.SkipNextCaptureDelta )
			{
				PanelWindows.SkipNextCaptureDelta = false;
				return;
			}

			var delta = new Vector2( dx, dy );
			PanelWindows.CaptureDelta += delta;
			target.Surface?.System.InputEventQueue.MouseMoved( target.ToSurface( delta ) );
			return;
		}

		PanelWindows.SetCursorPosition( target, target.ToSurface( new Vector2( x, y ) ) );
	}

	/// <summary>
	/// The cursor left a window. Without this a window the cursor has walked out of would carry
	/// on thinking it owns the mouse, because it stops getting move events.
	/// </summary>
	internal static void OnMouseLeave( IntPtr window )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;

		target.MouseInside = false;
	}

	internal static void OnMouseButton( IntPtr window, ButtonCode button, bool down, int clicks, KeyboardModifiers modifiers )
	{
		if ( PanelWindows.DragSession?.OnMouseButton( window, button, down ) == true ) return;

		// A click that landed on a window that ignores input - on a platform that didn't pass it
		// through to the window underneath - is a click on nothing. It dismisses the popups and
		// that's all.
		if ( PanelWindows.Find( window ) is { IgnoresInput: true } )
		{
			if ( down ) PanelWindows.DismissPopups();
			return;
		}

		// The window under the cursor, not the focused one - the mouse doesn't need focus
		if ( Target( window ) is not { } target ) return;

		// A button down anywhere that isn't a popup dismisses the popups, like OS menus. The
		// OS can't do this for us - a popup menu never takes real focus off its parent, so
		// there's no focus change to hear about.
		if ( down ) PanelWindows.DismissPopups( except: target );

		// The in-surface popups too, the way the game's input does - a click inside one
		// survives, anywhere else closes them
		if ( down ) BasePopup.CloseAll( target.Surface.Hovered );

		// A popup window can go with them - a click on nothing in it, say
		if ( !target.IsOpen ) return;

		if ( target.Surface.InputHandler?.MouseButton( button, down, clicks, modifiers ) == true ) return;
		if ( !target.IsOpen ) return;

		DispatchMouseButton( target.Surface, button, down, clicks, modifiers );
	}

	/// <summary>Deliver an accepted native mouse event, retaining the OS click count and event timing.</summary>
	internal static void DispatchMouseButton( UISurface surface, ButtonCode button, bool down, int clicks, KeyboardModifiers modifiers )
	{
		surface.SetMouseButton( button, down, modifiers, clicks );

		if ( down && clicks >= 2 && ToMouseButton( button ) is { } mouseButton )
		{
			// A third click arrives as its own event after the double, so a selection can grow
			// word then line the way it does everywhere else
			if ( clicks == 2 ) surface.SetDoubleClick( mouseButton );
			else if ( clicks == 3 ) surface.SetTripleClick( mouseButton );
		}
	}

	internal static void OnMouseWheel( IntPtr window, float x, float y, KeyboardModifiers modifiers )
	{
		if ( Target( window ) is not { } target ) return;

		if ( target.Surface.InputHandler?.MouseWheel( new Vector2( x, y ), modifiers ) == true ) return;

		target.Surface?.SetMouseWheel( new Vector2( x, y ), modifiers );
	}

	internal static void OnKey( IntPtr window, ButtonCode button, bool down, KeyboardModifiers modifiers, bool repeat = false, uint scanCode = 0 )
	{
		if ( PanelWindows.DragSession?.OnKey( window, button, down ) == true ) return;

		if ( KeyboardTarget( window ) is not { } target ) return;

		if ( target.Surface.InputHandler?.Key( new SurfaceKey( button, down, modifiers, repeat, scanCode ) ) == true ) return;

		target.Surface?.SetKey( button, down, modifiers );
	}

	internal static void OnText( IntPtr window, string text )
	{
		if ( KeyboardTarget( window ) is not { } target ) return;

		if ( target.Surface.InputHandler?.Text( text ) == true ) return;

		target.Surface?.TypeText( text );
	}

	/// <summary>
	/// The window a key pressed in this OS window goes to - an open menu takes the keyboard.
	/// </summary>
	static IPanelWindow KeyboardTarget( IntPtr window )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return null;

		return PanelWindows.KeyboardTarget( target );
	}

	/// <summary>
	/// An OS drag came in over a window. The payload arrives here once; the hover queries
	/// that follow reuse it.
	/// </summary>
	internal static void OnDragEnter( IntPtr window, string files, string text )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;

		var paths = files?.Split( '\n', StringSplitOptions.RemoveEmptyEntries );
		if ( target.Surface.InputHandler?.DragEnter( paths, text ) == true ) return;

		target.Surface.DragEnter( paths, text );
	}

	/// <summary>
	/// The drag moved - answer what dropping here would do, for the drag cursor.
	/// </summary>
	internal static int OnDragOver( IntPtr window, float x, float y )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return (int)DropAction.None;

		var position = target.ToSurface( new Vector2( x, y ) );
		return (int)(target.Surface.InputHandler?.DragOver( position ) ?? target.Surface.DragOver( position ));
	}

	/// <summary>
	/// The drag left the window without dropping.
	/// </summary>
	internal static void OnDragLeave( IntPtr window )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;

		target.Surface.InputHandler?.DragLeave();
		target.Surface?.DragLeave();
	}

	/// <summary>
	/// The payload landed. Returns what was done with it.
	/// </summary>
	internal static int OnDragDrop( IntPtr window, float x, float y )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return (int)DropAction.None;

		var position = target.ToSurface( new Vector2( x, y ) );
		return (int)(target.Surface.InputHandler?.Drop( position ) ?? target.Surface.Drop( position ));
	}

	/// <summary>
	/// An outgoing drag has the main thread parked in the OS drag loop - these pulses are
	/// the only frames that run until it lets go, same as a resize drag.
	/// </summary>
	internal static void OnDragFrame()
	{
		if ( PanelWindows.FrameAll() )
		{
			PanelWindows.FrameEnd();
		}
	}

	/// <summary>
	/// A file from the OS is being dropped on a window - they accumulate until the drop completes.
	/// </summary>
	internal static void OnDropFile( IntPtr window, string path )
	{
		PanelWindows.Find( window )?.Surface.DropFile( path );
	}

	/// <summary>
	/// Text from the OS is being dropped on a window.
	/// </summary>
	internal static void OnDropText( IntPtr window, string text )
	{
		PanelWindows.Find( window )?.Surface.DropText( text );
	}

	/// <summary>
	/// The drop landed - deliver it to the panel under the cursor.
	/// </summary>
	internal static void OnDropComplete( IntPtr window, float x, float y )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;

		var surface = target.Surface;
		var position = target.ToSurface( new Vector2( x, y ) );

		if ( surface.InputHandler?.DragEnter( surface.DraggedFiles, surface.DraggedText ) == true )
		{
			surface.DragLeave();
			surface.InputHandler.Drop( position );
			return;
		}

		surface.DropComplete( position );
	}

	// Windows with an IME composition in flight
	static readonly HashSet<IntPtr> _composing = new();

	/// <summary>
	/// The IME composition changed. A non-empty string is the pending composition; an empty one
	/// means it was committed or cancelled - committed text arrives through <see cref="OnText"/>
	/// either way, which is the filtered typing path.
	/// </summary>
	internal static void OnImeComposition( IntPtr window, string text )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;
		if ( target.Surface.InputHandler?.Composition( text ) == true ) return;

		if ( ImeComposition.Update( target.Surface.Focus, _composing.Contains( window ), text ) )
			_composing.Add( window );
		else
			_composing.Remove( window );
	}

	internal static void OnFocus( IntPtr window, bool focused )
	{
		PanelWindows.DragSession?.OnFocus( window, focused );

		if ( PanelWindows.Find( window ) is not { } target ) return;

		target.FocusChanged( focused );
		target.Surface?.InputHandler?.FocusChanged( focused );

		if ( !focused )
		{
			target.MouseInside = false;

			// The window lost the keyboard - a text box shouldn't sit there looking focused
			// with a blinking caret it can't type into
			target.Surface?.System.ClearFocus();

			// The keyboard left the app - unless it went into one of our popups, which is a
			// menu opening, any open menu goes away with it
			if ( !target.IsPopup && !PanelWindows.AnyPopupFocused() )
			{
				PanelWindows.DismissPopups();
			}
		}
	}

	/// <summary>
	/// A window was resized or exposed. Redraw it right now - during a resize drag the OS holds
	/// the thread in a modal loop and this is the only chance we get. That makes this a whole
	/// frame, so it ends with the frame-end bookkeeping too.
	/// </summary>
	internal static void OnResized( IntPtr window )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return;

		target.Resized();

		if ( target.Frame() )
		{
			PanelWindows.FrameEnd();
		}
	}

	internal static void OnStateChanged( IntPtr window, int state )
	{
		PanelWindows.Find( window )?.StateChanged( state );
	}

	internal static void OnClose( IntPtr window )
	{
		_composing.Remove( window );
		PanelWindows.Find( window )?.RequestClose();
	}

	internal static void OnMoved( IntPtr window )
	{
		PanelWindows.Find( window )?.Moved();
	}

	internal static void OnDisplayChanged( IntPtr window )
	{
		PanelWindows.Find( window )?.DisplayChanged();
	}

	/// <summary>
	/// What's under the cursor, so the OS knows whether a click drags the window, resizes it, or
	/// belongs to the UI.
	/// </summary>
	internal static int OnHitTest( IntPtr window, int x, int y )
	{
		if ( PanelWindows.Find( window ) is not { } target ) return 0;

		return (int)target.HitTest( target.ToSurface( new Vector2( x, y ) ) );
	}

	/// <summary>
	/// Where a mouse event should go. The window the cursor is in, falling back to the window the
	/// event was reported against.
	/// </summary>
	static IPanelWindow Target( IntPtr window )
	{
		return PanelWindows.Hovering ?? PanelWindows.Find( window );
	}

	static MouseButtons? ToMouseButton( ButtonCode button ) => button switch
	{
		ButtonCode.MouseLeft => MouseButtons.Left,
		ButtonCode.MouseRight => MouseButtons.Right,
		ButtonCode.MouseMiddle => MouseButtons.Middle,
		_ => null,
	};
}
