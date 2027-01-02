using Sandbox.Rendering;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// A camera's frame on Borealis.Vulkan: into a game window, an engine texture, or as a child of another.
/// </summary>
internal sealed partial class SceneBridge
{
	static readonly StringToken UIGammaOutput = new( "UIGammaOutput" );
	static readonly StringToken UIFrameGrabEncoded = new( "UIFrameGrabEncoded" );
	static readonly StringToken CopySource = new( "CustomTexture1" );
	static readonly StringToken SrgbTransfer = new( "D_SRGB_TRANSFER" );
	static readonly StringToken OverName = new( "D_OVER" );
	static readonly StringToken FlipXName = new( "FlipX" );
	static readonly StringToken FlipYName = new( "FlipY" );
	static readonly StringToken UberEffectsName = new( "UberEffects" );
	static readonly StringToken UberSource = new( "ColorBuffer" );
	static readonly StringToken HdrHeadroomName = new( "HdrHeadroom" );
	static readonly StringToken OutputDitherFrameName = new( "OutputDitherFrame" );

	// Where a camera's frame in a Borealis.Vulkan window goes, in the dev tools' timings
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings PrepareTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan camera prepare" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings SceneTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan camera scene" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings PostTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan camera post" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings OutputTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan camera output" );

	// The editor can have two frames recording. Their targets and mutable stage scratch must not overlap.
	sealed class OutputScratch : IDisposable
	{
		public BorealisVulkanView View;
		public RenderView UIOnlyView;
		public RenderAttributes CopyAttributes;
		public RenderAttributes UberAttributes;

		/// <summary>The plan of a camera's output with no frame (UI only).</summary>
		public StagePlan FramelessPlan;
		public Texture BitmapTarget;
		public Texture BitmapResolveTarget;
		public Texture LentTexture;
		public (SceneCamera Camera, BorealisVulkanFrame Frame, bool Ui, RenderView Overlay) WindowOutput;
		public readonly HashSet<(int, Stage)> StageFailures = new();

		public void ClearRouting()
		{
			if ( View is null ) return;
			View.RenderSceneObject = null;
			View.LightingWorld = null;
		}

		public void Dispose()
		{
			View?.Dispose();
			BitmapTarget?.Dispose();
			BitmapResolveTarget?.Dispose();
			LentTexture?.Dispose();
		}
	}

	OutputScratch mainOutput, renderOutput;
	Material copyMaterial, uberMaterial;
	OutputScratch Output => ThreadSafe.IsRenderThread ? renderOutput ??= new() : mainOutput ??= new();
	BorealisVulkanView gpuView => Output.View;

	// A target per output texture (a window's swap chain images, a scene panel's texture), made once, going with the texture
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture, RenderTarget> outputTargets = new();

	RenderTarget OutputTarget( Texture texture )
	{
		if ( outputTargets.TryGetValue( texture, out var known ) ) return known;
		var made = RenderTarget.From( texture );
		outputTargets.AddOrUpdate( texture, made );
		return made;
	}

	/// <summary>
	/// Render a camera into the frame <paramref name="window"/> is drawing, as a swap chain render does on Source 2's device:
	/// <list type="number">
	/// <item>its scene, by Borealis on the Borealis.Vulkan device, into a float target of its own (with no stages inside it yet);</item>
	/// <item>that frame handed to the engine's drawing (<see cref="BorealisVulkanFrame"/>), where the stages after the scene and
	/// post processing run, auto exposure counts its bucket, and tonemapping;</item>
	/// <item>the frame copied into the camera's part of the window, encoded as an sRGB swap chain stores it;</item>
	/// <item>the stages that draw into the output: after post processing, the UI, after the UI.</item>
	/// </list>
	/// A camera without a scene (UI only) clears its part of the window instead.
	/// </summary>
	void RenderInto( BorealisVulkanWindow window, SceneCamera camera, Vector2? size, in ViewSetup setup )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		var renderSize = size ?? window.Size;
		if ( renderSize.x < 1 || renderSize.y < 1 ) return;
		warmSize = window.Size;
		warmSamples = window.Samples;

		camera.OnPreRender( renderSize );
		var viewport = PixelViewport( camera, renderSize );
		if ( viewport.Width < 1 || viewport.Height < 1 ) return;
		var backend = (BorealisVulkanRenderBackend)RenderBackend.Default;

		// The main view outside the tools upscales as the player's settings ask, as native's does
		BorealisVulkanFrame frame = null;
		RenderView overlay = null;
		if ( !camera.UIOnly && camera.World.IsValid() )
		{
			var part = PartOfWindow( viewport, renderSize );
			frame = RenderScene( backend, camera, part ? viewport.Size : renderSize, window.Samples, setup, out var state, upscale: !Application.IsEditor && !camera.ToolsView, inWindow: true, destination: window, fullTarget: part );
			overlay = state.View;
		}
		else
		{
			var view = Output.UIOnlyView ??= new RenderView();
			FillView( view, camera, setup, renderSize );
			PrepareStageView( backend, camera, setup, view );
			gpuView.RenderSceneObject = null;
			gpuView.LightingWorld = null;
		}

		// A frame on screen has drawn its world: a game's scene isn't loaded ahead any more (BeginFrame)
		if ( frame is not null && !GameLoading( Sandbox.Engine.GlobalContext.Game?.ActiveScene ) ) RenderFor( camera.World ).Shown = true;

		// Made outside any block: materials can't be made while drawing
		copyMaterial ??= Material.FromShader( "shaders/passes/frame/copytexture.shader" );
		uberMaterial ??= Material.FromShader( "shaders/postprocess/pp_uber.shader" );

		var ui = setup.EnableUI ?? camera.RenderUI;
		gpuView.Target = OutputTarget( window.Target );
		gpuView.Viewport = viewport;
		using var _ = OutputTiming.Scope();
		var output = Output;
		var outer = output.WindowOutput;
		output.WindowOutput = (camera, frame, ui, overlay);
		try
		{
			window.Draw( gpuView, drawWindowOutput ??= DrawWindowOutput );
		}
		finally
		{
			output.WindowOutput = outer;
			frame?.Release();
		}
	}

	/// <summary>
	/// A camera drawing into part of the window (split screen, a picture in picture) renders its frame at that part's size,
	/// filling it, and the output copy puts the whole frame there.
	/// </summary>
	internal static bool PartOfWindow( Rect viewport, Vector2 window )
		=> viewport.Left != 0 || viewport.Top != 0 || viewport.Width != window.x || viewport.Height != window.y;

	void PrepareStageView( BorealisVulkanRenderBackend backend, SceneCamera camera, in ViewSetup setup, RenderView view )
	{
		Output.View ??= new BorealisVulkanView( backend );
		gpuView.Viewport = view.Viewport;
		gpuView.SrgbWrite = false;
		gpuView.PostProcessEnabled = setup.EnablePostprocessing ?? camera.EnablePostProcessing;
		gpuView.ToolsVisMode = view.ToolsVisMode;
		float aspect = view.Viewport.Height > 0 ? view.Viewport.Width / view.Viewport.Height : 1;
		gpuView.SetCamera( view.Position, view.Rotation, view.FieldOfView, view.ZNear, view.ZFar, aspect, view.Orthographic, view.OrthoSize );
	}

	// What the window's output block draws, which the one delegate handed to it reads, so a frame allocates no closure
	Action drawWindowOutput;

	void DrawWindowOutput()
	{
		var (camera, frame, ui, overlay) = Output.WindowOutput;
		using var wait = CameraComponent.DrawsWaitForPipelines ? MirrorContent.Gpu?.WaitForPipelinesScope( includeCustomShaders: true ) : default;
		using ( Borealis.RedrawnEveryFrame.Begin() )
			DrawOutput( camera, frame, ui, encode: true, false, false, overlay );
	}

	/// <summary>
	/// The scene of a camera as <see cref="RenderInto"/> renders it for the window, without drawing it anywhere: what its first
	/// frame makes (resident lists, child views, pipelines, targets, texture sizes asked for) is made now.
	/// </summary>
	void RenderUnseen( BorealisVulkanRenderBackend backend, SceneCamera camera, Vector2 size, int samples, in ViewSetup setup )
	{
		if ( size.x < 1 || size.y < 1 || camera.UIOnly || !camera.World.IsValid() ) return;

		var viewport = PixelViewport( camera, size );
		if ( viewport.Width < 1 || viewport.Height < 1 ) return;
		var part = PartOfWindow( viewport, size );
		RenderScene( backend, camera, part ? viewport.Size : size, samples, setup, out _, upscale: !Application.IsEditor && !camera.ToolsView,
			destination: Sandbox.Engine.GameWindow.Current?.Borealis, fullTarget: part )?.Release();

		// Never drawn: what its plan gave the output copy is planned again with its next frame
	}

	/// <summary>
	/// Render a camera into an engine texture on Borealis.Vulkan (a scene panel's), as native's texture render: its scene and stages
	/// as into a window, without multisampling, then the frame copied into the texture (mirrored as the setup asks) and the
	/// stages that draw into the output. A non-float texture is written encoded, as Source 2 writes one: through its sRGB view,
	/// keeping the frame's alpha (a scene panel's transparent background), or by the copy, opaque, for a format with none.
	/// </summary>
	bool RenderIntoTexture( BorealisVulkanRenderBackend backend, SceneCamera camera, Texture target, Vector2 size, in ViewSetup setup, out ViewData viewData, object destination = null )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		viewData = default;
		if ( size.x < 1 || size.y < 1 || !camera.World.IsValid() ) return false;

		var draw = setup;
		// The final copy flips color; the scene and its stages draw in unflipped camera coordinates.
		draw.FlipX = draw.FlipY = false;
		var frame = RenderScene( backend, camera, size, BorealisVulkanFrame.TextureRenderSamples, draw, out var state, destination: destination ?? target, fullTarget: true, leads: true );
		try
		{
			copyMaterial ??= Material.FromShader( "shaders/passes/frame/copytexture.shader" );
			uberMaterial ??= Material.FromShader( "shaders/postprocess/pp_uber.shader" );
			gpuView.Target = OutputTarget( target );
			// Source 2 writes a non-float texture encoded: through its sRGB view, or for a format with none (a game's RGBA32323232
			// scene target, RUN IT AGAIN's) as the output copy encodes it
			var encoded = !Source2Formats.From( target.ImageFormat ).IsFloat();
			var encode = encoded && !BorealisVulkanRenderBackend.HasSrgbView( target.ImageFormat );
			gpuView.SrgbWrite = encoded && !encode;
			using var _ = OutputTiming.Scope();
			using ( Graphics.Scope.CreateOnView( backend, gpuView ) )
			{
				gpuView.Bind();
				DrawOutput( camera, frame, setup.EnableUI ?? camera.RenderUI, encode, setup.FlipX == true, setup.FlipY == true, state.View );
			}

			viewData = ViewDataFor( state, target, setup.FlipX, setup.FlipY );
			return true;
		}
		finally
		{
			gpuView.SrgbWrite = false;
			frame.Release();
		}
	}

	/// <summary>
	/// A camera's output in the block being recorded, its target bound: the frame copied in (or the background, without one),
	/// then the stages that draw over the finished frame, as the view's <see cref="StagePlan"/> orders them. <paramref name="encode"/>
	/// is for an 8-bit target, bound through a linear view: the copy and the UI write gamma-encoded output into it, so the UI
	/// blends in gamma space like a browser.
	/// </summary>
	void DrawOutput( SceneCamera camera, BorealisVulkanFrame frame, bool ui, bool encode, bool flipX, bool flipY, RenderView overlay )
	{
		var plan = PlanOutput( camera, frame, ui, encode, flipX, flipY, overlay );

		// A depth grab over the output (a game's own post processing at AfterPostProcess) takes the frame's depth, which the
		// output's target doesn't have: given when a step over the output reads it
		var backend = Gpu;
		var previousDepth = backend?.OutputDepth;
		if ( backend is not null && frame is not null && (plan.OutputInputs & StageInputs.Depth) != 0 )
		{
			// One sample, as the grab's target has (made for the stages after the scene already, or now, binding its own target)
			var timed = backend.BeginTimed( "Post depth resolve" );
			backend.OutputDepth = frame.ResolvedDepth();
			backend.EndTimed( timed );
			if ( frame.Multisampled ) gpuView.Bind();
		}

		var outerPlan = camera.StagePlan;
		camera.StagePlan = plan;
		var notes = backend?.NotesDepthUse ?? false;
		if ( backend is not null ) backend.NotesDepthUse = true;
		try
		{
			DrawOutputStages( camera, frame, plan, encode, flipX, flipY, overlay );
		}
		finally
		{
			camera.StagePlan = outerPlan;
			if ( backend is not null )
			{
				backend.OutputDepth = previousDepth;
				backend.NotesDepthUse = notes;
			}
		}

		PublishStagePlan( camera, plan );
	}

	/// <summary>
	/// The output's steps of the camera's plan (<see cref="StagePlan.ResolveOutput"/>), with what the output copy takes: the
	/// first run after post processing, when it would read the frame's pixels where the copy puts them (unmirrored, the frame
	/// the output's size and filling it), nothing is drawn between them (early UI), and the camera's frame is all of the
	/// output (not blended over the cameras before it). A camera with no frame (UI only) gets a plan of its own.
	/// </summary>
	StagePlan PlanOutput( SceneCamera camera, BorealisVulkanFrame frame, bool ui, bool encode, bool flipX, bool flipY, RenderView overlay )
	{
		var plan = frame?.Plan;
		if ( plan is null )
		{
			plan = Output.FramelessPlan ??= new StagePlan();
			plan.ResolveFrameless();
		}

		var setup = new StagePlan.OutputSetup
		{
			Frame = frame is not null,
			UI = ui,
			EarlyUI = camera.Attributes.GetBool( "enableEarlyUI" ),
			Encode = encode,
			BlendsOver = (camera.ClearFlags & ClearFlags.Color) == 0,
		};

		if ( frame is not null )
		{
			var output = gpuView.Target?.ColorTarget;
			var viewport = gpuView.Viewport;
			var targetSize = output is null ? viewport.Size : new Vector2( output.Width, output.Height );
			var color = frame.Color;
			setup.CopyFits = uberMaterial is not null && !flipX && !flipY && viewport.Left == 0 && viewport.Top == 0
				&& viewport.Width == targetSize.x && viewport.Height == targetSize.y
				&& color.Width == (int)targetSize.x && color.Height == (int)targetSize.y;
			setup.Overlays = overlay is not null && BorealisVulkanCustomDraw.HasOverlays( overlay, out setup.OverlaysWithDepth );
		}

		plan.ResolveOutput( setup, camera );
		return plan;
	}

	/// <summary>
	/// The window camera's stage plan, given to the frame plan Borealis published for its view (<see cref="ManagedFramePlan.AttachStages"/>)
	/// while the dev tools show plans: a copy only then.
	/// </summary>
	void PublishStagePlan( SceneCamera camera, StagePlan plan )
	{
		var (windowCamera, frame, _, view) = Output.WindowOutput;
		if ( windowCamera != camera ) return;

		// A UI-only camera has no scene, so no frame plan from Borealis: its output's plan is published on its own
		if ( frame is null )
		{
			ManagedFramePlan.PublishOutputOnly( Output.UIOnlyView, camera.Name, plan );
			return;
		}

		if ( !ManagedFramePlan.WantsStages( view ) ) return;
		ManagedFramePlan.AttachStages( view, camera.Name, plan.Snapshot() );
	}

	void DrawOutputStages( SceneCamera camera, BorealisVulkanFrame frame, StagePlan plan, bool encode, bool flipX, bool flipY, RenderView overlay )
	{
		// The view's lookup tables, as the scene's blocks have them: film grain reads the blue noise
		BorealisVulkanFrame.SetViewTextures( Graphics.Attributes );

		if ( frame is not null )
		{
			// What draws over the output reads the view's constants, sized for the output (pp_uber's g_vRenderTargetSize), the
			// copy's uber post draw too
			var output = gpuView.Target?.ColorTarget;
			var viewport = gpuView.Viewport;
			var targetSize = output is null ? viewport.Size : new Vector2( output.Width, output.Height );
			frame.SetOutputConstants( viewport, targetSize );
			frame.BindDepthChain( Graphics.Attributes );
		}

		// Each step writes the colour its plan says: the UI (and the copy, into an 8-bit target bound linear) gamma-encoded;
		// post processing and what draws after the UI linear, as on Source 2's sRGB targets, so an 8-bit target is written
		// through its sRGB view meanwhile and their linear results are encoded (a game's own compositing at AfterUI, RUN IT
		// AGAIN's glare). An HDR window's float target has no sRGB view: the linear steps that draw get the frame decoded into a
		// linear target, put back before the next gamma one
		var target = gpuView.Target;
		var hdr = encode && target?.ColorTarget is { ImageFormat: ImageFormat.RGBA16161616F } ? BorealisVulkanWindow.Drawing : null;
		var linear = false;
		Graphics.Attributes.Set( HdrHeadroomName, hdr?.HdrHeadroom ?? 1.0f );

		var srgbWrite = gpuView.SrgbWrite;
		foreach ( ref readonly var step in plan.OutputSteps )
		{
			if ( !step.Runs ) continue;

			Graphics.Attributes.Set( UIGammaOutput, step.Colour == StageColour.Gamma );

			// Sampling a grab of an 8-bit window decodes it. One of an HDR window's is read as it's stored
			if ( hdr is not null ) Graphics.Attributes.Set( UIFrameGrabEncoded, step.Colour == StageColour.Gamma );
			if ( hdr is not null && step.Draws && linear != (step.Colour == StageColour.Linear) )
			{
				linear = !linear;
				SwitchLinear( hdr, target, linear );
			}

			var srgb = encode && hdr is null ? step.Colour == StageColour.Linear : srgbWrite;
			if ( gpuView.SrgbWrite != srgb )
			{
				gpuView.SrgbWrite = srgb;
				gpuView.Bind();
			}

			switch ( step.Kind )
			{
				case StageStepKind.OutputCopy:
					CopyFrame( camera, frame, plan, encode, flipX, flipY );
					break;

				// A window shows opaque whatever its background's alpha: some drivers present a window's alpha
				case StageStepKind.Background:
					if ( (camera.ClearFlags & ClearFlags.Color) != 0 ) Graphics.Clear( encode ? camera.BackgroundColor.WithAlpha( 1 ) : camera.BackgroundColor, true, false, false );
					break;

				case StageStepKind.Overlays:
					DrawOverlays( frame, overlay );
					break;

				case StageStepKind.Stage:
					RunStage( camera, step.Stage );
					break;
			}
		}

		if ( linear ) SwitchLinear( hdr, target, false );
		Graphics.Attributes.Set( UIGammaOutput, false );
		if ( hdr is not null ) Graphics.Attributes.Set( UIFrameGrabEncoded, false );
		if ( gpuView.SrgbWrite != srgbWrite )
		{
			gpuView.SrgbWrite = srgbWrite;
			gpuView.Bind();
		}
	}

	// Move an HDR window's frame into its linear target and draw there, or back into the window's
	void SwitchLinear( BorealisVulkanWindow window, RenderTarget target, bool linear )
	{
		if ( linear ) gpuView.Target = OutputTarget( window.BeginLinear() );
		else
		{
			window.EndLinear();
			gpuView.Target = target;
		}

		gpuView.Bind();
	}

	/// <summary>
	/// The camera's scene rendered by Borealis on the Borealis.Vulkan device, then its stages after the scene and its post processing
	/// over that frame. Null if it couldn't render. With <paramref name="samples"/> over one the scene is multisampled, as the
	/// game's anti-aliasing setting asks, and the stages get its resolved colour. With <paramref name="upscale"/> the player's
	/// upscaler runs (<see cref="BorealisVulkanUpscaler"/>): the scene and the stages up to the viewmodel's at the render size, the
	/// rest at <paramref name="size"/>. A scene shown in a window (<paramref name="inWindow"/>) gives the dev tools its frame plan
	/// and the debug views their report.
	/// </summary>
	BorealisVulkanFrame RenderScene( BorealisVulkanRenderBackend backend, SceneCamera camera, Vector2 size, int samples, in ViewSetup setup, out CameraState state, bool upscale = false, bool inWindow = false, object destination = null, bool fullTarget = false, bool leads = false )
	{
		using var wait = CameraComponent.DrawsWaitForPipelines ? MirrorContent.Gpu?.WaitForPipelinesScope( includeCustomShaders: true ) : default;
		// The view's viewport at the display size: the stages inside the scene's frame move it to theirs
		var display = new Vector2Int( (int)size.x, (int)size.y );
		var displayViewport = PixelViewport( camera, size, fullTarget );
		state = destination is null ? StateFor( camera, setup.ViewHash ) : CaptureStateFor( camera, setup.ViewHash, destination, null, directCapture: false );
		var upscaler = upscale ? state.GpuUpscaler ??= new BorealisVulkanUpscaler( backend ) : null;
		var upscaling = upscaler?.Begin( display, camera.ClearFlags, temporalAllowed: !camera.DisableAntiAliasing && !camera.Ortho ) ?? false;
		upscaler?.Track( setup.Transform?.Position ?? camera.Position, setup.Transform?.Rotation ?? camera.Rotation, camera.World );
		if ( camera.DisableAntiAliasing ) samples = 1;
		if ( upscaling )
		{
			size = upscaler.RenderSize;
			if ( upscaler.SingleSampled ) samples = 1;
			BorealisVulkanUpscaler.Prepare();
		}

		WorldRender render;
		using ( PrepareTiming.Scope() )
			render = Prepare( camera, setup, size, state, fullTarget ).Render;

		PrepareStageView( backend, camera, setup, state.View );
		// Painter still draws in display pixels, mapped to the upscaler's render viewport.
		gpuView.DisplayViewport = upscaling ? displayViewport : null;

		// A texture camera drawn before the frame's window camera draws the sun's cascades for that one, which takes them
		state.View.CascadesFor = leads ? LeadView( camera, state.View, render ) : null;

		state.View.UpscaledSize = upscaling ? displayViewport.Size : null;

		// A temporal upscaler's sub-pixel offset this frame, which the view's projection takes
		state.View.Jitter = upscaling ? upscaler.ClipJitter : Vector2.Zero;

		// Objects' own motion resolved from the ids only for a frame whose effects are made of motion (Motion::Get): a temporal
		// upscaler's motion vectors, motion blur. Screen-space reflections (on for every camera) read it too, for the last frame's
		// colour at a hit, and get it when one of those asks; without, camera motion, as before
		state.View.ObjectMotion = upscaling && upscaler.IsTemporal || camera.ReadsMotionVectors;

		// Graphics.Render in its stages (a highlight's outline) draws the camera's mirrored objects again
		gpuView.RenderSceneObject = state.Drawer.RenderOnGpu;

		// Graphics.SetupLighting in its stages lights from the probe volumes its view shows
		gpuView.LightingWorld = render.World;
		gpuView.LightingSubWorlds = state.View.SubWorlds;

		// Histogram and queries belong to the destination's view, not the camera's settings object.
		var exposure = camera.Tonemap.Enabled ? state.Exposure ??= backend.CreateExposure() : null;
		exposure?.SetSettings( BorealisVulkanRenderBackend.Settings( camera.Tonemap.Settings ) );
		exposure?.FrameUpdate( RealTime.NowDouble );
		state.View.ToneMapScalar = exposure?.Scale ?? 1.0f;

		// The frame's bucket is picked now, as native picks it when its pipeline adds the frame's AutoExposure layer
		var exposureBucket = exposure?.Reserve() ?? -1;

		// Its planar reflection first, with its exposure: it depends on nothing in the frame, and draws the sun's cascades for it
		RenderPlanarReflectionOnGpu( camera, state, setup, size, render, fullTarget );

		var targetSize = new Vector2Int( (int)size.x, (int)size.y );
		samples = Math.Max( samples, 1 );
		if ( state.GpuTarget is null || state.GpuTarget.Size != targetSize || state.GpuTarget.Samples != samples )
		{
			state.GpuTarget?.Dispose();
			state.GpuTarget = ViewTarget.Create( targetSize, samples, TextureFormat.RGBA16161616F, state.System.DepthFormat, "Borealis.Vulkan camera" );
		}

		// The stages before the scene is finished draw inside its frame. Ambient occlusion runs early on the async compute queue
		// when the frame overlaps compute (GpuCameraStages.RenderEarlyPostProcess), which its stage then skips; else in its stage
		var frame = state.GpuFrame ??= new BorealisVulkanFrame( backend );
		var stages = state.GpuStages ??= new GpuCameraStages { Run = RunStage };
		stages.Camera = camera;
		stages.System = state.System;
		stages.Frame = frame;
		stages.View = gpuView;
		stages.PrepareScreenSpaceReflections();

		// The view's stage plan, its scene stages first: Borealis schedules them from it (GpuCameraStages.MayDrawAt)
		var plan = frame.Plan ??= new StagePlan();
		plan.ResolveScene( camera );
		stages.Plan = plan;

		// Dynamic objects its overlay layers reach wait for the output (DrawOverlays)
		BorealisVulkanCustomDraw.ForgetOverlays( state.View );

		var scenePlan = camera.StagePlan;
		camera.StagePlan = plan;
		try
		{
			using ( SceneTiming.Scope() )
			using ( new Drawing( this, state ) )
				state.System.Render( render.World, state.View, state.GpuTarget, stages, inWindow );
		}
		finally
		{
			stages.Camera = null;
			stages.Plan = null;
			camera.StagePlan = scenePlan;
		}

		frame.Adopt( state.GpuTarget, state.System.Frame.Constants, state.System.BloomObjects, state.System.DepthChain, state.System.ObjectMotion );
		frame.DrewNothing = state.System.Frame.DrawsNothing;
		frame.HdrHeadroom = destination is BorealisVulkanWindow shownIn ? shownIn.HdrHeadroom : 1;

		gpuView.LayerType = SceneLayerType.Translucent;
		if ( upscaling ) gpuView.Viewport = state.View.Viewport;

		// The view's stage plan: what draws after the scene, in order, what it reads, and what the output copy takes (the
		// tonemap, when its run is the last thing to draw in its stage: the frame keeps its HDR colour). The frame's block runs
		// its steps; a multisampled frame resolves its depth only when one of them reads it

		using var _ = PostTiming.Scope();
		var outerPlan = camera.StagePlan;
		camera.StagePlan = plan;
		try
		{
			// The stages' draws tell which of their materials use depth (MaterialDepthUse), which the next frame's plan reads
			backend.NotesDepthUse = true;
			using ( frame.Begin( gpuView, depth: false, camera.Attributes, state.System.FrameContext ) )
			{
				// Tonemapping drawn in its stage, rather than by the output copy, ends at the display's white too
				Graphics.Attributes.Set( HdrHeadroomName, frame.HdrHeadroom );

				// In the block: what draws there follows the view's switches (post processing, debug views)
				plan.ResolveFrame( new StagePlan.FrameSetup
				{
					Upscaling = upscaling,
					Exposure = exposure is not null && exposureBucket >= 0,
					FoldTonemap = uberMaterial is not null,
				}, camera );
				if ( (plan.FrameInputs & StageInputs.Depth) != 0 ) frame.BindDepth( gpuView );

				// Borealis drew nothing into the frame: post processing starts from its clear colour (not upscaled)
				camera.FrameUniform = frame.DrewNothing && !upscaling;

				// Whether a step has drawn over the frame since Borealis (the exposure count only reads it)
				var drawnOver = false;
				foreach ( ref readonly var step in plan.FrameSteps )
				{
					if ( !step.Runs ) continue;
					drawnOver |= step.Draws && step.Kind != StageStepKind.Exposure;
					switch ( step.Kind )
					{
						case StageStepKind.Stage:
							// The stages after the upscale draw at the display size, unjittered
							if ( step.Stage == Stage.BeforePostProcess ) gpuView.DisplayViewport = null;
							RunStage( camera, step.Stage );
							break;

						// Upscaled before post processing, as native's
						case StageStepKind.Upscale:
							Upscale( upscaler, frame, state.View, displayViewport );
							break;

						case StageStepKind.Exposure:
							var timed = backend.BeginTimed( "Exposure count" );
							// A frame still its clear colour everywhere is counted without drawing
							if ( camera.FrameUniform && !drawnOver ) frame.CountExposure( exposure, CopiedColor( state.System.Frame.Clear, encode: false ), exposureBucket );
							else frame.CountExposure( exposure, exposureBucket );
							backend.EndTimed( timed );
							break;
					}
				}

				gpuView.DisplayViewport = null;

				// Still the clear colour everywhere when nothing drew since: what the output copy would write is then known
				frame.Uniform = camera.FrameUniform && !DrawsOver( plan.FrameSteps ) ? (Color?)state.System.Frame.Clear : null;
			}
		}
		finally
		{
			backend.NotesDepthUse = false;
			camera.StagePlan = outerPlan;
			camera.FrameUniform = false;
		}

		frame.End();
		return frame;
	}

	/// <summary>Whether any of the frame block's <paramref name="steps"/> that run draws into the frame (the exposure count only reads it).</summary>
	static bool DrawsOver( ReadOnlySpan<StageStep> steps )
	{
		foreach ( ref readonly var step in steps )
		{
			if ( step.Runs && step.Draws && step.Kind != StageStepKind.Exposure ) return true;
		}

		return false;
	}

	// The frame's window camera's view as it will draw, for a texture camera drawn before it (LeadView)
	readonly Borealis.RenderView leadView = new();

	/// <summary>
	/// The view the frame's window camera (<see cref="SceneRenderer.Lead"/>) will draw, as <see cref="RenderInto"/> prepares it,
	/// for <paramref name="view"/>, a texture camera drawn before it in the same world, to draw the sun's cascades for. Null
	/// when there's no such camera, or its view can't be told now: a temporal upscaler jitters it. A view that turns out other
	/// than this draws its own cascades (ShadowMapper.SameView).
	/// </summary>
	Borealis.RenderView LeadView( SceneCamera camera, Borealis.RenderView view, WorldRender render )
	{
		var (lead, size) = SceneRenderer.Lead;
		if ( lead is null || lead == camera || lead.World != camera.World || view.Reflection || lead.UIOnly || lead.Ortho ) return null;
		if ( BorealisVulkanWindow.Drawing is not { } window ) return null;

		var renderSize = size ?? window.Size;
		if ( renderSize.x < 1 || renderSize.y < 1 ) return null;

		// At the upscaler's render size when it upscales the camera, as it did last frame
		var setup = lead.MainView;
		if ( !Application.IsEditor && !lead.ToolsView && views.TryGetValue( new ViewKey( lead._cameraId, setup.ViewHash ), out var states ) && states.Main?.GpuUpscaler is { } upscaler && upscaler.Active != BorealisVulkanUpscaler.Mode.Off )
		{
			if ( upscaler.IsTemporal || upscaler.DisplaySize != new Vector2Int( (int)renderSize.x, (int)renderSize.y ) ) return null;
			renderSize = upscaler.RenderSize;
		}

		FillLead( leadView, lead, setup, renderSize, render, view.SubWorlds );
		leadView.Update();
		return leadView;
	}

	/// <summary>
	/// Fill <paramref name="into"/> as the camera's view will be prepared, for a view drawn before it to draw the sun's cascades
	/// for (<see cref="Borealis.RenderView.CascadesFor"/>). A copy, since updating the view itself would lose last frame's
	/// projection, which it keeps for reprojection.
	/// </summary>
	static void FillLead( Borealis.RenderView into, SceneCamera camera, in ViewSetup setup, Vector2 size, WorldRender render, ulong subWorlds, bool fullTarget = false )
	{
		FillView( into, camera, setup, size, render, fullTarget );
		into.SubWorlds = subWorlds;
		into.HostView = camera.Attributes;
		into.HostViewHash = setup.ViewHash;
		into.HostViewInstance = 0;
		into.HostCubeFace = -1;
	}

	/// <summary>
	/// The view of <paramref name="state"/>, about to be drawn, for its planar reflection to draw the sun's cascades for. The one
	/// it takes its own from, when it's a texture camera that draws them for the window's.
	/// </summary>
	static Borealis.RenderView ReflectionLead( SceneCamera camera, CameraState state, in ViewSetup setup, Vector2 size, WorldRender render, bool fullTarget )
	{
		var view = state.View;
		if ( view.CascadesFor is { } lead ) return lead;

		var copy = state.ReflectionLead ??= new Borealis.RenderView();
		FillLead( copy, camera, setup, size, render, view.SubWorlds, fullTarget );
		copy.HostViewInstance = view.HostViewInstance;
		copy.CameraAttributes = view.CameraAttributes;
		copy.Jitter = view.Jitter;
		copy.CopyOf = view;
		copy.Update();
		return copy;
	}

	/// <summary>
	/// The frame upscaled into the display size's <paramref name="displayViewport"/>, in its block: the constants after it are
	/// the frame's at the display size with the projection unjittered.
	/// </summary>
	void Upscale( BorealisVulkanUpscaler upscaler, BorealisVulkanFrame frame, RenderView view, Rect displayViewport )
	{
		var constants = System.Runtime.InteropServices.MemoryMarshal.Read<Borealis.Gpu.ViewConstants>( frame.Constants );
		var display = upscaler.DisplaySize;
		view.FillUpscaledConstants( ref constants, displayViewport, new Vector2( display.x, display.y ) );

		// Native's frustum: a horizontal field of view; the upscalers take the vertical one
		var aspect = view.Viewport.Height > 0 ? view.Viewport.Width / view.Viewport.Height : 1.0f;
		var verticalFov = 2.0f * MathF.Atan( MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f ) / aspect );
		upscaler.Upscale( frame, gpuView, displayViewport, constants, view.ZNear, view.ZFar, verticalFov );
	}

	readonly record struct CaptureOutput( CameraState State, GpuTexture Color, GpuTexture Depth );

	/// <summary>
	/// Render a child of the frame being drawn (a command list's <c>DrawView</c>, a water body's refraction) for
	/// <see cref="RenderCapture"/>: prepared and recorded now, and submitted before the parent's sampling lists. It draws
	/// into targets of its own the engine texture's size and format, which
	/// Borealis's draws then read in place of <paramref name="target"/> (and <paramref name="depthTarget"/>), through
	/// <see cref="MirrorContent.SetCapture"/>. It takes the parent's exposure and doesn't count into it: native's camera
	/// histogram counts its child views too, which Borealis leaves out on purpose. The camera's stages aren't drawn, and one
	/// begun inside an engine block draws no custom objects, dynamic objects or command lists (the graphics context is the
	/// parent's); one begun before a block opens (<see cref="SceneObject.BeforeCallbacks"/>) does.
	/// </summary>
	bool RenderOnGpu( SceneCamera camera, in ViewSetup setup, Texture target, Texture depthTarget, float toneMapScalar, out CaptureOutput output, bool child = false, object destination = null, Borealis.RenderView cascadesFor = null )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		output = default;
		if ( !camera.World.IsValid() || target.Width < 1 || target.Height < 1 ) return false;

		var format = Source2Formats.From( target.ImageFormat );
		if ( format == TextureFormat.Unknown ) return false;
		var state = CaptureStateFor( camera, setup.ViewHash, destination ?? target, depthTarget, directCapture: true );
		var (render, _) = Prepare( camera, setup, target.Size, state, fullTarget: true );
		state.View.ToneMapScalar = toneMapScalar;
		state.View.CascadesFor = cascadesFor;
		state.System.MayFinishLater = child;

		var size = new Vector2Int( target.Width, target.Height );
		var samples = depthTarget is null ? 1 : Source2Formats.Samples( depthTarget.MultisampleType );
		var useIntermediate = !format.IsFloat();
		var renderFormat = useIntermediate ? TextureFormat.RGBA16161616F : format;
		var depthFormat = depthTarget is null ? state.System.DepthFormat : TextureFormat.D32FS8;
		if ( state.GpuTarget is not { } drawn || drawn.Size != size || drawn.Samples != samples
			|| drawn.Color.Format != renderFormat || drawn.Depth.Format != depthFormat )
		{
			state.GpuTarget?.Dispose();
			drawn = state.GpuTarget = ViewTarget.Create( size, samples, renderFormat, depthFormat, "Borealis.Vulkan capture" );
		}

		GpuTexture color;
		using ( new Drawing( this, state ) )
		{
			if ( useIntermediate )
			{
				// Blend in HDR, then resolve into the destination's non-float format. Depth stays with the intermediate.
				if ( state.GpuOutput is not { } resolved || resolved.Size != size || resolved.Format != format )
				{
					state.GpuOutput?.Dispose();
					state.GpuOutput = resolved = RenderHost.Current.Device.CreateTexture( TextureDesc.Target( size.x, size.y, format ), "Borealis.Vulkan capture color" );
				}
				color = resolved;
				state.System.Render( render.World, state.View, color, samples, null, intermediate: drawn );
			}
			else
			{
				state.System.Render( render.World, state.View, drawn, null );
				color = drawn.Resolved;
			}
		}

		state.System.AfterSubmit( makeReadable, color, makesReadable: true );
		var depth = depthTarget is not null ? drawn.Depth : null;
		if ( depth is not null ) state.System.AfterSubmit( makeReadable, depth, makesReadable: true );
		output = new CaptureOutput( state, color, depth );
		return true;
	}

	static readonly Action<Borealis.GpuTexture> makeReadable = static texture => MirrorContent.Gpu.MakeReadable( texture );

	/// <summary>
	/// A top-level view's planar reflection, as native's pipeline renders one for its views (<see cref="PlanarReflections"/>): the
	/// plane covering the most of its screen, mirrored, as a reflection view of its own, rendered before the view into targets
	/// of its own that the view's attributes name for the planes' materials, with the view's exposure. The sun shadows it with
	/// the view's own cascades, which it draws and the view then takes. Reflections and orthographic views have none.
	/// </summary>
	void RenderPlanarReflectionOnGpu( SceneCamera camera, CameraState state, in ViewSetup setup, Vector2 size, WorldRender render, bool fullTarget )
	{
		var view = state.View;
		view.ViewAttributes = null;
		if ( setup.Reflection || view.Orthographic || camera.World is null ) return;

		var eye = new Transform( view.Position, view.Rotation );
		var viewport = view.Viewport;
		var aspect = viewport.Height > 0 ? viewport.Width / viewport.Height : 1;
		var frustum = state.PlanarFrustum ??= new PlanarFrustum();
		frustum.Of( view );
		if ( !PlanarReflections.Plan( camera, eye, view.FieldOfView, aspect, view.ZNear, view.ZFar, viewport.Size, new Visibility( frustum ), out var planned ) )
			return;

		var reflection = CommandList.ReflectionView( eye, view.FieldOfView, aspect, view.ZNear, view.ZFar, planned.Plane, planned.Setup );
		var target = planned.Target;
		var lead = ReflectionLead( camera, state, setup, size, render, fullTarget );
		if ( !RenderOnGpu( camera, reflection, target.ColorTarget, target.DepthTarget, view.ToneMapScalar, out var output, cascadesFor: lead ) ) return;

		var data = ViewDataFor( output.State, target.ColorTarget );
		PlanarReflections.RecordRendered( planned );
		var parameters = state.GpuViewParameters ??= MirrorContent.Gpu.CreateParameters();
		parameters.Set( "PlanarReflectionTexture", output.Color );
		parameters.Set( "PlanarReflectionDepthTexture", output.Depth );
		parameters.Set( "PlanarReflectionProjectionToView", data.ProjectionToView );
		parameters.Set( "PlanarReflectionDepthUvScaleBias", data.DepthUvScaleBias );
		parameters.Set( "PlanarReflectionViewport", data.Viewport );
		parameters.Set( "PlanarReflectionDepthRange", data.DepthRange );
		parameters.Set( "PlanarReflectionPlane", new Vector4( planned.Plane.Normal, planned.Plane.Distance ) );
		parameters.Set( "HasPlanarReflection", true );
		view.ViewAttributes = parameters;
	}

	/// <summary>
	/// The dynamic objects the scene's overlay layers reached (gizmos, debug overlays), after post processing as native draws
	/// its overlay layers: those depth tested against the frame's depth, single-sampled for the output.
	/// </summary>
	void DrawOverlays( BorealisVulkanFrame frame, RenderView view )
	{
		if ( !BorealisVulkanCustomDraw.HasOverlays( view, out var withDepth ) ) return;

		Texture depth = null;
		if ( withDepth && frame.Multisampled )
		{
			var resolve = Gpu?.BeginTimed( "Post depth resolve" ) ?? default;
			depth = frame.ResolvedDepth();
			Gpu?.EndTimed( resolve );
		}
		else if ( withDepth ) depth = frame.Depth;

		if ( depth is not null && frame.Multisampled ) gpuView.Bind();
		var timed = Gpu?.BeginTimed( "Output overlays" ) ?? default;
		try
		{
			BorealisVulkanCustomDraw.DrawOverlays( view, gpuView, depth );
		}
		finally
		{
			Gpu?.EndTimed( timed );
		}
	}

	/// <summary>
	/// The frame's colour into the bound target's viewport (<c>copytexture.shader</c>), encoded to sRGB when
	/// <paramref name="encode"/>, mirrored as asked. When the view's <paramref name="plan"/> gave it the camera's tonemap
	/// (<see cref="StagePlan.OutputTonemap"/>) or the first run after post processing (<see cref="StagePlan.OutputRun"/>), the copy is the uber post shader's
	/// draw of those effects from the frame (<c>pp_uber</c>'s output mode), and their own passes are skipped: the tonemap's
	/// copy and draw of the HDR frame, the run's of the output.
	/// </summary>
	void CopyFrame( SceneCamera camera, BorealisVulkanFrame frame, StagePlan plan, bool encode, bool flipX, bool flipY )
	{
		var output = Output;

		// A camera that doesn't clear colour (a view model's over the world's) draws over what the cameras before it drew: its
		// frame, cleared to nothing, blended over the output by its coverage
		var over = (camera.ClearFlags & ClearFlags.Color) == 0 ? 1 : 0;
		var uberAttributes = output.UberAttributes ??= RenderAttributes.CreateManaged();
		uberAttributes.Clear();
		var dither = encode && BorealisVulkanWindow.Drawing is not null && gpuView.Target?.ColorTarget is { ImageFormat: ImageFormat.RGBA8888 };
		var ditherFrame = dither ? (int)(Application.FrameCount % 64) : -1;
		var effects = uberMaterial is null ? UberPostEffect.None : SceneCamera.OutputPostProcess( plan, uberAttributes );
		plan.OutputEffects = effects;
		if ( effects != UberPostEffect.None )
		{
			effects |= UberPostEffect.Output;
			if ( encode ) effects |= UberPostEffect.Encode;
			uberAttributes.Set( UberEffectsName, (int)effects );
			uberAttributes.Set( UberSource, frame.Color );
			uberAttributes.Set( FlipXName, flipX );
			uberAttributes.Set( FlipYName, flipY );
			uberAttributes.Set( HdrHeadroomName, frame.HdrHeadroom );
			uberAttributes.Set( OutputDitherFrameName, ditherFrame );
			uberAttributes.SetCombo( OverName, over );
			BorealisVulkanFrame.SetViewTextures( uberAttributes );
			var uberTimed = Gpu?.BeginTimed( "Output uber post" ) ?? default;
			Graphics.Blit( uberMaterial, uberAttributes );
			Gpu?.EndTimed( uberTimed );
			return;
		}

		// A frame of one colour (BorealisVulkanFrame.Uniform) copied plainly over the whole output: the output is cleared to what the
		// copy would write, the colour as the float frame stores it, encoded as the copy encodes it, undithered. Blended over what's there,
		// only an opaque one, which replaces it exactly
		if ( frame.Uniform is { } uniform && !gpuView.SrgbWrite && FillsOutput() && (over == 0 || (float)(Half)uniform.a >= 1.0f) )
		{
			var clearTimed = Gpu?.BeginTimed( "Output clear" ) ?? default;
			Graphics.Clear( CopiedColor( uniform, encode ), true, false, false );
			Gpu?.EndTimed( clearTimed );
			return;
		}

		var copyAttributes = output.CopyAttributes ??= RenderAttributes.CreateManaged();
		copyAttributes.Set( CopySource, frame.Color );
		copyAttributes.Set( FlipXName, flipX );
		copyAttributes.Set( FlipYName, flipY );
		copyAttributes.Set( OutputDitherFrameName, ditherFrame );
		copyAttributes.SetCombo( SrgbTransfer, encode ? 1 : 0 );
		copyAttributes.SetCombo( OverName, over );
		var timed = Gpu?.BeginTimed( "Output copy" ) ?? default;
		Graphics.Blit( copyMaterial, copyAttributes );
		Gpu?.EndTimed( timed );
	}

	/// <summary>
	/// Whether the view's viewport covers all of its output target, which a clear of the target covers: from its corner, at
	/// least its size (a scaled widget's is a fraction of a pixel over, which its draws are clipped to).
	/// </summary>
	bool FillsOutput()
	{
		if ( gpuView.Target?.ColorTarget is not { } output ) return false;
		var viewport = gpuView.Viewport;
		return viewport.Left <= 0 && viewport.Top <= 0 && viewport.Right >= output.Width && viewport.Bottom >= output.Height;
	}

	/// <summary>
	/// What <c>copytexture.shader</c> writes for a frame texel of <paramref name="color"/>: the colour as the frame's half float
	/// stores it, sRGB-encoded with alpha 1 when <paramref name="encode"/> (<c>SrgbLinearToGamma</c>), else as it is.
	/// </summary>
	internal static Color CopiedColor( Color color, bool encode )
	{
		static float Stored( float value ) => (float)(Half)value;
		static float Encoded( float c ) => c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow( c, 1.0f / 2.4f ) - 0.055f;

		var r = Stored( color.r );
		var g = Stored( color.g );
		var b = Stored( color.b );
		return encode ? new Color( Encoded( r ), Encoded( g ), Encoded( b ), 1.0f ) : new Color( r, g, b, Stored( color.a ) );
	}

	/// <summary>A camera's stage, in the block being recorded. One that throws is logged once, and the frame goes on.</summary>
	void RunStage( SceneCamera camera, Stage stage )
	{
		var timed = Gpu?.BeginTimed( StageScopeName( stage ) ) ?? default;
		try
		{
			((IManagedCamera)camera).OnRenderStage( stage );
		}
		catch ( Exception e )
		{
			if ( Output.StageFailures.Add( (camera._cameraId, stage) ) ) Log.Warning( e, $"Borealis.Vulkan: {camera.Name}'s {stage} stage: {e.Message}" );
		}
		finally
		{
			Gpu?.EndTimed( timed );
		}
	}

	/// <summary>A stage's pass timer scope (<see cref="BorealisVulkanRenderBackend.BeginTimed"/>): named once, not per frame.</summary>
	static string StageScopeName( Stage stage ) => stage switch
	{
		Stage.AfterDepthPrepass => "Stage AfterDepthPrepass",
		Stage.AfterOpaque => "Stage AfterOpaque",
		Stage.AfterSkybox => "Stage AfterSkybox",
		Stage.AfterTransparent => "Stage AfterTransparent",
		Stage.AfterViewmodel => "Stage AfterViewmodel",
		Stage.EarlyUI => "Stage EarlyUI",
		Stage.BeforePostProcess => "Stage BeforePostProcess",
		Stage.Tonemapping => "Stage Tonemapping",
		Stage.AfterPostProcess => "Stage AfterPostProcess",
		Stage.UI => "Stage UI",
		Stage.AfterUI => "Stage AfterUI",
		_ => "Stage",
	};
}
