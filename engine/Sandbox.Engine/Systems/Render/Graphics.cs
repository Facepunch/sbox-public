using NativeEngine;
using Sandbox.Engine;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>
/// Used to render to the screen using your Graphics Card, or whatever you
/// kids are using in your crazy future computers. Whatever it is I'm sure
/// it isn't fungible and everyone has free money and no-one has to ever work.
/// </summary>
[Expose]
public static partial class Graphics
{
	/// <summary>
	/// Whether the initialized renderer supports GPU operations. False before initialization,
	/// after shutdown, and when using the empty renderer.
	/// </summary>
	public static bool IsAvailable { get; private set; }

	/// <summary>
	/// Unit tests that render (<c>SBOX_TEST_GRAPHICS=1</c>): set by the test app system before startup, so the process draws
	/// on a Borealis.Vulkan device as the game does. Other tests stay headless.
	/// </summary>
	internal static bool DrawsInTests { get; set; }

	/// <summary>
	/// Whether this process draws: everything but a dedicated server, a headless (console) app and a unit test that hasn't
	/// opted in (<see cref="DrawsInTests"/>). Read once <see cref="Application"/> is initialized.
	/// </summary>
	internal static bool ProcessDraws => !Application.IsDedicatedServer && !Application.IsHeadless && (!Application.IsUnitTest || DrawsInTests);

	/// <summary>
	/// Start the process's renderer: with <paramref name="draw"/>, a Borealis.Vulkan device of its own, which everything draws on;
	/// without, none (<see cref="HeadlessRenderBackend"/>: buffers keep their bytes and textures read back from their files).
	/// Source 2's render device is always the empty one, which only describes resources.
	/// </summary>
	internal static void Initialize( bool draw, bool scenes = true )
	{
		using var timing = ProfileScope.Open( "Graphics.Initialize" );

		IsAvailable = draw;

		if ( IsAvailable && RenderBackend.Default is HeadlessRenderBackend )
		{
			var options = DeviceOptionsFromCommandLine( scenes );

			// Slang surfaces compile on workers while their materials draw as their .shader, and the engine's start warming at
			// once, unless -wait-for-shaders (draws wait for each, as tests and captures do)
			Borealis.Backend.SurfaceShaders.CompileInBackgroundByDefault = !Sandbox.Utility.CommandLine.HasSwitch( "-wait-for-shaders" );
			CameraComponent.DrawsWaitForPipelines = Sandbox.Utility.CommandLine.HasSwitch( "-wait-for-shaders" );

			BorealisVulkanStartup.DisableSwitchableGraphicsLayer();

			// The device the startup splash began making after Steam initialized (BeginEarlyDevice), else one now. With VR on,
			// the headset's runtime picks the GPU and adds extensions
			var early = TakeEarlyDevice();
			_borealisVulkan = BorealisVulkanStartup.Create( () => early ?? VR.VRSystem.CreateDevice( required => CreateDevice( options, required ) ), b =>
			{
				// With -wait-for-shaders a draw also makes its pipeline where it's asked for instead of on the builders, and a draw
				// redrawn every frame for its shader variant rather than having it made on a worker, so the first frame a test or
				// capture draws is whole
				if ( Sandbox.Utility.CommandLine.HasSwitch( "-wait-for-shaders" ) )
				{
					b.Device.PipelinesOnBuilders = false;
					Borealis.Backend.ShaderDrawer.MakeVariantsAside = false;
				}

				// Models load in the background, as Source 2 streams them, unless -borealisvulkan-syncload
				b.Services.AsyncModels = !Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-syncload" );

				// Material textures stream with them, tails first, unless -borealisvulkan-nostream; -borealisvulkan-texturebudget <MiB> caps them
				b.Services.StreamTextures = b.Services.AsyncModels && !Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-nostream" );
				if ( Sandbox.Utility.CommandLine.GetSwitchInt( "-borealisvulkan-texturebudget", 0 ) is > 0 and var budget ) b.Services.TextureBudgetBytes = (long)budget << 20;
				// Frames are watched from the first, the menu's: what's made ahead from here on yields to them until a load says
				// otherwise (the host sets it each frame)
				b.Device.BuildersYield = true;
				if ( !Application.IsStandalonePanelBuild && scenes )
				{
					gameShadersPending = DeferGameShaders;
					if ( !gameShadersPending ) b.Services.Surfaces.Warm();
					// In cooked builds this walks every core archive, including unused game and tool shaders.
					// The player reads the passes requested by startup pipelines and draws instead.
					if ( !gameShadersPending || !b.Services.Passes.UseOffline ) b.Services.Passes.Warm();

					// Scene history includes shaders a panel app never draws. Keep that work out of its startup.
					b.Services.Passes.Prewarm();
				}

				// The pipelines the menu's first frame draws with, made ahead on the builders
				b.Services.QueueStartupPipelines( uiOnly: !scenes, shadowFilterQuality: Rendering.ShadowMapper.ShadowFilter );
			} );
			// Keep the task owning an early device until setup succeeded. Failure cleanup first stops the splash,
			// then AbandonEarlyDevice can release the device even when setup never published it here.
			System.Threading.Volatile.Write( ref earlyDevice, null );
			RenderBackend.SetDefault( _borealisVulkan );
			var adapter = _borealisVulkan.Device.Adapter;
			SystemInfo.SetGpu( adapter.Name, adapter.DriverVersion, adapter.DeviceLocalBytes, adapter.Integrated );

			// The GPU in every native crash report, as native's renderer put it there once its device was made
			BorealisVulkanCrashReports.Instance.UpdateGpu( adapter );
			Log.Info( $"Rendering on Borealis.Vulkan ({_borealisVulkan.Device.Adapter.Name}){DescribeValidation( options, _borealisVulkan.Device.ValidationEnabled )}{(early is not null ? ", prepared on a worker" : "")}; memory: {_borealisVulkan.Device.DescribeMemory()}" );
			if ( options.ValidationAsked && !_borealisVulkan.Device.ValidationEnabled )
				Log.Warning( "Vulkan validation was asked for, but the Khronos validation layer (VK_LAYER_KHRONOS_validation) isn't installed: nothing is validated" );
		}

		if ( !Application.IsStandalonePanelBuild && IsAvailable && scenes )
			Cmaa2Renderer.Initialize();
	}

