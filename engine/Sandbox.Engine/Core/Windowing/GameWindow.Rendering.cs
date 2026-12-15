using NativeEngine;
using Sandbox.Utility;

namespace Sandbox.Engine;

internal sealed partial class GameWindow
{
	static readonly ProfileScope gameRender = new( "Game.Render" );
	static readonly ProfileScope menuRender = new( "Menu.Render" );

	/// <summary>
	/// The frame gate: native's loop calls it after the frame's rendering has finished, and renders the next frame only if
	/// it returns true. On Borealis.Vulkan it presents the frame <see cref="Render"/> drew; without it there's nothing to present.
	/// </summary>
	internal static bool Present()
	{
		if ( Current is not { } game || game.borealis is null ) return true;

		using ( WindowPresentTiming.Scope() )
		{
			// A frame the render thread draws is presented there (DrawFrame)
			if ( game.handedOver ) game.presented = true;
			else
			{
				game.presented = game.borealis.PresentFrame();
				if ( game.presented ) game.OnPresented();
			}
			game.UpdateBorealisVulkanTitle();
		}

		if ( !game.handedOver ) game.FinishStartupFrame();
		return true;
	}

	// Whether this engine frame's drawing was handed to the render thread (Render), which presents it and starts the next
	// device frame itself
	bool handedOver;

	// Whether this engine frame presented on Borealis.Vulkan, so the next one's device frame starts ahead (HandOverFrame)
	bool presented;

	/// <summary>
	/// At the end of the native frame, once mode changes are applied: when this frame presented on Borealis.Vulkan, hand the
	/// next frame's device frame start and the window's next acquire to the frame thread, so the wait for the GPU and the
	/// swap chain is off the main thread while it ends this frame and runs the next one's game code.
	/// </summary>
	internal void HandOverFrame()
	{
		if ( borealis is null ) return;

		// The render thread starts the next device frame itself, after the frame it was handed
		if ( handedOver )
		{
			handedOver = false;
			presented = false;
			return;
		}

		if ( !presented ) return;
		presented = false;
		if ( RenderBackend.Default is BorealisVulkanRenderBackend backend ) backend.HandOverFrame( borealis );
	}

	/// <summary>
	/// Wait for the render thread to finish the frame handed to it, and finish the next frame's start here: before the sync
	/// point writes the game's changes into the render side, and before anything else in the frame's output uses the device.
	/// </summary>
	internal void JoinRenderThread()
	{
		if ( borealis is not null ) BorealisVulkanRenderBackend.JoinRenderThread();
	}

	/// <summary>
	/// At shutdown, before anything is released: the render thread (or the frame thread) finishes the frame handed to it and
	/// stops, and what the game wrote meanwhile is written. Frames from then on start on the main thread.
	/// </summary>
	internal void StopRenderThread()
	{
		if ( borealis is null || RenderBackend.Default is not BorealisVulkanRenderBackend backend ) return;
		backend.StopFrameThread();
		backend.WriteStagedNow();
		borealis.PresentAhead();
	}

	/// <summary>Whether the render thread is drawing a frame handed to it: what the frame's end disposes of waits for it.</summary>
	internal bool DrawingOnRenderThread => borealis is not null && BorealisVulkanRenderBackend.DrawingOnRenderThread;

	internal void Render()
	{
		try
		{
			// Without a Borealis.Vulkan device there's nothing to draw on
			if ( borealis is not null ) RenderOnBorealisVulkan();
		}
		finally
		{
			// The frame's end: objects deleted during it leave their worlds
			SceneWorld.RunEndOfFrameDeletes();
		}
	}

