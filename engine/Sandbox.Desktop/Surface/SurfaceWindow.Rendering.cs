using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using System;

namespace Sandbox.UI;

internal partial class SurfaceWindow
{
	bool _inFrame;

	internal enum FirstShowTiming
	{
		None,
		BeforeLayout,
		BeforePresent,
		AfterPresent
	}

	/// <summary>
	/// Wayland compositors do not map an xdg_surface until a buffer is committed after xdg_surface.configure,
	/// and SDL's Wayland_ShowWindow detaches any prior buffer (wl_surface_attach(NULL)) when creating the role.
	/// </summary>
	internal static bool ShouldShowBeforePresent( bool isLinux, string videoDriver ) =>
		isLinux && string.Equals( videoDriver, "wayland", StringComparison.OrdinalIgnoreCase );

	static bool IsWayland => ShouldShowBeforePresent( OperatingSystem.IsLinux(), Sdl.GetCurrentVideoDriver() );

	/// <summary>
	/// Decide when a hidden window performs its first <see cref="Show"/> relative to layout and present.
	/// </summary>
	internal static FirstShowTiming GetFirstShowTiming( bool isShown, bool sizeToContents, bool showBeforePresent )
	{
		if ( isShown ) return FirstShowTiming.None;
		if ( !showBeforePresent ) return FirstShowTiming.AfterPresent;
		return sizeToContents ? FirstShowTiming.BeforePresent : FirstShowTiming.BeforeLayout;
	}

	/// <summary>
	/// Skip frames while minimized, or after the window has already been shown and was later hidden.
	/// </summary>
	internal static bool ShouldSkipFrame( bool isMinimized, bool isShown, bool isVisible ) =>
		isMinimized || (isShown && !isVisible);

	/// <summary>
	/// Whether the OS window is on screen. A window is born hidden and appears once it has drawn
	/// its contents, so this is false for its first frame or two.
	/// </summary>
	public bool IsShown { get; internal set; }

	/// <summary>
	/// Resize the window to fit the first thing on the surface. Popups use this so a menu is
	/// exactly as big as its contents, however far outside the parent window that ends up.
	/// </summary>
	public bool SizeToContents { get; set; }

	/// <summary>
	/// Simulate and draw. Called once a frame by the engine loop, and again from resize events
	/// while a drag has the main thread parked in a modal loop.
	/// </summary>
	bool IPanelWindow.Frame()
	{
		using var _ = FrameTiming is { } timing ? timing() : default;
		return Frame();
	}

	/// <summary>
	/// Draw at most this many times a second. Zero draws whenever the engine loop does. A window over a game that doesn't
	/// need to keep up with it - a stats window, say - sets this so it isn't laying out and presenting at the game's
	/// frame rate. Skipped frames simply aren't drawn; the window keeps showing the last one.
	/// </summary>
	internal float MaxFramesPerSecond { get; set; }

	/// <summary>
	/// Where this window's frames are counted, when they shouldn't vanish into whatever's drawing them.
	/// </summary>
	internal DesktopServices.FrameScope FrameTiming { get; set; }

	RealTimeSince _sinceFrame;