	/// <summary>
	/// The validation the device has, as the startup line says it: what was asked for once the layer loaded, or that it
	/// couldn't load, so a run without errors isn't taken for a validated one.
	/// </summary>
	internal static string DescribeValidation( DeviceSettings options, bool enabled )
	{
		if ( !options.ValidationAsked ) return "";
		if ( !enabled ) return ", validation unavailable";

		var checks = new List<string>();
		if ( options.GpuAssisted || options.GpuAssistedDescriptors ) checks.Add( options.GpuAssistedDescriptors ? "GPU-assisted with descriptors" : "GPU-assisted" );
		if ( options.SyncValidation ) checks.Add( "synchronization" );
		return checks.Count == 0 ? ", validation on" : $", validation on ({string.Join( ", ", checks )})";
	}

	/// <summary>How the process's Borealis.Vulkan device is made, from the command line.</summary>
	internal readonly record struct DeviceSettings( bool Validation, bool GpuAssisted, bool GpuAssistedDescriptors, bool SyncValidation, bool Markers, bool PassMarkers, bool GpuDiagnostics, string PipelineCache, string CrashDumpFolder )
	{
		/// <summary>Whether any validation was asked for, which needs the layer.</summary>
		public bool ValidationAsked => Validation || GpuAssisted || GpuAssistedDescriptors || SyncValidation;
	}

