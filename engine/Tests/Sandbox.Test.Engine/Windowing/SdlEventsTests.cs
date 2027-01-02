using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine;
using Sandbox.UI;
using System;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using UITests.Controls;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class SdlEventsTests
{
	static int polls;
	static Sdl.EventType firstEvent;

	[TestMethod]
	public void MenuActivityIgnoresWindowEventsAndControllerDrift()
	{
		Assert.IsFalse( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.WindowPixelSizeChanged } ) );
		Assert.IsFalse( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.GamepadAxisMotion, GamepadAxis = { Value = 200 } } ) );
		Assert.IsTrue( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.GamepadAxisMotion, GamepadAxis = { Value = short.MinValue } } ) );
		Assert.IsTrue( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.GamepadButtonDown } ) );
		Assert.IsTrue( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.KeyDown } ) );
		Assert.IsTrue( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.MouseWheel } ) );
		Assert.IsTrue( SdlEvents.IsUserInput( new Sdl.Event { Type = Sdl.EventType.MouseMotion } ) );
	}

	[TestMethod]
	public void PanelCloseDoesNotQuitTheApplication() => WithEvents( () =>
	{
		var window = new FakePanelWindow { Handle = 1234 };
		PanelWindowInput.SetupWindow( window.Handle );
		PanelWindows.Register( window );
		try
		{
			SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.WindowCloseRequested } );
			Assert.IsTrue( window.CloseRequested );
			Assert.IsFalse( Application.WantsExit );
			PanelWindows.Unregister( window );
			Assert.IsTrue( PanelWindowInput.IsPanelWindow( window.Handle ), "Deferred native disposal must still consume panel events." );
			SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.WindowCloseRequested } );
			Assert.IsFalse( Application.WantsExit );
		}
		finally
		{
			PanelWindows.Unregister( window );
			PanelWindowInput.DetachWindow( window.Handle );
		}
		Assert.IsFalse( PanelWindowInput.IsPanelWindow( window.Handle ) );
		SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.WindowCloseRequested } );
		Assert.IsFalse( Application.WantsExit, "Closing another window must not quit the game." );
	} );

	[TestMethod]
	public void QuitStopsPollingAndNestedPollDoesNotDrainTheQueue() => WithEvents( () =>
	{
		SdlEvents.Poll();
		Assert.IsTrue( Application.WantsExit );
		Assert.AreEqual( 1, polls );
	} );

	[TestMethod]
	public void EventHandlerCanWaitForMoreEvents() => WithEvents( () =>
	{
		firstEvent = Sdl.EventType.WindowCloseRequested;

		var pollsAfterPoll = 0;
		var pollsAfterNested = 0;
		var window = new FakePanelWindow { Handle = 1234 };
		window.OnCloseRequested = () =>
		{
			SdlEvents.Poll();
			pollsAfterPoll = polls;
			SdlEvents.PollNested();
			pollsAfterNested = polls;
		};

		PanelWindowInput.SetupWindow( window.Handle );
		PanelWindows.Register( window );
		try
		{
			SdlEvents.Poll();
		}
		finally
		{
			PanelWindows.Unregister( window );
			PanelWindowInput.DetachWindow( window.Handle );
		}

		Assert.AreEqual( 1, pollsAfterPoll );
		Assert.AreEqual( 2, pollsAfterNested );
		Assert.AreEqual( 3, polls, "The poll that was interrupted carries on" );
	} );

	[TestMethod]
	[DataRow( 1, (int)ButtonCode.MouseLeft )]
	[DataRow( 2, (int)ButtonCode.MouseMiddle )]
	[DataRow( 3, (int)ButtonCode.MouseRight )]
	[DataRow( 4, (int)ButtonCode.MouseBack )]
	[DataRow( 5, (int)ButtonCode.MouseForward )]
	[DataRow( 6, (int)ButtonCode.BUTTON_CODE_INVALID )]
	public void MouseButtonsMatchSdl( int button, int expected ) => Assert.AreEqual( (ButtonCode)expected, SdlEvents.MouseButton( (byte)button ) );

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MouseButtonSyncsCursorPositionOutsideRelativeMode( bool relativeMode ) => WithEvents( () =>
	{
		var relative = typeof( WindowInput ).GetField( "relative", BindingFlags.NonPublic | BindingFlags.Static );
		var wasRelative = relative.GetValue( null );
		var position = InputRouter.MouseCursorPosition;
		try
		{
			relative.SetValue( null, false );
			InputRouter.OnMousePositionChange( 10, 10, 0, 0 );
			relative.SetValue( null, relativeMode );

			// Motion is dropped while the window is unfocused, so the activating click is the first event with the real position.
			SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.MouseButtonDown, Button = { Button = 1, X = 300, Y = 200 } } );
			SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.MouseButtonUp, Button = { Button = 1, X = 300, Y = 200 } } );

			Assert.AreEqual( relativeMode ? new Vector2( 10, 10 ) : new Vector2( 300, 200 ), InputRouter.MouseCursorPosition );
		}
		finally
		{
			relative.SetValue( null, false );
			InputRouter.OnMousePositionChange( position.x, position.y, 0, 0 );
			relative.SetValue( null, wasRelative );
		}
	} );

	[TestMethod]
	public void AGameInAPanelWindowTakesWhatsTypedAndTheCapturedMouse() => WithEvents( () =>
	{
		var focused = typeof( WindowInput ).GetField( "focused", BindingFlags.NonPublic | BindingFlags.Static );
		var relative = typeof( WindowInput ).GetField( "relative", BindingFlags.NonPublic | BindingFlags.Static );
		var before = (focused.GetValue( null ), relative.GetValue( null ));
		using var surface = new UISurface();
		var window = new FakePanelWindow { Handle = 1234, Surface = surface };
		PanelWindowInput.SetupWindow( window.Handle );
		PanelWindows.Register( window );
		WindowInput.SetHostSurface( new HostInWindow() );

		void Key( bool down ) => SdlEvents.Dispatch( new Sdl.Event { Type = down ? Sdl.EventType.KeyDown : Sdl.EventType.KeyUp, Key = { Scancode = 26, Key = (uint)'w' } } );
		void Button( bool down ) => SdlEvents.Dispatch( new Sdl.Event { Type = down ? Sdl.EventType.MouseButtonDown : Sdl.EventType.MouseButtonUp, Button = { Button = 1, Clicks = 1 } } );

		try
		{
			focused.SetValue( null, false );
			relative.SetValue( null, false );
			Key( true );
			Assert.IsFalse( InputRouter.IsButtonDown( ButtonCode.KEY_W ), "The editor has the keyboard." );

			focused.SetValue( null, true );
			Key( true );
			Assert.IsTrue( InputRouter.IsButtonDown( ButtonCode.KEY_W ) );
			Key( false );
			Assert.IsFalse( InputRouter.IsButtonDown( ButtonCode.KEY_W ) );

			Button( true );
			Assert.IsFalse( InputRouter.IsButtonDown( ButtonCode.MouseLeft ), "The window has the mouse, and passes it on itself." );

			relative.SetValue( null, true );
			Button( true );
			Assert.IsTrue( InputRouter.IsButtonDown( ButtonCode.MouseLeft ) );

			for ( var i = 0; i < 2; i++ ) SdlEvents.Dispatch( new Sdl.Event { Type = Sdl.EventType.MouseMotion, Motion = { XRel = 200, YRel = 100 } } );
			relative.SetValue( null, false );
			var delta = InputRouter.MouseCursorDelta;
			HostSurfaceInput.OnMousePosition( new Vector2( 10, 10 ) );
			Assert.AreEqual( delta, InputRouter.MouseCursorDelta, "Where the cursor is after a capture isn't a move from where the capture got to." );

			Button( false );
			Assert.IsFalse( InputRouter.IsButtonDown( ButtonCode.MouseLeft ), "Let go in the window after the capture ended." );
		}
		finally
		{
			focused.SetValue( null, before.Item1 );
			relative.SetValue( null, before.Item2 );
			WindowInput.SetHostSurface( null );
			PanelWindows.Unregister( window );
			PanelWindowInput.DetachWindow( window.Handle );
		}
	} );

	sealed class HostInWindow : IHostInputSurface
	{
		public IntPtr Window => 1234;
		public bool SetMouseCapture( bool capture ) => capture;
		public void WarpCursor( Vector2 position ) { }
	}

	[TestMethod]
	public void TheGameGetsTheWheelAsItTurned()
	{
		var wheel = Vector2.Zero;
		var context = new InputContext { OnGameMouseWheel = x => wheel = x };

		// Natural scrolling: UI follows the content, which moves opposite to the wheel
		context.IN_MouseWheel( new Vector2( 2, -3 ), new Vector2( -2, 3 ), default );
		Assert.AreEqual( new Vector2( -2, 3 ), wheel );
	}

	[TestMethod]
	public void CommandIsCtrlOnlyOnMacOS()
	{
		var expected = OperatingSystem.IsMacOS() ? KeyboardModifiers.Ctrl : KeyboardModifiers.None;
		Assert.AreEqual( expected, DesktopEvents.Modifiers( 0x0400 ) );
		Assert.AreEqual( expected, DesktopEvents.Modifiers( 0x0800 ) );
		Assert.AreEqual( KeyboardModifiers.Ctrl, DesktopEvents.Modifiers( 0x00c0 ) );
		Assert.AreEqual( KeyboardModifiers.None, DesktopEvents.Modifiers( 0x3000 ) );
	}

	[TestMethod]
	public void ModifierSidesAreNormalized()
	{
		Assert.AreEqual( KeyboardModifiers.Shift | KeyboardModifiers.Ctrl | KeyboardModifiers.Alt, SdlEvents.Modifiers( 0x0541 ) );
		Assert.AreEqual( KeyboardModifiers.Shift | KeyboardModifiers.Ctrl | KeyboardModifiers.Alt, SdlEvents.Modifiers( 0x0a82 ) );
		Assert.AreEqual( KeyboardModifiers.Shift, SdlEvents.Modifiers( 0x0003 ) );
		Assert.AreEqual( KeyboardModifiers.Ctrl, SdlEvents.Modifiers( 0x00c0 ) );
		Assert.AreEqual( KeyboardModifiers.Alt, SdlEvents.Modifiers( 0x0300 ) );
		Assert.AreEqual( KeyboardModifiers.None, SdlEvents.Modifiers( 0x3c00 ) ); // Num/caps lock and GUI have no managed modifier.
	}

	[TestMethod]
	public void GamepadEventsReadSdlWireLayout()
	{
		Span<byte> data = stackalloc byte[128];
		data.Clear();
		BinaryPrimitives.WriteUInt32LittleEndian( data, 0x650 );
		BinaryPrimitives.WriteUInt32LittleEndian( data[16..], 123 );
		data[20] = 4;
		BinaryPrimitives.WriteInt16LittleEndian( data[24..], -32768 );
		fixed ( byte* bytes = data )
		{
			var e = *(Sdl.Event*)bytes;
			Assert.AreEqual( Sdl.EventType.GamepadAxisMotion, e.Type );
			Assert.AreEqual( 123u, e.GamepadAxis.Which );
			Assert.AreEqual( (byte)4, e.GamepadAxis.Axis );
			Assert.AreEqual( (short)-32768, e.GamepadAxis.Value );
			Assert.AreEqual( 123u, e.GamepadDevice.Which );
			Assert.AreEqual( 123u, e.GamepadButton.Which );
			Assert.AreEqual( (byte)4, e.GamepadButton.Button );
		}
	}

	static void WithEvents( Action test )
	{
		var poll = Sdl.Calls.PollEvent;
		var window = Sdl.Calls.GetWindowFromEvent;
		var addWatch = Sdl.Calls.AddEventWatch;
		var removeWatch = Sdl.Calls.RemoveEventWatch;
		var startText = Sdl.Calls.StartTextInput;
		var hint = Sdl.Calls.SetHint;
		var dropTarget = Sdl.Extensions.SetWindowExternalDropTarget;
		var wasMainThread = ThreadSafe.IsMainThread;
		var wantsExit = Application.WantsExit;
		ThreadSafe.MarkMainThread();
		try
		{
			Sdl.Calls.PollEvent = &Poll;
			Sdl.Calls.GetWindowFromEvent = &GetWindow;
			Sdl.Calls.AddEventWatch = &Accept;
			Sdl.Calls.RemoveEventWatch = &RemoveWatch;
			Sdl.Calls.StartTextInput = &StartText;
			Sdl.Calls.SetHint = &AcceptHint;
			Sdl.Extensions.SetWindowExternalDropTarget = &Accept;
			Application.WantsExit = false;
			polls = 0;
			firstEvent = Sdl.EventType.Quit;
			test();
		}
		finally
		{
			Sdl.Calls.PollEvent = poll;
			Sdl.Calls.GetWindowFromEvent = window;
			Sdl.Calls.AddEventWatch = addWatch;
			Sdl.Calls.RemoveEventWatch = removeWatch;
			Sdl.Calls.StartTextInput = startText;
			Sdl.Calls.SetHint = hint;
			Sdl.Extensions.SetWindowExternalDropTarget = dropTarget;
			Application.WantsExit = wantsExit;
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static ).SetValue( null, wasMainThread );
		}
	}

	[UnmanagedCallersOnly]
	static byte Poll( Sdl.Event* e )
	{
		polls++;
		if ( polls > 1 ) return 0;
		SdlEvents.Poll();
		SdlEvents.PollNested();
		*e = new Sdl.Event { Type = firstEvent };
		return 1;
	}

	[UnmanagedCallersOnly] static nint GetWindow( nint e ) => (IntPtr)1234;
	[UnmanagedCallersOnly] static byte AcceptHint( byte* name, byte* value ) => 1;
	[UnmanagedCallersOnly] static byte Accept( nint first, nint second ) => 1;
	[UnmanagedCallersOnly] static void RemoveWatch( nint filter, nint userdata ) { }
	[UnmanagedCallersOnly] static byte StartText( nint window ) => 1;
}
