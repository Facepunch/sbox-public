using System.Diagnostics;
using System.Linq;

namespace Borealis;

/// <summary>
/// Renders a world through Collect, Prepare, Setup and Draw phases.
/// Owns persistent features and GPU resources; <see cref="RenderFrame"/> holds per-frame state.
/// Layers are ordered in <c>RenderSystem.Layers.cs</c> and recorded by <see cref="FrameRecorder"/>.
/// </summary>
public sealed partial class RenderSystem : IDisposable
{
	static readonly StringToken TransformBufferName = new( "g_TransformBuffer" );

	readonly List<RenderFeature> features = new();
	readonly GpuContext context;
	readonly TransformBuffer transforms = new();
	readonly ViewEnvironment environment = new();
	readonly LightBinnerFeature lightBinner = new();
	readonly MeshRenderFeature meshes = new();
	readonly AggregateRenderFeature aggregates = new();
	readonly ViewPass mainPass = new();
	readonly RenderFrame frame;
	readonly ShadowSystem shadows;
	readonly VolumetricFog fog = new();

	internal readonly OcclusionCuller Occlusion = new();
	internal readonly OcclusionHistory OcclusionHistory = new();

	/// <summary>
	/// Host captured at construction for settings, frame counts and diagnostics.
	/// </summary>
	internal RenderHost Host { get; }

	/// <summary>
	/// Device captured at construction for resource creation and frame submission.
	/// </summary>
	internal GpuDevice Device { get; }

	/// <summary>
	/// Textures this system's renders borrow, given back when each is submitted.
	/// </summary>
	internal TransientTextures Transients { get; } = new();

	internal bool OcclusionActive { get; private set; }

	/// <summary>
	/// Persistent camera fog and history.
	/// </summary>
	internal VolumetricFog Fog => fog;

	/// <summary>
	/// Enable the depth prepass to reduce forward overdraw. Defaults to true.
	/// </summary>
	public bool DepthPrepass { get; set; } = true;

	/// <summary>
	/// Enable worker recording. When disabled, record all segments on the main thread into one context.
	/// </summary>
	public bool ParallelRecording { get; set; } = ParallelRecordingDefault;

	/// <summary>
	/// Reuse resident draw lists for static meshes and aggregates. Infrequent views such as cube captures can disable this cache.
	/// </summary>
	internal bool KeepsResidentLists
	{
		get => aggregates.KeepsLists;
		set
		{
			aggregates.KeepsLists = value;
			if ( skybox is not null ) skybox.KeepsResidentLists = value;
		}
	}

	/// <summary>
	/// Default parallel-recording setting for new render systems.
	/// </summary>
	public static bool ParallelRecordingDefault { get; set; } = true;

	/// <summary>
	/// Lazily created recorder shared with the 3D skybox.
	/// </summary>
	FrameRecorder recorder;

	/// <summary>
	/// Enable sun and local-light shadow maps. Defaults to true.
	/// </summary>
	public bool Shadows { get; set; } = true;

	/// <summary>
	/// Draw the world's 2D sky. Defaults to true, matching <c>r_drawskybox</c>.
	/// </summary>
	public bool DrawSky { get; set; } = true;

	/// <summary>
	/// This frame's shadow views and shadow constants.
	/// </summary>
	internal ShadowSystem ShadowMaps => shadows;

	/// <summary>
	/// Fog and effects that sample sun shadows away from depth surfaces require casters outside the receiver mask.
	/// </summary>
	internal bool ReadsSunShadowsOffSurfaces => fog.ReadsSunShadows || shadows.ReceiverMasks is { EffectsReadSunShadows: true };

	/// <summary>Mark receivers missing from the main-view depth prepass.</summary>
	internal void MarkNonDepthReceivers( Shadows.ShadowReceiverMasks masks )
	{
		foreach ( var (center, extents) in meshes.NonDepthReceivers( mainPass ) ) masks.MarkBox( center, extents );
	}

	/// <summary>
	/// Last collected and prepared main-view pass.
	/// </summary>
	internal ViewPass MainPass => mainPass;

	/// <summary>
	/// Prepared frame transforms.
	/// </summary>
	internal TransformBuffer Transforms => transforms;

	/// <summary>
	/// Statistics from the last render.
	/// </summary>
	public RenderStats Stats { get; private set; }

	// Renders begun by any system, on any thread
	static long renders;

	/// <summary>
	/// Process-wide render sequence used to refresh per-render state once per object.
	/// </summary>
	internal long RenderNumber { get; private set; }

	internal void BeginRenderNumber() => RenderNumber = System.Threading.Interlocked.Increment( ref renders );

	/// <summary>
	/// Skybox preparation inherits the parent view's frame count because a worker can see a newer host frame.
	/// </summary>
	internal ulong HostFrame => skyboxFrame != 0 ? skyboxFrame : Host.FrameCount;

	/// <summary>
	/// Initialize shared shaders on the main thread before drawing so they are available from the first frame.
	/// </summary>
	public static void WarmUp()
	{
		SharedPasses.WarmUp();
		Borealis.Shadows.ContactShadows.WarmUp();
		OutputFlipLayer.WarmUp();
		Borealis.Shadows.ShadowSystem.WarmUp();
	}

	/// <summary>
	/// Create standard features and validate GPU struct layouts against native sizes.
	/// </summary>
	public RenderSystem() : this( RenderHost.Current )
	{
	}