	static DeviceSettings DeviceOptionsFromCommandLine( bool scenes )
	{
		var validation = Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-validation" );
		// With GPU-assisted validation as well (buffer bounds checked in the shaders; slow), for out-of-range reads that hang the GPU
		var gpuAssisted = Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-gpuav" );
		// With the layer's descriptor checks too (each descriptor a shader reads: in range, written, the image in the layout
		// it's read in), the only check of what bindless arrays read. They reset RDNA4, and lost the A10 with layer 1.4.309
		// (1.4.363 runs)
		var gpuAssistedDescriptors = Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-gpuav-descriptors" );
		// With synchronization validation as well (hazards between passes the barriers miss; slow)
		var syncValidation = Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-syncvalidation" );
		// Progress markers for the device-loss report at each list's ends, unless -borealisvulkan-nomarkers; at each pass's too
		// with -borealisvulkan-passmarkers. Not with synchronization validation: markers write their words unordered on purpose
		// (only read after a loss), and the layer reports every one
		var markers = !Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-nomarkers" ) && !syncValidation;
		// Native's -gpu_diagnostics: markers at each pass too, and Aftermath's instrumentation on NVIDIA
		var gpuDiagnostics = Sandbox.Utility.CommandLine.HasSwitch( "-gpu_diagnostics" );
		var passMarkers = markers && (gpuDiagnostics || Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-passmarkers" ));
		// The device's pipeline cache in game/.source2/borealispipelines, unless -borealisvulkan-nopipelinecache.
		// A project's editor keeps its own: the driver holds the whole loaded cache in memory, and one shared by every project
		// opened grew to a GiB, the prewarmed draws of the others' with it
		var pipelineCache = Sandbox.Utility.CommandLine.HasSwitch( "-borealisvulkan-nopipelinecache" ) ? null : System.IO.Path.Combine( EngineFileSystem.Root.GetFullPath( "/" ), ".source2", "borealispipelines" );
		if ( pipelineCache is not null && Sandbox.Utility.CommandLine.GetSwitch( "-project", "" ).TrimQuoted() is { Length: > 0 } project )
			pipelineCache = System.IO.Path.Combine( pipelineCache, $"{System.IO.Path.GetFileNameWithoutExtension( project )}-{System.IO.Path.GetFullPath( project ).ToLowerInvariant().FastHash():x8}" );
		else if ( pipelineCache is not null && !scenes )
			pipelineCache = System.IO.Path.Combine( pipelineCache, "panels" );

		// The driver can crash before login sets the launch tag, or in an offline session.
		BorealisVulkanCrashReports.Instance.SetTag( "launch_guid", Api.LaunchGuid );
		var dumpFolder = System.IO.Path.Combine( EngineFileSystem.Root.GetFullPath( "/" ), ".source2", "gpu-dumps", Api.LaunchGuid );
		return new DeviceSettings( validation, gpuAssisted, gpuAssistedDescriptors, syncValidation, markers, passMarkers, gpuDiagnostics, pipelineCache, dumpFolder );
	}

	static BorealisVulkanRenderBackend CreateDevice( DeviceSettings o, VulkanDeviceRequirements required ) => BorealisVulkanRenderBackend.Create(
		o.Validation, LogDeviceMessage, presentation: true, frames: true, markers: o.Markers, pipelineCacheFolder: o.PipelineCache,
		gpuAssisted: o.GpuAssisted, syncValidation: o.SyncValidation, gpuAssistedDescriptors: o.GpuAssistedDescriptors,
		passMarkers: o.PassMarkers, gpuDiagnostics: o.GpuDiagnostics, crashDumpFolder: o.CrashDumpFolder, required: required );

	static Task<BorealisVulkanRenderBackend> earlyDevice;

	/// <summary>
	/// Start making the game's Borealis.Vulkan device on a worker after Steam initializes its Vulkan layers, so the startup
	/// splash can draw on it and preparation overlaps the remaining setup. The same device <see cref="Initialize"/> would make: not with VR asked
	/// for, whose runtime picks the GPU, nor in a process that doesn't draw. A failure is logged and left for
	/// <see cref="Initialize"/> to meet again and report. Once, on the main thread, after the managed file system is up.
	/// </summary>
	internal static Task<BorealisVulkanRenderBackend> BeginEarlyDevice()
	{
		if ( earlyDevice is not null || _borealisVulkan is not null ) return earlyDevice;
		if ( !ProcessDraws || Application.IsEditor || RenderBackend.Default is not HeadlessRenderBackend ) return null;
		if ( Sandbox.Utility.CommandLine.HasSwitch( "-vr" ) && !Sandbox.Utility.CommandLine.HasSwitch( "-novr" ) ) return null;

		var options = DeviceOptionsFromCommandLine( scenes: true );
		BorealisVulkanStartup.DisableSwitchableGraphicsLayer();
		return earlyDevice = Task.Run( () =>
		{
			using var timing = ProfileScope.Open( "Graphics.EarlyDevice" );
			var device = CreateDevice( options, null );
			Engine.StartupMilestones.Mark( "DeviceReady" );
			return device;
		} );
	}

	/// <summary>The device <see cref="BeginEarlyDevice"/> made, waiting for it; null if there's none or it failed.</summary>
	static BorealisVulkanRenderBackend TakeEarlyDevice()
	{
		var task = earlyDevice;
		if ( task is null ) return null;

		try
		{
			using var wait = ProfileScope.Open( "Graphics.WaitForEarlyDevice" );
			return task.GetAwaiter().GetResult();
		}
		catch ( Exception e )
		{
			Log.Warning( $"Borealis.Vulkan couldn't start ahead of the engine, trying again: {e.Message}" );
			return null;
		}
	}

	/// <summary>
	/// At shutdown or a failed start: wait for an early device nothing took and let it go, so no worker is still making one as
	/// native and SDL go away.
	/// </summary>
	internal static void AbandonEarlyDevice()
	{
		var task = earlyDevice;
		earlyDevice = null;
		if ( task is null ) return;

		try { task.GetAwaiter().GetResult()?.Dispose(); }
		catch { }
	}

	/// <summary>The early device once it's made, for the startup splash: null while it's still being made, or with none.</summary>
	internal static BorealisVulkanRenderBackend EarlyDeviceIfReady => System.Threading.Volatile.Read( ref earlyDevice ) is { IsCompletedSuccessfully: true } task ? task.Result : System.Threading.Volatile.Read( ref _borealisVulkan );

	// The process's Borealis.Vulkan device; null in a process that doesn't draw
	static BorealisVulkanRenderBackend _borealisVulkan;

	// A menu draws its own UI and may request individual surfaces. Leave the full set of
	// map shaders and the previous game's recorded pipelines until a game is loading.
	internal static bool DeferGameShaders => !Application.IsEditor && !Application.IsStandalone && !Application.IsUnitTest && !Application.IsBenchmark;
	static bool gameShadersPending;

	internal static void WarmGameShaders( string ident )
	{
		if ( !DeferGameShaders || _borealisVulkan is null ) return;

		if ( Package.TryParseIdentParts( ident, out var parts ) ) ident = Package.FormatIdent( parts.org, parts.package );
		var game = $"{ident.ToLowerInvariant().FastHash():x8}";
		_borealisVulkan.Device.PrewarmRecordedShaders( game );
		_borealisVulkan.Services.Surfaces.PrewarmGame( game );

		if ( !gameShadersPending ) return;
		gameShadersPending = false;
		_borealisVulkan.Services.Surfaces.Warm();
	}

	internal static void MarkGameShaders()
	{
		if ( DeferGameShaders ) _borealisVulkan?.Services.Surfaces.MarkWarmedPrograms();
	}

	internal static void ReleaseGameShaders()
	{
		if ( !DeferGameShaders || _borealisVulkan is null ) return;
		_borealisVulkan.Services.Surfaces.ReleaseUnusedPrograms();
		gameShadersPending = true;
	}

	// A device message at its own severity
	static void LogDeviceMessage( Borealis.Vulkan.DeviceMessage m )
	{
		switch ( m.Severity )
		{
			case Borealis.Vulkan.MessageSeverity.Error: Log.Error( $"Borealis.Vulkan: {m.Text}" ); break;
			case Borealis.Vulkan.MessageSeverity.Warning: Log.Warning( $"Borealis.Vulkan: {m.Text}" ); break;
			case Borealis.Vulkan.MessageSeverity.Info: Log.Info( $"Borealis.Vulkan: {m.Text}" ); break;
			default: Log.Trace( $"Borealis.Vulkan: {m.Text}" ); break;
		}
	}

	/// <summary>The compiled content the process's Borealis.Vulkan device reads, or null without one.</summary>
	internal static Borealis.Content.ContentFiles BorealisVulkanContent => _borealisVulkan?.Services.Content;

	internal static Borealis.Vulkan.Device BorealisVulkanDevice => _borealisVulkan?.Device;

	/// <summary>
	/// No more frames: what the process's Borealis.Vulkan device kept of the last one's draws (their attributes and material)
	/// goes, ahead of the shutdown leak check, though the device itself stays until <see cref="Shutdown"/>.
	/// </summary>
	internal static void ReleaseFrameState() => _borealisVulkan?.ReleaseFrameState();

	internal static void Shutdown()
	{
		Cmaa2Renderer.Shutdown();

		if ( _borealisVulkan is not null )
		{
			// A loss no frame got to say (one met as the process closes) is reported before the device goes
			BorealisVulkanDeviceLost.ReportPending( _borealisVulkan.Device );

			// The windows' swap chains go first, once the render thread has drawn the frame handed to it
			BorealisVulkanRenderBackend.JoinRenderThread();
			BorealisVulkanWindow.DisposeAll();
			// The headset's session and swap chain live on the device
			VR.VRSystem.Shutdown();
			RenderBackend.SetDefault( null );
			_borealisVulkan.Dispose();
			_borealisVulkan = null;
		}

		IsAvailable = false;
	}

	public enum PrimitiveType
	{
		Points = NativeEngine.RenderPrimitiveType.RENDER_PRIM_POINTS,
		Lines = NativeEngine.RenderPrimitiveType.RENDER_PRIM_LINES,
		LinesWithAdjacency = NativeEngine.RenderPrimitiveType.RENDER_PRIM_LINES_WITH_ADJACENCY,
		LineStrip = NativeEngine.RenderPrimitiveType.RENDER_PRIM_LINE_STRIP,
		LineStripWithAdjacency = NativeEngine.RenderPrimitiveType.RENDER_PRIM_LINE_STRIP_WITH_ADJACENCY,
		Triangles = NativeEngine.RenderPrimitiveType.RENDER_PRIM_TRIANGLES,
		TrianglesWithAdjacency = NativeEngine.RenderPrimitiveType.RENDER_PRIM_TRIANGLES_WITH_ADJACENCY,
		TriangleStrip = NativeEngine.RenderPrimitiveType.RENDER_PRIM_TRIANGLE_STRIP,
		TriangleStripWithAdjacency = NativeEngine.RenderPrimitiveType.RENDER_PRIM_TRIANGLE_STRIP_WITH_ADJACENCY,
	}

	/// <summary>
	/// If true then we're currently rendering and
	/// you are safe to use the contents of this class
	/// </summary>
	public static bool IsActive => _state.active;

	/// <summary>
	/// The current layer type. This is useful to tell whether you're meant to be drawing opaque, transparent or shadow. You mainly
	/// don't need to think about this, but when you do, it's here.
	/// </summary>
	public static SceneLayerType LayerType => _state.layerType;

	struct RenderState
	{
		public bool active;
		public IFrameView view;
		public SceneLayerType layerType;
		public RenderAttributes attributes;
		public ImageFormat colorFormat;
		public MultisampleAmount msaaLevel;
		public Transform cameraTransform;
		internal RenderTarget renderTarget;
		internal float defaultMinZ;
		internal float defaultMaxZ;
		internal RenderBackend backend;
	}

	[ThreadStatic]
	private static RenderState _state;

	/// <summary>
	/// The device the block draws on, or the process's outside one.
	/// </summary>
	internal static RenderBackend Backend => _state.backend ?? RenderBackend.Default;

	/// <summary>
	/// Make <paramref name="backend"/> the device outside render blocks on this thread - where a recording that will draw
	/// on it uploads its buffers and resolves its bindless indices - until the returned one is put back. Null is the
	/// process's.
	/// </summary>
	internal static RenderBackend SetRecordingBackend( RenderBackend backend )
	{
		var previous = _state.backend;
		_state.backend = backend;
		return previous;
	}

	internal static ImageFormat IdealColorFormat => _state.colorFormat;
	internal static MultisampleAmount IdealMsaaLevel => _state.msaaLevel;

	/// <summary>
	/// When Frame grabbing, we store the result in this pooled render target. It stays checked out
	/// until the end of this render scope.
	/// </summary>
	[ThreadStatic]
	static HashSet<RenderTarget> grabbedTextures;

	/// <summary>
	/// In pixel size, where are we rendering to?
	/// </summary>
	public static Rect Viewport
	{
		get => Backend.GetViewport().Rect;
		set => Backend.SetViewport( value );
	}

	/// <summary>
	/// Access to the current render context's attributes. These will be used
	/// to set attributes in materials/shaders. This is cleared at the end of the render block.
	/// </summary>
	public static RenderAttributes Attributes => _state.attributes;

	/// <summary>
	/// The camera transform of the currently rendering view
	/// </summary>
	public static Transform CameraTransform => _state.cameraTransform;

	/// <summary>
	/// The camera position of the currently rendering view
	/// </summary>
	public static Vector3 CameraPosition => CameraTransform.Position;

	/// <summary>
	/// The camera rotation of the currently rendering view
	/// </summary>
	public static Rotation CameraRotation => CameraTransform.Rotation;

	/// <summary>
	/// GPU video memory budget in bytes, as reported by the OS (WDDM).
	/// </summary>
	public static ulong VideoMemoryBudget
	{
		get
		{
			return Graphics.IsAvailable ? BorealisVulkanMemory().Budget : 0;
		}
	}

	/// <summary>
	/// GPU video memory currently used by the engine's render system in bytes.
	/// This includes textures, buffers, and all other GPU allocations tracked by the engine.
	/// </summary>
	public static ulong VideoMemoryUsed
	{
		get
		{
			return Graphics.IsAvailable ? BorealisVulkanMemory().Used : 0;
		}
	}

	/// <summary>
	/// Without Source 2's device (its empty one reports nothing), the drawing device's largest device-local heap: what the
	/// process uses of it and the budget the OS gives it.
	/// </summary>
	static (ulong Used, ulong Budget) BorealisVulkanMemory()
	{
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend borealis ) return default;
		var (used, budget) = borealis.Device.DeviceLocalMemory();
		return ((ulong)Math.Max( used, 0 ), (ulong)Math.Max( budget, 0 ));
	}


