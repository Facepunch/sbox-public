using Sandbox.Engine;
using Sandbox.Rendering;
using Sandbox.UI;
using System;

namespace Editor;

//
// The editor's output goes: the scene view's PreFrame while the render thread still draws the last frame, then every
// window is laid out, then the views in them are rendered and the windows drawn with them. The last view goes to the
// render thread, and its window after it (docs/reference/borealis-render-thread.md, the editor).
//
public partial class SceneRenderingWidget
{
	// Between the start of the editor's output and RenderAll, when windows wait for the views in them
	static bool inOutput;

	// The views on screen this frame, and the windows waiting for them
	static readonly List<SceneRenderingWidget> shown = new();
	static readonly List<WidgetWindow> waiting = new();

	// The window this view is in this frame
	WidgetWindow shownIn;

	// The widget whose PreFrame ran ahead of the render thread's join this frame (PreFrameAhead), which its frame doesn't run again
	static SceneRenderingWidget preFramedAhead;

	// The widget whose frame goes to the render thread this frame while no game plays in a play widget (RenderAll)
	static SceneRenderingWidget handOver;

	// The window to draw after the last view, and whether that went to the render thread with it
	static WidgetWindow lastWindow;
	static bool handedOver;

	internal WidgetWindow HostWindow => GetWindow().Host?.Native as WidgetWindow;

	/// <summary>
	/// A window has been laid out: whether to leave drawing it to <see cref="RenderAll"/>, because views in it haven't been
	/// rendered yet.
	/// </summary>
	internal static bool DrawsLater( WidgetWindow window )
	{
		if ( !inOutput ) return false;

		foreach ( var view in shown )
		{
			if ( view.shownIn != window ) continue;
			if ( !waiting.Contains( window ) ) waiting.Add( window );
			return true;
		}

		return false;
	}

	/// <summary>
	/// In the frame's output before the main thread joins the render thread (<c>EngineLoop.OnClientOutput</c>): the scene view
	/// that this frame hands to the render thread (<see cref="RenderAll"/>) runs its <see cref="PreFrame"/> (the editor's camera,
	/// tools and gizmo drawing) now, while the render thread still draws the last frame. Its changes wait for the sync point and
	/// what it records is kept apart from the frame being drawn, as with the editor's update before it
	/// (<see cref="RenderSync.DeferWrites"/>). Only the scene view's extract and hand-over are left for after the join.
	/// Nothing while the scene view isn't handed over (no render thread, a game playing in a play widget, writes not deferred).
	/// </summary>
	internal static void PreFrameAhead()
	{
		inOutput = true;
		shown.Clear();
		waiting.Clear();

		preFramedAhead = null;
		if ( !RenderSync.DeferWrites || !BorealisVulkanFrameThread.Draws || RenderBackend.Default is not BorealisVulkanRenderBackend ) return;
		if ( GameMode.PlayWidget is not null && Game.IsPlaying ) return;
		if ( SceneViewToHandOver( All ) is not { borealis: not null } widget ) return;

		preFramedAhead = widget;
		try
		{
			using ( widget.Scene.PushScope() )
			using ( widget.GizmoInstance.PushScope() )
				widget.PreFrame();
		}
		catch ( Exception e )
		{
			if ( widget.renderFailed ) return;
			widget.renderFailed = true;
			Log.Error( e, $"Exception preparing {widget.Scene}" );
		}
	}

	/// <summary>
	/// The widget drawing the editor's view of a scene through its own camera that's handed to the render thread: the first one on
	/// screen with a scene editor camera, or null.
	/// </summary>
	static SceneRenderingWidget SceneViewToHandOver( List<SceneRenderingWidget> widgets )
	{
		foreach ( var widget in widgets )
		{
			if ( !widget.Visible || widget.renderingStopped || widget.HostWindow is not { IsShown: true, IsMinimized: false } ) continue;
			if ( widget.Camera is { IsSceneEditorCamera: true } camera && camera.IsValid() && widget.Scene.IsValid() ) return widget;
		}

		return null;
	}