	/// <summary>
	/// A render system of <paramref name="host"/>'s, on its device.
	/// </summary>
	internal RenderSystem( RenderHost host )
	{
		ArgumentNullException.ThrowIfNull( host );
		Host = host;
		Device = Host.Device;
		context = Device.CreateContext();
		ViewConstants.ValidateLayout();
		LightBinnerFeature.GpuLight.ValidateLayout();
		LightBinnerFeature.GpuEnvMap.ValidateLayout();
		LightBinnerFeature.GpuDecal.ValidateLayout();
		AggregateObject.FragmentDraw.ValidateLayout();
		shadows = new ShadowSystem( this );
		frame = new RenderFrame( this );

		// Lights first - they're binned before anything draws
		AddFeature( lightBinner );
		AddFeature( meshes );
		AddFeature( aggregates );

		// Opaque custom objects after the meshes and aggregates, as native draws the world before dynamic objects
		AddFeature( new LateCustomFeature( meshes ) );

		// Static mesh draws join the aggregates' GPU-driven call, after the mesh feature prepares each view
		aggregates.Meshes = meshes;
		meshes.Aggregates = aggregates;
	}

	/// <summary>
	/// The feature of a given type, or null.
	/// </summary>
	internal T GetFeature<T>() where T : RenderFeature => features.OfType<T>().FirstOrDefault();

	/// <summary>
	/// Append a feature. Earlier features take priority for accepted object types.
	/// </summary>
	internal void AddFeature( RenderFeature feature )
	{
		ArgumentNullException.ThrowIfNull( feature );

		feature.Index = features.Count;
		feature.Renderer = this;
		features.Add( feature );
	}

	/// <summary>
	/// Reserve reverse-Z depth 0–0.02 for the skybox (<c>CRenderingPipelineStandard::GetAdjustedViewport</c>).
	/// </summary>
	internal const float MainWorldMinZ = 0.02f;

	/// <summary>
	/// Reverse-Z depth gains a stencil when a pass needs one or the device cannot report material stencil use.
	/// Once enabled, the stencil persists across frames.
	/// </summary>
	internal TextureFormat DepthFormat => stencil || StencilAlways || Device is not { KnowsStencilUse: true } ? TextureFormat.D32FS8 : TextureFormat.D32;

	/// <summary>Force stencil on every view with <c>-depth-stencil</c>.</summary>
	internal static readonly bool StencilAlways = Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-depth-stencil", StringComparison.OrdinalIgnoreCase ) );

	// Something this system drew needed a stencil: its views' depth keeps one from then on
	bool stencil;

	/// <summary>
	/// Add stencil before recording if this frame or its skybox needs it. Caller-owned depth textures retain their format.
	/// </summary>
	void GiveStencil( RenderFrame skyFrame )
	{
		if ( Device is not { KnowsStencilUse: true } ) return;
		if ( !stencil && (overlayPrepass?.IsNeeded( frame ) == true || meshes.WantsStencil( mainPass ) || frame.Stages is { NeedsStencil: true } || (skyFrame is not null && skybox.meshes.WantsStencil( skyFrame.MainPass ))) ) stencil = true;
		if ( !stencil || frame.Output.Target is not { } target || target.Depth?.Format.HasStencil() != false ) return;

		// A flipped view draws with the view's depth through a target of its own
		if ( target == flipTarget && flipSource is { } source )
		{
			if ( !source.GiveStencil() ) return;
			flipTarget = new ViewTarget( flipTarget.Color, source.Depth, flipResolved );
			frame.Output = frame.Output with { Target = flipTarget };
			if ( skyFrame is not null ) skyFrame.Output = frame.Output;
			return;
		}

		target.GiveStencil();
	}

	/// <summary>
	/// Blend in an HDR intermediate, then copy to the texture for final stages (<c>CCameraRenderer::RenderToLayer</c>).
	/// </summary>
	internal void Render( RenderWorld world, RenderView view, GpuTexture output, int samples, IRenderStages stages, ViewTarget intermediate = null )
	{
		ArgumentNullException.ThrowIfNull( output );
		using var rendering = RenderHost.Rendering( Host );
		if ( unfinished.World is not null ) Finish();

		var size = new Vector2Int( output.Width, output.Height );
		if ( intermediate is null && (textureTarget is null || textureTarget.Size != size || textureTarget.Samples != samples) )
		{
			textureTarget?.Dispose();
			textureTarget = ViewTarget.Create( size, samples, TextureFormat.RGBA16161616F, DepthFormat, "Borealis output" );
		}

		// Final stages use MSAA scratch, resolved after all drawing.
		GpuTexture scratch = null;
		if ( samples > 1 )
		{
			if ( textureScratch is null || textureScratch.Size != size || textureScratch.Format != output.Format || textureScratch.Samples != samples )
			{
				textureScratch?.Dispose();
				textureScratch = Device.CreateTexture( TextureDesc.Target( size.x, size.y, output.Format, samples ), "Borealis output scratch" );
			}

			scratch = textureScratch;
		}

		// A flipped view draws into a texture of its own, then into the output mirrored
		var flipped = view.FlipX || view.FlipY;
		var drawn = flipped ? FlipColor( size, output.Format, 1 ) : output;
		Render( world, view, RenderOutput.ForTexture( intermediate ?? textureTarget, drawn, scratch ) with { FlipInto = flipped ? output : null, FlipX = view.FlipX, FlipY = view.FlipY }, stages );
	}

	ViewTarget textureTarget;
	GpuTexture textureScratch;

	// What a flipped view draws into before it's mirrored into its output (RenderOutput.FlipInto)
	GpuTexture flipColor, flipResolved;
	ViewTarget flipTarget, flipSource;

	/// <summary>
	/// The colour a flipped view draws into, made again when the size, format or sample count changes.
	/// </summary>
	GpuTexture FlipColor( Vector2Int size, TextureFormat format, int samples )
	{
		if ( flipColor is { } existing && existing.Size == size && existing.Format == format && existing.Samples == samples ) return existing;

		// The device retains resources used by in-flight frames.
		flipColor?.Dispose();
		flipResolved?.Dispose();
		flipResolved = null;
		flipTarget = null;

		var device = Device;
		// Multisampled HDR colour is sampled by its weighted resolve, which writes the resolved colour by compute (GpuContext.Resolve)
		var weighted = samples > 1 && format.IsHdrColor();
		flipColor = device.CreateTexture( TextureDesc.Target( size.x, size.y, format, samples ) with { SampledMultisampled = weighted }, "Borealis flipped output" );
		if ( samples > 1 ) flipResolved = device.CreateTexture( TextureDesc.Target( size.x, size.y, format ) with { Storage = weighted }, "Borealis flipped output resolved" );
		return flipColor;
	}

