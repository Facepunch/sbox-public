using Borealis.Gpu;
using Borealis.Vulkan;
using NativeEngine;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Draws window frames into an engine render target and copies the result into the swap-chain image for presentation.
/// </summary>
internal sealed partial class BorealisVulkanWindow : IDisposable, IDesktopWindowRenderer
{
	readonly BorealisVulkanRenderBackend backend;
	Texture target;

	// The target as Graphics draws into it, made with it rather than every frame
	RenderTarget targetAsRenderTarget;

	// A surface without a display may have no supported present mode. Keep drawing offscreen and retry swap-chain creation
	// in Update.
	SwapChain swapChain;
	readonly SurfaceSource surface;

	// On macOS, the layer the surface is made from: ours, over the window's view
	readonly CocoaMetalLayer metalLayer;
	bool vsyncWanted;
	long retryAt;

	/// <summary>The size frames are drawn at, in pixels.</summary>
	public Vector2 Size { get; private set; }

	/// <summary>The texture the last frame was drawn into: what was presented, converted first in HDR (<see cref="Hdr"/>).</summary>
	public Texture Target => target;

	public BorealisVulkanWindow( BorealisVulkanRenderBackend backend, IntPtr window, bool vsync ) : this( backend, WindowSurface.Of( window ), vsync )
	{
	}

	/// <summary>
	/// A game window's swap chain from what <see cref="WindowSurface.Of"/> captured on the main thread: this needs no SDL or
	/// Cocoa calls, so it can be made on another thread (the startup splash's). The window takes over the surface's wrappers.
	/// </summary>
	internal BorealisVulkanWindow( BorealisVulkanRenderBackend backend, WindowSurface prepared, bool vsync )
	{
		this.backend = backend;
		sdl = prepared.Sdl;
		metalLayer = prepared.MetalLayer;
		surface = prepared.Surface;
		vsyncWanted = vsync;
		var (width, height) = prepared.PixelSize;
		Size = new Vector2( width, height );
		TryPresenting( width, height );
		if ( swapChain is null ) Log.Warning( $"Borealis.Vulkan: the game window can't be presented to ({unpresentable}); its frames are drawn but not shown until it can be" );
		timestamps = CreateTimestamps( backend, out timestampMs );
		lock ( Live ) Live.Add( this );
	}

	string unpresentable;

	/// <summary>
	/// Make the game window's swap chain, or leave none when its surface can't be presented to: with no display attached the
	/// driver can't say what the surface takes, and the game goes on drawing rather than exiting. A lost device still throws.
	/// </summary>
	void TryPresenting( int width, int height )
	{
		try
		{
			startupAllowFullScreenExclusive ??= AllowFullScreenExclusive;
			swapChain = backend.CreateSwapChain( surface, Math.Max( width, 1 ), Math.Max( height, 1 ), vsyncWanted, startupAllowFullScreenExclusive.Value );

			// Queue presentation separately so the main thread can start the next frame.
			swapChain.PresentOnThread = true;
		}
		catch ( GpuException e ) when ( !e.IsDeviceLost && sdl is not null )
		{
			unpresentable = e.Message;
			retryAt = Environment.TickCount64 + 2000;
			BorealisVulkanStartup.SwapChainFailed( backend.Device, e );
		}
	}

	BorealisVulkanWindow( BorealisVulkanRenderBackend backend, SurfaceSource surface, CocoaMetalLayer metalLayer, IntPtr nativeWindow, Vector2 pixelSize, bool vsync )
	{
		this.backend = backend;
		this.metalLayer = metalLayer;
		NativeWindow = nativeWindow;
		try
		{
			swapChain = backend.CreateSwapChain( surface, Math.Max( (int)pixelSize.x, 1 ), Math.Max( (int)pixelSize.y, 1 ), vsync );
		}
		catch ( GpuException e ) when ( !e.IsDeviceLost )
		{
			// Reported as the game window's is; the editor's widget is left without one, as before
			BorealisVulkanStartup.SwapChainFailed( backend.Device, e );
			throw;
		}

		// Queue widget presents separately so they do not block the editor render thread.
		swapChain.PresentOnThread = true;
		Size = pixelSize;
		timestamps = CreateTimestamps( backend, out timestampMs );
		lock ( Live ) Live.Add( this );
	}