	/// <summary>
	/// Render every view that's on screen, and draw the windows they're in.
	/// </summary>
	internal static void RenderAll()
	{
		inOutput = false;
		opaque ??= MakeOpaque();

		var play = GameMode.PlayWidget;
		var renderThread = BorealisVulkanFrameThread.Draws && RenderBackend.Default is BorealisVulkanRenderBackend;
		var playing = play is not null && Game.IsPlaying;

		// While no game plays in a play widget, the editor's scene view goes to the render thread instead
		handOver = !renderThread || playing ? null : preFramedAhead is not null && shown.Contains( preFramedAhead ) ? preFramedAhead : SceneViewToHandOver( shown );
		RenderSync.DeferForRenderThread( renderThread && (playing || handOver is not null) );

		// The play widget or the scene view last: its frame goes to the render thread, and the others don't wait for it
		var last = play ?? handOver;
		if ( last is not null && !shown.Contains( last ) )
		{
			// Nobody sees it, but a headset does
			if ( last != play || !Sandbox.VR.VRSystem.IsActive || last.borealis?.Target is null ) last = null;
			else last.shownIn = null;
		}

		foreach ( var widget in shown )
		{
			if ( widget != last ) widget.RenderCatching();
		}

		foreach ( var window in waiting ) FindLive( window );

		lastWindow = last?.shownIn;
		if ( lastWindow is not null && !waiting.Contains( lastWindow ) ) lastWindow = null;

		foreach ( var window in waiting )
		{
			if ( window != lastWindow ) DrawWindow( window );
		}

		if ( last is not null )
		{
			handedOver = false;
			last.RenderCatching();

			if ( lastWindow is not null )
			{
				if ( handedOver ) lastWindow.Core.FrameDrawn();
				else DrawWindow( lastWindow );
			}
		}

		lastWindow = null;
		preFramedAhead = null;
		shown.Clear();
		waiting.Clear();
	}

	static readonly List<Texture> live = new();

	/// <summary>
	/// Tell a window where the views in it are, so it can leave the rest of itself as it was.
	/// </summary>
	static void FindLive( WidgetWindow window )
	{
		live.Clear();
		var all = new Rect();

		foreach ( var view in shown )
		{
			if ( view.shownIn != window || view.borealis?.Target is not { } target ) continue;

			var rect = view.DrawnBy.Box.Rect;
			if ( live.Count == 0 ) all = rect;
			else all.Add( rect );
			live.Add( target );
		}

		if ( live.Count > 0 ) window.Core?.DrawsLive( live, all );
	}

	static void DrawWindow( WidgetWindow window )
	{
		if ( !window.IsOpen ) return;

		try
		{
			window.Core.DrawFrame();
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Exception drawing a panel window" );
		}
	}

	void RenderCatching()
	{
		try
		{
			Render();
		}
		catch ( Exception e )
		{
			if ( renderFailed ) return;
			renderFailed = true;
			Log.Error( e, $"Exception rendering {Scene}" );
		}
	}

	void Render()
	{
		if ( borealis is null ) return;

		using var _ = FrameTiming.Scope();

		if ( !Scene.IsValid() )
		{
			if ( targetIsNew ) DrawNothing();
			return;
		}

		using ( Scene.PushScope() )
		{
			if ( preFramedAhead != this )
			{
				using ( GizmoInstance.PushScope() )
				{
					PreFrame();
					DrawFrame();
				}

				return;
			}

			// The gizmo frame already ran in PreFrameAhead: another one would draw nothing and drop its hitboxes and drawing.
			// The instance is only made active so the camera still draws its world
			var previous = Gizmo.Active;
			Gizmo.Active = GizmoInstance;
			try
			{
				DrawFrame();
			}
			finally
			{
				Gizmo.Active = previous;
			}
		}
	}

	/// <summary>
	/// There's no scene: black, rather than whatever was in the texture's memory.
	/// </summary>
	void DrawNothing()
	{
		if ( !borealis.BeginFrame( Color.Black ) ) return;
		borealis.EndFrame( DrawNoOverlay, screenshots: false );
		borealis.PresentFrame();
		targetIsNew = false;
	}