	/// <summary>
	/// A flipped view of a target: colour of its own in the target's format, with the target's depth, which stays as drawn.
	/// </summary>
	RenderOutput FlippedOutput( ViewTarget target, RenderView view )
	{
		var color = FlipColor( target.Size, target.Color.Format, target.Samples );
		if ( flipTarget is null || flipTarget.Depth != target.Depth ) flipTarget = new ViewTarget( color, target.Depth, flipResolved );
		flipSource = target;
		return RenderOutput.ForTarget( flipTarget ) with { FlipInto = target.Resolved, FlipX = view.FlipX, FlipY = view.FlipY };
	}

	/// <summary>
	/// Render and submit to a target. The viewport uses target pixels; MSAA resolves into <see cref="ViewTarget.Resolved"/>.
	/// </summary>
	public void Render( RenderWorld world, RenderView view, ViewTarget target )
		=> Render( world, view, target, stages: null );

	/// <summary>
	/// Render into a target, drawing <paramref name="stages"/> at native's stage points. A frame shown in a window
	/// (<paramref name="window"/>) gives the host its plan and debug views' report (<see cref="RenderOutput.Window"/>).
	/// </summary>
	internal void Render( RenderWorld world, RenderView view, ViewTarget target, IRenderStages stages, bool window = false )
	{
		ArgumentNullException.ThrowIfNull( target );
		if ( target.Color is null ) throw new ObjectDisposedException( nameof( ViewTarget ) );

		ArgumentNullException.ThrowIfNull( view );
		using var rendering = RenderHost.Rendering( Host );
		if ( unfinished.World is not null ) Finish();

		var output = !window && (view.FlipX || view.FlipY) ? FlippedOutput( target, view ) : RenderOutput.ForTarget( target );
		Render( world, view, output with { Window = window }, stages );
	}

	void Render( RenderWorld world, RenderView view, in RenderOutput output, IRenderStages stages = null )
	{
		ArgumentNullException.ThrowIfNull( world );

		// Not while another render of the world is under way (a child view's): its frame reads them
		if ( world.Rendering == 0 ) world.RefreshDrawnVolumes();
		world.Rendering++;
		var left = false;
		try
		{
			left = Record( world, view, output, stages );
		}
		finally
		{
			// A render left to finish keeps its world rendering until it's finished
			if ( !left ) world.Rendering--;
		}
	}

	/// <summary>The system whose frame this thread is recording: a view rendered meanwhile is its child.</summary>
	[ThreadStatic] static RenderSystem recordingHere;

	/// <summary>
	/// Submit the parent's shadow maps before the child draws, or promise them for a deferred child.
	/// Reflections use their own cascades, and children draw their own maps when early submission is unavailable.
	/// </summary>
	void SubmitShadowsFor( RenderView child, bool childLeftUnfinished )
	{
		if ( child.Reflection || frame.View is null ) return;

		// Maps this frame didn't draw are on the GPU already
		var last = recorder.LastSegmentOf<ShadowsReadyLayer>( frame );
		if ( shadows.Drawn.Length == 0 || (childLeftUnfinished ? recorder.PromiseThrough( last ) : recorder.SubmitThrough( last )) ) shadows.Submitted();
	}

	/// <summary>
	/// Record the frame. Returns true if submission is deferred.
	/// </summary>
	bool Record( RenderWorld world, RenderView view, in RenderOutput output, IRenderStages stages )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		ArgumentNullException.ThrowIfNull( world );
		ArgumentNullException.ThrowIfNull( view );

		var stats = new RenderStats { Objects = world.Count };
		BeginRenderNumber();

		// A child view of a frame this thread is recording: the parent's shadow maps go to the GPU first, so it uses them
		if ( recordingHere is { } parent && parent != this )
		{
			using ( Zones.ShadowsFirst.Start() ) parent.SubmitShadowsFor( view, LeavesUnfinished( output ) );
		}

		view.Update();
		frame.Begin( world, view, output, stages );
		BloomObjects = null;
		DepthChain = null;
		ObjectMotion = null;
		transforms.TracksSkins = view.ObjectMotion;

		var allocStart = GC.GetAllocatedBytesForCurrentThread();
		var start = Stopwatch.GetTimestamp();

		// Prepare joins the skybox worker before using its frame.
		using var skyboxHeld = new SkyboxHeld( this );
		BeginSkybox( world, view );
		using ( Zones.Collect.Start() ) Collect( world, view, ref stats );
		var collected = Stopwatch.GetTimestamp();
		var allocCollected = GC.GetAllocatedBytesForCurrentThread();

		// Release selected shadow maps if planning fails before setup assumes ownership.
		var setUp = false;
		using var shadowsHeld = new ShadowsHeld( shadows, ref setUp );
		using ( Zones.Prepare.Start() ) Prepare( world, view );

		stats.Lights = lightBinner.Count;
		if ( frame.DebugViews != DebugViews.None ) DescribeCulling( world, view, stats );

		var prepared = Stopwatch.GetTimestamp();
		var allocPrepared = GC.GetAllocatedBytesForCurrentThread();

		lap = prepared;

		fog.BeginFrame( view.VolumetricFog ?? world.Lighting.VolumetricFog, world.FogVolumes.Count > 0 && !view.Reflection, frame.Settings.VolumetricFog, frame.Settings.VolumetricFogSize );

		// Acquire the mask before setup writes its index to sun constants.
		_ = Layers;
		frame.ContactShadowMask = contactShadows?.MaskFor( frame );
		frame.Normals = reflections?.NormalsFor( frame );