	/// <summary>
	/// Draws frames into <see cref="Target"/> alone, for something else to draw: a view inside a panel window.
	/// </summary>
	internal BorealisVulkanWindow( BorealisVulkanRenderBackend backend )
	{
		this.backend = backend;
		timestamps = CreateTimestamps( backend, out timestampMs );
		lock ( Live ) Live.Add( this );
	}

	// Every window not disposed yet, so the device's shutdown can let go of them first (DisposeAll)
	static readonly List<BorealisVulkanWindow> Live = new();
	bool disposed;

	/// <summary>Release all live swap chains before device shutdown. Editor widgets can outlive the device.</summary>
	internal static void DisposeAll()
	{
		BorealisVulkanWindow[] windows;
		lock ( Live ) windows = Live.ToArray();

		foreach ( var window in windows )
		{
			try
			{
				window.PresentAhead();
			}
			catch ( GpuException e )
			{
				Log.Warning( $"Borealis.Vulkan: a window's last frame wasn't presented at shutdown: {e.Message}" );
			}
			finally
			{
				window.Dispose();
			}
		}
	}

	/// <summary>
	/// Wraps an externally owned window handle. Accepts a Win32 HWND, an X11 window ID (including Qt via XWayland), or a
	/// macOS NSView.
	/// </summary>
	public static BorealisVulkanWindow FromNativeWindow( BorealisVulkanRenderBackend backend, IntPtr window, Vector2 pixelSize, bool vsync )
	{
		if ( window == IntPtr.Zero ) return null;
		var (surface, metalLayer) = NativeSurfaceOf( window );
		return new BorealisVulkanWindow( backend, surface, metalLayer, window, pixelSize, vsync );
	}

	static (SurfaceSource Surface, CocoaMetalLayer MetalLayer) NativeSurfaceOf( IntPtr window )
	{
		if ( OperatingSystem.IsWindows() ) return (SurfaceSource.Win32( GetWindowLongPtrW( window, GWLP_HINSTANCE ), window ), null);
		if ( OperatingSystem.IsLinux() ) return (SurfaceSource.Xlib( X11Display, window ), null);
		if ( OperatingSystem.IsMacOS() )
		{
			var layer = CocoaMetalLayer.ForView( window );
			return (SurfaceSource.Metal( layer.Layer ), layer);
		}
		throw new PlatformNotSupportedException( "Borealis.Vulkan can't present to native windows on this platform" );
	}

	/// <summary>
	/// <see cref="FromNativeWindow"/> for a widget whose native window changed, its old one disposed first: null, with a
	/// warning, when the window can't be presented to, rather than failing the frame that moves it.
	/// </summary>
	public static BorealisVulkanWindow MoveToNativeWindow( BorealisVulkanRenderBackend backend, IntPtr window, Vector2 pixelSize )
	{
		try
		{
			return FromNativeWindow( backend, window, pixelSize, vsync: false );
		}
		catch ( GpuException e ) when ( !e.IsDeviceLost )
		{
			Log.Warning( $"Borealis.Vulkan: no swap chain on a widget's new native window: {e.Message}" );
			return null;
		}
	}

	/// <summary>The window system handle it presents to, made by <see cref="FromNativeWindow"/>; zero on an SDL window.</summary>
	public IntPtr NativeWindow { get; }

	const int GWLP_HINSTANCE = -6;

	[System.Runtime.InteropServices.DllImport( "user32.dll" )]
	static extern IntPtr GetWindowLongPtrW( IntPtr window, int index );

	static IntPtr x11Display;

	/// <summary>
	/// A connection of our own to the X server Qt's windows are on (<c>DISPLAY</c>, as Qt opens it): window ids belong to
	/// the server, so a surface made through it presents to Qt's window. Opened once and kept for the process.
	/// </summary>
	static IntPtr X11Display
	{
		get
		{
			if ( x11Display != IntPtr.Zero ) return x11Display;
			x11Display = XOpenDisplay( IntPtr.Zero );
			if ( x11Display == IntPtr.Zero ) throw new GpuException( $"Couldn't open the X display '{Environment.GetEnvironmentVariable( "DISPLAY" )}'" );
			return x11Display;
		}
	}

	[System.Runtime.InteropServices.DllImport( "libX11.so.6" )]
	static extern IntPtr XOpenDisplay( IntPtr name );