	internal bool Frame()
	{
		// SDL mode changes can send resize events before the transition has completed.
		if ( _applyingFullscreen ) return false;
		if ( Handle == IntPtr.Zero )
		{
			try
			{
				if ( Surface is null || !CreateNativeWindow() ) return false;
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		if ( ShouldSkipFrame( IsMinimized, IsShown, IsVisible ) ) return false;

		if ( MaxFramesPerSecond > 0 && IsShown && !_inFrame && _sinceFrame < 1f / MaxFramesPerSecond ) return false;
		_sinceFrame = 0;

		// Resize events land mid-frame during a drag, and we draw from those too
		if ( _inFrame && !AllowNestedFrame ) return false;

		var wasInFrame = _inFrame;
		var firstFrame = !IsShown;
		_inFrame = true;

		try
		{
			if ( SimulateFrame( firstFrame ) )
			{
				// Scene panels queue their render during simulate - fill them in before we draw,
				// otherwise a panel that just resized draws a texture with nothing in it yet.
				PanelHost.SceneServices?.BeforeRender();

				DrawFrame( firstFrame );
				return true;
			}
		}
		finally
		{
			_inFrame = wasInFrame;
		}

		return false;
	}

	/// <summary>
	/// Let frames run inside a frame that's already running - see IPanelWindow.
	/// </summary>
	public bool AllowNestedFrame { get; set; }

	/// <summary>
	/// Whether the panel with the mouse captured is one of ours. While it is, the OS cursor is
	/// hidden and pinned and the captured mouse delta reports the movement.
	/// </summary>
	bool HasMouseCapture => Panel.MouseCapture is { } captured && captured.FindRootPanel() == Surface?.Root;

	void UpdateMouseCapture()
	{
		if ( HasMouseCapture != (PanelWindows.CaptureWindow == this) )
			PanelWindowInput.SetRelativeMouse( this, HasMouseCapture );
	}

	/// <summary>
	/// Drop a capture held by one of our panels. The window is going away or losing focus, and
	/// a capture that outlives either leaves the cursor hidden with nothing to release it.
	/// </summary>
	void ReleaseMouseCapture()
	{
		if ( HasMouseCapture ) Panel.MouseCapture.SetMouseCapture( false );
		if ( PanelWindows.CaptureWindow == this ) PanelWindowInput.SetRelativeMouse( this, false );
	}

	/// <summary>
	/// Tick, input and layout. Returns false if there is nothing to draw afterwards.
	/// </summary>
	bool SimulateFrame( bool firstFrame )
	{
		if ( !ApplyFullscreen() || Window is null ) return false;

		// On Wayland, create and configure the xdg_surface before the first Vulkan present so SDL does not
		// detach the presented buffer and FIFO presentation cannot deadlock on an unmapped wl_surface.
		if ( GetFirstShowTiming( IsShown, SizeToContents, IsWayland ) == FirstShowTiming.BeforeLayout )
		{
			if ( !ShowAndSync() ) return false;
		}

		if ( _borealis is not null ? !_borealis.Update( Window.PixelSize ) : Window.PixelSize is { x: < 1 } or { y: < 1 } ) return false;

		UpdateMouseCapture();

		// Lay out and render at the actual swapchain size, including while a resize is pending.
		Surface.Size = _borealis?.Size ?? Window.PixelSize;

		// A window that sizes to its contents has nothing to show until it has some - drawing
		// now would put an empty window on the screen at whatever size it happens to be
		if ( SizeToContents && Surface.Root.ChildrenCount == 0 )
			return false;

		if ( FollowsDisplayScale )
		{
			var scale = DisplayScale;

			// Dragged onto a display that scales differently - the limits the OS is holding were
			// worked out in the old display's units
			if ( scale != Surface.DpiScale )
			{
				Surface.DpiScale = scale;
				ApplySizeLimits();
			}
		}

		Surface.MouseInside = _mouseInside;
		Surface.MouseMoved( _mousePosition );

		using ( StartupProfile.Measure( "First UI simulation and layout", firstFrame ) ) Surface.Simulate();

		// Panels can close the window from an event - if that happened there's nothing to draw
		if ( Handle == IntPtr.Zero )
			return false;

		UpdateImeArea();

		// Resizing to fit makes this frame a write-off, we draw on the next one
		if ( SizeToContents && FitToContents() )
			return false;

		return true;
	}

	Rect _imeArea;

	/// <summary>
	/// Tell the OS where text is being typed in this window, so the IME candidate window sits
	/// next to the caret instead of on top of it.
	/// </summary>
	void UpdateImeArea()
	{
		if ( Surface.Focus is not { } focus ) return;

		// Surface pixels to window coordinates
		var rect = focus.ImeCaretRect;
		rect = new Rect( PixelsToWindow( rect.Position ), PixelsToWindow( rect.Size ) );

		if ( rect == _imeArea ) return;
		_imeArea = rect;

		var area = new Sdl.Rect { X = (int)rect.Left, Y = (int)rect.Top, Width = (int)rect.Width, Height = (int)rect.Height };
		Sdl.SetTextInputArea( Handle, ref area, 0 );
	}

	bool ShowAndSync()
	{
		OnFirstShow();
		IsShown = Window.Show();
		if ( !IsShown ) return false;
		Window.Sync();
		return true;
	}

	void DrawFrame( bool firstFrame )
	{
		// SizeToContents popups stay hidden until FitToContents finishes, then configure on Wayland before presenting.
		if ( GetFirstShowTiming( IsShown, SizeToContents, IsWayland ) == FirstShowTiming.BeforePresent )
		{
			if ( !ShowAndSync() ) return;
			if ( _borealis is not null && !_borealis.Update( Window.PixelSize ) )
				return;
		}

		// The whole frame on Borealis.Vulkan; without it there's nothing to draw on
		using ( StartupProfile.Measure( "First render and present", firstFrame ) ) _borealis?.Present( BackgroundColor, ClearsBackground, Surface.Render );

		// A window is created hidden so the user never sees it blank at the wrong size - the
		// first drawn frame is when it appears. Anything asked of it before now, like being
		// maximized, is applied by SDL as it's shown.
		if ( GetFirstShowTiming( IsShown, SizeToContents, IsWayland ) == FirstShowTiming.AfterPresent )
		{
			OnFirstShow();
			IsShown = Window.Show();
		}

		ApplyCursorShape();
	}

	/// <summary>
	/// The window's UI as it stands drawn now into a texture of its size on <paramref name="device"/>, as a frame of the
	/// window draws it, and read back: for comparing what each device draws. On a device other than the process's, the
	/// panels' command lists are recorded again for it first (no tick, so the same frame), and again for the process's
	/// after.
	/// </summary>
	internal Color32[] RenderToPixels( IBufferDevice device = null ) => DesktopServices.Capture( this, device );

	/// <summary>
	/// Draw into the swap chain before the panels do - they're drawn over it. Turn
	/// <see cref="ClearsBackground"/> off and whatever this draws shows through the panels
	/// wherever they're transparent.
	/// </summary>


	/// <summary>
	/// Whether the swap chain is cleared to <see cref="BackgroundColor"/> before the panels draw.
	/// Off for a window that fills it itself before the panels.
	/// </summary>
	internal bool ClearsBackground { get; set; } = true;

	/// <summary>
	/// Whether the window follows its display's scale as it's dragged between displays.
	/// </summary>
	internal virtual bool FollowsDisplayScale => true;

	/// <summary>
	/// The window has drawn its first frame and is about to be shown.
	/// </summary>
	internal virtual void OnFirstShow() { }

	/// <summary>
	/// Shrink the window to whatever is on the surface. Returns true if we resized, in which case
	/// this frame is a write-off and we draw on the next one.
	/// </summary>
	bool FitToContents()
	{
		if ( Surface.Root.ChildrenCount == 0 ) return false;

		var content = Surface.Root.GetChild( 0 ).Box.Rect.Size;
		if ( content.x < 1 || content.y < 1 ) return false;

		// Round up - a window a fraction short clips what's in it
		var wanted = PixelsToWindow( new Vector2( MathF.Ceiling( content.x ), MathF.Ceiling( content.y ) ) );

		var width = (int)MathF.Ceiling( wanted.x );
		var height = (int)MathF.Ceiling( wanted.y );

		// Compared in window coordinates - they're the only sizes a window can take, and where one
		// is worth more than a pixel, comparing pixels never settles
		Sdl.GetWindowSize( Handle, out var currentWidth, out var currentHeight );
		if ( width == currentWidth && height == currentHeight ) return false;

		Sdl.SetWindowSize( Handle, width, height );

		return true;
	}
}