		// The 3D skybox draws its opaque pass with the same target, so with the world's pipelines (its draws write nothing
		// there: sbox/forward_normals.slangh): a skybox without it made a second pipeline of everything it shares with the world
		if ( frame.Skybox is { } sky ) sky.Normals = frame.Normals;
		if ( frame.Output.FlipInto is not null || frame.Output.Scratch is not null ) OutputFlipLayer.WarmUp();

		// Plan first: serial recording shares the frame context with skybox setup.
		var skyFrame = frame.Skybox;
		GiveStencil( skyFrame );
		recorder ??= new FrameRecorder( Host );
		var host = Host;
		var planStart = GraphMeasure.Now();
		var planAlloc = GraphMeasure.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
		using ( Zones.Plan.Start() ) recorder.Plan( frame, ParallelRecording, frame.Settings.AsyncCompute );
		if ( GraphMeasure.Enabled )
		{
			var planTicks = GraphMeasure.Now() - planStart;
			GraphMeasure.AddPlan( planTicks, GC.GetAllocatedBytesForCurrentThread() - planAlloc, recorder.SegmentCount, recorder.PlanChanged() );
			recorder.MeasureRender = GraphMeasure.BeginRender();
		}

		var plan = host.WantsFramePlan && output.Window ? recorder.Snapshot( view.Name ) : null;
		recorder.Measuring = plan is not null;
		if ( plan is not null )
		{
			plan.StartTicks = start;
			plan.MainThread = Environment.CurrentManagedThreadId;
		}

		// Clear attributes the camera stopped supplying before merging this frame's values.
		context.Attributes?.Clear();
		context.Begin();
		setUp = true;
		var started = false;
		try
		{
			// Skinning can be recorded on a worker only when the frame's draws aren't on the setup context it must precede
			meshes.SkinOnWorker = recorder.Parallel;
			if ( skybox is not null ) skybox.meshes.SkinOnWorker = recorder.Parallel;

			using ( Zones.Setup.Start() ) Setup( frame );

			if ( (frame.DebugViews & DebugViews.ShadowMaps) != 0 ) shadows.Describe( DebugReport, view.Viewport );

			// Submit skybox setup after main setup, before draws.
			if ( skyFrame is not null )
			{
				skybox.context.Attributes?.Clear();
				skybox.context.Begin( recorder.SeparateContexts ? null : context );
				skybox.Setup( skyFrame );
			}
			stats.SetupMs = Lap();

			// Frame attributes are read-only during recording. A child view rendered meanwhile (a draw's callback) may leave
			// its workers recording until this one's done.
			using ( Zones.Record.Start() )
			{
				var outer = recordingHere;
				recordingHere = this;
				try
				{
					recorder.BeginRecording();
				}
				finally
				{
					recordingHere = outer;
				}
			}

			started = true;
		}
		finally
		{
			if ( !started ) Abandon( skyFrame );
		}

		unfinished = new Unfinished { World = world, View = view, Stats = stats, Start = start, Collected = collected, Prepared = prepared, AllocStart = allocStart, AllocCollected = allocCollected, AllocPrepared = allocPrepared, Plan = plan, SkyFrame = skyFrame, Window = output.Window };
		if ( LeavesUnfinished( output ) )
		{
			if ( recordingHere is { } recording )
			{
				unfinished.Parent = recording;
				(recording.deferredChildren ??= new()).Add( this );
			}
			else
			{
				unfinished.Alone = true;
			}

			return true;
		}