	static TimestampQueries CreateTimestamps( BorealisVulkanRenderBackend backend, out double timestampMs )
	{
		timestampMs = 0;
		if ( !backend.Device.Capabilities.Timestamps ) return null;
		timestampMs = backend.Device.Capabilities.TimestampPeriod / 1e6;
		return backend.Device.CreateTimestamps( 2 * TimedFrames );
	}

	// A frame's GPU time: timestamps at the start of its first block and after the copy into the image, a pair for each of
	// the frames in flight, read back once the GPU is past them
	const int TimedFrames = 4;
	readonly TimestampQueries timestamps;
	readonly double timestampMs;
	ulong timedFrame;

	/// <summary>
	/// The GPU time of the latest frame read back (a few frames old), in milliseconds: from the start of its first block to
	/// the end of the copy into the presented image, every block and Borealis frame between included. Null without timestamps.
	/// </summary>
	public double? GpuFrameMs { get; private set; }

	/// <summary>Which frame <see cref="GpuFrameMs"/> was, counting from this window's first.</summary>
	public ulong GpuFrameNumber { get; private set; }

	int TimestampSlot => (int)(timedFrame % TimedFrames) * 2;

	readonly Borealis.Sdl.SdlWindow sdl;

	static SurfaceSource SurfaceOf( Borealis.Sdl.SdlNativeWindow native ) => native.Kind switch
	{
		Borealis.Sdl.SdlNativeWindow.Kinds.Win32 => SurfaceSource.Win32( native.Display, native.Window ),
		Borealis.Sdl.SdlNativeWindow.Kinds.X11 => SurfaceSource.Xlib( native.Display, native.Window ),
		Borealis.Sdl.SdlNativeWindow.Kinds.Wayland => SurfaceSource.Wayland( native.Display, native.Window ),
		_ => throw new PlatformNotSupportedException( $"Borealis.Vulkan windows can't present on {native.Kind} windows" ),
	};

	/// <summary>
	/// Match the window's size in pixels. False while it's zero-sized, with nothing to draw, unless it
	/// <see cref="DrawsWhileHidden"/>.
	/// </summary>
	public bool Update( Vector2 pixelSize ) => Update( pixelSize, null );

	/// <summary>
	/// <see cref="Update(Vector2)"/>, presenting in HDR as <paramref name="hdr"/> says when the surface can (<see cref="Hdr"/>).
	/// </summary>
	public bool Update( Vector2 pixelSize, HdrOutput? hdr )
	{
		// The frame thread is done with the swap chain before it's looked at (it acquires ahead, HandOverFrame)
		if ( backend.FrameAhead ) backend.FollowFrame();
		hidden = false;
		if ( acquiredAhead )
		{
			// An image acquired ahead is drawn at the size it has: minimised, with an empty frame, so it's presented; a new
			// size waits for the next frame, which acquires on this thread (AcquireAhead skips while it's waited for)
			if ( pixelSize.x < 1 || pixelSize.y < 1 )
			{
				acquiredAhead = false;
				resizeWanted = true;
				if ( target is not null ) Draw( backend, targetAsRenderTarget ??= RenderTarget.From( target ), Color.Black, true, static () => { }, this );
				return DrawHidden();
			}

			// Going in or out of HDR waits the same way, asked for here or met by the swap chain as it was made again. Its
			// brightness doesn't
			if ( pixelSize != Size || hdr.HasValue != hdrWanted.HasValue || Hdr.HasValue != AvailableHdr.HasValue ) resizeWanted = true;
			else
			{
				hdrWanted = hdr;
				if ( Hdr is not null ) Hdr = hdr;
			}

			return true;
		}

		// Minimised: the frame thread doesn't acquire for the window until it has a size again
		resizeWanted = pixelSize.x < 1 || pixelSize.y < 1;
		if ( resizeWanted ) return DrawHidden();

		// Apply a pending vsync change once the acquired image has been presented.
		if ( presentModeWanted && swapChain is not null && !swapChain.Current.IsValid )
		{
			presentModeWanted = false;
			swapChain.SetPresentMode( vsyncWanted ? PresentMode.Fifo : BorealisVulkanRenderBackend.NoVSyncMode );
		}

		// A close asked for the game window's swap chain to be made again (RemakeAfterClose), now that no image is acquired
		if ( remadeFor != Volatile.Read( ref remakeWanted ) && sdl is not null && swapChain is not null && !swapChain.Current.IsValid )
		{
			remadeFor = Volatile.Read( ref remakeWanted );
			swapChain.Resize( swapChain.Width, swapChain.Height );
		}

		// A window that couldn't be presented to tries again every two seconds (a display attached since)
		if ( swapChain is null && sdl is not null && Environment.TickCount64 >= retryAt )
		{
			TryPresenting( (int)pixelSize.x, (int)pixelSize.y );
			if ( swapChain is not null ) Log.Info( "Borealis.Vulkan: the game window can be presented to again" );
		}

		RequestHdr( hdr );
		if ( pixelSize != Size ) swapChain?.Resize( (int)pixelSize.x, (int)pixelSize.y );

		Hdr = AvailableHdr;
		var format = Hdr is null ? ImageFormat.RGBA8888 : ImageFormat.RGBA16161616F;
		if ( pixelSize == Size && target is not null && target.ImageFormat == format ) return true;

		metalLayer?.Fit( sdl?.PixelDensity );
		Size = pixelSize;
		target?.Dispose();
		ReleaseHdrTextures();
		target = Texture.CreateRenderTarget().WithSize( (int)pixelSize.x, (int)pixelSize.y ).WithFormat( format ).Create( "Borealis.Vulkan window" );
		targetAsRenderTarget = RenderTarget.From( target );
		if ( Hdr is not null ) _ = ConvertedTarget;
		return true;
	}

