using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine;
using Sandbox.UI;
using UITests.Controls;
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class WindowInputTests
{
	static bool relative, failCapture, failShow;
	static int screensaverDisables, screensaverEnables;
	static int creates, destroys, shows, hides, overrideCalls, stops, starts;
	static IntPtr relativeWindow, textWindow, selected;
	static bool appActive;
	static IntPtr keyboardFocus;
	static Sdl.Rect textArea;
	static int surfacesDestroyed;
	static bool failColor;
	static (int, int) hotspot;
	static (int, float, float) warp;

	[TestMethod]
	public void PlayFocusDoesNotControlApplicationActivation() => WithInput( () =>
	{
		SetActivation( false );
		appActive = true; // Focus notifications can arrive before the next activation poll.
		WindowInput.OnEditorGameFocusChange( 20, true );
		WindowInput.SetRelativeMouseMode( true );
		Assert.IsTrue( WindowInput.GetRelativeMouseMode() );
		Assert.AreEqual( (IntPtr)10, relativeWindow );
		Assert.AreEqual( 1, overrideCalls );
		WindowInput.OnEditorGameFocusChange( 20, false );
		Assert.IsTrue( WindowInput.IsAppActive() );
		Assert.IsFalse( WindowInput.HasMouseFocus() );
		Assert.IsFalse( WindowInput.GetRelativeMouseMode() );
		Assert.AreEqual( 2, overrideCalls );
		SetActivation( false );
		WindowInput.OnEditorGameFocusChange( 20, true );
		WindowInput.SetRelativeMouseMode( true );
		Assert.IsFalse( WindowInput.GetRelativeMouseMode(), "Capture requires application activation as well as play focus." );
		SetActivation( true );
		Assert.IsTrue( WindowInput.HasMouseFocus() );
		Assert.IsTrue( Application.IsFocused );
		var panel = new FakePanelWindow { Handle = 30 };
		PanelWindows.Register( panel );
		try
		{
			keyboardFocus = panel.Handle;
			SetActivation( false );
			Assert.IsTrue( WindowInput.IsAppActive(), "An SDL panel keeps the editor active even when the rest of it is inactive." );
			Assert.IsFalse( WindowInput.HasMouseFocus(), "Panel focus must not retain play-widget capture." );
			Assert.IsFalse( Application.IsFocused );
		}
		finally { PanelWindows.Unregister( panel ); }
	} );

	[TestMethod]
	public void FocusLossAndRegainInOnePollReleaseHeldButtons() => WithInput( () =>
	{
		IToolsDll.Current = null;
		WindowInput.SetEditorMainWindow( 0 );
		var current = typeof( GameWindow ).GetProperty( "Current", BindingFlags.Static | BindingFlags.NonPublic );
		var previous = GameWindow.Current;
		var getWindow = Sdl.Calls.GetWindowFromEvent;
		var destroy = Sdl.Calls.DestroyWindow;
		try
		{
			Sdl.Calls.GetWindowFromEvent = &EventWindow;
			Sdl.Calls.DestroyWindow = &DestroyWindow;
			using var window = new SdlWindow( 20 );
			var game = (GameWindow)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( typeof( GameWindow ) );
			typeof( GameWindow ).GetField( "window", BindingFlags.Instance | BindingFlags.NonPublic ).SetValue( game, window );
			current.SetValue( null, game );
			keyboardFocus = window.Handle;
			WindowInput.UpdateApplicationState();
			WindowInput.SetRelativeMouseMode( true );
			InputRouter.OnKey( ButtonCode.KEY_C, ButtonCode.KEY_C, true, false );
			InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );

			// SDL already reports the final focus while dispatching both events.
			eventWindow = 30;
			SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.WindowFocusLost } );
			Assert.IsTrue( InputRouter.IsButtonDown( ButtonCode.KEY_C ) );
			Assert.IsTrue( InputRouter.IsButtonDown( ButtonCode.MouseLeft ) );
			eventWindow = window.Handle;
			SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.WindowFocusLost } );
			WindowInput.UpdateApplicationState();
			Assert.IsTrue( WindowInput.HasMouseFocus() );
			Assert.IsTrue( WindowInput.GetRelativeMouseMode() );
			Assert.IsFalse( InputRouter.IsButtonDown( ButtonCode.KEY_C ) );
			Assert.IsFalse( InputRouter.IsButtonDown( ButtonCode.MouseLeft ) );
		}
		finally
		{
			current.SetValue( null, previous );
			Sdl.Calls.GetWindowFromEvent = getWindow;
			Sdl.Calls.DestroyWindow = destroy;
			InputRouter.OnWindowActive( false );
		}
	} );

	static nint eventWindow;
	[UnmanagedCallersOnly] static nint EventWindow( nint e ) => eventWindow;
	[UnmanagedCallersOnly] static void DestroyWindow( nint window ) { }

	[TestMethod]
	public void StandalonePanelFocusDoesNotCaptureTheGame() => WithInput( () =>
	{
		IToolsDll.Current = null;
		keyboardFocus = 30;
		WindowInput.UpdateApplicationState();
		Assert.IsTrue( WindowInput.IsAppActive() );
		WindowInput.SetRelativeMouseMode( true );
		Assert.IsFalse( WindowInput.GetRelativeMouseMode() );
		WindowInput.SetRelativeMouseMode( false );
		Assert.IsFalse( WindowInput.GetRelativeMouseMode() );
		Assert.AreEqual( 0, overrideCalls );
	} );

	[TestMethod]
	public void SdlFocusDoesNotOverrideEditorActivation() => WithInput( () =>
	{
		WindowInput.OnEditorGameFocusChange( 20, true );
		keyboardFocus = IntPtr.Zero;
		WindowInput.UpdateApplicationState();
		Assert.IsTrue( WindowInput.IsAppActive() );
		Assert.IsTrue( WindowInput.HasMouseFocus() );
		SetActivation( false );
		keyboardFocus = 20;
		WindowInput.OnEditorGameFocusChange( 20, true );
		WindowInput.UpdateApplicationState();
		Assert.IsFalse( WindowInput.IsAppActive() );
		Assert.IsFalse( WindowInput.HasMouseFocus() );
		SetActivation( true );
		Assert.IsTrue( WindowInput.HasMouseFocus() );
	} );

	[TestMethod]
	public void AGamePartOfAPanelWindowSharesItsFocusAndTyping() => WithHost( host =>
	{
		// Focus in the window is the editor's until the game's surface has it
		keyboardFocus = host.Window;
		WindowInput.UpdateApplicationState();
		WindowInput.SetIMEAllowed( false );
		Assert.IsFalse( WindowInput.HasMouseFocus() );
		Assert.AreEqual( 0, stops, "The editor types in it while the game hasn't focus." );

		WindowInput.OnEditorGameFocusChange( IntPtr.Zero, true );
		Assert.IsTrue( WindowInput.HasMouseFocus() );
		WindowInput.SetIMEAllowed( false );
		Assert.AreEqual( (1, 0, (IntPtr)30), (stops, starts, textWindow) );

		WindowInput.SetIMEAllowed( true );
		WindowInput.SetIMETextLocation( 5, 6, 7, 8 );
		Assert.AreEqual( (105, 206), (textArea.X, textArea.Y) );

		WindowInput.SetIMEAllowed( false );
		WindowInput.OnEditorGameFocusChange( IntPtr.Zero, false );
		Assert.AreEqual( (2, 2, (IntPtr)30), (stops, starts, textWindow), "The editor can type again." );
		Assert.IsFalse( WindowInput.HasMouseFocus() );
		Assert.IsTrue( WindowInput.IsAppActive() );
	} );

	[TestMethod]
	public void TypingComesBackToTheWindowTheGameLeft() => WithHost( host =>
	{
		keyboardFocus = host.Window;
		WindowInput.OnEditorGameFocusChange( IntPtr.Zero, true );
		WindowInput.SetIMEAllowed( false );

		var other = new FakePanelWindow { Handle = 40 };
		PanelWindows.Register( other );
		try
		{
			host.Window = other.Handle;
			WindowInput.OnEditorGameFocusChange( IntPtr.Zero, false );
			Assert.AreEqual( (1, (IntPtr)30), (starts, textWindow) );
		}
		finally { PanelWindows.Unregister( other ); }
	} );

	[TestMethod]
	public void AHostCapturesTheMouseUntilItLosesFocus() => WithHost( host =>
	{
		keyboardFocus = host.Window;
		WindowInput.SetRelativeMouseMode( true );
		Assert.IsFalse( host.Captured, "The game doesn't have focus." );

		WindowInput.OnEditorGameFocusChange( IntPtr.Zero, true );
		WindowInput.SetRelativeMouseMode( true );
		Assert.IsTrue( host.Captured );
		Assert.IsTrue( WindowInput.GetRelativeMouseMode() );

		keyboardFocus = IntPtr.Zero;
		SetActivation( false );
		Assert.IsFalse( host.Captured );
		Assert.IsFalse( WindowInput.GetRelativeMouseMode() );
	} );

	[TestMethod]
	public void AHostsCursorIsTheGamesWhileItHasFocus() => WithHost( host =>
	{
		host.HasCursor = true;
		Assert.IsFalse( WindowInput.HostHasCursor );
		WindowInput.OnEditorGameFocusChange( IntPtr.Zero, true );
		Assert.IsTrue( WindowInput.HostHasCursor );
		host.HasCursor = false;
		Assert.IsFalse( WindowInput.HostHasCursor );
	} );

	sealed class FakeHost : IHostInputSurface
	{
		public bool Captured;
		public IntPtr Window { get; set; }
		public bool HasCursor { get; set; }
		public bool SetMouseCapture( bool capture ) => Captured = capture;
		public void WarpCursor( Vector2 position ) { }
		public Vector2 ToWindow( Vector2 position ) => position + new Vector2( 100, 200 );
	}

	static void WithHost( Action<FakeHost> test ) => WithInput( () =>
	{
		var window = new FakePanelWindow { Handle = 30 };
		var host = new FakeHost { Window = window.Handle };
		PanelWindows.Register( window );
		WindowInput.SetHostSurface( host );
		try { test( host ); }
		finally
		{
			WindowInput.OnEditorGameFocusChange( IntPtr.Zero, false );
			WindowInput.SetHostSurface( null );
			PanelWindows.Unregister( window );
		}
	} );

	[TestMethod]
	public void FailedCaptureDoesNotClaimTheMouse() => WithInput( () =>
	{
		SetActivation( true );
		WindowInput.OnEditorGameFocusChange( 20, true );
		failCapture = true;
		InputRouter.UpdateMouseCapture( true );
		Assert.IsFalse( WindowInput.GetRelativeMouseMode() );
		Assert.IsTrue( InputRouter.MouseCursorVisible );
		Assert.AreEqual( 0, overrideCalls );

		failCapture = false;
		InputRouter.UpdateMouseCapture( true );
		Assert.IsFalse( InputRouter.MouseCursorVisible );
		warp = default;
		failCapture = true;
		InputRouter.UpdateMouseCapture( false );
		Assert.IsFalse( InputRouter.MouseCursorVisible );
		Assert.AreEqual( 0, warp.Item1 );
		failCapture = false;
		InputRouter.UpdateMouseCapture( false );
		Assert.IsTrue( InputRouter.MouseCursorVisible );
		Assert.AreEqual( 20, warp.Item1 );
	} );

	[TestMethod]
	public void FailedShowRetriesTheSameCursor() => WithInput( () =>
	{
		SdlCursors.SetCursor( "none" );
		failShow = true;
		SdlCursors.SetCursor( "arrow" );
		var before = shows;
		failShow = false;
		SdlCursors.SetCursor( "arrow" );
		SdlCursors.SetCursor( "arrow" );
		Assert.AreEqual( before + 1, shows );
	} );

	[TestMethod]
	public void PanelCaptureTracksFailuresAndTransfers() => WithInput( () =>
	{
		var first = new FakePanelWindow { Handle = 30 };
		var second = new FakePanelWindow { Handle = 40 };
		failCapture = true;
		PanelWindowInput.SetRelativeMouse( first, true );
		Assert.IsNull( PanelWindows.CaptureWindow );
		Assert.IsFalse( PanelWindows.SkipNextCaptureDelta );
		failCapture = false;
		PanelWindowInput.SetRelativeMouse( first, true );
		Assert.AreSame( first, PanelWindows.CaptureWindow );
		Assert.IsTrue( PanelWindows.SkipNextCaptureDelta );
		PanelWindows.CaptureDelta = new Vector2( 3, 4 );
		failCapture = true;
		PanelWindowInput.SetRelativeMouse( second, true );
		Assert.AreSame( first, PanelWindows.CaptureWindow, "A failed release must not transfer capture." );
		Assert.AreEqual( new Vector2( 3, 4 ), PanelWindows.CaptureDelta );
		failCapture = false;
		PanelWindowInput.SetRelativeMouse( second, true );
		Assert.AreSame( second, PanelWindows.CaptureWindow );
		Assert.AreEqual( Vector2.Zero, PanelWindows.CaptureDelta );
		PanelWindowInput.SetRelativeMouse( second, false );
		Assert.IsNull( PanelWindows.CaptureWindow );
		Assert.IsFalse( PanelWindows.SkipNextCaptureDelta );
		Assert.AreEqual( (40, 12f, 34f), warp );
		PanelWindowInput.SetRelativeMouse( first, true );
		failCapture = true;
		PanelWindows.Unregister( first );
		Assert.IsNull( PanelWindows.CaptureWindow, "A closed window must not retain capture when SDL rejects release." );
		Assert.IsFalse( PanelWindows.SkipNextCaptureDelta );
	} );

	[TestMethod]
	public void NamedCursorSelectionIsSharedAcrossWindows() => WithInput( () =>
	{
		SdlCursors.SetCursor( "text" );
		Assert.AreEqual( (IntPtr)101, selected );
		var before = shows;
		SdlCursors.SetCursor( "IBEAM" );
		Assert.AreEqual( before, shows, "Aliases should reuse the selected cursor." );
		SdlCursors.SetCursor( "pointer", allowCustom: false );
		SdlCursors.SetCursor( "text" );
		Assert.AreEqual( (IntPtr)101, selected, "Returning from a panel must restore the game cursor." );
		SdlCursors.ShowArrow();
		SdlCursors.SetCursor( "text" );
		Assert.AreEqual( (IntPtr)101, selected );
		Assert.IsTrue( SdlCursors.CreateCursor( "ibeam", new byte[16], 2, 2, 0, 0 ) );
		SdlCursors.SetCursor( "text" );
		Assert.AreEqual( (IntPtr)600, selected, "Custom cursors take precedence after alias resolution." );
		SdlCursors.SetCursor( "text", allowCustom: false );
		Assert.AreEqual( (IntPtr)101, selected );
		SdlCursors.SetCursor( "unknown" );
		Assert.AreEqual( (IntPtr)100, selected );
	} );

	[TestMethod]
	public void TextInputAndCaretUseTheEditorWindow() => WithInput( () =>
	{
		WindowInput.OnEditorGameFocusChange( 20, true );
		WindowInput.SetIMEAllowed( false );
		WindowInput.SetIMEAllowed( true );
		WindowInput.SetIMETextLocation( 5, 6, 7, 8 );
		Assert.AreEqual( 1, stops );
		Assert.AreEqual( 1, starts );
		Assert.AreEqual( (IntPtr)10, textWindow );
		Assert.AreEqual( 35, textArea.X );
		Assert.AreEqual( 46, textArea.Y );
		Assert.AreEqual( 7, textArea.Width );
		Assert.AreEqual( 8, textArea.Height );
		WindowInput.OnWindowDestroyed( 20 );
		Assert.IsFalse( WindowInput.HasMouseFocus() );
		WindowInput.OnWindowDestroyed( 10 );
		WindowInput.SetIMEAllowed( false );
		Assert.AreEqual( 1, stops, "A destroyed window must not receive SDL calls." );
	} );

	[TestMethod]
	public void CursorCacheDisposesOnceAndFocusRestoresSelection() => WithInput( () =>
	{
		SdlCursors.SetCursor( "ibeam" );
		SdlCursors.SetCursor( "ibeam" );
		Assert.AreEqual( 2, creates, "Arrow and I-beam should each be created once." );
		WindowInput.OnEditorGameFocusChange( 20, false );
		Assert.AreEqual( (IntPtr)100, selected );
		WindowInput.OnEditorGameFocusChange( 20, true );
		Assert.AreEqual( (IntPtr)101, selected );
		SdlCursors.SetCursor( "none" );
		Assert.IsTrue( hides > 0 );
		SdlCursors.Shutdown();
		SdlCursors.Shutdown();
		Assert.AreEqual( creates, destroys );
	} );

	[TestMethod]
	public void CustomCursorsReleaseSurfacesAndClampHotspots() => WithInput( () =>
	{
		var pixels = new byte[16];
		Assert.IsTrue( SdlCursors.CreateCursor( "test", pixels, 2, 2, -10, 20 ) );
		Assert.AreEqual( (0, 1), hotspot );
		Assert.AreEqual( 1, surfacesDestroyed );
		Assert.IsTrue( SdlCursors.CreateCursor( "TEST", pixels, 2, 2, 0, 0 ) );
		Assert.AreEqual( 1, surfacesDestroyed, "Names share one cursor regardless of case." );
		SdlCursors.SetCursor( "test" );
		SdlCursors.ShutdownUserCursors();
		Assert.IsFalse( SdlCursors.HasUserCursor( "test" ) );
		Assert.AreEqual( (IntPtr)100, selected );
		Assert.AreEqual( 1, destroys );
		failColor = true;
		Assert.IsFalse( SdlCursors.CreateCursor( "failed", pixels, 2, 2, 0, 0 ) );
		Assert.AreEqual( 2, surfacesDestroyed );
		Assert.IsFalse( SdlCursors.HasUserCursor( "failed" ) );
	} );

	[TestMethod]
	public void ScreensaverIsRestoredOnceOnShutdown() => WithInput( () =>
	{
		Assert.AreEqual( 1, screensaverDisables );
		Assert.AreEqual( 0, screensaverEnables );
		WindowInput.Shutdown();
		WindowInput.Shutdown();
		Assert.AreEqual( 1, screensaverEnables );
	} );

	[TestMethod]
	public void HeadlessInputSkipsScreensaver() => WithInput( () =>
	{
		WindowInput.Shutdown();
		typeof( Application ).GetProperty( nameof( Application.IsHeadless ) ).SetValue( null, true );
		WindowInput.Initialize();
		WindowInput.Shutdown();
		Assert.AreEqual( 1, screensaverDisables );
		Assert.AreEqual( 1, screensaverEnables );
	} );

	/// <summary>
	/// The editor, with the test saying whether it's in the foreground.
	/// </summary>
	sealed class FakeTools : ToolsDll, IToolsDll
	{
		bool IToolsDll.IsApplicationActive => appActive;
		void IToolsDll.SetRelativeMouseOverride( bool relative ) => overrideCalls++;
	}

	static void WithInput( Action test )
	{
		var disableScreensaver = Sdl.Calls.DisableScreenSaver;
		var enableScreensaver = Sdl.Calls.EnableScreenSaver;
		var tools = IToolsDll.Current;
		var keyboard = Sdl.Calls.GetKeyboardFocus;
		IToolsDll.Current = (IToolsDll)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( typeof( FakeTools ) );
		var saved4 = Sdl.Calls.CreateSystemCursor;
		var saved5 = Sdl.Calls.DestroyCursor;
		var saved6 = Sdl.Calls.SetCursor;
		var saved7 = Sdl.Calls.ShowCursor;
		var saved8 = Sdl.Calls.HideCursor;
		var saved9 = Sdl.Calls.GetWindowRelativeMouseMode;
		var saved10 = Sdl.Calls.SetWindowRelativeMouseMode;
		var saved11 = Sdl.Calls.StartTextInput;
		var saved12 = Sdl.Calls.StopTextInput;
		var saved13 = Sdl.Calls.SetTextInputArea;
		var saved14 = Sdl.Calls.GetWindowPosition;
		var createSurface = Sdl.Calls.CreateSurfaceFrom;
		var destroySurface = Sdl.Calls.DestroySurface;
		var createColor = Sdl.Calls.CreateColorCursor;
		var mouseState = Sdl.Calls.GetMouseState;
		var warpMouse = Sdl.Calls.WarpMouseInWindow;
		var unitTest = Application.IsUnitTest;
		var wasMainThread = ThreadSafe.IsMainThread;
		var headless = Application.IsHeadless;
		ThreadSafe.MarkMainThread();
		typeof( Application ).GetProperty( nameof( Application.IsHeadless ) ).SetValue( null, false );
		Application.IsUnitTest = false;
		try
		{
			Sdl.Calls.DisableScreenSaver = &DisableScreensaver;
			Sdl.Calls.EnableScreenSaver = &EnableScreensaver;
			screensaverDisables = screensaverEnables = 0;
			Sdl.Calls.GetKeyboardFocus = &KeyboardFocus;
			keyboardFocus = IntPtr.Zero;
			appActive = true;
			Sdl.Calls.CreateSystemCursor = &CreateCursor;
			Sdl.Calls.DestroyCursor = &DestroyCursor;
			Sdl.Calls.SetCursor = &SetCursor;
			Sdl.Calls.ShowCursor = &Show;
			Sdl.Calls.HideCursor = &Hide;
			Sdl.Calls.GetWindowRelativeMouseMode = &GetRelative;
			Sdl.Calls.SetWindowRelativeMouseMode = &SetRelative;
			Sdl.Calls.StartTextInput = &StartText;
			Sdl.Calls.StopTextInput = &StopText;
			Sdl.Calls.SetTextInputArea = &SetArea;
			Sdl.Calls.GetWindowPosition = &Position;
			Sdl.Calls.CreateSurfaceFrom = &CreateSurface;
			Sdl.Calls.DestroySurface = &DestroySurface;
			Sdl.Calls.CreateColorCursor = &CreateColor;
			Sdl.Calls.GetMouseState = &MouseState;
			Sdl.Calls.WarpMouseInWindow = &WarpMouse;
			PanelWindows.CaptureWindow = null;
			PanelWindows.SkipNextCaptureDelta = false;
			surfacesDestroyed = 0;
			failColor = false;
			relative = failCapture = failShow = false;
			creates = destroys = shows = hides = overrideCalls = stops = starts = 0;
			WindowInput.Initialize();
			WindowInput.SetEditorMainWindow( 10 );
			WindowInput.UpdateApplicationState();
			test();
		}
		finally
		{
			WindowInput.Shutdown();
			Sdl.Calls.DisableScreenSaver = disableScreensaver;
			Sdl.Calls.EnableScreenSaver = enableScreensaver;
			Sdl.Calls.CreateSystemCursor = saved4;
			Sdl.Calls.DestroyCursor = saved5;
			Sdl.Calls.SetCursor = saved6;
			Sdl.Calls.ShowCursor = saved7;
			Sdl.Calls.HideCursor = saved8;
			Sdl.Calls.GetWindowRelativeMouseMode = saved9;
			Sdl.Calls.SetWindowRelativeMouseMode = saved10;
			Sdl.Calls.StartTextInput = saved11;
			Sdl.Calls.StopTextInput = saved12;
			Sdl.Calls.SetTextInputArea = saved13;
			Sdl.Calls.GetWindowPosition = saved14;
			Sdl.Calls.CreateSurfaceFrom = createSurface;
			Sdl.Calls.DestroySurface = destroySurface;
			Sdl.Calls.CreateColorCursor = createColor;
			Sdl.Calls.GetMouseState = mouseState;
			Sdl.Calls.WarpMouseInWindow = warpMouse;
			PanelWindows.CaptureWindow = null;
			PanelWindows.CaptureDelta = 0;
			PanelWindows.SkipNextCaptureDelta = false;
			IToolsDll.Current = tools;
			Sdl.Calls.GetKeyboardFocus = keyboard;
			Application.IsUnitTest = unitTest;
			typeof( Application ).GetProperty( nameof( Application.IsHeadless ) ).SetValue( null, headless );
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static ).SetValue( null, wasMainThread );
		}
	}

	[UnmanagedCallersOnly] static uint MouseState( float* x, float* y ) { *x = 12; *y = 34; return 0; }
	[UnmanagedCallersOnly] static void WarpMouse( nint window, float x, float y ) => warp = ((int)window, x, y);
	[UnmanagedCallersOnly] static byte DisableScreensaver() { screensaverDisables++; return 1; }
	[UnmanagedCallersOnly] static byte EnableScreensaver() { screensaverEnables++; return 1; }

	[UnmanagedCallersOnly] static nint CreateSurface( int width, int height, uint format, nint pixels, int pitch ) => (IntPtr)500;
	[UnmanagedCallersOnly] static void DestroySurface( nint surface ) => surfacesDestroyed++;
	[UnmanagedCallersOnly] static nint CreateColor( nint surface, int x, int y ) { hotspot = (x, y); return failColor ? IntPtr.Zero : (IntPtr)600; }

	[UnmanagedCallersOnly] static IntPtr KeyboardFocus() => keyboardFocus;

	static void SetActivation( bool value )
	{
		appActive = value;
		WindowInput.UpdateApplicationState();
	}
	[UnmanagedCallersOnly] static nint CreateCursor( int type ) { creates++; return (IntPtr)(100 + type); }
	[UnmanagedCallersOnly] static void DestroyCursor( nint cursor ) => destroys++;
	[UnmanagedCallersOnly] static byte SetCursor( nint cursor ) { selected = cursor; return 1; }
	[UnmanagedCallersOnly] static byte Show() { shows++; return failShow ? (byte)0 : (byte)1; }
	[UnmanagedCallersOnly] static byte Hide() { hides++; return 1; }
	[UnmanagedCallersOnly] static byte GetRelative( nint window ) => relative && relativeWindow == window ? (byte)1 : (byte)0;
	[UnmanagedCallersOnly] static byte SetRelative( nint window, byte value ) { if ( failCapture ) return 0; relativeWindow = window; relative = value != 0; return 1; }
	[UnmanagedCallersOnly] static byte StartText( nint window ) { starts++; textWindow = window; return 1; }
	[UnmanagedCallersOnly] static byte StopText( nint window ) { stops++; textWindow = window; return 1; }
	[UnmanagedCallersOnly] static byte SetArea( nint window, Sdl.Rect* area, int cursor ) { textWindow = window; textArea = *area; return 1; }
	[UnmanagedCallersOnly] static byte Position( nint window, int* x, int* y ) { *x = window == (IntPtr)20 ? 40 : 10; *y = window == (IntPtr)20 ? 60 : 20; return 1; }
}