		Finish();
		return false;
	}

	/// <summary>
	/// Join recording workers and submit child views before submitting this frame.
	/// </summary>
	void Finish()
	{
		using var rendering = RenderHost.Rendering( Host );
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		var (world, view, stats, start, collected, prepared, skyFrame, plan) = (unfinished.World, unfinished.View, unfinished.Stats, unfinished.Start, unfinished.Collected, unfinished.Prepared, unfinished.SkyFrame, unfinished.Plan);
		var (allocStart, allocCollected, allocPrepared, window) = (unfinished.AllocStart, unfinished.AllocCollected, unfinished.AllocPrepared, unfinished.Window);
		var parent = unfinished.Parent;
		var alone = unfinished.Alone;
		unfinished = default;
		if ( parent is not null )
		{
			parent.deferredChildren.Remove( this );
			world.Rendering--;
		}
		else if ( alone )
		{
			world.Rendering--;
		}

		var host = Host;
		var submitted = false;
		try
		{
			using ( Zones.Record.Start() ) recorder.EndRecording( ref stats );
			FinishChildren();
			if ( plan is not null ) recorder.FillTimes( plan );
			RenderStats.AddCounts( ref stats, frame.Recorded );
			aggregates.AddCulledCounts( ref stats );
			if ( skyFrame is not null )
			{
				var skyStats = skybox.Stats;
				RenderStats.AddCounts( ref skyStats, skyFrame.Recorded );
				skybox.aggregates.AddCulledCounts( ref skyStats );
				skybox.Stats = skyStats;
				RenderStats.AddCounts( ref stats, skyStats );
			}
			Lap();

			using var _ = Zones.Submit.Start();
			var handedOver = Stopwatch.GetTimestamp();

			var tag = window ? host.Submitting( handedOver, view ) : 0;
			if ( plan is not null ) { plan.SubmitTicks = handedOver; plan.SubmitTag = tag; plan.View = view; }

			// After the shadow maps the parent promised this child (SubmitShadowsFor), if it's still recording
			parent?.recorder.SubmitPromised( wait: true );
			recorder.Submit();
			submitted = true;
			shadows.Submitted();
			skybox?.shadows.Submitted();
			shadows.PublishReports();
			skybox?.shadows.PublishReports();

			// A skybox whose frame wasn't planned drew nothing with its setup work
			skybox?.EndSetupWork( true );
		}
		finally
		{
			if ( !submitted ) Abandon( skyFrame );
			else EndFrame( skyFrame );
		}
		stats.SubmitMs = Lap();


		var drawn = Stopwatch.GetTimestamp();
		var allocDrawn = GC.GetAllocatedBytesForCurrentThread();

		stats.CollectAllocBytes = allocCollected - allocStart;
		stats.PrepareAllocBytes = allocPrepared - allocCollected;
		stats.DrawAllocBytes = allocDrawn - allocPrepared;

		stats.CollectMs = Stopwatch.GetElapsedTime( start, collected ).TotalMilliseconds;
		stats.PrepareMs = Stopwatch.GetElapsedTime( collected, prepared ).TotalMilliseconds;
		stats.DrawMs = Stopwatch.GetElapsedTime( prepared, drawn ).TotalMilliseconds;
		if ( OcclusionActive )
			stats.ObjectsOcclusionCulled = Occlusion.Culled;
		// After setup made this frame's shadow textures
		stats.ShadowResidentBytes = shadows.ResidentBytes;
		Stats = stats;

		if ( plan is not null )
		{
			plan.CollectMs = stats.CollectMs;
			plan.PrepareMs = stats.PrepareMs;
			plan.SetupMs = stats.SetupMs;
			plan.RecordMs = stats.RecordMs;
			plan.RecordWaitMs = stats.RecordWaitMs;
			plan.SubmitMs = stats.SubmitMs;
			plan.WorkerMs = stats.WorkerRecordMs;
			host.PublishFramePlan( plan );
		}

		host.Rendered( stats );

		// The overlay may still be reading the previous report on the main thread.
		if ( frame.DebugViews != DebugViews.None && window )
		{
			var published = new DebugViewReport();
			DebugReport.CopyTo( published );
			host.PublishDebugViews( published );
		}

		RunAfterSubmit();
	}

	/// <summary>
	/// The shadow maps a frame's Prepare chose, given back (<see cref="ShadowSystem.Abandon"/>) when it ends before the
	/// frame's setup took them over.
	/// </summary>
	readonly ref struct ShadowsHeld
	{
		readonly ShadowSystem shadows;
		readonly ref bool setUp;

		public ShadowsHeld( ShadowSystem shadows, ref bool setUp )
		{
			this.shadows = shadows;
			this.setUp = ref setUp;
		}

		public void Dispose()
		{
			if ( !setUp ) shadows.Abandon();
		}
	}

	/// <summary>A frame that failed: what it recorded is dropped, child views rendered meanwhile are finished.</summary>
	void Abandon( RenderFrame skyFrame )
	{
		try
		{
			FinishChildren();
		}
		finally
		{
			EndSetupWork( false );
			skybox?.EndSetupWork( false );
			recorder.End();
			context.End();
			transforms.Abandon();
			skybox?.transforms.Abandon();

			// The cache mustn't claim maps that were never drawn
			shadows.Abandon();
			EndFrame( skyFrame );
			ClearAfterSubmit();
		}
	}

	void EndFrame( RenderFrame skyFrame )
	{
		recorder.Clear();
		frame.End();
		skyFrame?.End();
		Transients.EndRender();
		skybox?.Transients.EndRender();
		ReleaseSkyboxWorld();
		Device.EndSubmitting();
	}

	/// <summary>
	/// What the debug views found this frame, for <see cref="RenderHost.PublishDebugViews"/>.
	/// </summary>
	internal DebugViewReport DebugReport { get; } = new();


	/// <summary>
	/// Start this frame's debug report with the main view's culling, and the LODs its meshes drew at.
	/// </summary>
	void DescribeCulling( RenderWorld world, RenderView view, in RenderStats stats )
	{
		var report = DebugReport;
		report.Clear();
		report.Views = frame.DebugViews;
		report.ViewName = view.Name;
		report.Viewport = view.Viewport;
		report.Frame = HostFrame;
		report.Objects = world.Count;
		report.Visible = stats.ObjectsVisible;
		report.Culled[(int)CullReason.Frustum] = stats.ObjectsFrustumCulled;
		report.Culled[(int)CullReason.Size] = stats.ObjectsSizeCulled;
		report.Culled[(int)CullReason.Tags] = stats.ObjectsTagCulled;
		report.OcclusionCulling = OcclusionActive;
		report.Occluded = OcclusionActive ? Occlusion.Culled : 0;
		report.HiZ = HiZCulls;
		(report.HiZCandidates, report.HiZOccluded, report.HiZOccludedIndices) = HiZCulls && RenderHost.Current?.Device is { } hizDevice ? hizDevice.HiZOccluded : default;

		var reasons = mainPass.CullReasons;
		var objects = world.Objects;
		foreach ( var index in mainPass.Visible( meshes ) )
		{
			if ( objects[index] is not MeshObject { Mesh: { } mesh } ) continue;
			if ( reasons is not null && reasons[index] != 0 ) continue;

			if ( mesh.LodCount > 1 ) report.Lods[Math.Min( meshes.LodOf( index ), DebugViewReport.MaxLods - 1 )]++;
			else report.SingleLod++;
		}
	}

	/// <summary>
	/// Set constants and resources, then upload and dispatch before any render pass.
	/// Skybox ambient and fog come from <see cref="RenderFrame.Space"/>.
	/// </summary>
	void Setup( RenderFrame frame )
	{
		var world = frame.World;
		var view = frame.View;

		// All classifiers have joined. Publish probe indices before recording any draw in this view.
		foreach ( var volume in world.DrawnLightProbeVolumes ) volume.UploadRequested();

		// Camera attributes precede pipeline overrides.
		view.CameraAttributes?.MergeTo( context.Attributes );
		view.ViewAttributes?.MergeTo( context.Attributes );
		frame.SetViewConstants( context );

		// Create shadow maps before writing their indices into sun constants.
		shadows.Setup( context, frame.ContactShadowMask );
		// Native uses no high-precision lighting offset for skyboxes.
		environment.Apply( context, world.Lighting, lightBinner, shadows.Directional, frame.Space, isSkybox ? default : view.Position, isSkybox ? null : fog, view );

		// Per-view debug mode (ToolsVis.hlsl, SetupShadingMode): the shaders' modes, not the engine's tools passes
		context.Attributes.Set( ToolsVisModeName, ToolsViews.ShaderMode( view ) );

		// Over the camera's attributes, as CameraRenderer.Configure sets it
		context.Attributes.Set( LightModulatorsDisabledName, !view.LightModulators );

		// No normals G-buffer: Normals::Sample rebuilds normals from depth and Roughness::Sample answers 1, for every view,
		// since the frame's attributes outlive the frame
		context.Attributes.Set( NormalsTextureIndexName, -1 );

		// A reflection's, over the camera's (CameraRenderer.Configure): nothing in it reads prepass normals
		if ( view.Reflection )
		{
			context.Attributes.Set( IsReflectionName, true );
			context.Attributes.Set( ReflectionShadowsName, view.ReflectionShadows );
			context.Attributes.Set( NeedsDepthNormalsName, false );
		}

		// Glass reads the native 3D skybox pipeline's combo (Skybox3DPipeline).
		if ( isSkybox ) context.Attributes.SetCombo( SkyboxCombo, 1 );

		for ( int i = 0; i < features.Count; i++ )
			features[i].BeforeUpload( context, transforms );

		var scope = context.BeginGpuScope( "Setup" );
		transforms.Upload( context );
		context.Attributes.Set( TransformBufferName, transforms.Current );
		context.InstanceIds = transforms.InstanceIds;
		context.Transforms = transforms;
		context.Occlusion = null;
		if ( OcclusionActive )
		{
			Occlusion.Upload( context, transforms.InstanceCount );
			context.Occlusion = Occlusion;
		}

		for ( int i = 0; i < features.Count; i++ )
		{
			// An oblique projection's near plane leans with its clip plane, and light clusters' rays meet it behind the camera,
			// or nowhere where they run along it: bin lights with the view's near plane square to it
			var square = features[i] == lightBinner && view.Projection is not null;
			if ( square ) frame.UseSquareConstants( context );
			features[i].Setup( context, mainPass );
			if ( square ) frame.UseFrameConstants( context );
		}

		// What this frame of the view reads of its prepass's ids, before anything of the frame begins the view (resident culling)
		context.ReadIds( mainPass, DepthPrepassLayer.ReadsOf( frame ) );

		// Both worlds have prepared. Resident culling uses the device's tables, not the skybox's view bindings.
		if ( !isSkybox )
		{
			using var zone = Zones.ResidentCull.Start();
			aggregates.CullResident( context, frame.Skybox is not null ? skybox.aggregates : null );
		}

		// The light binner writes the view's set before its culling reads it; a frame without one writes it here
		context.WriteViewSet();
		context.EndGpuScope( scope );

		for ( int i = 0; i < features.Count; i++ )
			features[i].BeginSetupWork();
	}

	/// <summary>
	/// Finish the features' setup work on workers: submit it right after this system's setup context, or discard it.
	/// </summary>
	internal void EndSetupWork( bool submit )
	{
		for ( int i = 0; i < features.Count; i++ )
			features[i].EndSetupWork( submit );
	}

	long lap;
	static readonly StringToken ToolsVisModeName = new( "ToolsVisMode" );
	static readonly StringToken LightModulatorsDisabledName = new( "LightModulatorsDisabled" );
	static readonly StringToken IsReflectionName = new( "IsReflection" );
	static readonly StringToken ReflectionShadowsName = new( "ReflectionShadows" );
	static readonly StringToken NeedsDepthNormalsName = new( "NeedsDepthNormals" );
	static readonly StringToken NormalsTextureIndexName = new( "NormalsTextureIndex" );

	/// <summary>
	/// Current or last rendered frame.
	/// </summary>
	internal RenderFrame Frame => frame;

	/// <summary>The normals and roughness target the frame's opaque pass writes while it traces reflections, for tests.</summary>
	internal GpuTexture ReflectionNormals => reflections?.Kept;

	/// <summary>
	/// Whether the opaque pass draws with a normals and roughness target while screen-space reflections are on
	/// (<see cref="ScreenSpaceReflectionsLayer.Enabled"/>) even with none to trace, as a view that traces them does: a cube
	/// capture's faces, whose draws then make the pipelines the view's do instead of ones without the target. Nothing reads
	/// what they write.
	/// </summary>
	internal bool DrawsNormalsTarget { get; set; }

	/// <summary>
	/// Setup context and parent attributes for recording segments.
	/// </summary>
	internal GpuContext FrameContext => context;

	/// <summary>
	/// The quarter-resolution bloom objects the last frame drew (<c>QuarterResEffectsBloomInputTexture</c>), or null when it drew
	/// none: what a camera's bloom effect after the frame adds. Valid until this system renders again.
	/// </summary>
	internal GpuTexture BloomObjects { get; set; }

	/// <summary>
	/// The depth chain the last frame built after its depth prepass (<see cref="DepthChainLayer"/>: min and max of its depth,
	/// mipped, which <c>Depth::Get</c> reads), readable, or null when it built none. Valid until this system renders again.
	/// </summary>
	internal GpuTexture DepthChain { get; set; }

	/// <summary>
	/// Each pixel's object motion the last frame resolved from its ids (<see cref="IdsNormalsLayer"/>, <c>BorealisObjectMotion</c>),
	/// a texel per pixel of its viewport, or null when it resolved none. Valid until this system renders again.
	/// </summary>
	internal GpuTexture ObjectMotion { get; set; }

	/// <summary>
	/// Milliseconds since the last lap, starting the next.
	/// </summary>
	double Lap()
	{
		var now = Stopwatch.GetTimestamp();
		var ms = Stopwatch.GetElapsedTime( lap, now ).TotalMilliseconds;
		lap = now;
		return ms;
	}

	/// <summary>
	/// Total runs across features for this view and layer.
	/// </summary>
	internal int RunCount( ViewPass view, MeshLayer layer )
	{
		var runs = 0;
		for ( int i = 0; i < features.Count; i++ )
			runs += features[i].RunCount( view, layer );
		return runs;
	}

	/// <summary>
	/// The first run of <paramref name="layer"/> in <paramref name="view"/> that copies the frame, across features, or -1.
	/// </summary>
	internal int FirstFrameBufferReader( ViewPass view, MeshLayer layer )
	{
		var start = 0;
		for ( int i = 0; i < features.Count; i++ )
		{
			var first = features[i].FirstFrameBufferReader( view, layer );
			if ( first >= 0 ) return start + first;
			start += features[i].RunCount( view, layer );
		}

		return -1;
	}

	/// <summary>
	/// Write estimated draw counts per run, in feature order.
	/// </summary>
	internal void RunWeights( ViewPass view, MeshLayer layer, Span<int> weights )
	{
		var start = 0;
		for ( int i = 0; i < features.Count; i++ )
		{
			var runs = features[i].RunCount( view, layer );
			if ( runs > 0 ) features[i].RunWeights( view, layer, weights.Slice( start, runs ) );
			start += runs;
		}
	}

	/// <summary>
	/// Mark the runs that must record on the main thread, in feature order, as <see cref="RunWeights"/> lays them out.
	/// </summary>
	internal void MainThreadRuns( ViewPass view, MeshLayer layer, Span<bool> mainThread )
	{
		var start = 0;
		for ( int i = 0; i < features.Count; i++ )
		{
			var runs = features[i].RunCount( view, layer );
			if ( runs > 0 ) features[i].MainThreadRuns( view, layer, mainThread.Slice( start, runs ) );
			start += runs;
		}
	}

	/// <summary>
	/// Whether every feature can record <paramref name="view"/>'s <paramref name="layer"/> on a worker thread.
	/// </summary>
	internal bool CanRecordOffMainThread( ViewPass view, MeshLayer layer )
	{
		for ( int i = 0; i < features.Count; i++ )
		{
			if ( !features[i].CanRecordOffMainThread( view, layer ) ) return false;
		}

		return true;
	}

	/// <summary>
	/// Whether the main view's selected runs read the frame-buffer copy.
	/// </summary>
	internal bool ReadsFrameBuffer( MeshRuns runs )
	{
		for ( int i = 0; i < features.Count; i++ )
		{
			if ( features[i].ReadsFrameBuffer( mainPass, runs ) ) return true;
		}

		return false;
	}

	GpuTexture frameBufferCopy, otherFrameBufferCopy;
	bool frameBufferCopyNew;

	// This system's frames, and the last that read the frame buffer copy
	ulong preparedFrames, frameBufferCopyRead;

	/// <summary>
	/// Number of consecutive frames without a reader before cached frame-buffer copies are released.
	/// </summary>
	internal const ulong IdleFrameBufferCopyFrames = 600;

	/// <summary>Times the frame buffer copies were freed after no frame read them for <see cref="IdleFrameBufferCopyFrames"/>, for tests.</summary>
	internal int FrameBufferCopiesIdled { get; private set; }

	// A frame that reads no copy: none, and those kept freed once idle
	GpuTexture NoFrameBufferCopy()
	{
		if ( frameBufferCopy is null && otherFrameBufferCopy is null || preparedFrames - frameBufferCopyRead < IdleFrameBufferCopyFrames ) return null;

		// The device retains resources used by in-flight frames.
		frameBufferCopy?.Dispose();
		otherFrameBufferCopy?.Dispose();
		frameBufferCopy = otherFrameBufferCopy = null;
		FrameBufferCopiesIdled++;
		return null;
	}

	/// <summary>
	/// Keep the last two frame-buffer copies to reuse alternating target sizes (<c>FindOrCreateFrameBufferScratchTexture</c>).
	/// Clear new copies because the depth-aware mask samples the previous frame's second mip.
	/// </summary>
	internal GpuTexture FrameBufferCopy( Rect viewport, bool blurred = true )
	{
		var width = (int)viewport.Width;
		var height = (int)viewport.Height;
		var mips = blurred ? (int)MathF.Log2( Math.Min( width, height ) ) + 1 : 1;
		frameBufferCopyRead = preparedFrames;
		if ( frameBufferCopy is { } existing && existing.Width == width && existing.Height == height && existing.Mips == mips ) return existing;
		(frameBufferCopy, otherFrameBufferCopy) = (otherFrameBufferCopy, frameBufferCopy);
		if ( frameBufferCopy is { } other && other.Width == width && other.Height == height && other.Mips == mips ) return other;

		// The device retains resources used by in-flight frames.
		frameBufferCopy?.Dispose();

		// Keep the general layout for compute mip writes and sampling.
		var desc = TextureDesc.Target( width, height, TextureFormat.RGBA16161616F, mips: mips ) with { Storage = true, GenerateMips = mips > 1 };
		var device = Device;
		frameBufferCopy = device.CreateTexture( desc, "Borealis frame buffer copy" );
		device.Clear( frameBufferCopy, Color.Transparent );
		frameBufferCopyNew = true;
		return frameBufferCopy;
	}

	/// <summary>
	/// Draw a run range in feature order. May execute on a worker thread.
	/// </summary>
	internal void DrawRange( GpuContext rc, ViewPass view, MeshLayer layer, int first, int count, ref RenderStats stats )
	{
		// A colour layer of a view in a geometric debug view draws every draw with the tools pass (ToolsViews)
		if ( rc is null )
		{
			DrawFeatures( rc, view, layer, first, count, ref stats );
			return;
		}

		rc.ToolsPass = layer.TakesToolsPass && !view.IsShadow ? ToolsViews.PassOf( view.View ) : ToolsPass.None;
		rc.DepthDrawnFirst = layer.DepthDrawnFirst;
		rc.CutoutsDepthDrawnFirst = layer.CutoutsDepthDrawnFirst && DepthPrepass;
		try
		{
			DrawFeatures( rc, view, layer, first, count, ref stats );
		}
		finally
		{
			rc.ToolsPass = ToolsPass.None;
			rc.DepthDrawnFirst = false;
			rc.CutoutsDepthDrawnFirst = false;
		}
	}

	void DrawFeatures( GpuContext rc, ViewPass view, MeshLayer layer, int first, int count, ref RenderStats stats )
	{
		var end = first + count;
		var start = 0;
		for ( int i = 0; i < features.Count && start < end; i++ )
		{
			var runs = features[i].RunCount( view, layer );
			var from = Math.Max( first - start, 0 );
			var to = Math.Min( end - start, runs );
			if ( from < to ) features[i].Draw( rc, view, layer, from, to - from, ref stats );
			start += runs;
		}
	}

	void BeginTransforms( RenderWorld world )
	{
		transforms.World = world;
		TransformBuffer borrow = null;
		if ( !isSkybox && recordingHere is { } parent && parent != this && parent.Device == Device
			&& parent.transforms.CanLendTo( transforms ) && parent.recorder.EnsureSetupForChild() )
			borrow = parent.transforms;
		transforms.Clear( borrow );
	}

	/// <summary>
	/// Prepare main-view runs and transforms, shadow views, then the 3D skybox.
	/// </summary>
	internal void Prepare( RenderWorld world, RenderView view )
	{
		// Begun by the collect when it left resident objects out
		if ( !collectedResident ) BeginTransforms( world );
		collectedResident = false;

		var wanted = occlusionWanted;
		Occlusion.Begin( frame.Settings.FragmentOcclusion );
		meshes.Occlusion = wanted ? Occlusion : null;
		aggregates.Occlusion = meshes.Occlusion;
		meshes.Parallel = ParallelRecording;
		meshes.KeepsReadArea = isSkybox;
		meshes.DebugViews = frame.DebugViews;

		// Lights first: shadow views are chosen from them. The shadow views then cull on workers while the main view's
		// other features prepare here - culling only reads what preparing doesn't write
		using ( Zones.LightPrepare.Start() ) lightBinner.Prepare( world, mainPass, transforms );
		using ( Zones.ShadowSelect.Start() ) shadows.Select( world, mainPass, lightBinner, features.Count, Shadows, isSkybox );

		// Resident casters reach the shadow views through their resident lists: the culls leave them out
		using ( Zones.ShadowResident.Start() ) aggregates.LeaveResidentOut( world, shadows.Passes, transforms );
		var shadowCull = shadows.BeginCull();
		try
		{
			for ( int i = 0; i < features.Count; i++ )
			{
				if ( features[i] != lightBinner ) features[i].Prepare( world, mainPass, transforms );
			}
		}
		finally
		{
			shadowCull.Join();
		}

		meshes.Occlusion = null;
		aggregates.Occlusion = null;
		OcclusionActive = wanted && Occlusion.InstanceCount > 0;
		OcclusionHistory.BeginFrame( OcclusionActive, view.Viewport, frame.Settings, (frame.DebugViews & DebugViews.CullReasons) != 0 );
		Occlusion.Previous = OcclusionHistory.EarlyDepth;
		Occlusion.RejectEarly = OcclusionHistory.RejectsEarly;

		using ( Zones.ShadowPrepare.Start() ) shadows.PreparePasses( transforms );

		// Here on the main thread: the translucent layer's parts copy into it on their workers
		preparedFrames++;
		frame.FrameBufferCopy = ReadsFrameBuffer( MeshRenderFeature.FrameBufferCopyingLists ) ? FrameBufferCopy( view.Viewport, view.RefractionBlur ) : NoFrameBufferCopy();

		// A 3D skybox's glass reads the copy where it is (it doesn't refract there), so the copy need only be made there; a
		// new copy is made whole, so what's around that is a frame's and not the cleared texture's
		frame.FrameBufferReadArea = frame.FrameBufferCopy is null || !isSkybox || frameBufferCopyNew || aggregates.ResidentReadsFrameBuffer( mainPass ) ? FrameBufferReadArea.All : meshes.ReadArea( mainPass );
		frameBufferCopyNew = false;

		using ( Zones.SkyboxPrepare.Start() )
		{
			if ( skyboxBegun ) EndSkybox( world, view );
			else PrepareSkybox( world, view );
		}
	}

	internal void Prepare( RenderWorld world, ViewPass view, TransformBuffer transforms )
	{
		for ( int i = 0; i < features.Count; i++ )
		{
			if ( view.IsShadow && !features[i].DrawsShadows ) continue;
			features[i].Prepare( world, view, transforms );
		}
	}

	/// <summary>
	/// Whether a prepared view draws from a resident list, besides what its visible lists hold.
	/// </summary>
	internal bool DrawsResident( ViewPass view ) => aggregates.DrawsResident( view );

	/// <summary>
	/// Release owned GPU resources. The device retains those used by in-flight frames.
	/// </summary>
	public void Dispose()
	{
		using var rendering = RenderHost.Rendering( Host );
		if ( unfinished.World is not null ) Finish();
		Device.ReleaseView( mainPass );
		Transients.Dispose();
		skybox?.Dispose();
		skybox = null;
		shadows.Dispose();
		fog.Dispose();
		textureTarget?.Dispose();
		textureScratch?.Dispose();
		textureTarget = null;
		flipColor?.Dispose();
		flipResolved?.Dispose();
		flipColor = flipResolved = null;
		flipTarget = null;
		frameBufferCopy?.Dispose();
		otherFrameBufferCopy?.Dispose();
		frameBufferCopy = otherFrameBufferCopy = null;
		transforms.Dispose();
		environment.Dispose();
		Occlusion.Dispose();
		OcclusionHistory.Dispose();

		foreach ( var feature in features )
			feature.Dispose();

		if ( layers is not null )
		{
			foreach ( var layer in layers )
				layer.Dispose();
		}

		// Segment contexts own native attributes.
		recorder?.Dispose();
		recorder = null;

		context.Dispose();
	}
}
