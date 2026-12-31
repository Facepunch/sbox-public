using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine.Settings;
using Sandbox.Utility;
using static Sandbox.Engine.SdlWindow;

namespace Sandbox.Engine;

/// <summary>
/// Owns the game's SDL window and main swap chain. The engine borrows them while running.
/// </summary>
[SkipHotload]
internal sealed partial class GameWindow : IDisposable
{
	internal static GameWindow Current { get; private set; }

	SdlWindow window;
	readonly string title;
	StartupSplash startupWindow;

	// The splash, drawn in place of the engine's frames until the menu's shell is usable (Render)
	StartupSplash cover;
	WindowMode? windowMode;
	VideoMode? pendingMode;
	bool attached;
	VideoMode startupVideoMode;

	// The window's swap chain on Borealis.Vulkan (docs/reference/borealis-vulkan-path.md)
	BorealisVulkanWindow borealis;

	/// <summary>The window's swap chain on Borealis.Vulkan; null in a process that doesn't draw.</summary>
	internal BorealisVulkanWindow Borealis => borealis;

	internal IntPtr Handle => window.Handle;

	internal GameSurface Surface => new( window.Handle, borealis?.VSync );

	internal string Title
	{
		set => window.Title = value;
	}

	internal void SetGameTitle( string gameTitle )
	{
		if ( Application.IsStandalone ) return;

		Title = string.IsNullOrWhiteSpace( gameTitle ) ? title : $"{gameTitle} - {title}";
	}