	/// <summary>
	/// Draw a frame with <paramref name="draw"/> (see <see cref="Draw(RenderBackend, Texture, Color, bool, Action)"/>) and
	/// present it. False when there was no image to draw into, minimised. With <paramref name="only"/> the rest of
	/// <see cref="Target"/> stays as the last frame left it.
	/// </summary>
	public bool Present( Color background, bool clear, Action draw, Rect? only = null )
	{
		if ( target is null ) return false;
		targetAsRenderTarget ??= RenderTarget.From( target );
		if ( swapChain is null )
		{
			Draw( backend, targetAsRenderTarget, background, clear, draw, null, only );
			return true;
		}

		// Acquired on the frame thread after the last frame handed to it (AcquireAhead), or now
		if ( acquiredAhead )
		{
			backend.FollowFrame();
			acquiredAhead = false;
		}
		else
		{
			backend.BeforeAcquire( swapChain );
			if ( !AcquireImage() ) return false;
		}

		try
		{
			Draw( backend, targetAsRenderTarget, background, clear, draw, this, only );
		}
		finally
		{
			// The acquired image has to be presented whatever the drawing did, or no later frame can acquire
			swapChain.Present();
		}
		return true;
	}

	/// <summary>
	/// Samples per pixel the cameras drawing into this window render their scenes with (the game's anti-aliasing setting).
	/// Their frames are resolved before post processing; the window's own target has one.
	/// </summary>
	public int Samples { get; set; } = 1;

	/// <summary>Whether the swap chain presents with vsync, or will once a change waiting for its acquired image applies.</summary>
	public bool VSync => swapChain is null || presentModeWanted ? vsyncWanted : swapChain.PresentMode == PresentMode.Fifo;

	/// <summary>
	/// Changes the present mode by recreating swap-chain images. Defers recreation while the frame thread holds an acquired
	/// image.
	/// </summary>
	public void SetVSync( bool vsync )
	{
		if ( VSync == vsync ) return;
		vsyncWanted = vsync;
		if ( swapChain is null ) return;

		// The frame thread may be presenting again on the swap chain (PresentAgain), and acquiring for it
		backend.StopKeepPresenting();
		if ( swapChain.Current.IsValid )
		{
			presentModeWanted = true;
			return;
		}

		presentModeWanted = false;
		swapChain.SetPresentMode( vsync ? PresentMode.Fifo : BorealisVulkanRenderBackend.NoVSyncMode );
	}

	[ConVar( "r_fullscreen_exclusive", Saved = true, Help = "Let the graphics driver switch the fullscreen game window to exclusive fullscreen. Off by default, which keeps the window composited by the desktop so alt-tab and screen capture work. Takes effect the next time the game starts." )]
	internal static bool AllowFullScreenExclusive { get; set; }

