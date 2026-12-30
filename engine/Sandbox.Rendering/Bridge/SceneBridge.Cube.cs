using Borealis.Backend;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Cube captures on Borealis.Vulkan: environment map probes, realtime and baked.
/// </summary>
internal sealed partial class SceneBridge
{
	/// <summary>
	/// The six faces cube captures render with, each a render system of its own, shared by every capture: a probe's camera is
	/// new for each capture, and six render systems made for each would cost more than the capture.
	/// </summary>
	readonly CameraState[] captureFaces = new CameraState[6];

	/// <summary>
	/// The sun cascades the faces draw into in turn, rather than a set each: a face reads its cascades only in its own frame, and
	/// six sets were six times the driver allocations (2-3 ms each) in the first frames each face renders after a load.
	/// </summary>
	Borealis.Shadows.SharedShadowTargets captureShadows;

	/// <summary>The face target, copy and filter of captures of each size and face samples.</summary>
	readonly Dictionary<(int Size, int Samples), CubeCapture> cubeCaptures = new();

	/// <summary>
	/// The most pixel samples a capture face draws with multisampled: a 256-pixel face at 4x. Faces of bigger cubes draw with one
	/// sample, as their targets at the window's count would take tens of megabytes each.
	/// </summary>
	internal const int MaxMultisampledFaceSamples = 256 * 256 * 4;

	/// <summary>
	/// The samples a capture's faces draw with: the window's, as its view draws (<see cref="WarmTarget(out Vector2, out int)"/>), so
	/// the faces' draws make the pipelines the view's do rather than single-sampled ones of their own (on a cold load most of a
	/// map's capture pipelines). One for a camera with stage hooks of its own (its stages draw on the face's target), and for a
	/// face over <see cref="MaxMultisampledFaceSamples"/>.
	/// </summary>
	internal static int CaptureSamples( int size, int windowSamples, bool hooked ) => hooked || windowSamples <= 1 || (long)size * size * windowSamples > MaxMultisampledFaceSamples ? 1 : windowSamples;

	/// <summary>
	/// A cube capture (an envmap probe) on the Borealis.Vulkan device, as native's six face views
	/// (<c>CCameraRenderer::RenderToCubeTexture</c>): mip 0 cleared to red, then six 90-degree faces of the camera's view, each
	/// a Borealis frame of its own (<see cref="RenderView.Capture"/>, exposure 1, no stages) copied into its slice as it
	/// finishes, so later faces see the earlier ones; then <c>CubemapRendering</c>'s filter at the quality it was made with.
	/// The cube is the engine texture's capture (<see cref="MirrorContent.CaptureCube"/>), which probes draw with. Its faces submit
	/// lists of their own, so a capture asked for inside a render block or one of our frames renders the same way, before what
	/// the block records. A camera with stage hooks of its own (the DDGI bake's) gets its after-transparent stage once each
	/// face is in its slice (<see cref="RunCaptureFaceStages"/>); no work after the faces runs other than the filter.
	/// </summary>
	public void RenderToCube( SceneCamera camera, Texture cube, in ViewSetup setup, CubemapRendering.GGXFilterType? filter = null )
		=> RenderToCubeCore( camera, cube, setup, filter, CubemapRendering.TakeCurrentPartialCapture() );

	/// <summary>
	/// Render selected cube faces into <paramref name="cube"/> with optional stale-face parallax reprojection and GGX filtering.
	/// </summary>
	public void RenderToCube( SceneCamera camera, Texture cube, in ViewSetup setup, CubemapRendering.GGXFilterType? filter, in CubemapRendering.PartialCaptureOptions partial )
		=> RenderToCubeCore( camera, cube, setup, filter, partial );

