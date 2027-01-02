using Sdl = Borealis.Sdl.SdlApi;
using System.Diagnostics;
using System.Threading;
using Sandbox.Engine.Settings;
using Sandbox.Utility;

namespace Sandbox.Engine;

/// <summary>
/// The client's startup splash, drawn on Vulkan in the game's own window from as early as the window exists.
/// <para>
/// The main thread makes the window, configured as the game's, shows it at once and captures its surface. The device starts
/// on a worker after Steam's Vulkan layers initialize (<see cref="Graphics.BeginEarlyDevice"/>). The splash's own thread
/// makes the window's swap chain once the device is there and presents the splash (<see cref="StartupSplashPainter"/>) at
/// the display's pace, whatever the main thread is doing; the main thread only passes it progress and pumps the window's
/// events. The engine's first frame takes the window, swap chain and all (<see cref="HandOver"/>): the thread stops, its
/// last frame is waited for, and from then the main thread draws the splash in place of the engine's frames until the menu's
/// shell is usable (<see cref="StartupReadiness"/>), or an exported game's loading screen takes over.
/// </para>
/// </summary>
[SkipHotload]
internal sealed class StartupSplash : IDisposable
{
	readonly bool standalone;
	readonly bool vsync;
	readonly StartupSplashPainter painter;
	readonly Action<global::Borealis.Vulkan.CommandList, global::Borealis.Vulkan.TextureHandle, int, int> record;
	readonly object state = new();

	// The window's surface, captured here on the main thread, and the swap chain the splash's thread makes from it
	WindowSurface surface;
	BorealisVulkanWindow window;

	// Whether a swap chain was made from the surface, which then owns its wrappers: the surface is still used to fit the
	// macOS layer from the main thread, but no longer disposed here
	volatile bool surfaceTaken;

	Thread thread;
	volatile bool stopping;
	volatile bool failed;
	float progress;
	string status = "Starting";
	int pixelWidth, pixelHeight;
	bool handleOwned = true;
	bool pollingEvents;
	bool handedOver;
	long frames;

	// Covering the menu once the engine has the window: progress eases on from where startup left it
	Stopwatch coverClock;
	float coverFrom;

	/// <summary>The game's SDL window, made by the splash and then the game's.</summary>
	internal IntPtr Handle { get; private set; }

	/// <summary>Whether the window was closed during startup: the game is quitting, and it's never shown again.</summary>
	internal bool Closed { get; private set; }

	internal float Progress { get { lock ( state ) return progress; } }
	internal string Status { get { lock ( state ) return status; } }

	/// <summary>Where the bar has got to on screen.</summary>
	internal float ShownProgress => painter.ShownProgress;

	/// <summary>Frames the splash has presented, for the tests and the startup's record.</summary>
	internal long FramesPresented => Interlocked.Read( ref frames );

