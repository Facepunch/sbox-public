using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Utility;

namespace Sandbox.Engine;

/// <summary>
/// Focus, mouse capture and text-input policy for the game and editor play surface.
/// </summary>
[SkipHotload]
internal static class WindowInput
{
	static bool initialized, active, focused, relative, imeAllowed, noIme;
	static IntPtr editorWindow, focusWindow;
	static IHostInputSurface hostSurface;
	static bool hostFocused;

	// The host's panel window that the game stopped text input in
	static IntPtr typingStoppedIn;
	static IntPtr InputWindow => HostWindow != IntPtr.Zero ? HostWindow : editorWindow != IntPtr.Zero ? editorWindow : GameWindow.Current?.Handle ?? IntPtr.Zero;

	/// <summary>
	/// The panel window the play surface is part of, or zero.
	/// </summary>
	internal static IntPtr HostWindow => hostSurface?.Window ?? IntPtr.Zero;

	/// <summary>
	/// Whether the cursor over a panel window is the game's to set: it has focus and the cursor is on its surface.
	/// </summary>
	internal static bool HostHasCursor => focused && hostSurface is { HasCursor: true };

	internal static void Initialize()
	{
		if ( Application.IsHeadless ) return;
		initialized = true;
		active = focused = relative = false;
		editorWindow = focusWindow = IntPtr.Zero;
		noIme = CommandLine.HasSwitch( "-noime" );
		imeAllowed = !noIme;
		Sdl.SetHint( "SDL_TOUCH_MOUSE_EVENTS", "0" );
		// Each window owns its close policy, including panels which cancel or hide on close.
		Sdl.SetHint( "SDL_QUIT_ON_LAST_WINDOW_CLOSE", "0" );
		Sdl.SetHint( "SDL_IME_IMPLEMENTED_UI", "composition" );
		if ( !Application.IsHeadless )
		{
			SdlWindow.WarnIfFailed( Sdl.DisableScreenSaver() );
			SdlCursors.Initialize();
		}
	}

	internal static bool HasMouseFocus() => focused;
	internal static bool IsAppActive() => active;
	internal static bool GetRelativeMouseMode() => relative;
	internal static IntPtr GetEditorMainWindow() => editorWindow;

	/// <summary>The editor's main window, as the <c>SDL_Window*</c> <see cref="QtSdlBridge.Register"/> returned.</summary>
	internal static void SetEditorMainWindow( IntPtr window ) => editorWindow = window;

	/// <summary>
	/// The play surface when the host owns its window and input (<see cref="IHostInputSurface"/>), or null while SDL
	/// wraps it. Set it before its focus changes, which come through <see cref="OnEditorGameFocusChange"/> with a zero
	/// window, and clear it after the surface lost focus.
	/// </summary>
	internal static void SetHostSurface( IHostInputSurface surface )
	{
		LetHostWindowType();
		hostSurface = surface;
	}

	/// <summary>
	/// The game doesn't have the keyboard, so what's typed in the window it's part of is the editor's.
	/// </summary>
	static void LetHostWindowType()
	{
		if ( HostWindow != IntPtr.Zero || typingStoppedIn != IntPtr.Zero ) SetIMEAllowed( true );
	}

	/// <summary>The play widget's <c>SDL_Window*</c> gained or lost focus.</summary>
	internal static void OnEditorGameFocusChange( IntPtr window, bool value )
	{
		if ( !initialized || Application.IsUnitTest ) return;
		focusWindow = value ? window : IntPtr.Zero;
		hostFocused = value && window == IntPtr.Zero && hostSurface is not null;
		UpdateApplicationState( forceFocusUpdate: true );
	}

	/// <summary>
	/// Reads activation from the host and keeps game focus separate from application activation.
	/// </summary>
	internal static void UpdateApplicationState( bool forceFocusUpdate = false, IntPtr lostFocusWindow = default )
	{
		if ( !initialized || Application.IsUnitTest ) return;
		var tools = IToolsDll.Current;
		var window = Sdl.GetKeyboardFocus();
		var panelFocused = window != IntPtr.Zero && window != HostWindow && Sandbox.UI.PanelWindows.Find( window ) is not null;
		var hostActive = tools?.IsApplicationActive ?? (window != IntPtr.Zero);
		var isActive = hostActive || panelFocused;
		var gameWindow = GameWindow.Current?.Handle ?? IntPtr.Zero;
		var hasFocus = hostActive && !panelFocused && (tools is not null ? focusWindow != IntPtr.Zero || hostFocused : gameWindow != IntPtr.Zero && window == gameWindow);
		// SDL can already report the game focused again by the time we read its loss event.
		// Release held input and restart the activation guard without toggling OS capture.
		if ( focused && hasFocus && tools is null && lostFocusWindow == gameWindow )
		{
			InputRouter.OnWindowActive( false );
			InputRouter.OnWindowActive( true );
		}

		if ( !forceFocusUpdate && active == isActive && focused == hasFocus ) return;
		active = isActive;
		if ( !active ) Sdl.SetModState( 0 );
		SetFocus( hasFocus );
	}