	/// <summary>
	/// The field of view of the currently rendering camera view, in degrees.
	/// </summary>
	public static float FieldOfView => ViewFrustum.GetCameraFOV();

	/// <summary>
	/// The frustum of the currently rendering camera view.
	/// </summary>
	public static Frustum Frustum
	{
		get
		{
			AssertRenderBlock();
			return FrustumOf( ViewFrustum );
		}
	}

	/// <summary>A native frustum's planes in world space, as <see cref="Frustum"/> gives a view's.</summary>
	internal static Frustum FrustumOf( CFrustum cf )
	{
		// Native planes are camera-relative.
		cf.GetPlane( 0, out var rn, out var rd );
		cf.GetPlane( 1, out var ln, out var ld );
		cf.GetPlane( 2, out var tn, out var td );
		cf.GetPlane( 3, out var bn, out var bd );
		cf.GetPlane( 4, out var nn, out var nd );
		cf.GetPlane( 5, out var fn, out var fd );

		var origin = cf.GetCameraPosition();
		return new Frustum(
			right: new Plane( rn, rd + origin.Dot( rn ) ),
			left: new Plane( ln, ld + origin.Dot( ln ) ),
			top: new Plane( tn, td + origin.Dot( tn ) ),
			bottom: new Plane( bn, bd + origin.Dot( bn ) ),
			near: new Plane( nn, nd + origin.Dot( nn ) ),
			far: new Plane( fn, fd + origin.Dot( fn ) )
		);
	}