	/// <summary>
	/// Make the game's window, configured as the game will have it (size, position, borderless), show it and start the splash.
	/// Main thread, once the managed file system is up and the device has been started (<see cref="Graphics.BeginEarlyDevice"/>).
	/// </summary>
	internal StartupSplash( string title )
	{
		using var timing = ProfileScope.Open( "StartupSplash" );
		ThreadSafe.AssertIsMainThread();
		if ( OperatingSystem.IsLinux() ) Sdl.SetHint( "SDL_VIDEO_X11_NET_WM_PING", "0" );

		standalone = Application.IsStandalone;
		BorealisVulkanWindow.ReadStartupFullScreenExclusive();
		painter = new StartupSplashPainter( standalone );
		record = painter.Record;

		GameWindow.VideoMode mode;
		using ( ProfileScope.Open( "StartupSplash.VideoMode" ) )
		{
			mode = GameWindow.VideoMode.FromCommandLine( RenderSettings.Instance );
		}
		vsync = mode.VSync;
		var requested = mode.Window;

		var borderless = requested.Fullscreen || requested.Borderless;
		var bounds = SdlDisplay.GetBounds( SdlDisplay.Primary, usable: !borderless );
		if ( bounds.Width <= 0 || bounds.Height <= 0 )
			throw new InvalidOperationException( "Couldn't determine primary display bounds for the startup window" );

		// Fullscreen is applied once the engine has the window (GameWindow's pending mode); until then it covers the display
		var size = requested.Fullscreen ? bounds.Size : requested.GetSize( bounds.Size );
		var width = Math.Max( (int)size.x, 1 );
		var height = Math.Max( (int)size.y, 1 );

		// Not SDL's startup window, which never erases its background: this one is shown before anything is presented to it,
		// and black is what SDL erases it to until the splash's first frame
		using ( ProfileScope.Open( "StartupSplash.CreateWindow" ) )
		{
			Handle = Sdl.CreateWindow( title, width, height, Sdl.WindowFlags.Hidden | (borderless ? Sdl.WindowFlags.Borderless : Sdl.WindowFlags.Resizable) | GameWindow.PixelDensityFlag );
		}
		if ( Handle == IntPtr.Zero )
			throw new InvalidOperationException( $"Couldn't create the game window: {Sdl.GetError()}" );

		try
		{
			var x = (int)bounds.Left + ((int)bounds.Width - width) / 2;
			var y = (int)bounds.Top + ((int)bounds.Height - height) / 2;
			if ( CommandLine.HasSwitch( "-x" ) ) x = CommandLine.GetSwitchInt( "-x", x );
			if ( CommandLine.HasSwitch( "-y" ) ) y = CommandLine.GetSwitchInt( "-y", y );

			SdlWindow.WarnIfFailed( Sdl.SetWindowPosition( Handle, x, y ) );
			SdlWindow.Check( Sdl.SetWindowBordered( Handle, !borderless ) );
			SdlWindow.Check( Sdl.SetWindowResizable( Handle, true ) );

			using ( ProfileScope.Open( "StartupSplash.ShowWindow" ) )
			{
				SdlWindow.Check( Sdl.ShowWindow( Handle ) );
				SdlWindow.WarnIfFailed( Sdl.SyncWindow( Handle ) );
			}
			StartupMilestones.Mark( "WindowShown" );

			using ( ProfileScope.Open( "StartupSplash.CaptureSurface" ) )
			{
				surface = WindowSurface.Of( Handle );
			}
			(pixelWidth, pixelHeight) = surface.PixelSize;

			if ( !standalone ) StartupReadiness.BeginCover();

			thread = new Thread( Run ) { IsBackground = true, Name = "Startup Splash" };
			thread.Start();
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	/// <summary>
	/// The splash's thread: decode the images, wait for the device, make the swap chain and present until stopped. A failure
	/// ends it, logged: the engine's own start then meets and reports whatever was wrong.
	/// </summary>
	void Run()
	{
		try
		{
			painter.LoadImages();

			BorealisVulkanRenderBackend backend = null;
			var frameStart = Stopwatch.GetTimestamp();
			while ( !stopping )
			{
				// The device the worker is making, or the engine's once it has one (the worker's failed, or VR made it)
				if ( backend is null )
				{
					backend = Graphics.EarlyDeviceIfReady;
					if ( backend is null )
					{
						Thread.Sleep( 2 );
						continue;
					}
				}

				if ( window is null )
				{
					using ( ProfileScope.Open( "StartupSplash.CreateSwapChain" ) )
					{
						window = new BorealisVulkanWindow( backend, surface, vsync );
						surfaceTaken = true;
					}
					painter.Attach( backend.Device );
				}

				if ( backend.Device.IsLost )
				{
					failed = true;
					return;
				}

				var (width, height, target, text) = Snapshot();
				painter.Advance( target );
				painter.Prepare( width, height, text );

				frameStart = Stopwatch.GetTimestamp();
				if ( window.PresentDirect( backend.Device, width, height, record ) && Interlocked.Increment( ref frames ) == 1 )
					StartupMilestones.Mark( "SplashFirstPresent" );

				// The acquire paces it with vsync; without, or minimised, it's held to about 60 frames a second
				var spent = Stopwatch.GetElapsedTime( frameStart ).TotalMilliseconds;
				if ( spent < 16 ) Thread.Sleep( (int)(16 - spent) );
			}
		}
		catch ( Exception e )
		{
			failed = true;
			Log.Warning( e, $"The startup splash stopped drawing: {e.Message}" );
		}
	}

	(int Width, int Height, float Progress, string Status) Snapshot()
	{
		lock ( state ) return (pixelWidth, pixelHeight, progress, status);
	}

	/// <summary>Move the bar on, never back, and keep the window responding. Main thread.</summary>
	internal void UpdateProgress( float value, string newStatus )
	{
		ThreadSafe.AssertIsMainThread();
		if ( float.IsNaN( value ) ) return;

		lock ( state )
		{
			value = Math.Clamp( value, 0, 1 );
			if ( value >= progress ) progress = value;
			if ( newStatus is not null ) status = newStatus;
		}

		PumpEvents();
	}

	/// <summary>
	/// Service the window while the main thread is busy starting the engine: closing it quits, a resize is passed to the splash,
	/// and once the engine has a game window everything else is routed as a frame would.
	/// </summary>
	unsafe void PumpEvents()
	{
		if ( pollingEvents || handedOver || Handle == IntPtr.Zero ) return;
		pollingEvents = true;
		try
		{
			var started = Stopwatch.GetTimestamp();
			while ( Sdl.PollEvent( out var e ) )
			{
				var eventWindow = Sdl.GetWindowFromEvent( (IntPtr)(&e) );
				if ( e.Type == Sdl.EventType.Quit || (e.Type == Sdl.EventType.WindowCloseRequested && eventWindow == Handle) )
				{
					Close();
					break;
				}

				// The window's own events are the splash's until the engine takes it, and its size is read again then
				if ( eventWindow == Handle )
				{
					if ( e.Type is Sdl.EventType.WindowResized or Sdl.EventType.WindowPixelSizeChanged or Sdl.EventType.WindowRestored or Sdl.EventType.WindowMaximized or Sdl.EventType.WindowMinimized )
						RefreshSize();
				}
				else if ( GameWindow.Current is not null )
				{
					try { SdlEvents.Dispatch( e ); }
					catch ( Exception exception ) { Log.Warning( exception, $"SDL event {e.Type} failed" ); }
				}

				if ( Stopwatch.GetElapsedTime( started ).TotalMilliseconds > 5 ) break;
			}
		}
		finally
		{
			pollingEvents = false;
		}
	}

	/// <summary>The window's size in pixels for the splash's thread, read here on the main thread, where SDL's calls belong.</summary>
	void RefreshSize()
	{
		var minimised = (Sdl.GetWindowFlags( Handle ) & Sdl.WindowFlags.Minimized) != 0;
		if ( !Sdl.GetWindowSizeInPixels( Handle, out var width, out var height ) ) return;
		surface?.Fit();
		lock ( state )
		{
			(pixelWidth, pixelHeight) = minimised ? (0, 0) : (width, height);
		}
	}

	/// <summary>
	/// The window was closed while starting: quit, hide it at once and stop drawing. It isn't destroyed until shutdown, and
	/// nothing shows it again.
	/// </summary>
	void Close()
	{
		if ( Closed ) return;
		Closed = true;
		Application.Exit();
		StopThread();
		if ( Handle != IntPtr.Zero ) SdlWindow.WarnIfFailed( Sdl.HideWindow( Handle ) );
	}

	/// <summary>The game window has adopted the SDL window: it destroys it from now on.</summary>
	internal void ReleaseHandle() => handleOwned = false;

	/// <summary>Stop the splash's thread, letting it finish the frame it's presenting.</summary>
	void StopThread()
	{
		var running = thread;
		if ( running is null ) return;

		stopping = true;

		// Ownership cannot pass to the engine, or teardown, until the splash has left the swap chain.
		// An acquire can outlast a refresh (for example while minimised); a timeout isn't a handover.
		running.Join();
		thread = null;
	}

	/// <summary>
	/// The engine's first frame takes the window: the splash's thread stops, the GPU finishes what it submitted, and the swap
	/// chain is handed over, before the device's first frame. Makes it now if the splash's thread never got to, on the
	/// engine's device. Main thread.
	/// </summary>
	internal BorealisVulkanWindow HandOver()
	{
		ThreadSafe.AssertIsMainThread();
		StopThread();
		handedOver = true;

		var backend = RenderBackend.Default as BorealisVulkanRenderBackend;
		if ( !Closed && window is null && backend is not null && surface is not null )
		{
			window = new BorealisVulkanWindow( backend, surface, vsync );
			surfaceTaken = true;
			if ( !failed && !Closed ) painter.Attach( backend.Device );
		}
		if ( !surfaceTaken ) surface?.Dispose();
		surface = null;

		if ( window is not null && backend is not null ) window.FinishDirect( backend.Device );

		StartupMilestones.Mark( "HandOver", $"{FramesPresented} splash frames{(failed ? ", splash failed" : "")}" );

		var handed = window;
		window = null;
		return handed;
	}

	/// <summary>
	/// Cover the menu while it's built, on the main thread, in place of the engine's frame: false when it can't draw (it
	/// failed, or there's no swap chain), and the engine should draw instead.
	/// </summary>
	internal bool PresentCover( BorealisVulkanWindow target, Vector2 pixelSize )
	{
		if ( failed || Closed || !painter.IsAttached || target is null || RenderBackend.Default is not BorealisVulkanRenderBackend backend ) return false;

		if ( coverClock is null )
		{
			coverClock = Stopwatch.StartNew();
			coverFrom = Math.Max( Progress, 0.4f );
		}

		// No way to tell how far along the menu is: ease on towards nearly done, slowing as it goes
		var target01 = coverFrom + (0.93f - coverFrom) * (1 - MathF.Exp( -(float)coverClock.Elapsed.TotalSeconds / 3 ));
		var (width, height) = ((int)pixelSize.x, (int)pixelSize.y);
		if ( (width, height) != (pixelWidth, pixelHeight) )
		{
			pixelWidth = width;
			pixelHeight = height;
			target.FitLayer();
		}

		try
		{
			painter.Advance( target01 );
			painter.Prepare( width, height, standalone ? null : "Building the menu" );
			if ( target.PresentDirect( backend.Device, width, height, record ) ) Interlocked.Increment( ref frames );
			return true;
		}
		catch ( Exception e ) when ( e is not global::Borealis.Vulkan.GpuException { IsDeviceLost: true } )
		{
			failed = true;
			Log.Warning( e, $"The startup splash stopped drawing: {e.Message}" );
			return false;
		}
	}

	/// <summary>
	/// Let go of everything: the thread first, then its drawing, a swap chain nobody took, and the window if no game window
	/// adopted it. Main thread, before the device and SDL go.
	/// </summary>
	public void Dispose()
	{
		StopThread();

		if ( window is not null )
		{
			if ( RenderBackend.Default is BorealisVulkanRenderBackend backend ) window.FinishDirect( backend.Device );
			else if ( Graphics.EarlyDeviceIfReady is { } early ) window.FinishDirect( early.Device );
			window.Dispose();
			window = null;
		}

		painter.Dispose();
		if ( !surfaceTaken ) surface?.Dispose();
		surface = null;

		if ( handleOwned && Handle != IntPtr.Zero ) Sdl.DestroyWindow( Handle );
		Handle = IntPtr.Zero;
	}
}