	/// <summary>
	/// A frame on Borealis.Vulkan: the game's and the menu's cameras draw into the window's target (<see cref="BorealisVulkanWindow.Drawing"/>),
	/// then the overlay, in the block that copies it into the acquired image. Scene panels render into their textures first,
	/// in blocks of their own. A minimised window draws nothing, unless a headset is fed from its frame.
	/// </summary>
	void RenderOnBorealisVulkan()
	{
		using var _ = WindowFrameTiming.Scope();

		// The startup splash in place of the frame, until the menu's shell is usable: the first frame drawn is the shell
		if ( DrawCover() ) return;

		borealis.DrawsWhileHidden = VR.VRSystem.IsActive;
		if ( !borealis.Update( window.PixelSize ) ) return;

		Sandbox.UI.ScenePanel.RenderPending();

		// The game's half on this thread: its cameras prepared, with every game hook that runs for them (the extract). One that
		// throws leaves the frame undrawn by the game: said, and the window shows the overlay over the cleared image
		extractThrew = false;
		Rendering.GameDrawExtract.BeginFrame();
		try
		{
			using ( global::Borealis.Zones.Extract.Start() )
			using ( gameRender.Start() )
			{
				drawnScene = IGameInstanceDll.Current is null ? null : Game.ExtractRender( drawnCameras );
				using ( menuRender.Start() )
					IMenuDll.Current?.OnRender( default );

				// The game's own custom objects' drawing, recorded per camera for the render thread to replay, when the frame may
				// draw there; last frame's recordings let go either way
				Rendering.GameDrawExtract.Extract( drawnCameras, record: drawnScene is not null && DrawsHereAnyway() is null );
			}
		}
		catch ( Exception e )
		{
			drawnScene = null;
			drawnCameras.Clear();
			extractThrew = true;
			if ( BorealisVulkanErrors.ShouldLog( e ) ) Log.Warning( e, $"Preparing the frame's cameras threw, so the game isn't drawn this frame: {e.Message}" );
		}

		// The drawing on the render thread, which presents it, unless this frame draws here (InlineReason)
		onStartupFramePresented = extractThrew ? null : Bootstrap.CaptureStartupMenuFrame( drawnScene );

		var inline = InlineReason();
		LastInlineReason = inline;
		if ( inline is null && RenderBackend.Default is BorealisVulkanRenderBackend backend && backend.HandOverRenderFrame( borealis, drawFrame ??= DrawFrame ) )
		{
			handedOver = true;
			HandedOverFrame = Application.FrameCount;
			BorealisVulkanFrameLatency.HandedOver( Application.FrameCount );
			return;
		}

		// Drawn here, a game's custom objects run their drawing, which teaches the extract what they draw in
		Rendering.GameDrawExtract.Learning( true );
		try
		{
			DrawFrame();
		}
		finally
		{
			Rendering.GameDrawExtract.Learning( false );
		}
	}

	/// <summary>The last frame whose drawing was handed to the render thread, for the deadline latency mode.</summary>
	internal ulong HandedOverFrame { get; private set; }

	// Shared by inline and render-thread presentation.
	void OnPresented()
	{
		if ( onStartupFramePresented is not null ) presentedAt = System.Diagnostics.Stopwatch.GetTimestamp();

		if ( RenderBackend.Default is BorealisVulkanRenderBackend backend ) BorealisVulkanFrameLatency.Presented( backend.Device, Application.FrameCount, backend.Device.LastFlushed( global::Borealis.Vulkan.QueueType.Graphics ) );
	}

	// What the frame draws, prepared by the extract: the game's scene and its cameras in order (null with nothing extracted:
	// the game draws as Game.Render does, on the main thread). The render thread reads them until the next frame's extract,
	// which waits for it
	Scene drawnScene;
	readonly List<CameraComponent> drawnCameras = new();
	bool extractThrew;
	Action drawFrame;

	Action<long> onStartupFramePresented;
	long? presentedAt;

	/// <summary>
	/// Deliver the presentation timestamp on the main thread, after an inline present or a render-thread join.
	/// </summary>
	internal void FinishStartupFrame()
	{
		if ( presentedAt is { } timestamp ) onStartupFramePresented?.Invoke( timestamp );
		onStartupFramePresented = null;
		presentedAt = null;
	}

	/// <summary>Why the last frame was drawn on the main thread rather than the render thread, or null if it wasn't.</summary>
	internal static string LastInlineReason { get; private set; }

	/// <summary>
	/// Why this frame draws on the main thread (serial, as before the render thread), or null for the render thread: game code
	/// would run in its drawing (a load drawn by the game itself, a game's custom object, a renderer drawn from a command list),
	/// or something reads the frame on this thread (a recording). The dev tools don't change it: the dock draws on whichever
	/// thread draws the overlay, so what they show is the path players run.
	/// </summary>
	string InlineReason()
	{
		if ( DrawsHereAnyway() is { } here ) return here;
		if ( Game.IsPlaying && Game.ActiveScene is not null && drawnScene is null && !extractThrew ) return "loading";
		if ( Rendering.RenderSync.GameDrawsInFrame is { } game ) return game;
		return null;
	}

