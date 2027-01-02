using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class GameWindowModeTests
{
	static bool fullscreen, waiting, canComplete;
	static int exitRequests, boundsQueries;
	static Vector2 size, position;
	static IntPtr displayMode;

	[TestMethod]
	public void FullscreenExitTimeoutDefersSizingUntilTheDesktopIsRestored()
	{
		var sync = Sdl.Calls.SyncWindow;
		var error = Sdl.Calls.GetError;
		var flags = Sdl.Calls.GetWindowFlags;
		var setFullscreen = Sdl.Calls.SetWindowFullscreen;
		var display = Sdl.Calls.GetDisplayForWindow;
		var bounds = Sdl.Calls.GetDisplayUsableBounds;
		var fullscreenMode = Sdl.Calls.SetWindowFullscreenMode;
		var bordered = Sdl.Calls.SetWindowBordered;
		var resizable = Sdl.Calls.SetWindowResizable;
		var setSize = Sdl.Calls.SetWindowSize;
		var setPosition = Sdl.Calls.SetWindowPosition;
		var destroy = Sdl.Calls.DestroyWindow;
		var wasMainThread = ThreadSafe.IsMainThread;
		ThreadSafe.MarkMainThread();

		try
		{
			Sdl.Calls.SyncWindow = &Sync;
			Sdl.Calls.GetError = &GetError;
			Sdl.Calls.GetWindowFlags = &GetFlags;
			Sdl.Calls.SetWindowFullscreen = &SetFullscreen;
			Sdl.Calls.GetDisplayForWindow = &GetDisplay;
			Sdl.Calls.GetDisplayUsableBounds = &GetBounds;
			Sdl.Calls.SetWindowFullscreenMode = &SetFullscreenMode;
			Sdl.Calls.SetWindowBordered = &SetFlag;
			Sdl.Calls.SetWindowResizable = &SetFlag;
			Sdl.Calls.SetWindowSize = &SetSize;
			Sdl.Calls.SetWindowPosition = &SetPosition;
			Sdl.Calls.DestroyWindow = &Destroy;

			fullscreen = true;
			waiting = canComplete = false;
			exitRequests = boundsQueries = 0;
			size = position = default;
			// Exercise the real mode application without creating an OS window or GPU resources.
			var window = (GameWindow)RuntimeHelpers.GetUninitializedObject( typeof( GameWindow ) );
			using var sdlWindow = new SdlWindow( (IntPtr)1 );
			typeof( GameWindow ).GetField( "window", BindingFlags.NonPublic | BindingFlags.Instance ).SetValue( window, sdlWindow );
			var apply = typeof( GameWindow ).GetMethod( "ApplyWindowMode", BindingFlags.NonPublic | BindingFlags.Instance )
				.CreateDelegate<Func<GameWindow.WindowMode, bool>>( window );
			var mode = new GameWindow.WindowMode( false, false, 3840, 2160 );

			Assert.IsFalse( apply( mode ) );
			Assert.AreEqual( 1, exitRequests );
			Assert.AreEqual( 0, boundsQueries, "The old exclusive bounds must not be used after a timeout." );

			Assert.IsFalse( apply( mode ) );
			Assert.AreEqual( 1, exitRequests, "A pending transition must finish before another request is issued." );
			Assert.AreEqual( 0, boundsQueries );

			canComplete = true;
			Assert.IsTrue( apply( mode ) );
			Assert.AreEqual( new Vector2( 2560, 1440 ), size );
			Assert.AreEqual( new Vector2( 100, 50 ), position );
			Assert.AreEqual( 1, boundsQueries );
			Assert.IsTrue( apply( mode ) );
			Assert.AreEqual( 1, boundsQueries, "Only a completed mode should be cached." );
			window.InvalidateWindowMode();
			Assert.IsTrue( apply( mode ) );
			Assert.AreEqual( 2, boundsQueries, "A user resize must allow the same mode to be applied again." );

			if ( GameWindow.UsesDesktopFullscreen )
			{
				foreach ( var requested in new[]
				{
					new GameWindow.WindowMode( false, true, 1280, 720 ),
					new GameWindow.WindowMode( true, false, 1280, 720 ),
					new GameWindow.WindowMode( true, true, 1280, 720 )
				} )
				{
					var previousBoundsQueries = boundsQueries;
					Assert.IsTrue( apply( requested ) );
					Assert.IsTrue( fullscreen );
					Assert.AreEqual( IntPtr.Zero, displayMode, "Linux and macOS must use desktop fullscreen." );
					Assert.AreEqual( previousBoundsQueries, boundsQueries, "Desktop fullscreen must not resize an ordinary window." );
					Assert.IsTrue( apply( mode ), "Returning to a bordered window must still work." );
					Assert.IsFalse( fullscreen );
				}
			}
		}
		finally
		{
			Sdl.Calls.SyncWindow = sync;
			Sdl.Calls.GetError = error;
			Sdl.Calls.GetWindowFlags = flags;
			Sdl.Calls.SetWindowFullscreen = setFullscreen;
			Sdl.Calls.GetDisplayForWindow = display;
			Sdl.Calls.GetDisplayUsableBounds = bounds;
			Sdl.Calls.SetWindowFullscreenMode = fullscreenMode;
			Sdl.Calls.SetWindowBordered = bordered;
			Sdl.Calls.SetWindowResizable = resizable;
			Sdl.Calls.SetWindowSize = setSize;
			Sdl.Calls.SetWindowPosition = setPosition;
			Sdl.Calls.DestroyWindow = destroy;
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static ).SetValue( null, wasMainThread );
		}
	}

	[UnmanagedCallersOnly]
	static byte Sync( nint window )
	{
		if ( !waiting ) return 1;
		if ( !canComplete ) return 0;
		waiting = fullscreen = false;
		return 1;
	}

	[UnmanagedCallersOnly]
	static void Destroy( nint window ) { }
	[UnmanagedCallersOnly]
	static byte* GetError() => default;
	[UnmanagedCallersOnly]
	static ulong GetFlags( nint window ) => fullscreen ? (ulong)Sdl.WindowFlags.Fullscreen : 0;
	[UnmanagedCallersOnly]
	static byte SetFullscreen( nint window, byte value )
	{
		if ( value != 0 )
		{
			fullscreen = true;
			return 1;
		}
		exitRequests++;
		waiting = true;
		return 1;
	}
	[UnmanagedCallersOnly]
	static uint GetDisplay( nint window ) => 1;
	[UnmanagedCallersOnly]
	static byte GetBounds( uint display, Sdl.Rect* bounds )
	{
		boundsQueries++;
		*bounds = new Sdl.Rect { X = 100, Y = 50, Width = fullscreen ? 1280 : 2560, Height = fullscreen ? 720 : 1440 };
		return 1;
	}
	[UnmanagedCallersOnly]
	static byte SetFullscreenMode( nint window, nint mode ) { displayMode = mode; return 1; }
	[UnmanagedCallersOnly]
	static byte SetFlag( nint window, byte value ) => 1;
	[UnmanagedCallersOnly]
	static byte SetSize( nint window, int width, int height )
	{
		size = new Vector2( width, height );
		return 1;
	}
	[UnmanagedCallersOnly]
	static byte SetPosition( nint window, int x, int y )
	{
		position = new Vector2( x, y );
		return 1;
	}
}