	/// <summary>
	/// <see cref="AllowFullScreenExclusive"/> as the game started, for every swap chain on the game window. The driver decides
	/// on exclusive fullscreen from the window's first swap chain and ignores later ones, and the startup splash makes that
	/// before convars are loaded (<see cref="ReadStartupFullScreenExclusive"/>).
	/// </summary>
	static bool? startupAllowFullScreenExclusive;

	/// <summary>Read <see cref="AllowFullScreenExclusive"/>'s saved or command line value before convars are loaded. Main thread.</summary>
	internal static void ReadStartupFullScreenExclusive() => startupAllowFullScreenExclusive = ConVarSystem.GetValueBeforeLoad( "r_fullscreen_exclusive", "engine" )?.ToBool() ?? false;

	/// <summary>
	/// For comparing presentation across a game's close (<c>BOREALIS_CLOSE_SWAPCHAIN=remake</c>): the game window's swap chain
	/// is made again when a game closes to the menu, rather than kept. Off by default.
	/// </summary>
	internal static readonly bool RemakesAfterClose = Environment.GetEnvironmentVariable( "BOREALIS_CLOSE_SWAPCHAIN" ) == "remake";

	// Closes that asked for the swap chain to be made again, and the one the game window last made it again for
	static int remakeWanted;
	int remadeFor;

	/// <summary>A game has closed to the menu: with <see cref="RemakesAfterClose"/>, the game window makes its swap chain again on its next update.</summary>
	internal static void RemakeAfterClose()
	{
		if ( !RemakesAfterClose ) return;
		var close = Interlocked.Increment( ref remakeWanted );
		BorealisVulkanRenderBackend.Breadcrumb( "swap chain to be made again after a close, closes:", close );
	}

	[ThreadStatic] static BorealisVulkanWindow drawing;
	static int drawingFrames;

	/// <summary>The active window on this thread, for routing its cameras and capturing its output.</summary>
	public static BorealisVulkanWindow Drawing => drawing;

	/// <summary>Whether any thread is drawing a window frame. An SDL resize must defer its own draw while this is true.</summary>
	internal static bool IsDrawing => Volatile.Read( ref drawingFrames ) != 0;

	/// <summary>
	/// Acquires an image and clears <see cref="Target"/> for a frame drawn in multiple blocks. Finish the frame with
	/// <see cref="EndFrame"/>.
	/// </summary>
	public bool BeginFrame( Color background )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		if ( target is null ) return false;
		if ( drawing is not null ) throw new InvalidOperationException( "A window frame is already drawing on this thread." );
		if ( swapChain is not null && !hidden ) backend.BeforeAcquire( swapChain );
		else backend.FollowFrame();
		try
		{
			// Acquired on the frame thread while the game ran (AcquireAhead), or now. Without an image a window that draws while
			// hidden draws the frame all the same, unshown
			var ahead = acquiredAhead;
			acquiredAhead = false;
			if ( !ahead && swapChain is not null && !hidden && !AcquireImage() && !DrawsWhileHidden ) return false;
		}
		catch ( GpuException e ) when ( e.IsDeviceLost )
		{
			// Met by the last frame's present, on the present thread (SwapChain.PresentOnThread): said as PresentFrame says it
			BorealisVulkanDeviceLost.Check( backend.Device );
			throw;
		}