	/// <summary>
	/// The most multisampling up to <paramref name="wanted"/> the device renders with: Borealis.Vulkan's answer, none before
	/// there's a device (or without one, as on a dedicated server).
	/// </summary>
	internal static RenderMultisampleType BestMultisampleType( RenderMultisampleType wanted )
		=> RenderBackend.Default is BorealisVulkanRenderBackend borealis ? borealis.BestMultisampleType( wanted ) : RenderMultisampleType.RENDER_MULTISAMPLE_NONE;

	internal static int RenderMultiSampleToNum( RenderMultisampleType msaaLevel )
	{
		switch ( msaaLevel )
		{
			case RenderMultisampleType.RENDER_MULTISAMPLE_NONE:
				return 1;
			case RenderMultisampleType.RENDER_MULTISAMPLE_2X:
				return 2;
			case RenderMultisampleType.RENDER_MULTISAMPLE_4X:
				return 4;
			case RenderMultisampleType.RENDER_MULTISAMPLE_6X:
				return 6;
			case RenderMultisampleType.RENDER_MULTISAMPLE_8X:
				return 8;
			case RenderMultisampleType.RENDER_MULTISAMPLE_16X:
				return 16;
			default:
				throw new System.Exception( "Unknown multisample amount" );
		}
	}

	/// <summary>
	/// Creates a scope where Graphics is safe to use.
	/// </summary>
	internal ref struct Scope
	{
		RenderState _previous;
		RenderAttributes _attributes;
		RenderBackend _backend;

		/// <summary>
		/// Begins rendering with no scene view on the process's device: a block of its own with managed attributes, submitted
		/// on disposal.
		/// </summary>
		internal static Scope Create() => CreateOn( RenderBackend.Default );

		/// <summary>
		/// Begins rendering with no scene view on <paramref name="backend"/>'s device: the block records into its own list, with
		/// managed attributes, and disposal submits it.
		/// </summary>
		internal static Scope CreateOn( RenderBackend backend ) => CreateOnView( backend, null );

		/// <summary>
		/// A block on <paramref name="backend"/>'s device drawing into a camera's frame: what the code drawing in it asks a view
		/// (post processing on, the frustum, binding a render target and going back to the frame's) is <paramref name="view"/>'s.
		/// </summary>
		internal static Scope CreateOnView( RenderBackend backend, BorealisVulkanView view )
		{
			ThreadSafe.AssertIsMainThread();

			if ( IsActive )
				throw new InvalidOperationException( "Standalone rendering cannot overlap another render scope." );

			var managed = backend.BeginBlock();
			var block = new Scope { _previous = _state, _attributes = managed, _backend = backend };
			// Its targets are single-sampled (a Borealis.Vulkan frame hands over its resolved colour), unless the view says
			_state = new RenderState { active = true, attributes = managed, backend = backend, msaaLevel = view?.Msaa ?? MultisampleAmount.MultisampleNone };
			if ( view is not null )
			{
				_state.view = view;
				_state.layerType = view.LayerType;

				// What a frame grab or a temporary target of the default format is made with
				if ( view.Target?.ColorTarget is { } color ) _state.colorFormat = color.ImageFormat;
				_state.cameraTransform = new Transform( view.Frustum.GetCameraPosition(), view.Frustum.GetCameraAngles() );
			}

			return block;
		}

		/// <summary>The block's attributes.</summary>
		internal RenderAttributes Attributes => _attributes;

		public void Dispose()
		{
			if ( _backend is null ) return;

			try
			{
				_backend.EndBlock();
			}
			finally
			{
				_state = _previous;
				ReturnGrabbedTextures();
			}
		}

		static void ReturnGrabbedTextures()
		{
			if ( grabbedTextures is not null )
			{
				// return to the pool
				foreach ( var tex in grabbedTextures )
				{
					tex.Dispose();
				}
				grabbedTextures.Clear();
			}
		}
	}