	void DrawFrame()
	{
		// PreFrame can destroy the widget
		if ( borealis is null ) return;
		targetIsNew = false;

		var play = GameMode.IsPlayWidget( this );
		if ( play && DrawsGame() )
		{
			DrawGameView();
			return;
		}

		if ( this == handOver && DrawSceneView() ) return;

		if ( !borealis.BeginFrame( Color.Black ) ) return;

		try
		{
			RenderScene();
		}
		finally
		{
			borealis.EndFrame( play ? DrawGameOverlay : DrawNoOverlay, screenshots: play );
			borealis.PresentFrame();
		}
	}

	void RenderScene()
	{
		PrepareSceneCamera();

		// Drawn here, after the render thread finished its frame: the same scene's view may have been handed to it before
		(Camera.IsValid() ? Camera.Scene : Scene)?.TakePostProcess();

		if ( Camera.IsValid() )
		{
			Camera.Scene?.PrepareSceneForRendering();
			Camera.AddToRenderList( default, borealis.Size );
		}
		else if ( Scene.IsValid() )
		{
			Scene.Render( default, borealis.Size );
		}
	}

	// Track if we've locked this widget's size for recording
	private bool _sizeLockedForRecording;
	private Vector2 _savedMinSize;
	private Vector2 _savedMaxSize;

	/// <summary>
	/// The scene camera's engine overlays, the recording camera and the widget's size while recording, before the frame draws.
	/// </summary>
	void PrepareSceneCamera()
	{
		var sceneCamera = GetSceneCamera();
		if ( sceneCamera is not null )
		{
			sceneCamera.EnableEngineOverlays = EnableEngineOverlays;
		}

		// Set the recording camera for video/screenshot recording (only if this widget has focus)
		if ( sceneCamera is not null && IsFocused )
		{
			SceneCamera.RecordingCamera = sceneCamera;
		}

		// Lock widget size during recording to prevent resolution changes
		if ( ScreenRecorder.IsRecording() && sceneCamera?.IsRecordingCamera == true && !_sizeLockedForRecording )
		{
			_savedMinSize = MinimumSize;
			_savedMaxSize = MaximumSize;
			MinimumSize = Size;
			MaximumSize = Size;
			_sizeLockedForRecording = true;
		}
		else if ( !ScreenRecorder.IsRecording() && _sizeLockedForRecording )
		{
			MinimumSize = _savedMinSize;
			MaximumSize = _savedMaxSize;
			_sizeLockedForRecording = false;
		}
	}

	/// <summary>
	/// The editor's own view of a scene (the scene view, an ejected camera) drawn as the game view is (<see cref="DrawGameView"/>):
	/// its camera prepared here, with the gizmos and editor drawing <see cref="PreFrame"/> made written for it, then the drawing
	/// handed to the render thread. False when it isn't drawn this way (no camera of its own, a reason to draw here, no render
	/// thread): the caller draws it here.
	/// </summary>
	bool DrawSceneView()
	{
		if ( !Camera.IsValid() || RenderBackend.Default is not BorealisVulkanRenderBackend backend ) return false;
		if ( GameWindow.DrawsHereAnyway() is not null ) return false;

		PrepareSceneCamera();
		drawnScene = Camera.Scene;
		drawnView = borealis;
		drawnCameras.Clear();
		drawsGame = false;
		GameDrawExtract.BeginFrame();
		using ( ExtractZone.Start() )
		{
			// The render thread draws the scene's post processing while the next update builds its own, including the main
			// camera's, whose layers the scene view's camera runs
			drawnScene?.TakePostProcess();
			drawnScene?.PrepareSceneForRendering();
			if ( Camera.PrepareForRenderList() ) drawnCameras.Add( Camera );
			GameDrawExtract.Extract( drawnCameras, record: true );
		}

		// What this frame changed in the scene and the gizmos' world since the frame's sync point, written for the drawing
		RenderSync.Run();

		if ( RenderSync.GameDrawsInFrame is null && HandOver( backend ) ) return true;

		DrawHere();
		return true;
	}

	/// <summary>
	/// Whether this play widget draws the game's own cameras, as the game window does: playing, through no camera of the
	/// editor's (not ejected), with no load showing.
	/// </summary>
	bool DrawsGame() => !Camera.IsValid() && Game.IsPlaying && !Scene.IsLoading && !LoadingScreen.IsVisible && !Networking.IsConnecting
		&& RenderBackend.Default is BorealisVulkanRenderBackend;