	static void SetFocus( bool value )
	{
		focused = value;
		InputRouter.OnWindowActive( focused );
		if ( focused ) SdlCursors.Restore();
		else
		{
			SetRelativeMouseMode( false );
			LetHostWindowType();
			SdlCursors.ShowArrow();
		}
	}

	internal static void SetRelativeMouseMode( bool value )
	{
		if ( !initialized || Application.IsUnitTest ) return;

		// Focus can change while loading or running editor callbacks, after the last event poll.
		// Releasing capture must remain unconditional, including when SetFocus calls back here.
		if ( value ) UpdateApplicationState();

		var window = InputWindow;
		value &= active && focused;
		var actual = hostSurface is not null ? hostSurface.SetMouseCapture( value ) : SdlWindow.SetRelativeMouseMode( window, value );
		if ( relative == actual ) return;
		relative = actual;

		// A host surface hides the cursor itself. The override would also have the editor drop all of Qt's input,
		// which is what the host surface gets its input from: it's there for SDL's windows, which take it from SDL.
		if ( hostSurface is null ) IToolsDll.Current?.SetRelativeMouseOverride( relative );
	}

	internal static void SetIMEAllowed( bool value )
	{
		if ( !focused && HostWindow != IntPtr.Zero ) value = true;

		var window = InputWindow;
		if ( typingStoppedIn != IntPtr.Zero )
		{
			// The surface can have left the window since, or the window closed
			if ( Sandbox.UI.PanelWindows.Find( typingStoppedIn ) is null )
			{
				typingStoppedIn = IntPtr.Zero;
				imeAllowed = true;
			}
			else if ( value ) window = typingStoppedIn;
		}

		if ( !initialized || noIme || imeAllowed == value ) return;
		if ( window == IntPtr.Zero ) return;
		if ( OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() )
		{
			if ( !value ) SdlWindow.WarnIfFailed( Sdl.ClearComposition( window ) );
		}
		else if ( !(value ? Sdl.StartTextInput( window ) : Sdl.StopTextInput( window )) )
		{
			Log.Warning( $"Couldn't change SDL text input: {Sdl.GetError()}" );
			return;
		}
		imeAllowed = value;
		typingStoppedIn = !value && window == HostWindow ? window : IntPtr.Zero;
		if ( !value )
		{
			var area = new Sdl.Rect();
			Sdl.SetTextInputArea( window, ref area, 0 );
		}
	}

	/// <summary>
	/// Set the caret rectangle in SDL window coordinates relative to the game/play window, translating to the editor top-level window when needed.
	/// </summary>
	internal static void SetIMETextLocation( int x, int y, int width, int height )
	{
		if ( !initialized || !imeAllowed || InputWindow == IntPtr.Zero ) return;
		if ( HostWindow != IntPtr.Zero )
		{
			if ( !focused ) return;
			var position = hostSurface.ToWindow( new Vector2( x, y ) );
			(x, y) = ((int)position.x, (int)position.y);
		}

		// The editor text-input window is the top level, while the caret is relative to the play widget.
		var surfaceWindow = focusWindow != IntPtr.Zero ? focusWindow : GameWindow.Current?.Handle ?? IntPtr.Zero;
		if ( surfaceWindow != IntPtr.Zero && surfaceWindow != InputWindow )
		{
			if ( !Sdl.GetWindowPosition( surfaceWindow, out var sx, out var sy ) ||
				!Sdl.GetWindowPosition( InputWindow, out var wx, out var wy ) ) return;
			x += sx - wx;
			y += sy - wy;
		}
		var area = new Sdl.Rect { X = x, Y = y, Width = width, Height = height };
		Sdl.SetTextInputArea( InputWindow, ref area, 0 );
	}

	internal static void SetCursorPosition( int x, int y, IntPtr window )
	{
		if ( !initialized ) return;

		UpdateApplicationState();
		if ( !active || !focused ) return;

		if ( window == IntPtr.Zero ) window = focusWindow;
		if ( window != IntPtr.Zero ) Sdl.WarpMouseInWindow( window, x, y );
		else if ( hostFocused ) hostSurface.WarpCursor( new Vector2( x, y ) );
	}

	internal static void OnWindowDestroyed( IntPtr window )
	{
		if ( !initialized || (window != editorWindow && window != focusWindow) ) return;
		SetFocus( false );
		if ( editorWindow == window ) editorWindow = IntPtr.Zero;
		if ( focusWindow == window ) focusWindow = IntPtr.Zero;
	}

	internal static void Shutdown()
	{
		if ( !initialized ) return;
		SetRelativeMouseMode( false );
		initialized = active = focused = relative = false;
		editorWindow = focusWindow = IntPtr.Zero;
		hostSurface = null;
		hostFocused = false;
		SdlCursors.Shutdown();
		if ( !Application.IsHeadless ) SdlWindow.WarnIfFailed( Sdl.EnableScreenSaver() );
	}
}
