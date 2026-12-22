using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class SdlWindowTests
{
	static Vector2 pixelSize;
	static bool modeAvailable, fullscreen, syncedAfterRequest;
	static int fullscreenExits;
	static IntPtr fullscreenMode;
	static readonly List<string> destroyed = new();

	[TestMethod]
	public void DisposeDestroysTheWindowOnlyOnce() => WithWindow( window =>
	{
		window.Dispose();
		window.Dispose();
		CollectionAssert.AreEqual( new[] { "window" }, destroyed );
		Assert.AreEqual( IntPtr.Zero, window.Handle );
	} );

	[TestMethod]
	public void DesktopFullscreenDoesNotSelectAnExclusiveMode() => WithWindow( window =>
	{
		modeAvailable = true;
		Assert.IsTrue( window.SetFullscreen( true ) );
		Assert.IsTrue( fullscreen );
		Assert.AreEqual( IntPtr.Zero, fullscreenMode );
		Assert.AreEqual( !OperatingSystem.IsLinux(), syncedAfterRequest,
			"Linux must not wait for a desktop fullscreen acknowledgement that Gamescope may never send." );
	} );

	[TestMethod]
	public void FullscreenModeChangesStayFullscreenAndFallbackUsesDesktop() => WithWindow( window =>
	{
		fullscreen = true;
		modeAvailable = true;
		Assert.IsTrue( window.SetFullscreen( true, 1920, 1080 ) );
		Assert.AreNotEqual( IntPtr.Zero, fullscreenMode );
		Assert.IsTrue( syncedAfterRequest );

		modeAvailable = false;
		Assert.IsTrue( window.SetFullscreen( true, 3840, 2160 ) );
		Assert.AreEqual( IntPtr.Zero, fullscreenMode );
		Assert.AreEqual( 0, fullscreenExits );
	} );

	static void WithWindow( Action<SdlWindow> test )
	{
		var getSize = Sdl.Calls.GetWindowSizeInPixels;
		var flags = Sdl.Calls.GetWindowFlags;
		var destroyWindow = Sdl.Calls.DestroyWindow;
		var sync = Sdl.Calls.SyncWindow;
		var getDisplay = Sdl.Calls.GetDisplayForWindow;
		var closest = Sdl.Calls.GetClosestFullscreenDisplayMode;
		var setMode = Sdl.Calls.SetWindowFullscreenMode;
		var setFullscreen = Sdl.Calls.SetWindowFullscreen;
		var wasMainThread = ThreadSafe.IsMainThread;
		ThreadSafe.MarkMainThread();
		try
		{
			Sdl.Calls.GetWindowSizeInPixels = &GetSize;
			Sdl.Calls.GetWindowFlags = &GetFlags;
			Sdl.Calls.DestroyWindow = &DestroyWindow;
			Sdl.Calls.SyncWindow = &Sync;
			Sdl.Calls.GetDisplayForWindow = &GetDisplay;
			Sdl.Calls.GetClosestFullscreenDisplayMode = &GetClosest;
			Sdl.Calls.SetWindowFullscreenMode = &SetMode;
			Sdl.Calls.SetWindowFullscreen = &SetFullscreen;

			pixelSize = new Vector2( 800, 600 );
			fullscreen = modeAvailable = syncedAfterRequest = false;
			fullscreenExits = 0;
			fullscreenMode = IntPtr.Zero;
			destroyed.Clear();
			using var window = new SdlWindow( (IntPtr)1 );
			test( window );
		}
		finally
		{
			Sdl.Calls.GetWindowSizeInPixels = getSize;
			Sdl.Calls.GetWindowFlags = flags;
			Sdl.Calls.DestroyWindow = destroyWindow;
			Sdl.Calls.SyncWindow = sync;
			Sdl.Calls.GetDisplayForWindow = getDisplay;
			Sdl.Calls.GetClosestFullscreenDisplayMode = closest;
			Sdl.Calls.SetWindowFullscreenMode = setMode;
			Sdl.Calls.SetWindowFullscreen = setFullscreen;
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.NonPublic | BindingFlags.Static ).SetValue( null, wasMainThread );
		}
	}

	[UnmanagedCallersOnly]
	static byte GetSize( nint window, int* width, int* height ) { *width = (int)pixelSize.x; *height = (int)pixelSize.y; return 1; }
	[UnmanagedCallersOnly]
	static ulong GetFlags( nint window ) => fullscreen ? (ulong)Sdl.WindowFlags.Fullscreen : 0;
	[UnmanagedCallersOnly]
	static void DestroyWindow( nint window ) => destroyed.Add( "window" );
	[UnmanagedCallersOnly]
	static byte Sync( nint window )
	{
		syncedAfterRequest = true;
		return 1;
	}
	[UnmanagedCallersOnly]
	static uint GetDisplay( nint window ) => 1;
	[UnmanagedCallersOnly]
	static byte GetClosest( uint display, int width, int height, float refresh, byte highDensity, Sdl.DisplayMode* mode )
	{
		*mode = new Sdl.DisplayMode { Width = width, Height = height, RefreshRate = refresh };
		return modeAvailable ? (byte)1 : (byte)0;
	}
	[UnmanagedCallersOnly]
	static byte SetMode( nint window, nint mode ) { fullscreenMode = mode; return 1; }
	[UnmanagedCallersOnly]
	static byte SetFullscreen( nint window, byte value )
	{
		syncedAfterRequest = false;
		fullscreen = value != 0;
		if ( !fullscreen ) fullscreenExits++;
		return 1;
	}
}