	/// <summary>
	/// A block in which a game's drawing is recorded rather than drawn (<see cref="Rendering.GameDrawExtract"/>): <see cref="Backend"/>
	/// is the recording backend, which keeps every call in the recording, the view is a camera's (as its block was when last
	/// drawn), the attributes are the recording's own, and a temporary target the drawing grabs or gives back stays with the
	/// recording until it's replayed.
	/// </summary>
	internal ref struct RecordingScope
	{
		RenderState _previous;
		HashSet<RenderTarget> _grabbed;
		Rendering.DrawRecording _recording;
		bool _active;

		internal static RecordingScope Create( Rendering.RecordingRenderBackend backend, Rendering.RecordingFrameView view, Rendering.DrawRecording into, SceneLayerType layerType, ImageFormat colorFormat, MultisampleAmount msaa )
		{
			ThreadSafe.AssertIsMainThread();

			if ( IsActive )
				throw new InvalidOperationException( "A recorded drawing cannot overlap another render scope." );

			var scope = new RecordingScope { _previous = _state, _grabbed = grabbedTextures, _recording = recording, _active = true };
			grabbedTextures = into.Grabbed;
			recording = into;
			_state = new RenderState
			{
				active = true,
				view = view,
				layerType = layerType,
				attributes = into.BlockAttributes,
				backend = backend,
				colorFormat = colorFormat,
				msaaLevel = msaa,
				cameraTransform = new Transform( view.Frustum.GetCameraPosition(), view.Frustum.GetCameraAngles() ),
			};

			return scope;
		}

		public void Dispose()
		{
			if ( !_active ) return;
			_state = _previous;
			grabbedTextures = _grabbed;
			recording = _recording;
		}
	}

	[ThreadStatic]
	static Rendering.DrawRecording recording;

	/// <summary>The recording a game's drawing on this thread goes into (<see cref="RecordingScope"/>), or null.</summary>
	internal static Rendering.DrawRecording Recording => recording;