	// Why this frame draws on the main thread whatever the game draws in it, or null (known before the extract)
	internal static string DrawsHereAnyway()
	{
		if ( !BorealisVulkanFrameThread.Enabled ) return "serial";
		if ( !BorealisVulkanFrameThread.Draws ) return "off";
		if ( ScreenRecorder.IsRecording() ) return "recording";
		// The headset's frame and swap chain are driven where the frame is drawn, the main thread
		if ( VR.VRSystem.IsActive ) return "vr";
		return null;
	}

	/// <summary>
	/// The frame's drawing (the extract prepared it): the window's image, the game's cameras into it, the overlay, and on the
	/// render thread the present. A throw on the render thread is said and the frame dropped, its image presented as drawn so far.
	/// </summary>
	void DrawFrame()
	{
		if ( !ThreadSafe.IsRenderThread )
		{
			DrawWindow();
			return;
		}

		var drawStart = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			DrawWindow();
		}
		catch ( Exception e ) when ( !(e is Borealis.Vulkan.GpuException { IsDeviceLost: true }) )
		{
			if ( BorealisVulkanErrors.ShouldLog( e ) ) Log.Warning( e, $"The render thread's frame threw: {e.Message}" );
		}

		BorealisVulkanFrameLatency.Drawn( Application.FrameCount, System.Diagnostics.Stopwatch.GetElapsedTime( drawStart ).TotalMilliseconds );
		if ( borealis.PresentFrame() ) OnPresented();
	}

	void DrawWindow()
	{
		// A skipped or failed draw may still present a partial image. Only arm the callback after the whole draw succeeds.
		var startup = onStartupFramePresented;
		onStartupFramePresented = null;

		// Envmap cube faces the frame's output left for its drawing, before anything draws into the window
		BorealisVulkanFrameThread.Doing = "envmap captures";
		Rendering.SceneRenderer.Current.DrawCaptures();

		BorealisVulkanFrameThread.Doing = "the window's begin";
		using ( WindowBeginTiming.Scope() )
		{
			if ( !borealis.BeginFrame( Color.Black ) ) return;
		}

		// The headset's frame wraps the window's: cameras targeting an eye render into it, and it ends once the window's frame
		// has been submitted
		VR.VRSystem.BeginRenderFrame();

		try
		{
			BorealisVulkanFrameThread.Doing = "the game's cameras";
			using ( gameRender.Start() )
			{
				if ( drawnScene is not null )
				{
					drawnScene.DrawRender( drawnCameras, default, null );
					if ( drawnCameras.Count > 0 ) BorealisVulkanRenderBackend.MarkRevealRendered( drawnScene );
				}
				else if ( !extractThrew ) IGameInstanceDll.Current?.OnRender( default );
			}
		}
		finally
		{
			BorealisVulkanFrameThread.Doing = "the overlay";
			try
			{
				using ( WindowOverlayTiming.Scope() )
					borealis.EndFrame( Graphics.RenderOverlay );
			}
			finally
			{
				VR.VRSystem.EndRenderFrame();
			}

			BorealisVulkanFrameThread.Doing = "the present";
		}

		if ( startup is not null && borealis.HasPresentableImage ) onStartupFramePresented = startup;
	}

	BorealisVulkanTitle borealisTitle;

	// Live stats in the title on Borealis.Vulkan: the game's name, else the map's, else the window's own
	void UpdateBorealisVulkanTitle()
	{
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend ) return;
		borealisTitle ??= new BorealisVulkanTitle();
		borealisTitle.Frame( borealis, backend, Application.GamePackage?.Title ?? backend.LastMap ?? title, setTitle ??= window.SetTitle );
	}

	Action<System.Text.StringBuilder> setTitle;

	// Where a Borealis.Vulkan window's frame goes, in the dev tools' timings
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings WindowFrameTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan window" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings WindowBeginTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan window begin" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings WindowOverlayTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan window overlay" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings WindowPresentTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan window present" );
}