	// What the handed over frame draws, prepared by the extract: its scene's cameras in order, and the texture. The render
	// thread reads them until the next frame's extract, which joins it first
	readonly List<CameraComponent> drawnCameras = new();
	Scene drawnScene;
	BorealisVulkanWindow drawnView;
	SurfaceWindow drawnWindow;
	bool drawsGame;
	Action drawFrame;

	static readonly Sandbox.Diagnostics.ProfileScope ExtractZone = new( "Editor.GameViewExtract" );

	/// <summary>
	/// The game view's frame, as the game window's (docs/reference/borealis-render-thread.md, the editor): the game's half here
	/// (the extract: its cameras prepared, with every game hook that runs for them), then the drawing (the cameras, the overlay,
	/// the window it's in) handed to the render thread, while the main thread ends the frame and runs the editor and the next
	/// frame's game code. It draws here instead when game code would run in the drawing (a game's custom object the extract
	/// didn't record), something reads the frame on this thread (the dev tools, a recording) or there's no render thread.
	/// </summary>
	void DrawGameView()
	{
		PrepareSceneCamera();
		var backend = (BorealisVulkanRenderBackend)RenderBackend.Default;
		var here = GameWindow.DrawsHereAnyway();

		drawnScene = Scene;
		drawnView = borealis;
		drawsGame = true;
		GameDrawExtract.BeginFrame();
		using ( ExtractZone.Start() )
		{
			Scene.ExtractRender( drawnCameras );
			GameDrawExtract.Extract( drawnCameras, record: here is null );
		}

		here ??= RenderSync.GameDrawsInFrame;
		if ( here is null && HandOver( backend ) ) return;

		DrawHere();
	}

	/// <summary>
	/// Hand the drawing to the render thread, with the window it's in. A window that hasn't been on screen yet is shown once
	/// it's drawn, so that's drawn here.
	/// </summary>
	bool HandOver( BorealisVulkanRenderBackend backend )
	{
		if ( lastWindow is { IsShown: false } ) return false;

		drawnWindow = lastWindow?.Core;
		handedOver = backend.HandOverRenderFrame( drawnWindow?.Renderer as BorealisVulkanWindow, drawFrame ??= DrawHandedOver );
		return handedOver;
	}

	void DrawHere()
	{
		// Drawn here, a game's custom objects run their drawing, which teaches the extract what they draw
		GameDrawExtract.Learning( true );
		try
		{
			DrawView();
		}
		finally
		{
			GameDrawExtract.Learning( false );
		}
	}

	/// <summary>
	/// On the render thread, where a throw is said and that part of the frame dropped.
	/// </summary>
	void DrawHandedOver()
	{
		try
		{
			DrawView();
		}
		catch ( Exception e ) when ( !(e is Borealis.Vulkan.GpuException { IsDeviceLost: true }) )
		{
			if ( BorealisVulkanErrors.ShouldLog( e ) ) Log.Warning( e, $"The render thread's frame of the game view threw: {e.Message}" );
		}

		try
		{
			drawnWindow?.PresentFrame();
		}
		catch ( Exception e ) when ( !(e is Borealis.Vulkan.GpuException { IsDeviceLost: true }) )
		{
			if ( BorealisVulkanErrors.ShouldLog( e ) ) Log.Warning( e, $"The render thread couldn't draw the game view's window: {e.Message}" );
		}
	}

	void DrawView()
	{
		if ( !drawnView.BeginFrame( Color.Black ) ) return;

		// The game's headset frame wraps the game view's, as it wraps the game window's (GameWindow.DrawWindow)
		if ( drawsGame ) Sandbox.VR.VRSystem.BeginRenderFrame();

		try
		{
			drawnScene.DrawRender( drawnCameras, default, drawnView.Size );
		}
		finally
		{
			try
			{
				drawnView.EndFrame( drawsGame ? DrawGameOverlay : DrawNoOverlay, screenshots: drawsGame );
				drawnView.PresentFrame();
			}
			finally
			{
				if ( drawsGame ) Sandbox.VR.VRSystem.EndRenderFrame();
			}
		}
	}

	// Where a widget's frame goes, in the dev tools' timings
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings FrameTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan widget" );
}