	/// <summary>Uses private attributes for a drawing pass, preserving its caller's attributes.</summary>
	internal readonly ref struct AttributeScope
	{
		readonly RenderAttributes previous;
		internal AttributeScope( RenderAttributes attributes )
		{
			previous = _state.attributes;
			_state.attributes = attributes;
		}
		public void Dispose() => _state.attributes = previous;
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal static void AssertRenderBlock()
	{
		if ( !IsActive )
			throw new System.Exception( "Tried to render outside of rendering block" );
	}

	/// <summary>
	/// Setup the lighting attributes for this current object. Place them in the targetAttributes
	/// </summary>
	public static void SetupLighting( SceneObject obj, RenderAttributes targetAttributes = null )
	{
		targetAttributes ??= Attributes;

		Assert.NotNull( targetAttributes );
		Assert.IsValid( obj );

		// A standalone block has no view to light from
		if ( _state.view is { } view )
			view.SetupLighting( obj, targetAttributes );
	}

	/// <summary>
	/// Grabs the current viewport's color texture and stores it in targetName on renderAttributes.
	/// </summary>
	public static RenderTarget GrabFrameTexture( string targetName = "FrameTexture", RenderAttributes renderAttributes = null, DownsampleMethod downsampleMethod = DownsampleMethod.None, int maxMips = 0 )
		=> GrabFrameTexture( targetName, renderAttributes, downsampleMethod, maxMips, engineOwned: false );

	/// <summary>
	/// As above, with <paramref name="engineOwned"/> taking the copy from the engine's own pool, for grabs of the menu UI.
	/// </summary>
	internal static RenderTarget GrabFrameTexture( string targetName, RenderAttributes renderAttributes, DownsampleMethod downsampleMethod, int maxMips, bool engineOwned )
	{
		renderAttributes ??= Attributes;

		AssertRenderBlock();

		bool withMips = downsampleMethod != DownsampleMethod.None;
		var numMips = 1;
		if ( withMips )
		{
			var fullMips = (int)Math.Log2( Math.Max( Viewport.Width, Viewport.Height ) );
			numMips = maxMips > 0 ? Math.Min( maxMips, fullMips ) : fullMips;
		}

		// Grab a new one - which may very well be the one we just returned
		var frameTexture = engineOwned
			? RenderTarget.GetEngineTemporary( 1, ImageFormat.Default, ImageFormat.None, MultisampleAmount.MultisampleNone, numMips, targetName )
			: RenderTarget.GetTemporary( 1, ImageFormat.Default, ImageFormat.None, msaa: MultisampleAmount.MultisampleNone, numMips: numMips, targetName );

		Backend.ResolveColor( frameTexture.ColorTarget, Viewport );

		// Generate a mip chain if we want one
		if ( withMips ) GenerateMipMaps( frameTexture.ColorTarget, downsampleMethod );

		grabbedTextures ??= new();
		grabbedTextures.Add( frameTexture );

		renderAttributes.Set( targetName, frameTexture.ColorTarget );

		return frameTexture;
	}

	[Obsolete( "Use GrabFrameTexture with DownsampleMethod instead" )]
	public static void GrabFrameTexture( string targetName, RenderAttributes renderAttributes, bool withMips )
	{
		GrabFrameTexture( targetName, renderAttributes, withMips ? DownsampleMethod.GaussianBlur : DownsampleMethod.None );
	}

	/// <summary>
	/// Grabs the current depth texture and stores it in targetName on renderAttributes.
	/// </summary>
	public static RenderTarget GrabDepthTexture( string targetName = "DepthTexture", RenderAttributes renderAttributes = null )
	{
		renderAttributes ??= Attributes;

		AssertRenderBlock();

		// Grab a new one - which may very well be the one we just returned
		var grabbedTexture = RenderTarget.GetTemporary( 1, ImageFormat.None, Backend.GrabDepthFormat, msaa: MultisampleAmount.MultisampleScreen, targetName: targetName );

		Backend.ResolveDepth( grabbedTexture.DepthTarget, Viewport );

		grabbedTextures ??= new();
		grabbedTextures.Add( grabbedTexture );

		renderAttributes.Set( targetName, grabbedTexture.DepthTarget );

		return grabbedTexture;
	}





	/// <summary>
	/// Get or set the current render target. Setting this will bind the render target and change the viewport to match it.
	/// </summary>
	public static RenderTarget RenderTarget
	{
		get => _state.renderTarget;
		set
		{
			ThreadSafe.AssertIsMainThread();

			if ( _state.renderTarget == value )
				return;

			var view = _state.view;
			// A standalone block takes a depth target with its colour (a Borealis frame's, which post processing reads); it
			// draws to the colour
			if ( view is null && value?.ColorTarget is null )
				throw new InvalidOperationException( "Standalone rendering requires a color target." );

			// Going from default render target to custom render target
			if ( _state.renderTarget == null )
			{
				var viewport = Backend.GetViewport();
				// Save off min/max Z values here, so we can restore them later.
				_state.defaultMinZ = viewport.MinZ;
				_state.defaultMaxZ = viewport.MaxZ;
			}

			_state.renderTarget = value;

			// Resetting to default render target
			if ( _state.renderTarget == null )
			{
				view?.RestoreTargets( _state.defaultMinZ, _state.defaultMaxZ );
				return;
			}

			if ( view is not null )
			{
				view.BindTarget( _state.renderTarget );
			}
			else
			{
				_state.colorFormat = _state.renderTarget.ColorTarget.ImageFormat;
				Backend.BindRenderTarget( _state.renderTarget );
			}
			Viewport = new Rect( 0, 0, _state.renderTarget.Width, _state.renderTarget.Height );
		}
	}

	/// <summary>
	/// Clear the current drawing context to given color.
	/// </summary>
	/// <param name="color">Color to clear to.</param>
	/// <param name="clearColor">Whether to clear the color buffer at all.</param>
	/// <param name="clearDepth">Whether to clear the depth buffer.</param>
	/// <param name="clearStencil">Whether to clear the stencil buffer.</param>
	public static void Clear( Color color, bool clearColor = true, bool clearDepth = true, bool clearStencil = true )
	{
		ThreadSafe.AssertIsMainThread();
		Backend.Clear( color, clearColor, clearDepth, clearStencil );
	}

	/// <summary>
	/// Clear the current drawing context to given color.
	/// </summary>
	/// <param name="clearColor">Whether to clear the color buffer to transparent color.</param>
	/// <param name="clearDepth">Whether to clear the depth buffer.</param>
	public static void Clear( bool clearColor = true, bool clearDepth = true )
	{
		Clear( Color.Transparent, clearColor, clearDepth, false );
	}

	/// <summary>
	/// Render this camera to the specified texture target, as <c>CameraComponent.RenderToTexture</c>
	/// does: a camera component's camera renders through its component, which prepares its scene first. False when there's
	/// nothing to render or nothing to render into.
	/// </summary>
	[Obsolete( "Use CameraComponent.RenderToTexture" )]
	public static bool RenderToTexture( SceneCamera camera, Texture target )
	{
		if ( camera is null || !target.IsValid() ) return false;

		if ( Game.ActiveScene is { } scene )
		{
			foreach ( var component in scene.Cameras )
			{
				if ( component.SceneCamera == camera ) return component.RenderToTexture( target );
			}
		}

		if ( !camera.World.IsValid() ) return false;
		return camera.RenderToTexture( target, null, default, out _ );
	}

	/// <summary>
	/// Copies pixel data from one texture to another on the GPU.
	/// The selected levels must match in size and format. Copies requiring streamed data become
	/// visible at a later frame boundary. Until then, draws see the previous contents. A subsequent
	/// copy of the pending level shares the read. A failed read leaves the destination unchanged.
	/// Writing to the destination, including binding it as a render target or generating mips,
	/// cancels a pending copy. Partial writes operate on the previously visible pixels.
	/// </summary>
	public static void CopyTexture( Texture srcTexture, Texture dstTexture )
	{
		ThreadSafe.AssertIsMainThread();
		if ( srcTexture == null ) throw new ArgumentNullException( nameof( srcTexture ) );
		if ( dstTexture == null ) throw new ArgumentNullException( nameof( dstTexture ) );
		if ( srcTexture.ImageFormat != dstTexture.ImageFormat ) throw new ArgumentException( "Source and destination texture format must match!" );
		if ( srcTexture.Size != dstTexture.Size ) throw new ArgumentException( "Source and destination texture size must match!" );
		if ( CopyDepth( srcTexture, 0 ) != CopyDepth( dstTexture, 0 ) ) throw new ArgumentException( "Source and destination volume texture depth must match!" );

		Backend.CopyTexture( srcTexture, dstTexture, 0, 0, 0, 0 );
	}

	/// <summary>
	/// The slices a copy of one mip moves (<see cref="CopyTexture(Texture, Texture, int, int, int, int)"/>): a volume's depth
	/// at that mip, 1 for any other texture. Checked here, where it's called: a recorded copy only reaches the device later.
	/// </summary>
	internal static int CopyDepth( bool volume, int depth, int mip ) => volume ? Math.Max( 1, depth >> mip ) : 1;

	static int CopyDepth( Texture texture, int mip ) => CopyDepth( texture.Desc, mip );

	/// <summary>The slices a copy of one mip of a texture so described moves (<see cref="CopyDepth(bool, int, int)"/>).</summary>
	internal static int CopyDepth( in CTextureDesc desc, int mip ) => CopyDepth( desc.m_nFlags.HasFlag( RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE ), desc.m_nDepth, mip );

	/// <summary>Compatibility overload that copies one subresource. The legacy mip-count arguments are ignored.</summary>
	[Obsolete( "Use the CopyTexture overload without 'srcMipLevels' and 'dstMipLevels' parameters instead." )]
	public static void CopyTexture( Texture srcTexture, Texture dstTexture, int srcMipSlice = 0, int srcArraySlice = 0, int srcMipLevels = 1, int dstMipSlice = 0, int dstArraySlice = 0, int dstMipLevels = 1 )
	{
		CopyTexture( srcTexture, dstTexture, srcMipSlice, srcArraySlice, dstMipSlice, dstArraySlice );
	}

	/// <summary>
	/// Copies pixel data from one texture to another on the GPU.
	/// The selected levels must match in size and format. Copies requiring streamed data become
	/// visible at a later frame boundary. Until then, draws see the previous contents. A subsequent
	/// copy of the pending level shares the read. A failed read leaves the destination unchanged.
	/// Writing to the destination, including binding it as a render target or generating mips,
	/// cancels a pending copy. Partial writes operate on the previously visible pixels.
	/// Select a mip and array slice independently on each texture.
	/// </summary>
	public static void CopyTexture( Texture srcTexture, Texture dstTexture, int srcMipSlice = 0, int srcArraySlice = 0, int dstMipSlice = 0, int dstArraySlice = 0 )
	{
		ThreadSafe.AssertIsMainThread();
		if ( srcTexture == null ) throw new ArgumentNullException( nameof( srcTexture ) );
		if ( dstTexture == null ) throw new ArgumentNullException( nameof( dstTexture ) );

		if ( srcTexture.ImageFormat != dstTexture.ImageFormat ) throw new ArgumentException( "Source and destination texture format must match!" );

		if ( srcMipSlice < 0 || srcMipSlice >= srcTexture.Mips ) throw new ArgumentException( $"{nameof( srcMipSlice )} out of bounds" );
		if ( dstMipSlice < 0 || dstMipSlice >= dstTexture.Mips ) throw new ArgumentException( $"{nameof( dstMipSlice )} out of bounds" );

		var srcDesc = srcTexture.Desc;
		var dstDesc = dstTexture.Desc;

		if ( srcArraySlice < 0 || srcArraySlice >= srcDesc.ArrayCount ) throw new ArgumentException( $"{nameof( srcArraySlice )} out of bounds" );
		if ( dstArraySlice < 0 || dstArraySlice >= dstDesc.ArrayCount ) throw new ArgumentException( $"{nameof( dstArraySlice )} out of bounds" );

		var srcMipWidth = Math.Max( 1, srcTexture.Width >> srcMipSlice );
		var srcMipHeight = Math.Max( 1, srcTexture.Height >> srcMipSlice );
		var dstMipWidth = Math.Max( 1, dstTexture.Width >> dstMipSlice );
		var dstMipHeight = Math.Max( 1, dstTexture.Height >> dstMipSlice );

		if ( srcMipWidth != dstMipWidth || srcMipHeight != dstMipHeight )
			throw new ArgumentException( "Source and destination texture mip level sizes must match!" );
		if ( CopyDepth( srcTexture, srcMipSlice ) != CopyDepth( dstTexture, dstMipSlice ) )
			throw new ArgumentException( "Source and destination volume texture mip level depths must match!" );

		Backend.CopyTexture( srcTexture, dstTexture, srcMipSlice, srcArraySlice, dstMipSlice, dstArraySlice );
	}

	/// <summary>
	/// Forces the GPU to flush all pending commands and wait for completion.
	/// Useful when you need to ensure GPU work is finished before proceeding.
	/// Can be called outside of a render block.
	/// </summary>
	public static void FlushGPU()
	{
		if ( !Graphics.IsAvailable )
			return;

		(RenderBackend.Default as BorealisVulkanRenderBackend)?.WaitIdle();
	}
}
