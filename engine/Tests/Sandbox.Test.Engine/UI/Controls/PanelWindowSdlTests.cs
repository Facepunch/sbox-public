using NativeEngine;
using Sandbox.UI;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Reflection;

namespace UITests.Controls;

[TestClass, DoNotParallelize]
public unsafe class PanelWindowSdlTests
{
	FakePanelWindow window;
	delegate* unmanaged< IntPtr, float, float, void > savedWarp;
	static IntPtr dialogCallback, dialogContext;

	[TestMethod]
	public void OverlappingDialogsDoNotShareASelection()
	{
		var saved = Sdl.__N.globalSdl_ShowOpenFolderDialogAt;
		var wasMainThread = ThreadSafe.IsMainThread;
		ThreadSafe.MarkMainThread();
		try
		{
			Sdl.__N.globalSdl_ShowOpenFolderDialogAt = &OpenFolder;
			var first = PanelWindowDialogs.PickFolder( IntPtr.Zero, null );
			var second = PanelWindowDialogs.PickSaveFile( IntPtr.Zero, null, null );
			Assert.IsTrue( second.IsCompletedSuccessfully );
			Assert.IsNull( second.Result );
			Assert.IsFalse( first.IsCompleted, "The original dialog must remain pending." );
		}
		finally
		{
			if ( dialogCallback != IntPtr.Zero )
			{
				((delegate* unmanaged[Cdecl]< IntPtr, IntPtr, int, void >)dialogCallback)( dialogContext, IntPtr.Zero, -1 );
				MainThread.RunQueues();
				dialogCallback = IntPtr.Zero;
			}
			Sdl.__N.globalSdl_ShowOpenFolderDialogAt = saved;
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static ).SetValue( null, wasMainThread );
		}
	}

	[UnmanagedCallersOnly]
	static void OpenFolder( IntPtr callback, IntPtr context, IntPtr window, IntPtr path )
	{
		dialogCallback = callback;
		dialogContext = context;
	}

	[TestInitialize]
	public void Setup()
	{
		savedWarp = Sdl.__N.globalSdl_WarpMouseInWindow;
		Sdl.__N.globalSdl_WarpMouseInWindow = &WarpMouse;
		window = new FakePanelWindow { Handle = 1234 };
		PanelWindows.Register( window );
	}

	[TestCleanup]
	public void Cleanup()
	{
		Sdl.__N.globalSdl_WarpMouseInWindow = savedWarp;
		PanelWindows.CaptureWindow = null;
		PanelWindows.CaptureDelta = default;
		PanelWindows.SkipNextCaptureDelta = false;
		PanelWindows.Unregister( window );
	}

	[UnmanagedCallersOnly]
	static void WarpMouse( IntPtr window, float x, float y ) { }

	// Write SDL's wire layout independently of the managed structs, including their padding.
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public unsafe void MouseMotionPreservesPositionAndRelativeDelta( bool captured )
	{
		Span<byte> data = stackalloc byte[128];
		data.Clear();
		BinaryPrimitives.WriteUInt32LittleEndian( data, 0x400 ); // SDL_EVENT_MOUSE_MOTION
		BinaryPrimitives.WriteSingleLittleEndian( data[28..], 120.5f );
		BinaryPrimitives.WriteSingleLittleEndian( data[32..], 75.25f );
		BinaryPrimitives.WriteSingleLittleEndian( data[36..], -3.5f );
		BinaryPrimitives.WriteSingleLittleEndian( data[40..], 2.25f );
		if ( captured ) PanelWindows.CaptureWindow = window;

		fixed ( byte* e = data ) PanelWindowInput.OnEvent( window.Handle, in *(Sdl.Event*)e );

		Assert.AreEqual( captured ? new Vector2( -3.5f, 2.25f ) : Vector2.Zero, PanelWindows.CaptureDelta );
		Assert.AreEqual( captured ? Vector2.Zero : new Vector2( 120.5f, 75.25f ), window.CursorPosition );
	}

	/// <summary>
	/// The axis can travel farther than the window while the pointer stays on the label.
	/// </summary>
	[TestMethod]
	public void NumberEntryScrubsWithPinnedCursor()
	{
		ThreadSafe.MarkMainThread();
		using var surface = new UISurface();
		var entry = surface.Root.AddChild<NumberEntry>();
		entry.Prefix = "X";
		entry.Text = "0";
		entry.PrefixLabel.Box.Rect = new Rect( 0, 0, 24, 24 );
		surface.Root.MousePos = new Vector2( 12, 12 );

		void Button( string name, string button ) => entry.DispatchEventImmediate( new MousePanelEvent( name, entry, button ) );

		Button( "onmousedown", "mouseleft" );
		Assert.IsTrue( entry.HasMouseCapture );
		window.Surface = surface;
		PanelWindows.CaptureWindow = window;
		MoveCapturedMouse( entry, 2000, 140 );
		Assert.AreEqual( "20", entry.Text );

		surface.SetMouseButton( MouseButtons.Right, true );
		MoveCapturedMouse( entry, -1000, 0 );
		Assert.AreEqual( "19", entry.Text );

		surface.SetMouseButton( MouseButtons.Right, false );
		Button( "onmouseup", "mouseright" );
		Assert.IsTrue( entry.HasMouseCapture );
		Button( "onmouseup", "mouseleft" );
		entry.Tick();
		Assert.IsFalse( entry.HasMouseCapture );
		Assert.AreEqual( "19", entry.Text );
	}

	/// <summary>
	/// The slider's prefix uses relative motion and keeps a pending edit until the left button is released.
	/// </summary>
	[TestMethod]
	public void SliderPrefixScrubsWithPinnedCursor()
	{
		ThreadSafe.MarkMainThread();
		using var surface = new UISurface();
		float value = 50;
		var slider = surface.Root.AddChild<SliderControl>();
		slider.Property = Game.TypeLibrary.CreateProperty<float>( "Amount", () => value, v => value = v,
			[new RangeAttribute( 0, 100 ), new StepAttribute( 1 ), new ApplyOnReleaseAttribute()] );
		var chip = slider.Children.Single( child => child.HasClass( "prefix-chip" ) );
		chip.Box.Rect = new Rect( 0, 0, 24, 24 );
		surface.Root.MousePos = new Vector2( 12, 12 );

		void Button( string name, string button ) => chip.DispatchEventImmediate( new MousePanelEvent( name, chip, button ) );

		Button( "onmousedown", "mouseleft" );
		Assert.IsTrue( slider.HasMouseCapture );
		window.Surface = surface;
		PanelWindows.CaptureWindow = window;
		MoveCapturedMouse( slider, 2000, 0 );
		Assert.AreEqual( 100f, slider.Value );

		surface.SetMouseButton( MouseButtons.Right, true );
		Button( "onmousedown", "mouseright" );
		MoveCapturedMouse( slider, -1010, 0 );
		Assert.AreEqual( 90f, slider.Value );

		surface.SetMouseButton( MouseButtons.Right, false );
		Button( "onmouseup", "mouseright" );
		Assert.IsTrue( slider.HasMouseCapture );
		Assert.AreEqual( 50f, value );

		Button( "onmouseup", "mouseleft" );
		Assert.IsFalse( slider.HasMouseCapture );
		Assert.AreEqual( 90f, value );
	}

	void MoveCapturedMouse( Panel owner, float dx, float dy )
	{
		PanelWindowInput.OnMouseMove( window.Handle, 12, 12, dx, dy );
		window.Surface.System.Input.Tick( [], false );
		owner.RunPendingEvents();
	}

	/// <summary>
	/// Ordinary moves carry the accumulated surface delta to the pressed panel once.
	/// </summary>
	[TestMethod]
	public void MouseMoveCarriesAccumulatedDelta()
	{
		ThreadSafe.MarkMainThread();
		using var surface = new UISurface();
		var pressed = surface.Root.AddChild<Panel>();
		var hovered = surface.Root.AddChild<Panel>();
		var moves = new List<Vector2>();
		pressed.AddEventListener( "onmousemove", e => moves.Add( ((MousePanelEvent)e).MouseDelta ) );

		surface.MouseMoved( new Vector2( 4, -8 ) );
		surface.MouseMoved( new Vector2( 9, -2 ) );
		surface.System.InputEventQueue.Tick( hovered, pressed );
		surface.System.InputEventQueue.Tick( hovered, pressed );
		pressed.RunPendingEvents();

		CollectionAssert.AreEqual( new[] { new Vector2( 9, -2 ) }, moves );
	}

	[TestMethod]
	[DataRow( 0x209u, 1 )] // SDL_EVENT_WINDOW_MINIMIZED
	[DataRow( 0x20au, 2 )] // SDL_EVENT_WINDOW_MAXIMIZED
	[DataRow( 0x20bu, 0 )] // SDL_EVENT_WINDOW_RESTORED
	public unsafe void WindowStateEventsReachTheirWindow( uint type, int expected )
	{
		window.StateChanged( -1 );
		var e = new Sdl.Event { Type = (Sdl.EventType)type };
		PanelWindowInput.OnEvent( window.Handle, in e );
		Assert.AreEqual( expected, window.WindowState );
	}

	[TestMethod]
	public unsafe void CloseRequestOnlyClosesTheAddressedWindow()
	{
		var e = new Sdl.Event { Type = (Sdl.EventType)0x210 }; // SDL_EVENT_WINDOW_CLOSE_REQUESTED
		PanelWindowInput.OnEvent( 5678, in e );
		Assert.IsFalse( window.CloseRequested );
		PanelWindowInput.OnEvent( window.Handle, in e );
		Assert.IsTrue( window.CloseRequested );
	}
}