	void RenderToCubeCore( SceneCamera camera, Texture cube, in ViewSetup setup, CubemapRendering.GGXFilterType? filter, CubemapRendering.PartialCaptureOptions? partial )
	{
		if ( cube is null || Gpu is null || MirrorContent.Gpu is not { } device ) return;

		var hooked = camera.OnRenderStageHook is not null;
		if ( !camera.World.IsValid() ) return;
		if ( cube.Depth != 6 ) throw new Exception( "Expected a texture with 6 depth slices for RenderToCubeTexture" );

		var faceMask = partial.HasValue ? (partial.Value.FaceMask & 0x3Fu) : 0x3Fu;
		if ( faceMask == 0 ) return;

		var size = cube.Width;
		if ( size <= 0 || MirrorContent.CaptureCube( cube ) is not { } target ) return;

		CubeCapture.ReprojectionSetup? reprojection = null;
		if ( partial is { ReprojectStaleFaces: true } p && faceMask != 0x3Fu )
		{
			reprojection = new CubeCapture.ReprojectionSetup
			{
				CurrentCubeTransform = p.CurrentCubeTransform,
				PrevFaceTransforms = new CubeCapture.FaceTransforms
				{
					F0 = p.PrevFaceTransforms.F0,
					F1 = p.PrevFaceTransforms.F1,
					F2 = p.PrevFaceTransforms.F2,
					F3 = p.PrevFaceTransforms.F3,
					F4 = p.PrevFaceTransforms.F4,
					F5 = p.PrevFaceTransforms.F5,
				},
				ProjectionMode = !p.UseParallax ? 2 : (p.Projection == SceneCubemap.ProjectionMode.Box ? 0 : 1),
				Bounds = p.Bounds
			};
		}

		// Captures run first in the engine's frame: its device frame starts before the faces record, not inside one
		Gpu.FollowFrame();

		// Captures spread over frames are finished first, their faces waiting in the targets this one would draw into, unless
		// this one is spread too: it then waits its turn behind them
		var spreads = SpreadCaptureMs >= 0 && !hooked;
		if ( !spreads || spreadCameras.Count == 0 && SpreadCameraMade() is null ) ContinueSpreadCapture( double.MaxValue );

		camera.OnPreRender( new Vector2( size, size ) );
		var view = setup;

		WarmTarget( out _, out var windowSamples );
		var samples = CaptureSamples( size, windowSamples, hooked );
		if ( !cubeCaptures.TryGetValue( (size, samples), out var capture ) ) cubeCaptures[(size, samples)] = capture = new CubeCapture( device, size, samples );
		var quality = capture.CanFilter ? (int?)filter : null;

		// The envmap scheduler's: faces while its time lasts, the rest in later frames, the cube keeping its last capture meanwhile.
		// With the faces left for the frame's drawing (FacesInDrawing) none renders here
		if ( spreads )
		{
			// The camera the spread capture renders from, one of a few kept for every spread capture: made only on the main
			// thread, and its faces may render on the render thread
			var copy = spreadCameras.Pop();
			copy.ZNear = camera.ZNear;
			copy.ZFar = camera.ZFar;
			copy.Position = camera.Position;
			copy.Rotation = camera.Rotation;
			copy.World = camera.World;
			copy.ExcludeTags.SetFrom( camera.ExcludeTags );
			queuedSpreads.Enqueue( new SpreadCapture( copy, target, capture, view, quality, size, QuickCapture, faceMask, reprojection, partial?.OnCompleted ) );
			if ( !FacesInDrawing ) ContinueSpreadCapture( SpreadCaptureMs );
			return;
		}

		// While a loaded scene waits behind its screen for these (BorealisVulkanRenderBackend.Revealing), captures run back to back:
		// their faces record on workers, as spread faces do once the screen has gone
		var parallel = !hooked && BorealisVulkanRenderBackend.Revealing is not null;
		var reprojected = false;
		if ( faceMask == 0x3Fu && reprojection is null )
		{
			capture.Render( target, ( i, faceTarget ) => RenderCaptureFace( device, camera, view, size, i, faceTarget, parallel ), quality,
				hooked ? ( i, faceTarget ) => RunCaptureFaceStages( camera, i, faceTarget ) : null );
		}
		else
		{
			capture.Render( target, ( i, faceTarget ) => RenderCaptureFace( device, camera, view, size, i, faceTarget, parallel ), quality,
				faceMask, reprojection, hooked ? ( i, faceTarget ) => RunCaptureFaceStages( camera, i, faceTarget ) : null, out reprojected );
		}

		partial?.OnCompleted?.Invoke( reprojected );
	}

	// The engine's drawing on a capture face, for a camera's stages (RunCaptureFaceStages)
	BorealisVulkanFrame captureFrame;
	BorealisVulkanView captureView;

	/// <summary>
	/// A capture camera's stages on face <paramref name="i"/>, once it's in the cube's slice: its after-transparent stage in a
	/// block on the face's frame (its colour and depth, its view constants), as native runs a cube face's stages in its view.
	/// The DDGI bake's hook copies each face's depth (<see cref="Graphics.DepthTexture"/>) and integrates the probe after the
	/// sixth, which reads the whole cube.
	/// </summary>
	void RunCaptureFaceStages( SceneCamera camera, int i, ViewTarget faceTarget )
	{
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend || captureFaces[i] is not { } state ) return;