	internal GameWindow( string title, StartupSplash startupWindow = null )
	{
		ThreadSafe.AssertIsMainThread();
		var mode = VideoMode.FromCommandLine( RenderSettings.Instance );
		var fullscreen = mode.Window.Fullscreen;

		Sdl.SetHint( "SDL_MOUSE_FOCUS_CLICKTHROUGH", "1" );
		if ( UsesDesktopFullscreen && mode.Window.Borderless ) fullscreen = true;
		if ( OperatingSystem.IsLinux() ) Sdl.SetHint( "SDL_VIDEO_X11_NET_WM_PING", "0" );
		var initialStartupProgress = startupWindow?.Progress ?? 0.02f;
		var initialStartupStatus = startupWindow?.Status ?? "Initializing Vulkan";

		// The splash's window is the game's: the splash's thread keeps presenting to it until the first frame, when
		// CompleteStartup takes its swap chain over
		this.startupWindow = startupWindow is not null && startupWindow.Handle != IntPtr.Zero ? startupWindow : null;
		if ( this.startupWindow is null ) startupWindow?.Dispose();
		startupVideoMode = mode;

		this.title = title;
		if ( this.startupWindow is not null )
		{
			window = new SdlWindow( this.startupWindow.Handle );
			this.startupWindow.ReleaseHandle();
		}
		else window = CreateVulkanWindow( title, mode );

		try
		{
			if ( this.startupWindow is not null )
			{
				windowMode = null;
				Screen.Size = window.PixelSize;
				if ( fullscreen ) pendingMode = mode;
				Current = this;
				UpdateStartupProgress( initialStartupProgress, initialStartupStatus );
				return;

			}

			InitializeVulkanWindow( mode );
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	void AttachSwapChain( VideoMode mode, BorealisVulkanWindow existing = null )
	{
		if ( RenderBackend.Default is BorealisVulkanRenderBackend device )
		{
			borealis = existing ?? new BorealisVulkanWindow( device, window.Handle, WindowVSync( mode ) );
			borealis.SetVSync( WindowVSync( mode ) );
			borealis.Samples = SampleCount( mode.Multisample );
			hdrMode = mode.Hdr;

			// Scene changes are written at the sync point, unless the game runs serially
			// and a frame's drawing runs on the render thread while the main thread records the next one
			if ( BorealisVulkanFrameThread.Enabled )
			{
				Rendering.RenderSync.DeferWrites = true;
				Rendering.RenderSync.Overlapping = BorealisVulkanFrameThread.Draws;
			}
		}
		else existing?.Dispose();

		// Without Borealis.Vulkan nothing draws into the window
		GameWindowNative.Attach( window.Handle, default );
		attached = true;
		WarnIfFailed( Sdl.StartTextInput( window.Handle ) );
	}

	/// <summary>
	/// Take the splash's window over, with its swap chain, at the top of the first frame: before the device's first frame,
	/// so the splash's thread has stopped and the GPU has finished its frames by the time anything else uses the device.
	/// </summary>
	internal void CompleteStartup()
	{
		if ( startupWindow is not { } splash ) return;
		ThreadSafe.AssertIsMainThread();

		startupFinished = true;
		startupWindow = null;
		var swapChain = splash.HandOver();

		// Closed while starting: the game is quitting, and the window stays hidden
		if ( splash.Closed )
		{
			pendingMode = null;
			swapChain?.Dispose();
			splash.Dispose();
			StartupReadiness.Reveal( "closed" );
			return;
		}
		AttachSwapChain( startupVideoMode, swapChain );
		Screen.UpdateFromEngine();

		// An exported game has no menu: its own loading screen takes over from the splash, where the splash's bar left off.
		// Otherwise the splash carries on in place of the engine's frames until the menu's shell is usable (Render)
		if ( Application.IsStandalone )
		{
			StandaloneLoadingScreen.TakeOver( splash.ShownProgress );
			splash.Dispose();
		}
		else if ( StartupReadiness.IsCovering ) cover = splash;
		else splash.Dispose();
	}

	/// <summary>
	/// Draw the splash in place of this frame, on the main thread, while the menu's shell isn't usable yet: true if it did, and
	/// the engine's frame isn't drawn. Its last frame is finished with before the engine's own first one.
	/// </summary>
	bool DrawCover()
	{
		if ( cover is null ) return false;

		// Layout can queue textures and retire resources even without drawing the menu yet.
		// Advance the device normally so that work doesn't accumulate until the reveal frame.
		if ( RenderBackend.Default is BorealisVulkanRenderBackend backend ) backend.FollowFrame();

		if ( !StartupReadiness.TryReveal() )
		{
			if ( borealis is not null && cover.PresentCover( borealis, window.PixelSize ) ) return true;
			StartupReadiness.Reveal( "splash_failed" );
		}

		if ( StartupReadiness.RevealReason == "shell" ) _ = ClosedGameMemory.MenuReady();
		EndCover();
		return false;
	}

	void EndCover()
	{
		if ( cover is not { } splash ) return;
		cover = null;
		StartupReadiness.Reveal( "splash_gone" );
		if ( borealis is not null && RenderBackend.Default is BorealisVulkanRenderBackend backend ) borealis.FinishDirect( backend.Device );
		splash.Dispose();
	}

	/// <summary>Stop startup drawing before shutdown releases resources, including before the first engine frame.</summary>
	internal void StopStartup()
	{
		startupWindow?.Dispose();
		startupWindow = null;
		EndCover();
	}

	static SdlWindow CreateVulkanWindow( string title, VideoMode mode )
	{
		var width = Math.Max( mode.Window.Width, 1 );
		var height = Math.Max( mode.Window.Height, 1 );
		return new SdlWindow( Sdl.CreateWindow( title, width, height, Sdl.WindowFlags.Hidden | Sdl.WindowFlags.Resizable | Sdl.WindowFlags.Vulkan | PixelDensityFlag ) );
	}

	void InitializeVulkanWindow( VideoMode mode )
	{
		var fullscreen = mode.Window.Fullscreen || (UsesDesktopFullscreen && mode.Window.Borderless);

		if ( !ApplyWindowMode( mode.Window ) )
		{
			pendingMode = mode;
		}

		if ( CommandLine.HasSwitch( "-x" ) || CommandLine.HasSwitch( "-y" ) )
		{
			WarnIfFailed( Sdl.GetWindowPosition( window.Handle, out var x, out var y ) );
			WarnIfFailed( Sdl.SetWindowPosition( window.Handle, CommandLine.GetSwitchInt( "-x", x ), CommandLine.GetSwitchInt( "-y", y ) ) );
			window.Sync();
		}

		AttachSwapChain( mode );

		Current = this;
		if ( CommandLine.HasSwitch( "-nowindow" ) ) return;

		if ( fullscreen && window.Show() )
		{
			pendingMode = mode;
			ApplyPendingMode();
		}
		if ( !fullscreen ) window.Show();
	}
	internal void QueueVideoMode( VideoMode mode )
	{
		ThreadSafe.AssertIsMainThread();
		pendingMode = mode;
	}

	internal void InvalidateWindowMode() => windowMode = null;

	/// <summary>Apply mode changes after the native frame has finished using the swap chain.</summary>
	internal void ApplyPendingMode()
	{
		if ( pendingMode is not { } video ) return;
		ThreadSafe.AssertIsMainThread();

		// The swap chain is the render thread's until it has drawn the frame handed to it
		JoinRenderThread();
		if ( (window.Flags & Sdl.WindowFlags.Minimized) != 0 ) return;
		var size = window.PixelSize;
		if ( size.x < 1 || size.y < 1 ) return;

		if ( !ApplyWindowMode( video.Window ) ) return;

		// A Borealis.Vulkan swap chain follows the window's size every frame (Render); only vsync is a mode of its own
		if ( borealis is not null )
		{
			borealis.SetVSync( WindowVSync( video ) );
			borealis.Samples = SampleCount( video.Multisample );
			hdrMode = video.Hdr;
		}
		if ( pendingMode == video ) pendingMode = null;
	}

	/// <summary>Whether the window waits for vertical sync: never in VR, where the headset paces the frames (VRSystem.BeginRenderFrame).</summary>
	static bool WindowVSync( VideoMode mode ) => mode.VSync && !VR.VRSystem.IsActive;

	// The HDR settings applied, read every frame
	HdrMode hdrMode;

	/// <summary>Whether the display the window is on is in HDR.</summary>
	internal bool OnHdrDisplay => window?.HdrDisplay is not null;

	/// <summary>
	/// How the next frame is presented in HDR, or null in SDR: asked every frame, as the window can move to another display and
	/// the desktop's HDR and brightness can change. Never in VR, where the window mirrors the headset.
	/// </summary>
	HdrOutput? WantedHdr => hdrMode.Enabled && !VR.VRSystem.IsActive ? hdrMode.For( window.HdrDisplay ) : null;

	/// <summary>Samples per pixel a game window's scenes render with on Borealis.Vulkan: the setting, as the device allows it.</summary>
	static int SampleCount( RenderMultisampleType multisample ) => Graphics.RenderMultiSampleToNum( Graphics.BestMultisampleType( multisample ) );

	bool ApplyWindowMode( WindowMode requested )
	{
		ThreadSafe.AssertIsMainThread();

		// Desktop fullscreen hides desktop panels without switching display modes.
		if ( UsesDesktopFullscreen && (requested.Fullscreen || requested.Borderless) )
		{
			requested = requested with
			{
				Fullscreen = true,
				Width = 0,
				Height = 0
			};
		}

		if ( windowMode == requested ) return window.Sync();
		windowMode = null;

		if ( !window.SetFullscreen( requested.Fullscreen, requested.Width, requested.Height ) ) return false;
		if ( !requested.Fullscreen )
		{
			// Bounds must reflect the restored desktop, not the previous exclusive resolution.
			var bounds = SdlDisplay.GetBounds( SdlDisplay.ForWindow( window.Handle ), usable: !requested.Borderless );
			Check( bounds.Width > 0 && bounds.Height > 0 );
			var size = requested.GetSize( bounds.Size );
			var (width, height) = ((int)size.x, (int)size.y);
			WarnIfFailed( Sdl.SetWindowBordered( window.Handle, !requested.Borderless ) );
			WarnIfFailed( Sdl.SetWindowResizable( window.Handle, true ) );
			Check( Sdl.SetWindowSize( window.Handle, width, height ) );
			WarnIfFailed( Sdl.SetWindowPosition( window.Handle, (int)bounds.Left + ((int)bounds.Width - width) / 2, (int)bounds.Top + ((int)bounds.Height - height) / 2 ) );
			if ( !window.Sync() ) return false;
		}

		windowMode = requested;
		return true;
	}

	/// <summary>
	/// Let go of the engine texture the window's frames are drawn into, and the scene and cameras the last frame drew (the game's
	/// scene, with its map's textures and models), at shutdown once no frame will be drawn, before the engine's leak check: the
	/// window itself goes later. A frame drawn after makes them again.
	/// </summary>
	public void ReleaseFrameTarget()
	{
		JoinRenderThread();
		EndCover();
		drawnScene = null;
		drawnCameras.Clear();
		borealis?.ReleaseTarget();
	}

	public void Dispose()
	{
		ThreadSafe.AssertIsMainThread();
		if ( window.Handle == IntPtr.Zero ) return;

		if ( Current == this ) Current = null;
		EndCover();
		startupWindow?.Dispose();
		startupWindow = null;
		if ( attached )
		{
			GameWindowNative.Detach( window.Handle );
			attached = false;
		}

		// Its surface goes before the window
		borealis?.Dispose();
		borealis = null;
		window.Dispose();
	}
}