		Interlocked.Increment( ref drawingFrames );
		drawing = this;
		try
		{
			using var scope = Graphics.Scope.CreateOn( backend );
			Graphics.RenderTarget = TargetOfWindow();
			Graphics.Clear( background, true, false, false );
			if ( timestamps is not null ) backend.WriteTimestamp( timestamps, TimestampSlot, PipelineStage.TopOfPipe, reset: 2 );
			return true;
		}
		catch
		{
			StopDrawing();
			throw;
		}
	}

	void StopDrawing()
	{
		if ( !ReferenceEquals( drawing, this ) ) return;
		drawing = null;
		Interlocked.Decrement( ref drawingFrames );
	}

	// An image the frame thread acquired for the next frame, and a size or vsync change that waits for a frame without one
	bool acquiredAhead, resizeWanted, presentModeWanted;

	/// <summary>
	/// Keep drawing frames while the window can't show them (minimised, or without an image to draw into), at the last size
	/// and unpresented, for something else fed from the frame: a headset.
	/// </summary>
	public bool DrawsWhileHidden { get; set; }

	// This frame is drawn while hidden (DrawsWhileHidden)
	bool hidden;

	bool DrawHidden() => hidden = DrawsWhileHidden && target is not null;

	/// <summary>Whether the frame thread holds an image it acquired for the next frame, for the tests.</summary>
	internal bool AcquiredAhead => acquiredAhead;

	// A frame drawn with no swap chain to show it in, which PresentFrame counts as presented
	bool drawnUnshown;

	/// <summary>
	/// Whether the frame has a swap-chain image to present to the window.
	/// </summary>
	internal bool HasPresentableImage => swapChain is { Current.IsValid: true };

	/// <summary>
	/// Acquires the next image on the frame thread. With vsync off, leave the acquire to BeginFrame if the previous present
	/// is still being queued.
	/// </summary>
	internal void AcquireAhead()
	{
		if ( target is null || resizeWanted || presentModeWanted || Size.x < 1 || Size.y < 1 || swapChain is null || swapChain.Current.IsValid ) return;
		if ( swapChain.PresentMode != PresentMode.Fifo && swapChain.Presenting ) return;
		using var timing = AcquireAheadTiming.Scope();
		acquiredAhead = AcquireImage();
	}

	/// <summary>Forget an image acquired ahead: the device was lost meanwhile.</summary>
	internal void ForgetAhead() => acquiredAhead = false;

	/// <summary>
	/// Presents any image acquired ahead before destroying the swap chain. Call after the frame thread has stopped.
	/// </summary>
	internal void PresentAhead()
	{
		if ( !acquiredAhead ) return;
		acquiredAhead = false;
		if ( target is not null ) Draw( backend, targetAsRenderTarget ??= RenderTarget.From( target ), Color.Black, true, static () => { }, this );
		if ( swapChain is { Current.IsValid: true } ) swapChain.Present();
	}

	/// <summary>
	/// Acquires the swap chain's next image, timed as presentation waiting (<see cref="FramePacingWait"/>): with vsync on a
	/// slow display most of a frame can go here.
	/// </summary>
	bool AcquireImage()
	{
		using var waiting = FramePacingWait.SwapChainWait();
		return swapChain.Acquire( out _ );
	}

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings AcquireAheadTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan window acquire ahead" );

	/// <summary>
	/// A block drawing into the window's target through <paramref name="view"/> (a camera's frame, or the overlay's), with its
	/// targets bound. <paramref name="present"/> copies the target into the acquired image last.
	/// </summary>
	public void Draw( BorealisVulkanView view, Action draw, bool present = false )
	{
		using var scope = Graphics.Scope.CreateOnView( backend, view );
		view.Bind();
		try
		{
			draw();
		}
		finally
		{
			// The acquired image has to be presented whatever the drawing did, or the next frame can't acquire
			if ( present )
			{
				// With nothing acquired (no swap chain yet: nothing can be shown) the frame is drawn all the same
				if ( swapChain is { Current.IsValid: true } chain )
				{
					var timed = backend.BeginTimed( "Copy to swap chain" );
					CopyToImage( chain );
					backend.EndTimed( timed );
				}
				else drawnUnshown = true;
				if ( timestamps is not null ) backend.WriteTimestamp( timestamps, TimestampSlot + 1, PipelineStage.AllCommands );
			}
		}
	}

	BorealisVulkanView overlay;

	// The window's target as a render target, made again only when the target is; and the overlay EndFrame draws, which the
	// one delegate handed to Draw reads, so a frame allocates neither
	(Texture Texture, RenderTarget Target) windowTarget;
	Action overlayDraw, drawOverlay;

	RenderTarget TargetOfWindow()
	{
		if ( !ReferenceEquals( windowTarget.Texture, target ) ) windowTarget = (target, RenderTarget.From( target ));
		return windowTarget.Target;
	}

	void DrawOverlay()
	{
		Graphics.Attributes.Set( "UIGammaOutput", true );
		Graphics.Attributes.Set( "UIFrameGrabEncoded", Hdr is not null );
		var timed = backend.BeginTimed( "Window overlay" );
		try
		{
			overlayDraw();
		}
		finally
		{
			backend.EndTimed( timed );
		}
	}

	/// <summary>
	/// Draws the gamma-encoded overlay across the window, copies the target to the acquired image and handles requested
	/// screenshots.
	/// </summary>
	public void EndFrame( Action draw, bool screenshots = true )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		try
		{
			overlay ??= new BorealisVulkanView( backend );
			overlay.Target = TargetOfWindow();
			overlay.Viewport = new Rect( 0, 0, Size.x, Size.y );
			overlayDraw = draw;
			try
			{
				Draw( overlay, drawOverlay ??= DrawOverlay, present: true );
			}
			finally
			{
				overlayDraw = null;
			}

			// The frame as it's presented, for screenshots asked for during it
			if ( screenshots && ScreenshotService.IsPending )
			{
				using var hdrFrame = Hdr10Frame();
				ScreenshotService.ProcessFrame( backend, StandardFrame(), hdrFrame );
			}
		}
		finally
		{
			StopDrawing();
		}
	}

	/// <summary>
	/// Present the image <see cref="EndFrame"/> drew. False when no frame was drawn since the last.
	/// </summary>
	public bool PresentFrame()
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		if ( HasPresentableImage )
		{
			try
			{
				swapChain.Present();
			}
			catch ( GpuException e ) when ( e.IsDeviceLost )
			{
				// Said once, with what the GPU was doing when it was lost, and the process exits as native's does
				BorealisVulkanDeviceLost.Check( backend.Device );
				throw;
			}
		}
		else if ( !drawnUnshown ) return false;

		drawnUnshown = false;

		// The oldest pair in flight, the frame TimedFrames - 1 back
		if ( timestamps is not null )
		{
			Span<ulong> ticks = stackalloc ulong[2];
			var oldest = timedFrame - (TimedFrames - 1);
			if ( timedFrame >= TimedFrames - 1 && timestamps.TryRead( (int)(oldest % TimedFrames) * 2, ticks ) && ticks[1] >= ticks[0] )
			{
				GpuFrameMs = (ticks[1] - ticks[0]) * timestampMs;
				GpuFrameNumber = oldest;
			}
			timedFrame++;
		}

		return true;
	}

	/// <summary>
	/// Draws into the window target with optional clearing. UI shaders write gamma-encoded output to a linear 8-bit view so
	/// blending happens in gamma space.
	/// </summary>
	public static void Draw( RenderBackend device, Texture target, Color background, bool clear, Action draw ) => Draw( device, RenderTarget.From( target ), background, clear, draw, null );

	static void Draw( RenderBackend device, RenderTarget renderTarget, Color background, bool clear, Action draw, BorealisVulkanWindow present, Rect? only = null )
	{
		using var scope = Graphics.Scope.CreateOn( device );
		Graphics.RenderTarget = renderTarget;
		var gpu = device as BorealisVulkanRenderBackend;
		if ( only is { } part && gpu is not null ) gpu.ClipTo( renderTarget.ColorTarget, part );
		else if ( clear ) Graphics.Clear( background, true, false, false );
		scope.Attributes.Set( "UIGammaOutput", true );
		if ( present?.Hdr is not null ) scope.Attributes.Set( "UIFrameGrabEncoded", true );
		var timed = gpu?.BeginTimed( "Window UI" ) ?? default;
		try
		{
			draw();
		}
		finally
		{
			gpu?.EndTimed( timed );
			gpu?.Unclip();

			// The acquired image has to be presented whatever the drawing did, or the next frame can't acquire
			if ( present is not null )
			{
				timed = gpu.BeginTimed( "Copy to swap chain" );
				present.CopyToImage( present.swapChain );
				gpu.EndTimed( timed );
			}
		}
	}

	/// <summary>Let go of the frame's target now: the window is closing, and its swap chain goes later.</summary>
	public void ReleaseTarget()
	{
		// The frame thread may be presenting it again while the main thread is away (PresentAgain)
		backend.StopKeepPresenting();
		if ( backend.FrameAhead ) backend.FollowFrame();
		PresentAhead();
		target?.Dispose();
		target = null;
		targetAsRenderTarget = null;
		ReleaseHdrTextures();
	}

	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		lock ( Live ) Live.Remove( this );

		// The frame thread may be acquiring for this window
		if ( backend.FrameAhead ) backend.FollowFrame();
		if ( swapChain is not null )
		{
			backend.Forget( swapChain );
			swapChain.Dispose();
		}
		metalLayer?.Dispose();
		sdl?.Dispose();
		timestamps?.Dispose();
		ReleaseTarget();
		overlay?.Dispose();
		overlay = null;
	}
}