		var frame = captureFrame ??= new BorealisVulkanFrame( backend );
		var view = captureView ??= new BorealisVulkanView( backend );
		frame.Adopt( faceTarget, state.System.Frame.Constants );
		var face = state.View;
		view.Viewport = face.Viewport;
		view.SrgbWrite = false;
		view.PostProcessEnabled = false;
		view.LayerType = SceneLayerType.Translucent;
		view.RenderSceneObject = null;
		view.SetCamera( face.Position, face.Rotation, face.FieldOfView, face.ZNear, face.ZFar, 1, face.Orthographic, face.OrthoSize );
		view.CubeFace = i;
		// The face's plan: only AfterTransparent runs on a cube face
		var plan = frame.Plan ??= new StagePlan();
		plan.ResolveCubeFace( camera );
		var outerPlan = camera.StagePlan;
		camera.StagePlan = plan;
		try
		{
			using ( frame.Begin( view ) )
			{
				foreach ( ref readonly var step in plan.FrameSteps )
					if ( step.Runs ) RunStage( camera, step.Stage );
			}
		}
		finally
		{
			camera.StagePlan = outerPlan;
			view.CubeFace = -1;
			frame.Release();
		}
	}

	/// <summary>
	/// Set by the envmap scheduler around a capture it starts: spread it over frames, rendering faces for this many
	/// milliseconds now (at least one) and the rest when it continues (<see cref="ContinueSpreadCapture"/>). Negative: whole now.
	/// </summary>
	internal double SpreadCaptureMs { get; set; } = -1;

	/// <summary>
	/// Set by the envmap scheduler around a probe's first capture: its faces leave out what's smaller than
	/// <see cref="QuickSizeCull"/> of the face and the sun's shadows, for a cube that's there sooner, refined by a full capture
	/// later. Only spread captures are quick.
	/// </summary>
	internal bool QuickCapture { get; set; }

	/// <summary>
	/// The screen size, as a fraction of a quick capture's face (<see cref="RenderView.SizeCullThreshold"/>), below which its
	/// faces leave an object out: 3%, four texels of a 128-texel face, against the 0.25% every other view culls at.
	/// </summary>
	internal static float QuickSizeCull { get; set; } = 0.03f;

	/// <summary>A capture spread over frames: a copy of its camera, its cube, whether it's quick, the face bitmask and the next face to render.</summary>
	sealed record SpreadCapture( SceneCamera Camera, GpuTexture Target, CubeCapture Capture, ViewSetup View, int? Filter, int Size, bool Quick, uint FaceMask, CubeCapture.ReprojectionSetup? Reprojection, Action<bool> OnCompleted )
	{
		public int Next { get; set; }
		public int RemainingFaces { get; set; } = System.Numerics.BitOperations.PopCount( FaceMask & 0x3Fu );
		public bool DeferPipelines { get; set; }
		public bool RetryAfterBuild { get; set; }
	}

	// The spread capture whose faces render now, and those waiting behind it in the order they started: one at a time, as
	// captures of a size share their face targets
	SpreadCapture spread;
	readonly Queue<SpreadCapture> queuedSpreads = new();

	// The spread captures' cameras not in use (RenderToCube), and the delegate their faces render through, which reads the capture
	readonly Stack<SceneCamera> spreadCameras = new( MaxSpreadCaptures );
	Action<int, ViewTarget> renderSpreadFace;

	/// <summary>The most spread captures under way and waiting at once: each holds a camera of its own.</summary>
	const int MaxSpreadCaptures = 8;

	// Every spread capture camera made, kept until shutdown
	readonly SceneCamera[] spreadCameraPool = new SceneCamera[MaxSpreadCaptures];

	/// <summary>A new spread capture camera, free for a capture, or null when <see cref="MaxSpreadCaptures"/> are made.</summary>
	SceneCamera SpreadCameraMade()
	{
		var i = Array.IndexOf( spreadCameraPool, null );
		if ( i < 0 ) return null;
		spreadCameraPool[i] = new SceneCamera( "Spread cube capture" ) { FieldOfView = 90 };
		spreadCameras.Push( spreadCameraPool[i] );
		return spreadCameraPool[i];
	}

	/// <summary>Whether a spread capture camera can be acquired without forcing queued captures to drain synchronously.</summary>
	internal bool HasFreeSpreadCamera => spreadCameras.Count > 0 || Array.IndexOf( spreadCameraPool, null ) >= 0;

	/// <summary>Whether a capture is spread over frames and not finished.</summary>
	internal bool CaptureSpread => spread is not null || queuedSpreads.Count > 0;

	/// <summary>The faces the spread captures still have to render: the one under way's and those waiting.</summary>
	internal int QueuedFaces
	{
		get
		{
			var count = spread?.RemainingFaces ?? 0;
			foreach ( var queued in queuedSpreads )
				count += queued.RemainingFaces;
			return count;
		}
	}

	/// <summary>
	/// Milliseconds a spread capture's face takes, as the last ones took on average: for the scheduler, to start as many
	/// captures as its time fits.
	/// </summary>
	internal double FaceMs { get; private set; } = 3;

	/// <summary>
	/// Whether a spread capture's faces wait for the game window's drawing (<see cref="DrawCaptures"/>, on the render thread
	/// when the frame is handed to it) rather than rendering where the capture starts or continues. Set by the envmap scheduler.
	/// </summary>
	internal bool FacesInDrawing { get; set; }

	/// <summary>
	/// Milliseconds of the spread capture's faces the next drawing renders (<see cref="DrawCaptures"/>; at least one face when
	/// above zero). Set by the envmap scheduler, on the main thread, for the frame it hands over.
	/// </summary>
	internal double DrawingBudgetMs { get; set; }

	// Milliseconds the drawings spent on faces since the scheduler last took them (TakeDrawnMs)
	double drawnMs;

	/// <summary>Milliseconds the drawings spent on faces since this was last called, on the main thread after the render thread's join.</summary>
	internal double TakeDrawnMs()
	{
		var ms = drawnMs;
		drawnMs = 0;
		return ms;
	}

	/// <inheritdoc/>
	public void DrawCaptures()
	{
		var budget = DrawingBudgetMs;
		DrawingBudgetMs = 0;
		if ( !CaptureSpread || budget <= 0 ) return;

		// A face that throws drops its capture, not the window's frame drawn after it
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			ContinueSpreadCapture( budget );
		}
		catch ( Exception e ) when ( e is not Borealis.Vulkan.GpuException { IsDeviceLost: true } )
		{
			if ( spread is not null ) EndSpreadCapture();
			if ( !warnedDrawnCapture )
			{
				warnedDrawnCapture = true;
				Log.Warning( e, $"Borealis.Vulkan: an envmap capture's face threw in the frame's drawing, so the capture was dropped: {e.Message}" );
			}
		}

		drawnMs += System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
	}

	bool warnedDrawnCapture;

	/// <summary>
	/// Render the spread captures' next faces for up to <paramref name="ms"/> milliseconds (at least one), in the order they
	/// started; once one has all six, copy them into its cube and filter it, and go on to the next while time is left. Its
	/// milliseconds.
	/// </summary>
	internal double ContinueSpreadCapture( double ms )
	{
		if ( !CaptureSpread || MirrorContent.Gpu is null ) return 0;

		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		Gpu?.FollowFrame();
		renderSpreadFace ??= RenderSpreadFace;
		var rendered = false;
		try
		{
			ContinueSpreadCaptures( start, ms, ref rendered );
		}
		finally
		{
			FinishLeftFace();
		}

		return System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
	}

	/// <summary>
	/// Whether a quick capture's faces overlap (on): each face's frame is left to finish after its workers
	/// (<see cref="RenderSystem.FinishesWhenAsked"/>) while the next face prepares and records, and is finished once the next
	/// has begun, so the faces still reach the GPU in order. Only quick captures: they draw no shadows, and a face whose
	/// cascades the face before it hasn't submitted draws its own.
	/// </summary>
	internal static bool OverlapQuickFaces { get; set; } = true;

	// The face whose frame was left to finish after its workers (OverlapQuickFaces), until the next face has begun
	RenderSystem leftFace;

	void FinishLeftFace()
	{
		var face = leftFace;
		leftFace = null;
		face?.FinishLeft();
	}

	void ContinueSpreadCaptures( long start, double ms, ref bool rendered )
	{
		while ( spread is not null || queuedSpreads.TryDequeue( out spread ) )
		{
			var s = spread;
			if ( !s.Target.IsValid || s.Camera.World is null )
			{
				EndSpreadCapture();
				continue;
			}

			// At least one face whatever the time, then faces while one more fits, as long as the recent ones took
			if ( rendered && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds + FaceMs > ms ) break;
			s.Camera.OnPreRender( new Vector2( s.Size, s.Size ) );
			while ( s.Next < 6 )
			{
				var face = s.Next;
				if ( (s.FaceMask & (1u << face)) == 0 )
				{
					s.Next++;
					continue;
				}

				// Full probes can keep their previous cube while a new material's pipeline builds.
				// A forced drain must finish now so its caller can reuse the face targets.
				var device = MirrorContent.Gpu;
				s.DeferPipelines = !s.Quick && ms < double.MaxValue && !CameraComponent.DrawsWaitForPipelines;
				var skipped = s.DeferPipelines ? device.Gpu.DeferredPipelines.SkippedDraws : 0;
				var standIns = device.CompilingStandInDraws;
				var pending = device.Passes.PendingAsks;
				var faceStart = System.Diagnostics.Stopwatch.GetTimestamp();
				s.Capture.RenderFace( face, renderSpreadFace );
				rendered = true;
				FaceMs += (System.Diagnostics.Stopwatch.GetElapsedTime( faceStart ).TotalMilliseconds - FaceMs) * 0.1;
				if ( s.DeferPipelines && (device.Gpu.DeferredPipelines.SkippedDraws != skipped
					|| device.CompilingStandInDraws != standIns || device.Passes.PendingAsks != pending) )
				{
					// A build may have finished during recording. Retry once even then, but don't
					// let a permanently unavailable shader hold up the entire probe queue.
					var building = device.HasPendingShaderWork;
					if ( building || !s.RetryAfterBuild )
					{
						s.RetryAfterBuild = !building;
						return;
					}
				}
				s.RetryAfterBuild = false;
				s.Next++;
				s.RemainingFaces--;
				if ( System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds + FaceMs > ms ) break;
			}

			if ( s.RemainingFaces > 0 ) break;
			FinishLeftFace();
			var reprojected = false;
			if ( s.FaceMask == 0x3Fu && s.Reprojection is null )
				s.Capture.FinishFaces( s.Target, s.Filter );
			else
				s.Capture.FinishFaces( s.Target, s.Filter, s.FaceMask, s.Reprojection, out reprojected );
			EndSpreadCapture();
			s.OnCompleted?.Invoke( reprojected );
		}
	}

	void RenderSpreadFace( int i, ViewTarget faceTarget )
	{
		var s = spread;
		RenderCaptureFace( MirrorContent.Gpu, s.Camera, s.View, s.Size, i, faceTarget, parallel: FacesInDrawing, quick: s.Quick, deferPipelines: s.DeferPipelines );
	}

	// The spread capture is done: its camera keeps no world alive meanwhile, and waits for the next
	void EndSpreadCapture()
	{
		spread.Camera.World = null;
		spreadCameras.Push( spread.Camera );
		spread = null;
	}

	/// <summary>One face of a capture: the camera's view turned to it, 90 degrees, no UI, into <paramref name="faceTarget"/>.</summary>
	void RenderCaptureFace( BackendDevice device, SceneCamera camera, ViewSetup view, int size, int i, ViewTarget faceTarget, bool parallel = false, bool quick = false, bool deferPipelines = false )
	{
		var face = view;
		face.Transform = new Transform( camera.Position, camera.Rotation * SceneCamera.CubeRotations[i] );
		face.FieldOfView = 90;
		face.EnableUI = false;

		// Recorded on this thread, as the lab's captures are: a face is a small frame, and six back to back in one engine
		// frame gain nothing from workers. A face of a capture spread over the window's drawings (FacesInDrawing) is one or two
		// a frame, on the thread drawing the window, and records on workers as the window's frame does
		// The faces' render systems draw one world: what they keep from a frame (lists, plans, tables) is that world's, and kept
		// across a map change (KeepCaptures) it would point at the last map's freed buffers
		if ( captureWorld != camera.World )
		{
			FinishLeftFace();
			FreeCaptureFaces( camera.World );
		}
		var made = captureFaces[i] is null;
		using var zone = (made ? Borealis.Zones.CaptureFaceMade : Borealis.Zones.CaptureFace).Start();
		var state = captureFaces[i] ??= new CameraState( camera );
		state.System.ShadowMaps.Shared = captureShadows ??= new Borealis.Shadows.SharedShadowTargets();

		// A face draws once a capture, and the world changes between: resident lists kept for it would be made again almost every
		// time (from scratch in its first frames after a load, tens of milliseconds a face)
		state.System.KeepsResidentLists = false;
		state.System.ParallelRecording = parallel && RenderSystem.ParallelRecordingDefault;

		// With the normals target the window's view draws with while it traces reflections, for its pipelines too
		state.System.DrawsNormalsTarget = faceTarget.Samples > 1;
		lastCaptureFace = Application.FrameCount;
		lastCaptureFaceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		state.Camera.SetTarget( camera );
		// What preparing the world loads (a map's textures and lightmaps at the first capture after a load) written with the face's
		// submission rather than each submitted and waited for
		WorldRender render;
		CameraState prepared;
		using ( device.Gpu.DeferUploads() )
			(render, prepared) = Prepare( camera, face, new Vector2( size, size ), state );
		prepared.View.Capture = true;
		prepared.View.HostCubeFace = i;
		prepared.View.ToneMapScalar = 1;
		if ( quick ) prepared.View.SizeCullThreshold = QuickSizeCull;
		prepared.System.Shadows = !quick;
		// A quick face overlapping the next (OverlapQuickFaces) is left to finish once the next has begun: the one before it
		// finishes now
		var overlaps = quick && parallel && OverlapQuickFaces && state.System.ParallelRecording;
		state.System.FinishesWhenAsked = overlaps;
		using var wait = (!quick && !deferPipelines) || CameraComponent.DrawsWaitForPipelines ? device.WaitForPipelinesScope( includeCustomShaders: true ) : default;
		using ( new Drawing( this, prepared ) )
			prepared.System.Render( render.World, prepared.View, faceTarget, null );
		FinishLeftFace();
		if ( overlaps && state.System.IsUnfinished ) leftFace = state.System;
	}

	/// <summary>Free the capture faces and their copies and filters.</summary>
	// The engine frame a capture last rendered a face in, for freeing the faces' systems once captures stop
	ulong lastCaptureFace;
	long lastCaptureFaceTicks;

	// The world the capture faces' render systems last drew
	SceneWorld captureWorld;

	/// <summary>The world the capture faces' render systems were made for, or null with none made. For tests.</summary>
	internal SceneWorld CaptureFacesWorld => captureFaces[0] is null ? null : captureWorld;

	void FreeCaptureFaces( SceneWorld world )
	{
		captureWorld = world;
		for ( int i = 0; i < captureFaces.Length; i++ )
		{
			captureFaces[i]?.Dispose();
			captureFaces[i] = null;
		}

		captureShadows?.Dispose();
		captureShadows = null;
	}

	/// <summary>
	/// Captures are still to come (the scene has envmap probes): the capture faces stay made rather than being freed as idle,
	/// so the next capture doesn't make their render systems and targets again (the driver's allocations, a few milliseconds a
	/// face).
	/// </summary>
	internal void KeepCaptures()
	{
		if ( lastCaptureFace == 0 ) return;
		lastCaptureFace = Application.FrameCount;
		lastCaptureFaceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	/// <summary>Release the capture faces' render systems and targets once they go idle.</summary>
	void FreeIdleCaptures( ulong frame )
	{
		if ( CaptureSpread || lastCaptureFace == 0 || !CaptureIdlePolicy.Expired( frame, lastCaptureFace, lastCaptureFaceTicks ) ) return;
		lastCaptureFace = 0;
		FreeCaptureFaces( null );
		foreach ( var (_, capture) in cubeCaptures ) capture.Dispose();
		cubeCaptures.Clear();
		FreeCaptureStages();
	}

	void FreeCaptureStages()
	{
		captureFrame?.Dispose();
		captureFrame = null;
		captureView?.Dispose();
		captureView = null;
	}

	void ShutdownCaptures()
	{
		spread = null;
		queuedSpreads.Clear();
		spreadCameras.Clear();
		for ( int i = 0; i < spreadCameraPool.Length; i++ )
		{
			spreadCameraPool[i]?.Dispose();
			spreadCameraPool[i] = null;
		}
		FreeCaptureFaces( null );
		foreach ( var (_, capture) in cubeCaptures ) capture.Dispose();
		cubeCaptures.Clear();
		FreeCaptureStages();
	}
}
