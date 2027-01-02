using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Source2.Materials;
using Borealis.Shaders;
using Sandbox.Rendering;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using GpuCommandList = Borealis.Vulkan.CommandList;
using GpuDevice = Borealis.Vulkan.Device;
using GpuFormat = Borealis.Vulkan.Format;
using Num = System.Numerics;
using ProgramType = Borealis.Shaders.ShaderProgramType;
using RenderViewport = NativeEngine.RenderViewport;

namespace Sandbox;

/// <summary>
/// What an external runtime, such as OpenXR, needs of the device: instance and device extensions, and the GPU to use, given
/// the new <c>VkInstance</c>.
/// </summary>
internal sealed record VulkanDeviceRequirements( IReadOnlyList<string> InstanceExtensions, IReadOnlyList<string> DeviceExtensions, Func<nint, nint> PhysicalDevice );

/// <summary>
/// Records engine graphics calls into Borealis command lists. Engine textures and buffers acquire a backing on first use,
/// which the backend releases when the resource or the backend is disposed.
/// </summary>
internal sealed partial class BorealisVulkanRenderBackend : RenderBackend, IDisposable
{
	readonly GpuDevice gpu;
	readonly BackendDevice services;
	readonly ContentFiles files;
	readonly ShaderDrawer drawer;
	readonly GraphicsContext context;
	readonly bool ownsDevice;
	readonly IntPtr uploadKey;
	static int nextKey;

	readonly ConditionalWeakTable<Texture, Backing<TextureHandle>> textures = new();
	readonly ConditionalWeakTable<GpuBuffer, Backing<BufferHandle>> buffers = new();
	// Backings made here (not borrowed): destroyed when their texture is released, or collected without being released
	readonly HashSet<TextureHandle> textureOwners = new();

	// Owned backings whose texture or buffer was collected without being released (their finalizers), freed at the next frame
	readonly System.Collections.Concurrent.ConcurrentQueue<TextureHandle> collectedTextures = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<BufferHandle> collectedBuffers = new();

	/// <summary>Owned backings freed after their texture or buffer was collected without being released, for soaks and tests.</summary>
	internal int CollectedBackingsFreed { get; private set; }
	readonly HashSet<BufferHandle> ownedBuffers = new();
	readonly Dictionary<SamplerState, (SamplerHandle Sampler, int Index)> samplers = new();
	readonly ShadersByPath shaders = new();
	readonly Dictionary<uint, string> names = new();
	readonly ShaderAttributes lowered = new();

	GpuCommandList list;
	GpuCommandList lendNext;
	bool lent;
	readonly BufferHandle pipelineTextures;

	// SetRenderState's material, for the draw after it
	Material pendingMaterial;
	ShaderFile pendingShader;
	RenderAttributes pendingAttributes;

	sealed class Backing<T>( T handle )
	{
		public T Handle = handle;

		/// <summary>
		/// Order in which this backing was made or queued (<see cref="backingGeneration"/>): a deferred release queued
		/// before a texture got a new backing while the render thread drew doesn't release the new backing.
		/// </summary>
		public long Generation;

		/// <summary>
		/// Set for a backing made here: where its handle goes when its engine resource is collected without being released (a
		/// GpuBuffer's or Texture's finalizer doesn't reach this backend), so the device memory goes with it.
		/// </summary>
		public System.Collections.Concurrent.ConcurrentQueue<T> Collected;

		/// <summary>
		/// Whether this backing made its image (textureOwners): only it gives the image up. A borrowed one, of another's image
		/// (a Borealis frame's target, another engine texture's), leaves it to its owner.
		/// </summary>
		public bool Owned;

		~Backing() => Collected?.Enqueue( Handle );
	}

	/// <summary>
	/// Free owned backings whose engine textures and buffers were collected without being released, and images only views
	/// held whose last view was collected.
	/// </summary>
	internal void FreeCollectedBackings()
	{
		NoteCollections();
		var before = CollectedBackingsFreed;
		while ( collectedBuffers.TryDequeue( out var buffer ) )
		{
			if ( !ownedBuffers.Remove( buffer ) ) continue;
			gpu.Destroy( buffer );
			CollectedBackingsFreed++;
		}

		if ( !collectedTextures.IsEmpty || !leases.Ended.IsEmpty )
		{
			lock ( textureOwners )
			{
				while ( collectedTextures.TryDequeue( out var texture ) )
				{
					if ( !textureOwners.Remove( texture ) ) continue;
					if ( LetGoOfImage( texture ) ) CollectedBackingsFreed++;
				}

				EndViewHolds();
			}
		}

		if ( CollectedBackingsFreed != before ) gpu.Breadcrumb( "collected backings destroyed:", CollectedBackingsFreed - before );
	}

	int fullCollectionsSeen;

	/// <summary>A breadcrumb for each full collection that finished since the last frame: its finalizers free GPU memory next.</summary>
	void NoteCollections()
	{
		var full = GC.CollectionCount( GC.MaxGeneration );
		if ( full == fullCollectionsSeen ) return;
		fullCollectionsSeen = full;
		gpu.Breadcrumb( "full managed collections so far:", full );
	}

	/// <summary>Note something rare the engine did in the device's breadcrumbs, for a loss report (<see cref="GpuDevice.Breadcrumb"/>).</summary>
	internal static void Breadcrumb( string what, long detail = 0 ) => (RenderBackend.Default as BorealisVulkanRenderBackend)?.gpu.Breadcrumb( what, detail );

	/// <summary>
	/// Creates a device for engine drawing. Source 2 application and engine names select the matching driver profile,
	/// which affects trilinear filtering on some drivers. <paramref name="required"/> is what an external runtime needs of
	/// the device.
	/// </summary>
	public static BorealisVulkanRenderBackend Create( bool validation = false, Action<DeviceMessage> message = null, bool source2Names = true, bool presentation = false, bool frames = false, bool markers = false, string pipelineCacheFolder = null, bool gpuAssisted = false, bool syncValidation = false, bool gpuAssistedDescriptors = false, bool passMarkers = false, bool gpuDiagnostics = false, string crashDumpFolder = null, VulkanDeviceRequirements required = null )
	{
		using var timing = ProfileScope.Open( "BorealisVulkanRenderBackend.Create" );

		var gpu = GpuDevice.Create( new DeviceOptions
		{
			Profiler = new TraceZones(),
			ApplicationName = source2Names ? "Sbox" : "Borealis",
			EngineName = source2Names ? "Source2" : "Borealis",
			Validation = validation || gpuAssisted || syncValidation || gpuAssistedDescriptors,
			// Descriptor checks validate bindless image layouts but can reset RDNA4 hardware, so they require a separate
			// opt-in.
			GpuAssistedValidation = gpuAssisted || gpuAssistedDescriptors,
			SynchronizationValidation = syncValidation,
			GpuAssistedDescriptorChecks = gpuAssistedDescriptors,
			Presentation = presentation,
			ProgressMarkers = markers,
			PassProgressMarkers = passMarkers,
			HangWatch = frames && Environment.GetEnvironmentVariable( "BOREALIS_HANGWATCH" ) != "0",
			PipelineCacheFolder = pipelineCacheFolder,
			PipelineCacheGeneration = Borealis.Slang.SlangCompiler.Version,
			DeferRecordedShaders = frames && Graphics.DeferGameShaders,
			Message = message,

			InstanceExtensions = required?.InstanceExtensions,
			DeviceExtensions = required?.DeviceExtensions,
			RequiredPhysicalDevice = required?.PhysicalDevice,

			CrashReporter = frames ? BorealisVulkanCrashReports.Instance : null,
			GpuDiagnostics = gpuDiagnostics,
			CrashDumpFolder = crashDumpFolder,

			OptionalInstanceExtensions = frames ? Borealis.Backend.Upscalers.TemporalUpscaler.DlssInstanceExtensions() : null,
			OptionalDeviceExtensions = frames ? Borealis.Backend.Upscalers.TemporalUpscaler.DlssDeviceExtensions : null,
		} );

		Borealis.Source2.Compression.Meshopt.Profiler = gpu.Profiler;

		// Streamed textures' new images swapped in at most once a second, as each swap waits for the GPU
		gpu.ReplaceAfterSeconds = 1;
		try
		{
			return new BorealisVulkanRenderBackend( gpu, ownsDevice: true ) { followsFrames = frames };
		}
		catch ( Exception e )
		{
			// The device was made, what the backend needs next wasn't: a startup failure on its GPU, and the device goes
			var failure = BorealisVulkanStartup.AsStartupFailure( e, gpu );
			gpu.Dispose();
			if ( ReferenceEquals( failure, e ) ) throw;
			throw failure;
		}
	}

	/// <summary>Profiles device work and reports slow pipeline or shader compilation on threads recording a frame.</summary>
	sealed class TraceZones : IDeviceProfiler
	{
		// The render thread's (and job workers') open zones: when each began, or 0 for a zone that isn't a compile
		[ThreadStatic] static long[] started;
		[ThreadStatic] static int depth;

		public void BeginZone( nint name, uint color )
		{
			Sandbox.Utility.ProfilerZones.Begin( name );
			if ( !ThreadSafe.IsRenderThread && !IsJobWorker ) return;

			started ??= new long[16];
			var compile = name == Borealis.Vulkan.Device.PipelineZoneName || name == Borealis.Vulkan.Device.ShaderModuleZoneName;
			if ( depth < started.Length ) started[depth] = compile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			depth++;
		}

		public void EndZone()
		{
			Sandbox.Utility.ProfilerZones.End();
			if ( (!ThreadSafe.IsRenderThread && !IsJobWorker) || depth == 0 ) return;

			depth--;
			if ( depth >= started.Length || started[depth] == 0 ) return;
			var ms = System.Diagnostics.Stopwatch.GetElapsedTime( started[depth] ).TotalMilliseconds;
			var what = Borealis.Vulkan.Device.CurrentCompileName is { Length: > 0 } compileName ? $" ({compileName})" : "";
			if ( !ThreadSafe.IsRenderThread )
			{
				if ( ms > SlowWorkerCompileMs ) Log.Warning( $"{System.Threading.Thread.CurrentThread.Name} took {ms:F1} ms making a pipeline or shader module{what} while recording{FirstStack( ref saidSlowWorkerCompile )}" );
				return;
			}

			System.Threading.Interlocked.Increment( ref renderThreadCompiles );
			RenderThreadCompileTiming.AddMillisecondsFromAnyThread( ms );
			if ( ms > SlowRenderThreadCompileMs ) Log.Warning( $"The render thread waited {ms:F1} ms making a pipeline or shader module{what}, which it should never make{FirstStack( ref saidSlowRenderThreadCompile )}" );
		}
	}

	static long renderThreadCompiles;

	/// <summary>Pipelines and shader modules the render thread made (it should make none), for the tests and stats.</summary>
	internal static long RenderThreadCompiles => System.Threading.Interlocked.Read( ref renderThreadCompiles );

	const double SlowRenderThreadCompileMs = 20;
	static int saidSlowWorkerCompile, saidSlowRenderThreadCompile;

	// The caller's stack the first time a slow make is logged, nothing after
	static string FirstStack( ref int said ) => System.Threading.Interlocked.Exchange( ref said, 1 ) == 0 ? $": at {new System.Diagnostics.StackTrace( 3, false )}" : "";
	const double SlowWorkerCompileMs = 50;

	// The job dispatcher's threads, which record a frame's segments (not the pipeline builders, which compile on purpose)
	static bool IsJobWorker => System.Threading.Thread.CurrentThread.Name?.StartsWith( "JobDispatcher", StringComparison.Ordinal ) == true;
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings RenderThreadCompileTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis render thread compiles" );

	sealed class LoadingDraws
	{
		public int Unseen;
		public int Revealed;
	}

	// A UI device must not initialize scene loading state. In NativeAOT even an empty generic
	// table retains its key type's runtime metadata and the scene's virtual methods.
	static ConditionalWeakTable<Scene, LoadingDraws> loadingDraws => SceneLoadingState.Draws;
	static class SceneLoadingState
	{
		internal static readonly ConditionalWeakTable<Scene, LoadingDraws> Draws = new();
	}

	/// <summary>The loading screen's warm-up render for this scene was submitted.</summary>
	internal static void MarkUnseenRendered( Scene scene )
	{
		if ( scene is not null && loadingDraws.TryGetValue( scene, out var draws ) )
			System.Threading.Interlocked.Increment( ref draws.Unseen );
	}

	/// <summary>The game's cameras drew this scene behind the loading screen.</summary>
	internal static void MarkRevealRendered( Scene scene )
	{
		if ( scene is not null && Revealing == scene && loadingDraws.TryGetValue( scene, out var draws ) )
			System.Threading.Interlocked.Increment( ref draws.Revealed );
	}

	/// <summary>
	/// Use scene loading tasks and visible loading state. A game that mounts a map directly can leave its instance loading
	/// flag set.
	/// </summary>
	internal static bool GameLoading( Scene scene ) => (scene?.IsLoading ?? false) || LoadingScreen.IsVisible || Networking.IsConnecting;

	/// <summary>The most frames it waits for an unseen render once the models are made (a scene with no camera has none).</summary>
	internal static int UnseenRenderWaitFrames { get; set; } = 8;

	const int ContentWaitLimitSeconds = 60;
	const int PipelineWarmupSeconds = 3;

	/// <summary>
	/// Waits behind the loading screen for models, textures and pipelines requested by the scene.
	/// The unseen-render wait is bounded so scenes without a camera can finish.
	/// </summary>
	internal static async Task WaitForContent( Scene scene )
	{
		if ( (RenderBackend.Default as BorealisVulkanRenderBackend)?.services is not { AsyncModels: true } services ) return;
		var draws = loadingDraws.GetOrCreateValue( scene );
		var deadline = TimeSpan.FromSeconds( ContentWaitLimitSeconds );
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var made = false;
		var reported = false;
		var rendersAt = 0;
		ulong madeFrame = 0;
		while ( scene.IsValid )
		{
			var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime( start );
			// A previous run's shaders and common dispatches may never be used by this scene.
			// Keep waiting for requested stages, fallbacks and draws even after the warmup budget expires.
			var compiling = elapsed.TotalSeconds < PipelineWarmupSeconds ? services.CompilingShaders
				: services.CompilingSceneStages || services.Gpu.DeferredPipelines.Pending > 0;
			if ( services.LoadingModels || compiling )
			{
				made = false;
			}
			else
			{
				if ( !made )
				{
					made = true;
					madeFrame = Application.FrameCount;
					rendersAt = System.Threading.Volatile.Read( ref draws.Unseen );
				}

				// Frames, not seconds: a loading frame can take half a second
				var rendered = System.Threading.Volatile.Read( ref draws.Unseen ) != rendersAt || Application.FrameCount - madeFrame >= (ulong)UnseenRenderWaitFrames;
				if ( rendered && !services.StreamingTextures ) break;
			}

			if ( elapsed >= deadline )
			{
				Log.Warning( $"Borealis content wait exceeded {ContentWaitLimitSeconds} seconds (models={services.LoadingModels}, textures={services.StreamingTextures}, {services.DescribeShaderWork()})." );
				break;
			}
			if ( !reported && elapsed.TotalSeconds >= 5 )
			{
				reported = true;
				Log.Info( $"Borealis content still loading (models={services.LoadingModels}, textures={services.StreamingTextures}, {services.DescribeShaderWork()})." );
			}

			await FrameStartWaiters.Next();
		}
	}

	/// <summary>Finishes loading at frame start so the game can tick and render in the same frame.</summary>
	internal static Task BeforeLoadFinishes() => (RenderBackend.Default as BorealisVulkanRenderBackend)?.services is { AsyncModels: true } ? FrameStartWaiters.Next() : Task.CompletedTask;

	/// <summary>Whether the loading screen covers the first game frames while their resources are prepared.</summary>
	internal static bool HoldsReveal => RevealFrames > 0 && !Application.IsEditor && !Application.IsHeadless && !Application.IsUnitTest
		&& (RenderBackend.Default as BorealisVulkanRenderBackend)?.services is { AsyncModels: true } && Sandbox.Engine.GameWindow.Current?.Borealis is not null;

	/// <summary>Frames the game ticks and draws behind the loading screen once its scene has loaded, at least (0: none, the screen goes with the load).</summary>
	internal static int RevealFrames { get; set; } = 2;

	/// <summary>The longest the loading screen stays up for them (<see cref="RevealWhenDrawn(Scene)"/>).</summary>
	internal static double RevealWaitSeconds { get; set; } = 3;

	/// <summary>Maximum seconds to wait after loading for visible envmap probes to capture. Zero disables the wait.</summary>
	internal static double RevealCaptureSeconds { get; set; } = 6;

	/// <summary>
	/// Keeps the loading screen visible while the game draws its first frames and captures visible probes, up to their
	/// deadlines.
	/// Hides the screen at frame start only if it still belongs to this load.
	/// </summary>
	internal static Task RevealWhenDrawn( Scene scene ) => RevealWhenDrawn( scene, ShownFramesStillMaking(), () => EnvmapsUncaptured( scene ) );

	/// <summary>
	/// Finds the active game-window camera during loading, before the scene selects its main camera. Picks as
	/// <see cref="Scene.Camera"/> does.
	/// </summary>
	internal static CameraComponent ShownCamera( Scene scene )
	{
		if ( scene.Camera is { IsValid: true, Active: true, RenderTarget: null, IsSceneEditorCamera: false } main ) return main;
		// The scene index has an allocation-free enumerator.
		CameraComponent best = null;
		foreach ( var camera in scene.Query<CameraComponent>() )
		{
			if ( !camera.Active || camera.RenderTarget is not null || camera.IsSceneEditorCamera ) continue;
			if ( camera.IsBetterMainCameraThan( best ) ) best = camera;
		}

		return best;
	}

	/// <summary>
	/// Whether any of <paramref name="scene"/>'s envmap probes waits for a capture: of those its shown camera sees
	/// (<see cref="EnvmapProbe.InfluenceIn"/>), or of all of them without a camera.
	/// </summary>
	internal static bool EnvmapsUncaptured( Scene scene )
	{
		if ( !scene.IsValid() ) return false;
		var frustum = ShownCamera( scene ) is { } camera ? camera.GetFrustum() : (Frustum?)null;
		foreach ( var envmap in scene.EnvmapProbes() )
		{
			if ( envmap.Dirty && (frustum is not { } seen || envmap.InfluenceIn( seen, out _, out _ )) ) return true;
		}

		return false;
	}

	/// <summary>Tracks outstanding scene resources and draws that waited while their pipelines were made.</summary>
	static Func<bool> ShownFramesStillMaking()
	{
		long seen = -1;
		return () => (RenderBackend.Default as BorealisVulkanRenderBackend)?.services is { } services
			&& StillMaking( services.LoadingModels, services.CompilingSceneStages, services.StreamingTextures, services.Gpu.DeferredPipelines.FramesWithWaits, ref seen );
	}

	/// <summary>
	/// Count frames that waited for a pipeline when checking for pipeline work, rather than pipelines pending: those can belong
	/// to envmap captures outside the visible frame.
	/// </summary>
	internal static bool StillMaking( bool loadingModels, bool compilingStages, bool streamingTextures, long framesWithWaits, ref long seen )
	{
		var waited = seen < 0 || framesWithWaits != seen;
		seen = framesWithWaits;
		return loadingModels || compilingStages || streamingTextures || waited;
	}

	/// <summary>
	/// <see cref="RevealWhenDrawn(Scene)"/>, with what says the frames still make something given, and what says envmap probes
	/// still wait for their first capture (null: none do).
	/// </summary>
	internal static async Task RevealWhenDrawn( Scene scene, Func<bool> making, Func<bool> waitsForCaptures = null )
	{
		var change = LoadingScreen.Changes;
		var draws = loadingDraws.GetOrCreateValue( scene );
		var last = System.Threading.Volatile.Read( ref draws.Revealed );
		var start = 0L;
		var drawn = 0;
		var ready = 0;
		revealing = scene;
		try
		{
			while ( drawn < RevealFrames || ready < 2 )
			{
				await FrameStartWaiters.Next();
				if ( LoadingScreen.Changes != change ) return;

				// Timed from the first frame after the load's: that one finishes the load (a second or two with an empty cache)
				if ( start == 0 ) start = System.Diagnostics.Stopwatch.GetTimestamp();
				var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;
				var capturing = waitsForCaptures is not null && elapsed < RevealCaptureSeconds && scene.IsValid() && waitsForCaptures();
				if ( !scene.IsValid() || elapsed >= RevealWaitSeconds && !capturing ) break;
				var count = System.Threading.Volatile.Read( ref draws.Revealed );
				if ( count == last ) continue;

				drawn += count - last;
				last = count;
				ready = making() || capturing ? 0 : ready + 1;
			}

			LoadingScreen.IsVisible = false;
		}
		finally
		{
			if ( Revealing == scene ) revealing = null;
		}
	}

	/// <summary>The loaded scene drawing behind the loading screen. It uses the normal camera and render-thread path.</summary>
	internal static Scene Revealing => revealing;
	static volatile Scene revealing;

	/// <summary>Validation errors the device has reported.</summary>
	public int ValidationErrors => gpu.ValidationErrors;

	bool followsFrames;
	ulong frame;

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings FrameStartTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan frame start" );

	internal void FollowFrame()
	{
		// Report device loss even inside a borrowed block.
		BorealisVulkanDeviceLost.Check( gpu );
		if ( !followsFrames ) return;
		if ( ForceFaultFrame > 0 && !forcedFault && (ulong)Application.FrameCount >= ForceFaultFrame ) ForceFault();
		if ( lendNext is not null && !Overlapping ) return;

		JoinFrameThread();
		if ( frame >= Application.FrameCount ) return;
		using var timing = FrameStartTiming.Scope();
		frame = Application.FrameCount;
		SubmitUploads();
		FreeModelGeometry();
		FreeCollectedBackings();
		TakeReplacedShaders();
		LimitAnisotropy();
		LimitTextureSize();
		BiasMips( Application.FrameCount );

		// Behind a loading screen nobody watches the frames: what a map loads is made and streamed with bigger budgets
		services.LoadShadowFilterQuality = Rendering.ShadowMapper.ShadowFilter;
		services.Loading = GameLoading( Sandbox.Engine.GlobalContext.Game?.ActiveScene );
		services.BeginFrame();
		PublishCopies();
		TimeFrame();
		if ( frame % PipelineCacheSaveFrames == 0 ) FlushPipelineCache();
	}

	/// <summary>
	/// Injects a GPU page fault at or after the requested engine frame. Requires <c>-borealisvulkan-bufferaddresses</c>.
	/// </summary>
	static readonly ulong ForceFaultFrame = (ulong)Math.Max( Sandbox.Utility.CommandLine.GetSwitchInt( "-borealisvulkan-forcefault", 0 ), 0 );

	bool forcedFault;

	void ForceFault()
	{
		forcedFault = true;
		Log.Warning( $"Borealis.Vulkan: losing the device on purpose at frame {Application.FrameCount} (-borealisvulkan-forcefault)" );
		try { gpu.ForceGpuFault(); }
		catch ( Exception e ) { Log.Warning( $"Borealis.Vulkan: no forced fault: {e.Message}" ); }
	}

	[ConVar( "r_borealis_forward_wave32", Help = "Use 32-lane subgroups for opaque Borealis surface shaders on supported AMD GPUs." )]
	internal static bool ForwardWave32
	{
		get => SurfaceShaders.ForwardWave32;
		set => SurfaceShaders.ForwardWave32 = value;
	}

	/// <summary>
	/// Native's <c>r_max_anisotropy</c> (its render device's, which Borealis.Vulkan runs without): the texture quality
	/// profiles and the player's saved setting set it.
	/// </summary>
	[ConVar( "r_max_anisotropy", Saved = true, Min = 1, Max = 16, Help = "Clamp max anisotropic filtering to this maximum (1 disables anisotropic filtering)." )]
	internal static int MaxAnisotropy { get; set; } = 4;

	int anisotropyChanges = -1;

	/// <summary>
	/// Every sampler's anisotropy at most the player's <c>r_max_anisotropy</c> (native's default 4), as native clamps each
	/// anisotropic sampler to it; read again when a convar changed, before anything records in the frame.
	/// </summary>
	void LimitAnisotropy()
	{
		var changes = ConVarSystem.Changes;
		if ( changes == anisotropyChanges ) return;
		anisotropyChanges = changes;
		gpu.SetAnisotropyLimit( ConVarSystem.GetFloat( "r_max_anisotropy", 4, true ) );
	}

	[ConVar( "r_texture_stream_max_resolution", Help = "Largest side of the finest mip streamed textures may hold. -1 for any." )]
	internal static int TextureMaxResolution { get; set; } = -1;

	void LimitTextureSize() => services.TextureMaxSide = TextureMaxResolution;

	float mipBias;
	ulong mipBiasFrame;

	/// <summary>
	/// A temporal upscaler running this frame asks for its texture mip bias (native's <c>SetTextureGlobalMipLODBias</c>):
	/// the samplers take it at the start of the next frame (<see cref="GpuDevice.SetGlobalMipBias"/>), as native's device
	/// rebuilds its samplers between frames.
	/// </summary>
	internal void RequestMipBias( float bias )
	{
		mipBias = bias;
		mipBiasFrame = Application.FrameCount;
	}

	/// <summary>
	/// The mip bias a temporal upscaler asked for within the last two frames, or none, as native drops its upscaler (and the
	/// bias) once no view has used it for two frames; before anything records in the frame.
	/// </summary>
	void BiasMips( ulong frameCount )
	{
		var bias = mipBiasFrame > 0 && frameCount - mipBiasFrame <= 2 ? mipBias : 0.0f;
		gpu.SetGlobalMipBias( bias );
	}

	// The GPU's busy time per device frame: a pass timer over every list (Borealis's and the engine's blocks), read back
	// once the GPU is past the frame. Someone else's timer (a lab's, a probe's) replaces it while it's set.
	Borealis.Backend.PassTimer busyTimer;
	List<Borealis.Backend.PassTimer.Timing> busyTimings = new(), publishedTimings = new();
	readonly List<Borealis.Backend.PassTimer.TickTiming> busyTicks = new(), captureTicks = new();
	readonly List<GpuCaptureFrame> captureFrames = new();

	/// <summary>
	/// The lists and passes of the device frame <see cref="GpuBusyFrame"/>, in the order they began on the GPU: what the
	/// dev tools' GPU passes show (<see cref="Sandbox.Diagnostics.GpuProfilerStats"/>). Replaced as a later frame is read.
	/// </summary>
	internal IReadOnlyList<Borealis.Backend.PassTimer.Timing> GpuBusyTimings => publishedTimings;

	/// <summary>
	/// The GPU's busy time in a recent device frame, in milliseconds: every list's execution added up, the engine's blocks
	/// and Borealis's frames, without the time the GPU waited between them. Null without timestamps. As native's GPU frame time.
	/// </summary>
	public double? GpuBusyMs { get; private set; }

	/// <summary>Which device frame <see cref="GpuBusyMs"/> was (the engine frame it followed).</summary>
	public ulong GpuBusyFrame { get; private set; }

	/// <summary>
	/// A device frame read for a profiler capture: its <paramref name="Count"/> scopes in device ticks, a device tick and its
	/// <see cref="System.Diagnostics.Stopwatch"/> time sampled together after (null where the device can't), when the frame
	/// began on the host in Stopwatch ticks, and its busy time.
	/// </summary>
	internal readonly record struct GpuCaptureFrame( int Count, (ulong Device, long Host)? Clock, long Began, double BusyMs );

	// Frames a capture hasn't taken yet, at most, and the scopes of those past it
	const int MaxCaptureFrames = 64;
	int captureLost;

	/// <summary>
	/// Move the frames read since the last call, while a profiler capture wants GPU passes
	/// (<see cref="Sandbox.Diagnostics.Profiler.WantsGpuTimings"/>), into <paramref name="frames"/>, and their scopes in order into <paramref name="ticks"/>.
	/// Returns the scopes of frames dropped because too many were waiting.
	/// </summary>
	internal int TakeCaptureFrames( List<GpuCaptureFrame> frames, List<Borealis.Backend.PassTimer.TickTiming> ticks )
	{
		lock ( GpuBusyLock )
		{
			frames.AddRange( captureFrames );
			ticks.AddRange( captureTicks );
			captureFrames.Clear();
			captureTicks.Clear();
			var lost = captureLost;
			captureLost = 0;
			return lost;
		}
	}

	/// <summary>Minimum interval between timing readbacks when both the GPU profiler and GPU counter capture are inactive.</summary>
	internal const int BusyReadFrames = 8;

	/// <summary>The first device frame the next read of <see cref="GpuBusyMs"/> may take (<see cref="NextBusyRead"/>).</summary>
	long busyReadFrom;

	/// <summary>Returns the next eligible device frame after a successful timing read.</summary>
	internal static long NextBusyRead( long read, bool everyFrame ) => read + (everyFrame ? 1 : BusyReadFrames);

	/// <summary>Held while <see cref="GpuBusyTimings"/> is swapped for a later frame's, and by whoever reads it.</summary>
	internal readonly System.Threading.Lock GpuBusyLock = new();

	void TimeFrame()
	{
		// The last frame's read has finished before its slot can be begun again
		FinishBusyRead();
		UpdateGpuBound();

		if ( busyTimer is null )
		{
			if ( services.PassTimer is not null || !gpu.Capabilities.Timestamps ) return;
			// -pass-stats: each pass also counts primitives and shader invocations, whose queries cost time, so not for timing
			busyTimer = new Borealis.Backend.PassTimer( gpu, statistics: Sandbox.Utility.CommandLine.HasSwitch( "-pass-stats" ) );
		}

		services.PassTimer ??= busyTimer;
		if ( services.PassTimer != busyTimer ) return;

		// Some drivers resolve a counter heap for each timestamp. Sample only list boundaries unless a capture needs
		// individual passes.
		var everyFrame = Sandbox.Diagnostics.GpuProfilerStats.Enabled || counterTimeline is not null;
		busyTimer.ListsOnly = !everyFrame;
		// Only where passes are looked at one by one, not for telemetry or the dev tools' other tabs, whose GPU time should
		// be the frames players draw
		busyTimer.SplitRendering = Sandbox.Diagnostics.DevTools.IsCollecting( "rendering" ) || Sandbox.Diagnostics.Profiler.WantsGpuTimings;
		if ( everyFrame ) timedFrame = 0;
		if ( everyFrame || (timedFrame == 0 && (long)frame >= busyReadFrom) )
		{
			busyTimer.BeginFrame( (long)frame );
			if ( !everyFrame ) timedFrame = (long)frame;
		}
		else
		{
			busyTimer.SkipFrame();
		}

		// The GPU has finished with the slot this far behind. The worker reads it before the next frame can reuse it.
		var done = (long)frame - (Borealis.Backend.PassTimer.Slots - 1);
		if ( everyFrame )
		{
			if ( done <= 0 || done < busyReadFrom ) return;
			busyReadFrame = done;
		}
		else
		{
			if ( timedFrame == 0 || done < timedFrame ) return;
			busyReadFrame = timedFrame;
			timedFrame = 0;
		}

		busyReadCaller = Environment.CurrentManagedThreadId;
		busyReadTicks = Sandbox.Diagnostics.Profiler.WantsGpuTimings;
		busyReading = true;
		busyRead = JobDispatcher.Begin( 1, this, static ( backend, _ ) => backend.ReadBusy(), itemsPerBatch: 1 );
	}

	// The frame timed for the next read when frames aren't timed every one, 0 for none
	long timedFrame;

	JobHandle busyRead;
	bool busyReading;
	long busyReadFrame;
	bool busyReadOk;
	bool busyReadTicks;
	int busyReadCaller;

	/// <summary>Busy timer reads that ran on a worker rather than the thread that started the frame, for the tests.</summary>
	internal long BusyReadsElsewhere { get; private set; }

	// On a worker: read the frame TimeFrame asked for and publish it
	void ReadBusy()
	{
		using var zone = global::Borealis.Zones.GpuTimingsRead.Start();
		if ( Environment.CurrentManagedThreadId != busyReadCaller ) BusyReadsElsewhere++;
		busyReadOk = busyTimer.TryRead( busyReadFrame, busyTimings, busyReadTicks ? busyTicks : null );
		if ( !busyReadOk ) return;
		(ulong, long)? clock = busyReadTicks && gpu.TryCalibrate( out var deviceTicks, out var hostTicks ) ? (deviceTicks, hostTicks) : null;

		var busy = 0.0;
		foreach ( var timing in busyTimings )
		{
			if ( timing.Kind == Borealis.Backend.PassTimer.ScopeKind.List ) busy += timing.Ms;
		}

		lock ( GpuBusyLock )
		{
			GpuBusyMs = busy;
			GpuBusyFrame = (ulong)busyReadFrame;
			if ( counterTimeline is not null ) AddCounterTimeline( busyTimings );
			(busyTimings, publishedTimings) = (publishedTimings, busyTimings);
			if ( !busyReadTicks )
			{
				captureFrames.Clear();
				captureTicks.Clear();
				captureLost = 0;
			}
			else if ( captureFrames.Count < MaxCaptureFrames )
			{
				captureFrames.Add( new( busyTicks.Count, clock, busyTimer.BeganTicks( busyReadFrame ), busy ) );
				captureTicks.AddRange( busyTicks );
			}
			else captureLost += busyTicks.Count;
		}
	}

	/// <summary>
	/// Wait for the busy timer's read started last frame, if one was, and take when the next may be: before the timer begins
	/// another frame, and before it goes.
	/// </summary>
	void FinishBusyRead()
	{
		if ( !busyReading ) return;
		busyReading = false;
		var handle = busyRead;
		busyRead = default;
		handle.Join();

		// Every frame while the dev tools' GPU view or a GPU counter capture (r_gpucounters) reads them
		if ( busyReadOk ) busyReadFrom = NextBusyRead( busyReadFrame, Sandbox.Diagnostics.GpuProfilerStats.Enabled || counterTimeline is not null );
	}

	/// <summary>
	/// Whether recent frames are GPU-bound enough to overlap work with async compute. Defaults to true until timestamps are
	/// available.
	/// </summary>
	internal bool GpuBound { get; private set; } = true;

	long boundTicks, boundSlotWaits;
	double boundFrameMs, boundSlotWaitShare;
	ulong boundBusyFrame;

	void UpdateGpuBound()
	{
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		var waits = gpu.FrameSlotWaitTicks;
		if ( boundTicks != 0 )
		{
			var ticks = now - boundTicks;
			var ms = ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

			// A hitch (a load, a breakpoint) says nothing about steady frames
			if ( ms > 0 && ms < 100 )
			{
				var waitShare = (double)(waits - boundSlotWaits) / ticks;
				boundFrameMs = boundFrameMs == 0 ? ms : boundFrameMs + (ms - boundFrameMs) * 0.1;
				boundSlotWaitShare += (waitShare - boundSlotWaitShare) * 0.1;
			}
		}

		boundTicks = now;
		boundSlotWaits = waits;

		// Hysteresis keeps frames near the thresholds on the same async compute plan.
		if ( GpuBusyMs is not { } busy || GpuBusyFrame == boundBusyFrame || boundFrameMs <= 0 ) return;
		boundBusyFrame = GpuBusyFrame;
		var busyShare = busy / boundFrameMs;
		GpuBound = GpuBound ? busyShare >= 0.7 || boundSlotWaitShare >= 0.02 : busyShare >= 0.85 || boundSlotWaitShare >= 0.1;
	}

	const ulong PipelineCacheSaveFrames = 900;

	System.Threading.SemaphoreSlim pipelineCacheSave = new( 1, 1 );

	/// <summary>Queues a pipeline cache save on a worker unless one is already pending.</summary>
	internal void FlushPipelineCache()
	{
		var gate = System.Threading.Volatile.Read( ref pipelineCacheSave );
		if ( gate is null || gpu.PipelineCachePath is null || !gate.Wait( 0 ) ) return;

		// Reuse the work item for periodic saves.
		bool queued = false;
		try
		{
			queued = System.Threading.ThreadPool.UnsafeQueueUserWorkItem( pipelineCacheSaver ??= new PipelineCacheSaver( this, gate ), preferLocal: false );
		}
		finally
		{
			if ( !queued ) gate.Release();
		}
	}

	PipelineCacheSaver pipelineCacheSaver;

	sealed class PipelineCacheSaver( BorealisVulkanRenderBackend backend, System.Threading.SemaphoreSlim gate ) : System.Threading.IThreadPoolWorkItem
	{
		public void Execute()
		{
			try
			{
				backend.gpu.SavePipelineCache();
				backend.services.SavePipelineManifest();
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Saving the pipeline cache failed: {e.Message}" );
			}
			finally
			{
				gate.Release();
			}
		}
	}

	/// <summary>Finds the physical path of a compiled asset in the game or menu mounts. Package files are named by hash.</summary>
	internal static string MountedFile( string path ) => MountedFile( path, out _ );

	/// <summary>Reports mount read failures so the caller can retry a lookup.</summary>
	internal static string MountedFile( string path, out bool failed )
	{
		failed = false;
		foreach ( var context in (Sandbox.Engine.GlobalContext[])[Sandbox.Engine.GlobalContext.Game, Sandbox.Engine.GlobalContext.Menu] )
		{
			if ( context?.FileMount is not { } mount ) continue;
			try
			{
				if ( mount.FileExists( path ) && mount.GetFullPath( path ) is { } full ) return full;
			}
			catch ( System.IO.IOException )
			{
				failed = true;
			}
		}

		return null;
	}

	/// <summary>
	/// The engine's content: in its own folder, where the rest of what it reads is, else found from <paramref name="start"/>
	/// (the executable's folder unless given) or above it. It has no folders when neither has <c>core/shaders</c>.
	/// </summary>
	internal static ContentFiles FindGame( string start = null )
	{
		// Its own folder first: the search goes up to the drive's root, so it'd take any core/shaders above the executable
		if ( EngineFileSystem.Root is { } root && root.DirectoryExists( "/core/shaders" ) ) start = root.GetFullPath( "/" );
		return ContentFiles.FindGame( start );
	}

	BorealisVulkanRenderBackend( GpuDevice gpu, bool ownsDevice )
	{
		this.gpu = gpu;
		this.ownsDevice = ownsDevice;
		files = FindGame();
		// A mount change during lookup makes the result temporary.
		var content = files;
		files.Resolve = path =>
		{
			var found = MountedFile( path, out var failed );
			if ( failed ) content.ResolveFailed();
			return found;
		};
		files.ResolveSource = path =>
		{
			var found = MountedSource( path, out var failed );
			if ( failed ) content.ResolveFailed();
			return found;
		};
		files.SourcesVersion = MountsVersion;

		// Slang that game code compiled (Shader.CompileAsync), found by its name under compiled/
		System.IO.Directory.CreateDirectory( Sandbox.Engine.Shaders.GameShaders.SlangFolder );
		files.AddFallback( Sandbox.Engine.Shaders.GameShaders.SlangFolder );
		services = new BackendDevice( gpu, files );
		// The source-authoring switch must never enable on-demand compilation in a shipped game.
		if ( Application.IsRetail && !Application.IsEditor && !Application.IsUnitTest )
			services.Passes.UseOffline = services.Surfaces.UseOffline = true;
		services.Shaders.Unloaded = message => Log.Warning( $"Borealis.Vulkan: {message}" );

		// Invalidate cached shader lookups when watched sources or compiled shaders change.
		Action<string> libraryWritten = services.Shaders.FileWritten;
		shaderFileWritten = path => ShaderFileWritten( path, libraryWritten );
		BaseFileSystem.FileWritten += shaderFileWritten;
		services.Passes.Error = message => Log.Warning( $"Borealis.Vulkan: {message}" );
		services.Passes.Info = message => Log.Info( message );
		services.Surfaces.Info = message => Log.Info( message );
		services.Surfaces.Error = message => Log.Warning( $"Borealis.Vulkan: {message}" );
		services.Warn = message => Log.Warning( message );
#if !RETAIL
		// Development builds check what draws and dispatches bind against their shaders, once a variant and attribute set
		ShaderDrawer.CheckBindingsByDefault = true;
		StringToken.KeepLiteralNames = true;
		BindingChecks.DefaultReport = message => Log.Warning( $"Borealis.Vulkan: {message}" );
#endif
		drawer = new ShaderDrawer( services );
		context = new GraphicsContext( gpu, drawer, null ) { Warn = message => Log.Warning( message ) };

		// What command lists record their blits and dispatches reading (StageInputs.SunShadows), from the shader files this reads
		MaterialSunShadows.Resolve = ReadsSunShadowsOffSurfaces;
		MaterialStencil.Resolve = NeedsStencil;

		// The frame's pipeline textures (ambient occlusion's and reflections' results) by bindless index, 0 for none: what
		// Source 2's scene system keeps per frame (PipelineTextureSlot)
		pipelineTextures = gpu.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "Pipeline textures" } );
		gpu.WriteBuffer<uint>( pipelineTextures, [0, 0, 0, 0] );
		gpu.SetBindlessBuffer( ShaderAbi.BindlessPipelineTextures, pipelineTextures );
		uploadKey = new IntPtr( -1 - System.Threading.Interlocked.Increment( ref nextKey ) );
		Register( this );
	}

	/// <summary>The device everything records on.</summary>
	public GpuDevice Device => gpu;

	/// <summary>The context blocks record through.</summary>
	public GraphicsContext Context => context;

	/// <summary>
	/// The renderer services draws bind through: the device's shaders, placeholders and material objects, shared with
	/// Borealis's scene on this device.
	/// </summary>
	public BackendDevice Services => services;

	/// <summary>Bind through material objects (the default); off binds by reflection every draw, for comparisons.</summary>
	public bool MaterialObjects
	{
		get => drawer.MaterialObjects;
		set => drawer.MaterialObjects = value;
	}

	/// <summary>Material objects made, sets written through them and held now, and draws that fell back to reflection.</summary>
	public (int Objects, int SetsWritten, int SetsHeld, int Fallbacks) MaterialObjectStats
	{
		get
		{
			var (objects, written, held) = drawer.MaterialObjectStats;
			return (objects, written, held, drawer.Fallbacks);
		}
	}

	//
	// Blocks and resources
	//

	public override RenderAttributes BeginBlock()
	{
		// Joined first: while the render thread draws, the block recording is its own
		FollowFrame();
		if ( list is not null ) throw new InvalidOperationException( "A Borealis.Vulkan block is already recording." );

		TrackWorkerTextures();
		WriteWorkerUpdates();
		WriteSheets();
		// A block recording into the list of uploads (BeginUpdateWork) goes in it, not after it
		if ( !inUploads ) SubmitUploads();
		PollReadbacks();
		lent = lendNext is not null;
		list = lendNext ?? gpu.BeginCommandList( QueueType.Graphics, "Graphics block" );
		if ( !lent ) list.WaitForPipelines = services.WaitsForAllPipelines || CameraComponent.DrawsWaitForPipelines;
		lendNext = null;
		try
		{
			presentTo = null;
			context.Begin( list );
			pendingShader = null;
			pendingAttributes = null;

			// Timed with Borealis's lists when a pass timer is on (diagnostics): the engine's own blocks, not lent ones
			if ( !lent && services.PassTimer is { } timer )
			{
				timer.ResetIn( list );
				blockTimer = timer.Begin( list, "Engine block", Borealis.Backend.PassTimer.ScopeKind.List );
			}
			else blockTimer = -1;

			// One set for every block, emptied as each starts: blocks don't overlap
			reusedBlockAttributes ??= RenderAttributes.CreateManaged();
			reusedBlockAttributes.Clear();
			return blockAttributes = reusedBlockAttributes;
		}
		catch
		{
			if ( !lent ) list.Discard();
			list = null;
			lent = false;
			throw;
		}
	}

	int blockTimer = -1;

	/// <summary>The pass timer the frame's lists are timed by, if any: engine scopes inside them time themselves with it.</summary>
	internal Borealis.Backend.PassTimer ScopeTimer => services.PassTimer;

	/// <summary>Starts a named GPU timing scope inside the current command list if pass timing is enabled.</summary>
	internal TimedScope BeginTimed( string name )
	{
		if ( list is null || services.PassTimer is not { } timer ) return default;
		return new TimedScope( list, timer.Begin( list, name, Borealis.Backend.PassTimer.ScopeKind.Own, count: false ) );
	}

	/// <summary>End a scope <see cref="BeginTimed"/> began, while its list is still the one recording.</summary>
	internal void EndTimed( TimedScope scope )
	{
		if ( scope.List is null || scope.Id < 0 || scope.List != list ) return;
		services.PassTimer?.End( list, scope.Id );
	}

	/// <summary>A scope <see cref="BeginTimed"/> began: its list and its pass timer scope.</summary>
	internal readonly record struct TimedScope( GpuCommandList List, int Id );

	/// <summary>
	/// After the last frame: drop what the last block and draw were given, which would hold their textures and material
	/// past their owners, and the sheet cache. Blocks remake the set as they start, and sheets are written again when asked for.
	/// </summary>
	internal void ReleaseFrameState()
	{
		pendingAttributes = null;
		pendingMaterial = null;
		pendingShader = null;
		blockAttributes = null;
		reusedBlockAttributes = null;
		drawer.ReleasePass();
		ReleaseModelAttributes();
		ReleaseGameDrawSets();
		ReleaseSheets();
		// The last few materials looked up hold them past the leak check at shutdown
		Array.Clear( nameKeys );
		Array.Clear( nameValues );
		Array.Clear( backingKeys );
		Array.Clear( backingValues );
	}

	// The block's attributes, which a draw's own are layered over, as Source 2's contexts layer them
	RenderAttributes blockAttributes, reusedBlockAttributes;

	/// <summary>Records the next block into the supplied list. Its owner submits it.</summary>
	internal void LendNextBlock( GpuCommandList list ) => lendNext = list;

	/// <summary>Binds the frame view set so draws and dispatches can read its environment, lights, clusters and shadows.</summary>
	internal void BindViewSet( BindingSetHandle viewSet )
	{
		if ( list is not null && viewSet.IsValid ) list.SetViewSet( viewSet );
	}

	/// <summary>
	/// The context whose lent list a custom object's block records into while a draw census runs, so its model draws are
	/// counted there (<see cref="BackendContext.CensusGameDraw"/>); null otherwise.
	/// </summary>
	internal BackendContext CensusContext { get; set; }

	/// <summary>
	/// Draw with a lent frame's transform buffer as <c>g_TransformBuffer</c> (under the draws' own attributes) and its instance
	/// ids at <paramref name="offset"/> bytes (<see cref="ShaderDrawer.InstanceIds"/>), as a custom object inside Borealis's
	/// frame draws on Source 2. Default handles stop.
	/// </summary>
	internal void LendInstances( BufferHandle transforms, BufferHandle ids, long offset, Borealis.Gpu.TransformBuffer objectFrame = null )
	{
		lentTransforms = transforms;
		lentIds = ids;
		lentObjectFrame = objectFrame;
		drawer.InstanceIds = (ids, offset);
	}

	// The lent frame's instance ids, and the frame's transforms when they start at an object's own instance (a custom
	// object's, bound for it): a count of instances is that object's. Null where no object's is bound (draw callbacks)
	BufferHandle lentIds;
	Borealis.Gpu.TransformBuffer lentObjectFrame;

	/// <summary>
	/// <paramref name="count"/> copies of <paramref name="slot"/> as an instance id stream, in the list's upload memory: every
	/// instance of a draw reads the object's transform.
	/// </summary>
	(BufferHandle Buffer, long Offset) RepeatedIds( int slot, int count )
	{
		var upload = Recording.AllocateUpload( count * sizeof( uint ), sizeof( uint ) );
		System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( upload.Data )[..count].Fill( (uint)slot );
		return (upload.Buffer, upload.Offset);
	}

	BufferHandle lentTransforms;

	/// <summary>The depth range draws map to (<see cref="ShaderDrawer.DepthRange"/>): a lent frame's, else 0 to 1.</summary>
	internal (float Min, float Max) DepthRange
	{
		get => drawer.DepthRange;
		set => drawer.DepthRange = value;
	}

	/// <summary>
	/// The shader mode draws take by name (<see cref="GraphicsContext.Mode"/>): <c>Depth</c> where a custom object draws into
	/// a shadow map or the depth prepass. Null draws each shader's first mode.
	/// </summary>
	internal string DrawMode
	{
		get => context.Mode;
		set => context.Mode = value;
	}

	/// <summary>The depth bias of draws into depth alone (<see cref="ShaderDrawer.DepthBias"/>): a shadow map's.</summary>
	internal (int Constant, float Slope) DepthBias
	{
		get => drawer.DepthBias;
		set => drawer.DepthBias = value;
	}

	/// <summary>Write a GPU timestamp in this block's list (<see cref="GraphicsContext.WriteTimestamp"/>).</summary>
	internal void WriteTimestamp( TimestampQueries queries, int index, PipelineStage stage, int reset = 0 )
	{
		_ = Recording;
		context.WriteTimestamp( queries, index, stage, reset );
	}


	/// <summary>
	/// Name <paramref name="texture"/> as the frame's pipeline texture in <paramref name="slot"/> (<c>PipelineTextureSlot</c>)
	/// for what draws after, in this block's list, as Source 2's scene system does for ambient occlusion's result.
	/// </summary>
	internal void SetPipelineTexture( int slot, Texture texture )
	{
		_ = Recording;
		Span<uint> index = [(uint)TextureIndex( texture )];
		if ( list.Queue == QueueType.Compute ) computeSlots |= 1 << slot;
		context.MemoryBarrier();
		context.UpdateBuffer( pipelineTextures, MemoryMarshal.AsBytes( index ), slot * 4 );
	}

	// Pipeline texture slots set on the async compute queue since the last clear (ambient occlusion, run early)
	int computeSlots;

	/// <summary>
	/// Name no pipeline textures for what draws after, in this block's list: what a frame starts with. Slots the async compute
	/// queue set for this frame (<see cref="SetPipelineTexture"/> in a compute block, before the frame's first stage) are left
	/// as they are: that queue may be writing them while this one clears.
	/// </summary>
	internal void ClearPipelineTextures()
	{
		_ = Recording;
		context.MemoryBarrier();
		if ( computeSlots == 0 ) context.UpdateBuffer( pipelineTextures, stackalloc byte[16], 0 );
		else
		{
			Span<byte> none = stackalloc byte[4];
			for ( int slot = 0; slot < 4; slot++ )
			{
				if ( (computeSlots & (1 << slot)) == 0 ) context.UpdateBuffer( pipelineTextures, none, slot * 4 );
			}
		}

		computeSlots = 0;
	}

	public override void EndBlock()
	{
		try
		{
			FlushGameDraws();
			context.FinishReadable();
			if ( blockTimer >= 0 ) services.PassTimer?.End( list, blockTimer );
			blockTimer = -1;
			if ( inUploads )
			{
				// Read back once the uploads are submitted, with the work before and after it in their list
				uploadReadbacks.AddRange( blockReadbacks );
				blockReadbacks.Clear();
				uploads?.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
				written.Clear();
			}
			else
			{
				var finished = list;
				list = null;

				// A wait on the submit lock can run queued continuations. Graphics is still active here,
				// but a compute dispatch from a continuation would have no list to record into.
				using var noContext = NoSyncContext.Enter();

				// Batch the list with the next queue submission, unless it recorded an async readback that should start on the GPU now.
				var submitted = lent ? default : presentTo is null && services.BatchSubmits && blockReadbacks.Count == 0 ? gpu.SubmitLater( finished ) : gpu.Submit( finished, default, presentTo );
				SubmittedReadbacks( blockReadbacks, submitted );
			}
		}
		finally
		{
			if ( !lent ) list?.Discard();
			inUploads = false;
			// A viewport's depth range set in a block of its own ends with it (a lent frame keeps its own)
			if ( !lent ) DepthRange = (0, 1);
			list = null;
			lent = false;
			presentTo = null;
			pendingAttributes = null;
			pendingMaterial = null;
			pendingLayout = null;
			blockAttributes = null;
			drawer.Material = null;
		}
	}

	// Whether the block recording records into the list of uploads (BeginUpdateWork)
	bool inUploads;

	/// <summary>Blocks the game asked for outside one, recorded with the uploads rather than submitted each, for the tests.</summary>
	internal int UpdateWorkRecorded { get; private set; }

	/// <summary>
	/// Records main-thread work outside a block in the upload list. Buffer writes, dispatches, painting and readbacks
	/// observe call order.
	/// </summary>
	internal override Graphics.Scope BeginUpdateWork()
	{
		FromMain();
		if ( list is not null || lendNext is not null || !ThreadSafe.IsMainThread ) return Graphics.Scope.CreateOn( this );

		var into = UploadList();
		into.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
		written.Clear();
		lendNext = into;
		inUploads = true;
		UpdateWorkRecorded++;
		try
		{
			return Graphics.Scope.CreateOn( this );
		}
		catch
		{
			lendNext = null;
			inUploads = false;
			throw;
		}
	}

	SwapChain presentTo;
	readonly Dictionary<SwapChain, ulong> acquiredIn = new();

	/// <summary>
	/// Call before a swap chain acquires: a second acquire in one device frame (a window drawn twice in an engine frame,
	/// from a resize) starts the next device frame, since each frame slot has one acquire semaphore per swap chain.
	/// </summary>
	public void BeforeAcquire( SwapChain swapChain )
	{
		// The frame has to have started before the acquire, so the acquire's semaphore belongs to the frame whose submit
		// waits on it
		FollowFrame();
		if ( acquiredIn.TryGetValue( swapChain, out var last ) && last == gpu.FrameNumber )
		{
			SubmitUploads();
			services.BeginFrame();
			PublishCopies();
		}

		acquiredIn[swapChain] = gpu.FrameNumber;
	}

	/// <summary>Forget a swap chain that's going away.</summary>
	public void Forget( SwapChain swapChain ) => acquiredIn.Remove( swapChain );

	/// <summary>
	/// How a game window presents with vsync off: <see cref="PresentMode.Immediate"/>, or what the environment variable
	/// <c>BOREALIS_NOVSYNC_MODE</c> asks for (<c>mailbox</c>, <c>latest</c> for <see cref="PresentMode.FifoLatestReady"/>, <c>fifo</c>),
	/// for comparing present modes in device-loss repros.
	/// </summary>
	internal static PresentMode NoVSyncMode { get; } = System.Environment.GetEnvironmentVariable( "BOREALIS_NOVSYNC_MODE" )?.ToLowerInvariant() switch
	{
		"mailbox" => PresentMode.Mailbox,
		"fifo" => PresentMode.Fifo,
		"latest" => PresentMode.FifoLatestReady,
		_ => PresentMode.Immediate,
	};

	/// <summary>
	/// A swap chain on a window, presenting with vsync or as soon as it can.
	/// </summary>
	public SwapChain CreateSwapChain( SurfaceSource surface, int width, int height, bool vsync, bool allowFullScreenExclusive = false ) => gpu.CreateSwapChain( new SwapChainInfo
	{
		Surface = surface,
		Width = width,
		Height = height,
		PresentMode = vsync ? PresentMode.Fifo : NoVSyncMode,
		Linear = true,
		AllowFullScreenExclusive = allowFullScreenExclusive,
	} );

	/// <summary>
	/// Copy a texture into the image <paramref name="swapChain"/> acquired, last thing in the block, which then submits for
	/// that image; present it after the block ends.
	/// </summary>
	public void CopyToSwapChain( Texture source, SwapChain swapChain )
	{
		_ = Recording;
		context.CopyToPresent( TextureOf( source ), swapChain.Current );
		presentTo = swapChain;
	}

	/// <summary>
	/// Copy two eye textures side by side over an image owned outside the device (an OpenXR swap chain's, just acquired), in
	/// the block being recorded, leaving it a colour target. The eyes have to be copy compatible with the image.
	/// </summary>
	internal void CopyEyesToExternal( Texture left, Texture right, TextureHandle image )
	{
		_ = Recording;
		ReadOnlySpan<(TextureHandle, int, int)> eyes = [(TextureOf( left ), 0, 0), (TextureOf( right ), left.Width, 0)];
		context.CopyToExternal( image, ImageLayout.ColorTarget, eyes );
	}

	/// <summary>Blit <paramref name="from"/> of <paramref name="source"/> into <paramref name="to"/> of <paramref name="destination"/>, in the block being recorded.</summary>
	internal void BlitTexture( Texture source, (int X, int Y, int Width, int Height) from, Texture destination, (int X, int Y, int Width, int Height) to )
	{
		_ = Recording;
		context.Blit( TextureOf( source ), from, TextureOf( destination ), to );
	}

	internal void AddMapContent( string vpk )
	{
		vpk = System.IO.Path.GetFullPath( vpk );
		var sky = System.IO.Path.Combine( System.IO.Path.GetDirectoryName( vpk ), System.IO.Path.GetFileNameWithoutExtension( vpk ) + "_sky.vpk" );
		var added = mapPackages.Add( vpk );
		if ( added )
		{
			// Search the package root after the engine content so shipped assets take precedence.
			if ( System.IO.Path.GetDirectoryName( System.IO.Path.GetDirectoryName( vpk ) ) is { } root && mapRoots.Add( root ) ) files.AddFallback( root );
			AddPackage( vpk );

			if ( System.IO.File.Exists( sky ) && mapPackages.Add( sky ) ) AddPackage( sky );
		}

		// Request lightmaps on each load because the last world using them may have released them.
		var map = System.IO.Path.GetFileNameWithoutExtension( vpk );
		services.ReadMapLightmapsAhead( $"maps/{map}" );
		if ( System.IO.File.Exists( sky ) ) services.ReadMapLightmapsAhead( $"maps/{map}_sky" );
	}

	void AddPackage( string vpk )
	{
		var package = Borealis.Source2.Resources.VpkFile.Open( vpk );
		mapVpks.Add( package );
		files.AddPackage( package );
	}

	readonly List<Borealis.Source2.Resources.VpkFile> mapVpks = new();

	readonly HashSet<string> mapPackages = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> mapRoots = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Wait until everything submitted has finished.</summary>
	public void WaitIdle() => gpu.WaitIdle();

	public override IntPtr UploadContext => uploadKey;

	public override int TextureIndex( Texture texture ) => gpu.BindlessIndex( SampledTextureOf( texture ) );

	public override int SamplerIndex( SamplerState state )
	{
		// Asked for from more than one thread at once (UI painting among them)
		lock ( samplers )
		{
			if ( samplers.TryGetValue( state, out var made ) ) return made.Index;

			var info = state.Filter switch
			{
				FilterMode.Point => SamplerInfo.Point(),
				FilterMode.Bilinear => SamplerInfo.Linear() with { MipFilter = Filter.Nearest },
				FilterMode.Anisotropic => SamplerInfo.Linear( anisotropy: state.MaxAnisotropy ),
				_ => SamplerInfo.Linear(),
			};
			info.AddressU = Address( state.AddressModeU );
			info.AddressV = Address( state.AddressModeV );
			info.AddressW = Address( state.AddressModeW );
			info.MaxLod = 15;
			info.MipBias = state.MipLodBias;

			// Native's samplers from a SamplerState don't take the upscalers' global mip bias
			info.FixedMipBias = true;

			var sampler = gpu.CreateSampler( info );
			made = (sampler, gpu.SamplerIndex( sampler ));
			samplers[state] = made;
			return made.Index;
		}
	}

	static AddressMode Address( TextureAddressMode mode ) => mode switch
	{
		TextureAddressMode.Mirror or TextureAddressMode.MirrorOnce => AddressMode.Mirror,
		TextureAddressMode.Clamp => AddressMode.Clamp,
		TextureAddressMode.Border => AddressMode.Border,
		_ => AddressMode.Wrap,
	};

	/// <summary>Requests streamed mips at the given draw size.</summary>
	public override void MarkUsed( Texture texture, int requiredMipSize )
	{
		if ( texture is null ) return;
		if ( MaterialTextureOf( texture ) is { } backing ) services.AskTexture( backing, requiredMipSize );
	}

	public override void ForgetFile( string path ) => Release( path );

	public override void Release( object resource )
	{
		// While the render thread draws a frame, what it draws with stays until it's done: released at the main thread's next
		// join (ReleaseDeferred), as resources the game lets go of mid-frame are on the main thread
		if ( drawing && !ThreadSafe.IsRenderThread )
		{
			if ( resource is Texture texture )
			{
				// Order against Make on this or a worker thread: Make takes its generation under textureOwners before
				// reading InitialPixels, so a backing made after this release has a higher generation and stays.
				long cutoff;
				lock ( textureOwners ) cutoff = System.Threading.Interlocked.Increment( ref backingGeneration );
				lock ( deferredReleases ) deferredReleases.Add( (texture, cutoff) );
				return;
			}

			lock ( deferredReleases ) deferredReleases.Add( resource );
			return;
		}

		ReleaseNow( resource );
	}

	// Released while the render thread drew (Release), and a copy walked as they're released
	readonly List<object> deferredReleases = new(), releasing = new();
	long backingGeneration;

	/// <summary>Resources released while the render thread drew, not released yet, for the tests.</summary>
	internal int ReleasesDeferred
	{
		get
		{
			lock ( deferredReleases ) return deferredReleases.Count;
		}
	}

	/// <summary>Releases resources queued while the render thread drew.</summary>
	void ReleaseDeferred()
	{
		lock ( deferredReleases )
		{
			if ( deferredReleases.Count == 0 ) return;
			releasing.AddRange( deferredReleases );
			deferredReleases.Clear();
		}

		foreach ( var resource in releasing ) ReleaseNow( resource );
		releasing.Clear();
	}

	/// <summary>
	/// A texture that took another's place (<see cref="Texture.CopyFrom"/>) when the pixels the other was made with are gone
	/// (<see cref="Make"/> lets them go) gets a copy of the other's image. Behind a render thread's drawing, in order with the
	/// release of the copy <paramref name="to"/> had, which it would otherwise follow.
	/// </summary>
	public override void Adopt( Texture from, Texture to )
	{
		if ( drawing && !ThreadSafe.IsRenderThread )
		{
			var generation = System.Threading.Interlocked.Increment( ref backingGeneration );
			lock ( deferredReleases ) deferredReleases.Add( (from, to, generation) );
			return;
		}

		if ( !drawing && ThreadSafe.IsMainThread )
		{
			if ( staged.Count > 0 ) WriteStaged();
			ReleaseDeferred();
		}
		AdoptNow( from, to, System.Threading.Interlocked.Increment( ref backingGeneration ) );
	}

	void InstallCopy( Texture texture, TextureHandle image, long generation )
	{
		lock ( textureOwners )
		{
			textures.Add( texture, new Backing<TextureHandle>( image ) { Collected = collectedTextures, Owned = true, Generation = generation } );
			textureOwners.Add( image );
		}
		backingsVersion++;
	}

	void AdoptNow( Texture from, Texture to, long generation )
	{
		TextureHandle source;
		lock ( textureOwners )
		{
			// A render target (other than a mipmapped image given TSPEC_RENDER_TARGET only for mip generation) is drawn
			// into again, and a borrowed backing stays its owner's
			var generatedMips = from.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_TEXTURE_GEN_MIP_MAPS );
			if ( !textures.TryGetValue( from, out var backing ) || !backing.Owned || (from.IsRenderTarget && !generatedMips) ) return;
			source = backing.Handle;
		}

		if ( textures.TryGetValue( to, out _ ) ) ReleaseNow( to );
		var info = gpu.InfoOf( source );
		var copy = gpu.CreateTexture( info );
		Track( copy, ImageLayout.Undefined );
		InstallCopy( to, copy, generation );
		var layers = ArrayLayersOf( info );
		void CopyAll()
		{
			for ( int mip = 0; mip < info.Mips; mip++ )
			{
				for ( int layer = 0; layer < layers; layer++ ) CopyTexture( from, to, mip, layer, mip, layer );
			}
		}

		if ( OutsideBlock )
		{
			using ( BeginUpdateWork() ) CopyAll();
		}
		else CopyAll();
	}

	void ReleaseNow( object resource )
	{
		switch ( resource )
		{
			case ValueTuple<Texture, Texture, long> adopted:
				AdoptNow( adopted.Item1, adopted.Item2, adopted.Item3 );
				break;

			case ValueTuple<Texture, long> deferred:
				ReleaseTextureNow( deferred.Item1, deferred.Item2 );
				break;

			case Texture texture:
				ReleaseTextureNow( texture, long.MaxValue );
				break;

			case string path:
				services.ForgetTexture( path );
				break;

			case GpuBuffer buffer when buffers.TryGetValue( buffer, out var backing ):
				backingsVersion++;
				// Writes waiting for the next block may name it: submit them first, so it's freed after they've run
				SubmitUploads();
				ForgetCounter( buffer );
				buffers.Remove( buffer );
				backing.Collected = null;
				if ( ownedBuffers.Remove( backing.Handle ) ) gpu.Destroy( backing.Handle );
				break;

			case GpuBuffer buffer:
				backingsVersion++;
				ForgetCounter( buffer );
				break;

			default:
				backingsVersion++;
				break;
		}
	}

	void ReleaseTextureNow( Texture texture, long maxGeneration )
	{
		Backing<TextureHandle> removed = null;
		lock ( textureOwners )
		{
			if ( textures.TryGetValue( texture, out var backing ) )
			{
				// A deferred release queued before a new backing was made (CopyFrom on an unused placeholder while the
				// render thread drew, followed by painting the replacement in the same frame) must not destroy the new
				// backing after Make already consumed its InitialPixels.
				if ( backing.Generation > maxGeneration ) return;

				textures.Remove( texture );
				backing.Collected = null;
				removed = backing;

				// Only the backing that made the image gives it up, its layout tracked while views still hold it (the end of the
				// block makes it readable for them). A borrowed one (a Borealis frame's target, another texture's image) stays
				// its owner's, tracked for that owner
				if ( backing.Owned )
				{
					if ( textureOwners.Remove( backing.Handle ) ) LetGoOfImage( backing.Handle );
				}
				else if ( !textureOwners.Contains( backing.Handle ) && !heldImages.ContainsKey( backing.Handle ) ) context.Forget( backing.Handle );
			}
		}

		backingsVersion++;
		Released?.Invoke( this, texture );
		if ( removed is not null ) ForgetView( texture, removed.Handle );
	}

	/// <summary>
	/// Uses an externally owned image as the texture backing and starts tracking it in the supplied layout. Releases any
	/// previous backing first.
	/// </summary>
	internal void Borrow( Texture texture, TextureHandle handle, ImageLayout layout )
	{
		if ( textures.TryGetValue( texture, out var backing ) )
		{
			if ( backing.Handle == handle )
			{
				context.Track( handle, layout );
				return;
			}

			Release( texture );
		}

		textures.Add( texture, new Backing<TextureHandle>( handle ) { Generation = System.Threading.Interlocked.Increment( ref backingGeneration ) } );
		backingsVersion++;
		context.Track( handle, layout );
	}

	/// <summary>
	/// Drops tracking and mip views when returning a borrowed image to its owner. Its engine texture keeps the backing for
	/// the next borrow.
	/// </summary>
	internal void ForgetBorrowed( TextureHandle handle ) => context.Forget( handle );

	/// <summary>The layout an engine texture's backing is in, as the recording left it.</summary>
	internal ImageLayout LayoutOf( Texture texture ) => textures.TryGetValue( texture, out var backing ) ? context.LayoutOf( backing.Handle ) : ImageLayout.Undefined;

	/// <summary>
	/// Returns the device backing, creating it on first use. Render targets start cleared, material textures can borrow
	/// their image, and missing image data falls back to a transparent pixel.
	/// </summary>
	internal TextureHandle TextureOf( Texture texture )
	{
		ArgumentNullException.ThrowIfNull( texture );

		// What the device uses is what's in use (Texture.LastUsed): caches and animated textures go by it
		texture.UsedOnDevice();

		// A realtime probe's cube is captured into a cube of Borealis's: read that, not a copy nothing writes
		if ( texture.Depth == 6 && RenderedInto?.Invoke( this, texture ) is BackendTexture rendered ) return rendered.Handle;

		// One made already is looked up on any thread without waiting (a panel painting on the main thread asks for its
		// textures' indices while the render thread draws). What workers made is tracked before the main thread records with
		// it
		var mainThread = ThreadSafe.IsMainThread;
		var overlapping = mainThread && drawing && !ThreadSafe.IsRenderThread;
		if ( (!mainThread || overlapping || workerTracks.IsEmpty) && textures.TryGetValue( texture, out var known ) ) return known.Handle;

		// While the render thread draws, the main thread records nothing, so a made texture's layout tracking can wait for its
		// next recording, and a texture made meanwhile is made as a worker makes one (below), without waiting for the drawing
		var ownsContext = mainThread && !overlapping;
		if ( ownsContext ) FromMain();
		if ( ownsContext && !workerTracks.IsEmpty ) TrackWorkerTextures();

		if ( textures.TryGetValue( texture, out var backing ) ) return backing.Handle;

		// Looked up each time rather than kept: streaming swaps its image
		if ( MaterialTextureOf( texture ) is { } material ) return material.Handle;

		// Serialize backing creation across callers. A worker, or the main thread during render-thread drawing, records
		// uploads in its own deferred list.
		lock ( textureOwners )
		{
			using var deferred = ownsContext ? default : gpu.DeferUploads();

			// No description: a texture that failed to load, which Source 2 draws with its error texture (and without its
			// device has no description of at all)
			if ( texture.Width <= 0 || texture.Height <= 0 ) return ErrorTexture();
			return textures.TryGetValue( texture, out backing ) ? backing.Handle : Make( texture );
		}
	}

	/// <summary>
	/// The texture a draw or a copy reads for <paramref name="texture"/>: for a render target a view of Borealis's drew last
	/// (<see cref="Texture.DrawnByView"/>, a mirror's <c>DrawReflection</c>), the texture that view drew into
	/// (<see cref="RenderedInto"/>), as the scene's own draws read it; else <see cref="TextureOf"/>.
	/// </summary>
	TextureHandle SampledTextureOf( Texture texture )
	{
		if ( texture.DrawnByView && RenderedInto?.Invoke( this, texture ) is BackendTexture rendered )
		{
			texture.UsedOnDevice();
			return rendered.Handle;
		}

		return TextureOf( texture );
	}

	/// <summary>
	/// The texture a readback copies for <paramref name="texture"/>: what a view drew into last, as draws read it, with the layout
	/// that view left it in; else the engine's own backing, with no layout.
	/// </summary>
	(TextureHandle Handle, ImageLayout? ViewLayout) ReadSourceOf( Texture texture )
	{
		if ( (texture.DrawnByView || texture.Depth == 6) && RenderedInto?.Invoke( this, texture ) is BackendTexture rendered )
			return (rendered.Handle, rendered.Layout);

		return (TextureOf( texture ), null);
	}

	/// <summary>A texture attribute's binding: what a draw samples, or for a dispatch the engine's own copy.</summary>
	TextureHandle BoundTextureOf( Texture texture )
	{
		if ( !loweringDispatch ) return SampledTextureOf( texture );
		if ( texture.UAVAccess ) EngineWrites( texture );
		else TakeViewPixels( texture );
		return TextureOf( texture );
	}

	/// <summary>
	/// Makes the engine copy authoritative before writing. A partial overwrite first preserves the pixels last rendered by a
	/// view.
	/// </summary>
	void EngineWrites( Texture texture, bool whole = false )
	{
		if ( texture is null ) return;
		if ( pendingCopies.Count > 0 ) CancelCopy( texture, partialWrite: !whole );
		TakeViewPixels( texture, whole );
	}

	void TakeViewPixels( Texture texture, bool whole = false )
	{
		if ( !texture.DrawnByView ) return;

		// What the view drew is found by the flag, so before it's cleared (with the queue drawn first, LeaveView)
		var drawn = whole ? null : RenderedInto?.Invoke( this, texture ) as BackendTexture;
		LeaveView( texture );
		if ( drawn is null ) return;

		// The view's texture is left where Borealis's frames expect it: readable
		var layout = drawn.Layout;
		context.Track( drawn.Handle, layout );
		context.CopyTexture( drawn.Handle, TextureOf( texture ) );
		context.PrepareNative( drawn.Handle, layout, false );
	}

	/// <summary>
	/// The engine takes <paramref name="texture"/> back from the view that drew it: game draws queued before draw first, so one
	/// the device leaves to its CPU-driven way still reads the view's texture, as it was queued.
	/// </summary>
	void LeaveView( Texture texture )
	{
		if ( !texture.DrawnByView ) return;
		if ( ThreadSafe.IsMainThread ) FlushGameDraws();
		LeavingViewForTest?.Invoke( texture, queuedCount );
		texture.DrawnByView = false;
	}

	/// <summary>Tests: a texture leaving its view, and how many game draws were still queued then.</summary>
	internal static Action<Texture, int> LeavingViewForTest;

	/// <summary>Layouts of textures workers made, for the main thread's context (<see cref="Track"/>).</summary>
	readonly System.Collections.Concurrent.ConcurrentQueue<(TextureHandle Handle, ImageLayout Layout)> workerTracks = new();

	/// <summary>The layouts queued for the main thread's context and not taken yet, in order, for the tests.</summary>
	internal ImageLayout[] QueuedLayoutsForTests => workerTracks.Select( t => t.Layout ).ToArray();

	/// <summary>
	/// Tell the context a texture made here is in <paramref name="layout"/>: at once on the main thread, which records
	/// through it; from a worker, before the main thread next records or looks a texture up.
	/// </summary>
	void Track( TextureHandle handle, ImageLayout layout )
	{
		if ( ThreadSafe.IsMainThread && !Overlapping ) context.Track( handle, layout );
		else workerTracks.Enqueue( (handle, layout) );
	}

	/// <summary>
	/// The list a texture made on this thread writes into, if it has one of its own (<see cref="GpuDevice.DeferUploads"/>): a
	/// worker's, or the main thread's while the render thread draws with the main thread's lists and context.
	/// </summary>
	GpuCommandList OwnUploads => (!ThreadSafe.IsMainThread || Overlapping) ? gpu.DeferredList : null;

	void TrackWorkerTextures()
	{
		// Not one released meanwhile: its release had nothing to forget yet, and the end of every block would move it
		while ( workerTracks.TryDequeue( out var tracked ) )
		{
			if ( gpu.IsAlive( tracked.Handle ) ) context.Track( tracked.Handle, tracked.Layout );
		}
	}

	/// <summary>
	/// Resolves a render target to the image last drawn by a Borealis view, including captured probe cubes. Set by
	/// Sandbox.Rendering.
	/// </summary>
	internal static Func<BorealisVulkanRenderBackend, Texture, global::Borealis.GpuTexture> RenderedInto { get; set; }

	/// <summary>
	/// An engine texture was released (disposed, or its contents replaced): what was rendered into it for this device
	/// (<see cref="RenderedInto"/>, a realtime probe's cube) goes with it. Set by Sandbox.Rendering.
	/// </summary>
	internal static Action<BorealisVulkanRenderBackend, Texture> Released { get; set; }

	/// <summary>Returns the best multisampling level the device supports up to the requested level.</summary>
	internal NativeEngine.RenderMultisampleType BestMultisampleType( NativeEngine.RenderMultisampleType wanted ) => BestMultisampleType( wanted, gpu.Capabilities.ColorSampleCounts );

	/// <summary>
	/// The most multisampling up to <paramref name="wanted"/> whose sample count is in <paramref name="supportedCounts"/> (a bit
	/// per count, as Vulkan lists them): 2x, 4x or 8x, as render targets draw (<see cref="SamplesOf"/>: 16x draws 8); none
	/// when there's none.
	/// </summary>
	internal static NativeEngine.RenderMultisampleType BestMultisampleType( NativeEngine.RenderMultisampleType wanted, int supportedCounts )
	{
		ReadOnlySpan<NativeEngine.RenderMultisampleType> fewer = [NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_8X, NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_4X, NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_2X];
		var most = Graphics.RenderMultiSampleToNum( wanted );
		foreach ( var type in fewer )
		{
			var samples = Graphics.RenderMultiSampleToNum( type );
			if ( samples <= most && (supportedCounts & samples) != 0 ) return type;
		}

		return NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_NONE;
	}

	/// <summary>A render target's samples as its multisampling asks: what Vulkan has (6x is 4x, 16x is 8x).</summary>
	static int SamplesOf( NativeEngine.RenderMultisampleType type ) => type switch
	{
		NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_2X => 2,
		NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_4X or NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_6X => 4,
		NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_8X or NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_16X => 8,
		_ => 1,
	};

	TextureHandle Make( Texture texture )
	{
		var generation = System.Threading.Interlocked.Increment( ref backingGeneration );

		// A file the device has loaded for good (the view's lookup tables, which Borealis's view environment reads too):
		// borrowed, as a frame's target is, rather than read into a second copy
		var source = TextureStreamSource.SourceOf( texture );
		if ( !texture.IsRenderTarget && source is null && SharedFile( texture ) is { } shared )
		{
			textures.Add( texture, new Backing<TextureHandle>( shared.Handle ) { Generation = generation } );
			Track( shared.Handle, ImageLayout.ShaderRead );
			return shared.Handle;
		}


		// The pixels it's made from, let go after only if nothing replaced them meanwhile
		var madeFrom = texture.InitialPixels;
		TextureHandle handle;
		if ( texture.IsRenderTarget )
		{
			// Its samples (a multisampled one is still sampled, as Texture2DMS) and an array's layers or a cube's faces, as it was made
			var samples = SamplesOf( texture.MultisampleType );
			var info = TextureInfo.RenderTarget( texture.Width, texture.Height, FormatOf( texture.ImageFormat ), samples, $"Engine target {texture.Width}x{texture.Height}" );
			info.Usage |= TextureUsage.Sampled;
			info.Mips = samples > 1 ? 1 : Math.Max( texture.Mips, 1 );
			var desc = texture.Desc;
			var cube = desc.IsCube && samples == 1;
			var layered = cube || desc is { IsArray: true, IsCube: false };
			if ( layered )
			{
				info.Layers = desc.IsArray ? Math.Max( (int)desc.m_nDepth, 1 ) : 1;
				info.Dimension = !cube ? TextureDimension.Texture2DArray : desc.IsArray ? TextureDimension.TextureCubeArray : TextureDimension.TextureCube;
			}
			var depth = info.Format.IsDepth();
			// Mipmapped runtime images (Bitmap.ToTexture) carry TSPEC_RENDER_TARGET for mip generation
			// without TSPEC_UAV; only allocate a bindless storage slot when compute UAV access was requested.
			if ( !depth && samples == 1 && texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) ) info.Usage |= TextureUsage.Storage;
			handle = gpu.CreateTexture( info );

			// A target made with pixels - an image whose mips Source 2 generates, or one made for compute - starts with them
			if ( samples == 1 && !layered && (InitialPixels( texture, info.Format ) ?? (RawPixels( texture ) is { } raw && raw.Format == info.Format ? raw.Data : null)) is { } pixels )
			{
				Upload( handle, info, pixels, ImageLayout.Undefined );
			}
			else if ( samples == 1 && layered && texture.InitialPixels is { } data && DataFormatOf( texture.ImageFormat ) == info.Format.Linear() && HoldsEveryMip( info, data ) is { } everyMip )
			{
				// An array's every layer, a cube's every face
				Write( handle, info, data, everyMip );
			}
			else
			{
				if ( !depth && texture.InitialColor is { } clear ) ClearNew( handle, clear );
				else Track( handle, ImageLayout.Undefined );
			}
		}
		else if ( source is not null )
		{
			var image = source.Create( services, UploadList() );
			if ( image is null ) return ErrorTexture();
			handle = image.Handle;
			streamedImages[handle] = image;
			int size = texture.MarkedMipSize;
			if ( size >= 0 ) services.AskTexture( image, size );
			Track( handle, ImageLayout.ShaderRead );
		}
		else if ( FromFile( texture ) is { } file )
		{
			handle = file;
		}
		else if ( FromData( texture ) is { } data )
		{
			handle = data;
		}
		else if ( texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE ) )
		{
			handle = VolumeOf( texture );
		}
		else if ( LayeredOf( texture ) is { } layered )
		{
			handle = layered;
		}
		else if ( InitialPixels( texture, GpuFormat.RGBA8Unorm ) is { } pixels )
		{
			// With its mips, as Source 2 generates them from the first, and storage when it was made for compute
			var info = TextureInfo.Texture2D( texture.Width, texture.Height, GpuFormat.RGBA8Unorm, Math.Max( texture.Mips, 1 ), $"Engine image {texture.Width}x{texture.Height}" );
			if ( texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) ) info.Usage |= TextureUsage.Storage;
			handle = gpu.CreateTexture( info );
			Upload( handle, info, pixels, ImageLayout.Undefined );
		}
		else if ( RawPixels( texture ) is { } raw )
		{
			// Another format made with its first mip's data (float images, lookup tables): the same bytes, and storage
			// when it was made for compute
			var info = TextureInfo.Texture2D( texture.Width, texture.Height, raw.Format, Math.Max( texture.Mips, 1 ), $"Engine image {texture.Width}x{texture.Height}" );
			if ( texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) ) info.Usage |= TextureUsage.Storage;
			handle = gpu.CreateTexture( info );
			Upload( handle, info, raw.Data, ImageLayout.Undefined );
		}
		else if ( (texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) || (texture.InitialPixels is null && texture.InitialColor is not null)) && texture.Depth <= 1 && DataFormatOf( texture.ImageFormat ) is var storage && storage != GpuFormat.Unknown )
		{
			// Made empty, for compute to fill (a terrain's baked normals) or made at run time with no pixels: its own format,
			// storage when made for compute, cleared as a new target is, to the colour it was made or last cleared with
			var info = TextureInfo.Texture2D( texture.Width, texture.Height, storage, Math.Max( texture.Mips, 1 ), $"Engine storage {texture.Width}x{texture.Height}" );
			if ( texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) ) info.Usage |= TextureUsage.Storage;
			handle = gpu.CreateTexture( info );
			ClearNew( handle, texture.InitialColor ?? Color.Transparent );
		}
		else
		{
			handle = Unreadable( texture );
		}

		textures.Add( texture, new Backing<TextureHandle>( handle ) { Collected = collectedTextures, Owned = true, Generation = generation } );
		textureOwners.Add( handle );

		// Its copy is made, and nothing else reads the pixels it was made from but a device making its own copy: as the
		// only device, let them go (Texture.GetPixels reads the copy, and a texture taking this one's place copies it: Adopt).
		// Pixels another thread gave it since (CopyFrom) aren't these, and are kept
		if ( madeFrom is not null && RenderBackend.IsOnlyDevice( this ) ) texture.ForgetInitialPixels( madeFrom );
		return handle;
	}

	/// <summary>Creates a 3D image for a volume texture so sampled and storage views have the correct dimension.</summary>
	TextureHandle VolumeOf( Texture texture )
	{
		var format = DataFormatOf( texture.ImageFormat );
		var known = format != GpuFormat.Unknown;
		var info = new TextureInfo
		{
			Width = texture.Width,
			Height = texture.Height,
			Depth = Math.Max( texture.Depth, 1 ),
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Dimension = TextureDimension.Texture3D,
			Format = known ? format : GpuFormat.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = $"Engine volume {texture.Width}x{texture.Height}x{texture.Depth}",
		};
		if ( texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) ) info.Usage |= TextureUsage.Storage;

		var handle = gpu.CreateTexture( info );
		var size = (long)info.Width * info.Height * info.Depth * info.Format.BytesPerBlock();
		if ( known && texture.InitialPixels is { } data && data.Length >= size )
		{
			Upload( handle, info, data.AsSpan( 0, (int)size ), ImageLayout.Undefined );
		}
		else
		{
			ClearNew( handle, Color.Transparent );
		}

		return handle;
	}

	TextureHandle errorTexture;

	/// <summary>Source 2's error texture: a 32x32 magenta and black checkerboard of 4 pixel squares.</summary>
	TextureHandle ErrorTexture()
	{
		if ( errorTexture.IsValid ) return errorTexture;

		const int size = 32;
		var pixels = new byte[size * size * 4];
		for ( int y = 0; y < size; y++ )
		{
			for ( int x = 0; x < size; x++ )
			{
				var magenta = ((x & 4) ^ (y & 4)) != 0;
				pixels[(y * size + x) * 4] = magenta ? (byte)255 : (byte)0;
				pixels[(y * size + x) * 4 + 2] = magenta ? (byte)255 : (byte)0;
				pixels[(y * size + x) * 4 + 3] = 255;
			}
		}

		var info = TextureInfo.Texture2D( size, size, GpuFormat.RGBA8Unorm, name: "Engine error texture" );
		errorTexture = gpu.CreateTexture( info );
		Upload( errorTexture, info, pixels, ImageLayout.Undefined );
		return errorTexture;
	}

	/// <summary>
	/// The image that receives mip requests, owned by this texture or by the material that loaded it.
	/// </summary>
	BackendTexture MaterialTextureOf( Texture texture )
	{
		if ( textures.TryGetValue( texture, out var own )
			&& streamedImages.TryGetValue( own.Handle, out var image ) ) return image;
		if ( !Texture.MaterialOrigins.TryGetValue( texture, out var origin ) || origin is not Texture.MaterialOrigin o ) return null;
		return services.LoadedMaterialTexture( o.Material, o.Parameter ) as BackendTexture;
	}

	public override byte[] ReadCompiledPrefix( string path, long most )
	{
		try
		{
			return files.TryReadPrefix( path, most );
		}
		catch ( System.IO.IOException )
		{
			// A package mounting or unmounting while it reads: not found this time
			return null;
		}
	}

	/// <summary>The device's own texture for a compiled <c>.vtex</c> it has pinned (<see cref="BackendDevice.PinnedTexture"/>), when it's the file's size.</summary>
	BackendTexture SharedFile( Texture texture )
	{
		if ( texture.FilePath() is not { } path ) return null;
		return services.PinnedTexture( path ) is { } shared && shared.Width == texture.Width && shared.Height == texture.Height ? shared : null;
	}

	/// <summary>A texture loaded from a compiled <c>.vtex</c>, read from that file.</summary>
	TextureHandle? FromFile( Texture texture )
	{
		if ( texture.FilePath() is not { } path ) return null;
		if ( files.Find( path ) is not { } file ) return null;

		try
		{
			TextureFile read;
			try
			{
				read = TextureFile.Load( file );
			}
			catch ( System.IO.FileNotFoundException ) when ( files.Find( path ) is { } again && again != file )
			{
				// A web-streamed texture's downloaded part replaced while it was found
				read = TextureFile.Load( again );
			}

			var handle = read.Create( gpu, path, UploadList() );
			Track( handle, ImageLayout.ShaderRead );

			// Content no one else moves: the streamer copies it out of a block being emptied, or the block stays
			services.Streamer.Keep( handle );
			return handle;
		}
		catch ( NotSupportedException )
		{
			return null;
		}
		catch ( System.IO.InvalidDataException e )
		{
			// A file with no mip whose data is all there: made once, as unreadable, rather than read and thrown again in every
			// frame that draws it or failing what asked for it (a terrain's materials)
			Log.Warning( $"Borealis.Vulkan: {path} can't be read: {e.Message}" );
			return null;
		}
	}

	/// <summary>
	/// Mip 0 of the pixels a texture was made with, in <paramref name="format"/> (RGBA8 or BGRA8), when it was made in one
	/// of those.
	/// </summary>
	static byte[] InitialPixels( Texture texture, GpuFormat format )
	{
		if ( texture.InitialPixels is not { } data ) return null;
		if ( texture.ImageFormat is not (ImageFormat.RGBA8888 or ImageFormat.BGRA8888) ) return null;

		var size = texture.Width * texture.Height * 4;
		if ( data.Length < size ) return null;

		var pixels = data.Length == size ? data : data[..size];
		var swap = (texture.ImageFormat == ImageFormat.BGRA8888) != (format == GpuFormat.BGRA8Unorm);
		if ( !swap ) return pixels;

		pixels = pixels == data ? (byte[])data.Clone() : pixels;
		for ( int i = 0; i < size; i += 4 ) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
		return pixels;
	}

	/// <summary>
	/// Mip 0 of the pixels a texture was made with, as they are, when its format has a Borealis.Vulkan form and they're at
	/// least one mip's worth.
	/// </summary>
	static (GpuFormat Format, byte[] Data)? RawPixels( Texture texture )
	{
		if ( texture.InitialPixels is not { } data || texture.Depth > 1 ) return null;
		var format = DataFormatOf( texture.ImageFormat );
		if ( format == GpuFormat.Unknown ) return null;
		var size = texture.Width * texture.Height * format.BytesPerBlock();
		if ( data.Length < size ) return null;
		return (format, data.Length == size ? data : data[..size]);
	}

	/// <summary>The Borealis.Vulkan form of an uncompressed engine format, or Unknown.</summary>
	static GpuFormat DataFormatOf( ImageFormat format ) => format switch
	{
		ImageFormat.RGBA8888 or ImageFormat.RGBX8888 or ImageFormat.RGBA8888_LINEAR or ImageFormat.LINEAR_RGBA8888 => GpuFormat.RGBA8Unorm,
		ImageFormat.BGRA8888 or ImageFormat.BGRX8888 or ImageFormat.BGRA8888_LINEAR or ImageFormat.BGRX8888_LINEAR or ImageFormat.LINEAR_BGRA8888 or ImageFormat.LINEAR_BGRX8888 => GpuFormat.BGRA8Unorm,
		ImageFormat.A8 or ImageFormat.I8 or ImageFormat.LINEAR_I8 => GpuFormat.R8Unorm,
		ImageFormat.IA88 => GpuFormat.RG8Unorm,
		ImageFormat.RGBA16161616 or ImageFormat.LINEAR_RGBA16161616 => GpuFormat.RGBA16Unorm,
		ImageFormat.BGRA1010102 => GpuFormat.BGR10A2Unorm,
		ImageFormat.RG3232 => GpuFormat.RG32Uint,
		ImageFormat.RGBA32323232 => GpuFormat.RGBA32Uint,
		ImageFormat.R32F => GpuFormat.R32Float,
		ImageFormat.RG3232F => GpuFormat.RG32Float,
		ImageFormat.RGBA32323232F => GpuFormat.RGBA32Float,
		ImageFormat.RGBA16161616F => GpuFormat.RGBA16Float,
		ImageFormat.RG1616F => GpuFormat.RG16Float,
		ImageFormat.I16F or ImageFormat.R16F => GpuFormat.R16Float,
		ImageFormat.R11G11B10F => GpuFormat.RG11B10Float,
		ImageFormat.RGBA1010102 => GpuFormat.RGB10A2Unorm,
		ImageFormat.R16 => GpuFormat.R16Unorm,
		ImageFormat.RG1616 => GpuFormat.RG16Unorm,
		ImageFormat.R32_UINT => GpuFormat.R32Uint,
		_ => GpuFormat.Unknown,
	};

	/// <summary>
	/// A texture with nothing to make it from: one transparent pixel, kept
	/// as its backing so it isn't made again each time it's asked for, and said once.
	/// </summary>
	TextureHandle Unreadable( Texture texture )
	{
		// Made for a write (Update): empty in its own format and size, which the write fills
		if ( makingForWrite && EmptyForWrite( texture ) is { } empty ) return empty;

		Log.Warning( $"Borealis.Vulkan: {(string.IsNullOrEmpty( texture.ResourcePath ) ? $"a {texture.Width}x{texture.Height} {texture.ImageFormat} texture" : texture.ResourcePath)} has nothing to read, so it draws transparent" );
		var handle = gpu.CreateTexture( TextureInfo.Texture2D( 1, 1, GpuFormat.RGBA8Unorm, name: StandInName ) );
		ClearNew( handle, Color.Transparent );
		return handle;
	}

	/// <summary>The name of <see cref="Unreadable"/>'s transparent pixel, which a write replaces.</summary>
	const string StandInName = "Engine image without pixels";

	// While Update makes the backing it writes (MakeForWrite)
	bool makingForWrite;

	/// <summary>Make a texture's backing for a write to it: one with nothing to read is made empty, not as the stand-in.</summary>
	void MakeForWrite( Texture texture )
	{
		makingForWrite = true;
		try
		{
			TextureOf( texture );
		}
		finally
		{
			makingForWrite = false;
		}
	}

	/// <summary>
	/// A plain 2D texture with nothing to read, about to be written: in its own format, size and mips (storage when made for
	/// compute), cleared to transparent. Null for one in a format with no Borealis.Vulkan form, or a volume, array or cube.
	/// </summary>
	TextureHandle? EmptyForWrite( Texture texture )
	{
		var format = DataFormatOf( texture.ImageFormat );
		if ( format == GpuFormat.Unknown || texture.Depth > 1 || texture.Desc.IsArray || texture.Desc.IsCube ) return null;

		var info = TextureInfo.Texture2D( texture.Width, texture.Height, format, Math.Max( texture.Mips, 1 ), $"Engine image {texture.Width}x{texture.Height}" );
		if ( texture.Desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_UAV ) ) info.Usage |= TextureUsage.Storage;
		var handle = gpu.CreateTexture( info );
		ClearNew( handle, Color.Transparent );
		return handle;
	}

	/// <summary>
	/// Uploads mip zero and generates the remaining uncompressed mips on the current upload list. Leaves the image in
	/// <see cref="ImageLayout.ShaderRead"/>.
	/// </summary>
	void Upload( TextureHandle handle, in TextureInfo info, ReadOnlySpan<byte> pixels, ImageLayout from, int x = 0, int y = 0, int width = 0, int height = 0, int layer = 0 )
	{
		var target = UploadList();
		target.Barrier( new TextureBarrier
		{
			Texture = handle,
			OldLayout = from,
			NewLayout = ImageLayout.CopyDestination,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = from == ImageLayout.Undefined ? MemoryAccess.None : MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.Transfer,
			DestinationAccess = MemoryAccess.TransferWrite,
		} );

		target.UpdateTexture( handle, pixels, 0, layer, width > 0 ? width : info.Width, height > 0 ? height : info.Height, x, y );
		target.Barrier( MipBarrier( handle, 0, ImageLayout.CopyDestination, ImageLayout.ShaderRead ) );
		// A compressed format's mips can't be made from its first on the device: they stay as they were, readable again
		if ( info.Mips > 1 && !info.Format.IsCompressed() ) FillMips( target, handle, info, ImageLayout.CopyDestination, layer );
		else
		{
			for ( int mip = 1; mip < info.Mips; mip++ ) target.Barrier( MipBarrier( handle, mip, ImageLayout.CopyDestination, ImageLayout.ShaderRead ) );
		}
		Track( handle, ImageLayout.ShaderRead );
		TextureUploads++;
	}

	/// <summary>Texture writes recorded rather than submitted and waited for, for tests.</summary>
	public int TextureUploads { get; private set; }

	/// <summary>
	/// Where a write is recorded: the block being recorded (outside any rendering scope), or the list of uploads
	/// submitted before the next one; on a worker making a texture (<see cref="TextureOf"/>), the worker's own list.
	/// </summary>
	GpuCommandList UploadList()
	{
		if ( OwnUploads is { } deferred ) return deferred;
		FromMain();

		if ( list is not null )
		{
			// Into the block: game draws queued before the write draw first, reading what they were queued with
			FlushGameDraws();
			context.MemoryBarrier();
			return list;
		}

		DropStaleUploads();
		if ( uploads is null ) BeginUploads();
		return uploads;
	}

	/// <summary>
	/// For a main-thread write that looks a backing and its layout up before recording: begins the list of uploads first.
	/// Beginning it can join the frame thread (<see cref="WaitForAheadSwitch"/>, after a frame that threw), whose releases
	/// and adopted copies change backings and layouts; looked up before, the write would record from a layout already gone.
	/// </summary>
	void BeginUploadsFirst()
	{
		if ( list is null && OwnUploads is null ) UploadList();
	}

	/// <summary>
	/// Blits each lower mip from the previous level. Mip zero starts readable, the lower mips start in
	/// <paramref name="rest"/>, and the selected layers finish readable.
	/// </summary>
	void FillMips( GpuCommandList mips, TextureHandle handle, in TextureInfo info, ImageLayout rest, int onlyLayer = -1 )
		=> ImageMipmaps.Generate( mips, handle, info, rest, onlyLayer );

	/// <summary>
	/// Updates mip zero and regenerates lower mips for uncompressed textures only. Array and cube updates use
	/// <paramref name="z"/> and <paramref name="depth"/> as a layer range.
	/// </summary>
	public override bool Update( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth )
	{
		// While the render thread draws, kept and written after it, in order with the main thread's buffer writes
		if ( Overlapping )
		{
			StageTextureUpdate( texture, data, x, y, z, width, height, depth );
			return true;
		}

		if ( ThreadSafe.IsMainThread )
		{
			FromMain();
			BeginUploadsFirst();
		}

		LeaveView( texture );

		if ( !textures.TryGetValue( texture, out var backing ) )
		{
			var desc = texture.Desc;
			if ( (z != 0 || depth > 1) && !(desc.IsArray || desc.IsCube || desc.m_nFlags.Contains( NativeEngine.RuntimeTextureSpecificationFlags.TSPEC_VOLUME_TEXTURE )) ) return true;

			// From a worker: made with the update on the main thread, before the next block
			if ( !ThreadSafe.IsMainThread ) return QueueWorkerUpdate( texture, data, x, y, z, width, height, depth );

			// A material's texture or the error texture has no copy of its own to write
			MakeForWrite( texture );
			if ( !textures.TryGetValue( texture, out backing ) ) return true;
		}

		var info = gpu.InfoOf( backing.Handle );

		// Drawn before its first write (a web panel's page, its panel recorded while the render thread drew): the transparent
		// stand-in no write fits gives way to a copy made for the write, rather than the write being dropped
		if ( info.Name == StandInName )
		{
			if ( !ThreadSafe.IsMainThread ) return QueueWorkerUpdate( texture, data, x, y, z, width, height, depth );

			ReleaseNow( texture );
			MakeForWrite( texture );
			if ( !textures.TryGetValue( texture, out backing ) ) return false;
			info = gpu.InfoOf( backing.Handle );
		}

		// A compressed texture (DXT3 as BC2) takes its own blocks (its mips past the first stay as they are: Upload)
		if ( UploadFormatOf( texture.ImageFormat ) != info.Format ) return false;
		var compressed = info.Format.IsCompressed();

		// A volume takes every slice at once (CommandList.CopyBufferToTexture), so only an update of all of them; anything
		// else takes layers within its own (a 2D texture has one)
		var volume = info.Dimension == TextureDimension.Texture3D;
		var slices = volume ? info.Depth : 1;
		var layers = volume ? 1 : Math.Max( depth, 1 );
		if ( volume ? z != 0 || (depth > 1 && depth != slices) : z < 0 || z + layers > ArrayLayersOf( info ) ) return false;

		width = width > 0 ? width : info.Width;
		height = height > 0 ? height : info.Height;
		if ( slices > 1 && (x != 0 || y != 0 || width != info.Width || height != info.Height) ) return false;
		if ( x + width > info.Width || y + height > info.Height ) return false;

		// Whole blocks: from a block's corner, to a block's or the texture's edge
		if ( compressed && (x % 4 != 0 || y % 4 != 0 || (width % 4 != 0 && x + width != info.Width) || (height % 4 != 0 && y + height != info.Height)) ) return false;
		var layerSize = info.Format.RowPitch( width ) * info.Format.Rows( height ) * slices;
		var size = layerSize * layers;
		if ( data.Length < size ) return false;

		// From a worker (an animated texture decodes and updates its frames on the thread pool): written at the start of the
		// next block, so nothing records into the main thread's lists from another thread
		if ( !ThreadSafe.IsMainThread ) return QueueWorkerUpdate( texture, data[..size], x, y, z, width, height, depth );

		var from = context.LayoutOf( backing.Handle );
		for ( int layer = 0; layer < layers; layer++ )
		{
			Upload( backing.Handle, info, data.Slice( layer * layerSize, layerSize ), from, x, y, width, height, z + layer );
			from = ImageLayout.ShaderRead;
		}

		return true;
	}

	// With what each texture was made from when the worker updated it, which the engine forgets once Update returns: UpdateKept
	readonly System.Collections.Concurrent.ConcurrentQueue<(Texture Texture, byte[] Data, int Size, byte[] InitialPixels, Color? InitialColor, int X, int Y, int Z, int Width, int Height, int Depth)> workerUpdates = new();

	bool QueueWorkerUpdate( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth )
	{
		var buffer = ArrayPool<byte>.Shared.Rent( data.Length );
		data.CopyTo( buffer );
		workerUpdates.Enqueue( (texture, buffer, data.Length, texture.InitialPixels, texture.InitialColor, x, y, z, width, height, depth) );
		return true;
	}

	/// <summary>
	/// Restores the initial pixels or clear colour while replaying a deferred update. First-time backing creation needs data
	/// the original update has already released.
	/// </summary>
	bool UpdateKept( Texture texture, ReadOnlySpan<byte> data, byte[] initialPixels, Color? initialColor, int x, int y, int z, int width, int height, int depth )
	{
		var restore = texture.InitialPixels is null && texture.InitialColor is null && (initialPixels is not null || initialColor is not null);
		if ( restore )
		{
			texture.InitialPixels = initialPixels;
			texture.InitialColor = initialColor;
		}

		try
		{
			return Update( texture, data, x, y, z, width, height, depth );
		}
		finally
		{
			if ( restore )
			{
				texture.InitialPixels = null;
				texture.InitialColor = null;
			}
		}
	}

	/// <summary>
	/// A texture cleared to one colour: its copy here is cleared, in the block being recorded or in a list of its own. From a
	/// worker, or for a copy a clear can't write (compressed, depth), false: the copy is made again when next used.
	/// </summary>
	public override bool Cleared( Texture texture, Color color )
	{
		// While the render thread draws, kept and cleared after it, in order with the main thread's other writes
		if ( Overlapping )
		{
			StageTextureClear( texture, color );
			return true;
		}

		if ( ThreadSafe.IsMainThread ) FromMain();
		LeaveView( texture );
		if ( !textures.TryGetValue( texture, out var backing ) ) return true;
		if ( !ThreadSafe.IsMainThread ) return false;

		var format = gpu.InfoOf( backing.Handle ).Format;
		if ( format.IsCompressed() || format.IsDepth() ) return false;

		ClearNow( backing.Handle, color );
		return true;
	}

	/// <summary>Write the texture updates workers asked for since the last block, before a block starts recording.</summary>
	void WriteWorkerUpdates()
	{
		while ( workerUpdates.TryDequeue( out var update ) )
		{
			try
			{
				// Made (if it wasn't yet when the worker updated it) and written now, through the main thread's checks
				if ( update.Texture.IsValid && !UpdateKept( update.Texture, update.Data.AsSpan( 0, update.Size ), update.InitialPixels, update.InitialColor, update.X, update.Y, update.Z, update.Width, update.Height, update.Depth ) ) Release( update.Texture );
			}
			finally
			{
				ArrayPool<byte>.Shared.Return( update.Data );
			}
		}
	}

	static TextureBarrier MipBarrier( TextureHandle texture, int mip, ImageLayout from, ImageLayout to ) => new()
	{
		Texture = texture,
		OldLayout = from,
		NewLayout = to,
		SourceStage = PipelineStage.AllCommands,
		SourceAccess = from == ImageLayout.Undefined ? MemoryAccess.None : MemoryAccess.MemoryWrite,
		DestinationStage = PipelineStage.AllCommands,
		DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
		BaseMip = mip,
		MipCount = 1,
	};

	/// <summary>
	/// A texture just made, cleared to <paramref name="color"/>. Made where the context isn't this thread's, its layout is
	/// queued for the context once, as the clear leaves it: the context's thread takes queued layouts as each block begins,
	/// so a layout queued in two steps can reach it a block apart.
	/// </summary>
	void ClearNew( TextureHandle handle, Color color )
	{
		if ( OwnUploads is null ) Track( handle, ImageLayout.Undefined );
		ClearNow( handle, color );
	}

	/// <summary>Clear a new target now, in the block being recorded or on its own.</summary>
	void ClearNow( TextureHandle handle, Color color )
	{
		var value = new Num.Vector4( color.r, color.g, color.b, color.a );

		// A worker's new texture: cleared in its own list, without the main thread's context, and left readable, where the
		// context takes a texture it hasn't been told of yet to be
		if ( OwnUploads is { } deferred )
		{
			deferred.Barrier( TextureBarrier.Transition( handle, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			deferred.ClearTexture( handle, value );
			deferred.Barrier( TextureBarrier.Transition( handle, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
			Track( handle, ImageLayout.ShaderRead );
			return;
		}

		if ( list is not null )
		{
			FlushGameDraws();
			context.ClearTexture( handle, value );
			return;
		}

		SubmitUploads();
		var clear = gpu.BeginCommandList( QueueType.Graphics, "Clear new target" );
		context.Begin( clear );
		context.ClearTexture( handle, value );
		context.Finish();
		gpu.Submit( clear );
	}

	const string UncompressedTangentFrame = "UncompressedTangentFrame";

	// An A8 target is one channel written and read as red (ambient occlusion's result), as its R8 image holds it. Depth with
	// stencil is 32-bit float depth, as the frame's depth is
	static GpuFormat FormatOf( ImageFormat format ) => format switch
	{
		ImageFormat.D24S8 or ImageFormat.LINEAR_D24S8 or ImageFormat.D24FS8 or ImageFormat.D32FS8 => GpuFormat.D32FloatS8Uint,
		ImageFormat.D32 or ImageFormat.D24X8 => GpuFormat.D32Float,
		ImageFormat.D16 => GpuFormat.D16Unorm,
		_ => format is not ImageFormat.I8 && DataFormatOf( format ) is var mapped && mapped != GpuFormat.Unknown
			? mapped
			: throw new NotSupportedException( $"Render target format {format} on Borealis.Vulkan" ),
	};

	/// <summary>
	/// Whether a colour render target made in <paramref name="format"/> has an sRGB view, so drawing into it can be encoded by the
	/// hardware. One without (RGBA16161616, RGBA32323232) is encoded by what draws into it, where Source 2 writes it encoded.
	/// </summary>
	internal static bool HasSrgbView( ImageFormat format ) => DataFormatOf( format ).HasSrgb();

	/// <summary>Chunk size in bytes for copying buffers from another device.</summary>
	internal static int BackingCopyPiece = 64 << 20;

	internal BufferHandle BufferOf( GpuBuffer buffer )
	{
		ArgumentNullException.ThrowIfNull( buffer );
		if ( buffers.TryGetValue( buffer, out var backing ) ) return backing.Handle;

		var size = Math.Max( (long)buffer.ElementCount * buffer.ElementSize, 16 );
		var handle = gpu.CreateBuffer( new BufferInfo
		{
			Size = size,
			Usage = BufferUsage.Storage | BufferUsage.Index | BufferUsage.Vertex | BufferUsage.Indirect | BufferUsage.CopySource | BufferUsage.CopyDestination,
			Name = buffer.DebugName ?? "Engine buffer",
			Stride = buffer.ElementSize,
		} );

		// Publish the backing only after copying from its originating device, so a failed read can be retried.
		if ( buffer.Origin is { } origin && origin != this && origin is not Rendering.RecordingRenderBackend )
		{
			try
			{
				// A piece at a time: a buffer can be larger than one array (or an int of bytes)
				var total = (long)buffer.ElementCount * buffer.ElementSize;
				var piece = new byte[(int)Math.Min( total, BackingCopyPiece )];
				for ( long at = 0; at < total; at += piece.Length )
				{
					var part = piece.AsSpan( 0, (int)Math.Min( piece.Length, total - at ) );
					origin.ReadBuffer( buffer, part, at );
					gpu.WriteBuffer( handle, part, at );
				}
			}
			catch
			{
				gpu.Destroy( handle );
				throw;
			}
		}

		buffers.Add( buffer, new Backing<BufferHandle>( handle ) { Collected = collectedBuffers } );
		ownedBuffers.Add( handle );
		return handle;
	}

	/// <summary>The compiled shader a material draws with (its shader, without material values).</summary>
	// The shader each material names, worked out again only when its shader may have changed (a reload, or set in code)
	sealed class ShaderName
	{
		public string Path;
		public int ShaderVersion = -1;

		// The shader the path loaded, as of shaders.Version: found again without hashing the path
		public ShaderFile Shader;
		public int Loaded = -1;
	}

	readonly ConditionalWeakTable<Material, ShaderName> shaderNames = new();

	// Last few materials drawn with: a draw looks its material up first
	readonly Material[] nameKeys = new Material[4];
	readonly ShaderName[] nameValues = new ShaderName[4];
	int nameNext;

	ShaderFile ShaderOf( Material material )
	{
		ShaderName name = null;
		for ( int i = 0; i < nameKeys.Length; i++ )
		{
			if ( ReferenceEquals( nameKeys[i], material ) ) { name = nameValues[i]; break; }
		}

		if ( name is null )
		{
			name = shaderNames.GetOrCreateValue( material );
			(nameKeys[nameNext], nameValues[nameNext]) = (material, name);
			nameNext = (nameNext + 1) & 3;
		}

		if ( name.ShaderVersion != material.ShaderVersion )
		{
			// As code gave it, else as its compiled file names it; the material system only for one with no file of ours to
			// read (an error material keeps the error shader it was given)
			name.Path = material.ShaderNameFromCode ?? Material.FileShaderName( files, material.FilePath, reread: name.ShaderVersion >= 0 ) ?? material.native.GetString( "shader", "" );
			name.ShaderVersion = material.ShaderVersion;
			name.Loaded = -1;
		}

		// A shader file written or a mount changed since a path wasn't found, or was found where a mount may change it: it's
		// looked for again
		shaders.Observe( files.Version, services.Shaders.FilesGeneration );
		if ( name.Loaded == shaders.Version ) return name.Shader;
		var path = name.Path;
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( shaders.TryGet( path, out var shader ) )
		{
			(name.Shader, name.Loaded) = (shader, shaders.Version);
			return shader;
		}

		var file = ShaderPath( path );

		// Compute shaders name their path under shaders/ (postprocess/postprocess_bloom_cs). Found under that second name, the
		// first may still turn up in a mount
		shader = drawer.Shaders.Load( file, out var mountDependent, out var retry );
		if ( shader is null && !file.StartsWith( "shaders/", StringComparison.OrdinalIgnoreCase ) )
		{
			shader = drawer.Shaders.Load( "shaders/" + file, out _, out var retrySecond );
			(mountDependent, retry) = (true, retry | retrySecond);
		}

		if ( shader is not null ) AddNames( shader );
		shader = Kept( path, shader, mountDependent, retry );
		(name.Shader, name.Loaded) = (shader, shaders.Version);
		return shader;
	}

	ShaderFile Shader( string path )
	{
		shaders.Observe( files.Version, services.Shaders.FilesGeneration );
		if ( shaders.TryGet( path, out var shader ) ) return shader;
		shader = drawer.Shaders.Load( path, out var mountDependent, out var retry );
		if ( shader is not null ) AddNames( shader );
		return Kept( path, shader, mountDependent, retry );
	}

	/// <summary>
	/// Keeps drawing the old shader until the frame handoff can publish the replacement and update its materials together.
	/// </summary>
	ShaderFile Kept( string path, ShaderFile shader, bool mountDependent, bool retry )
	{
		if ( shaders.Set( path, shader, mountDependent, retry ) is not { } before ) return shader;
		shaders.Defer( path, before, shader, mountDependent, retry );
		return before;
	}

	/// <summary>
	/// Applies deferred replacements between frames. Only materials naming the replaced path move, even when paths shared a
	/// shader.
	/// </summary>
	void TakeReplacedShaders()
	{
		if ( !shaders.AnyDeferred ) return;
		foreach ( var replacement in shaders.TakeDeferred() )
		{
			var file = ShaderPath( replacement.Path );
			List<BackendMaterial> named = null;
			foreach ( var (material, backing) in materialFiles )
			{
				if ( backing.File is not { } held || !ReferenceEquals( held.Shader, replacement.Before ) ) continue;
				if ( shaderNames.TryGetValue( material, out var name ) && string.Equals( name.Path, replacement.Path, StringComparison.OrdinalIgnoreCase ) ) (named ??= new()).Add( held );
			}

			services.ReloadMaterialsOfShader( replacement.Before, replacement.Now, asked => string.Equals( ShaderPath( asked ), file, StringComparison.OrdinalIgnoreCase ), named );
			shaders.Publish( replacement );
		}
	}

	/// <summary>
	/// A shader compiled while running isn't under this device's content (the engine links it into GAME, or keeps an
	/// anonymous one in memory): take its bytes by the name its materials give, and forget what materials resolved to before.
	/// </summary>
	public override void ShaderCompiled( string path, byte[] compiled )
	{
		if ( !ThreadSafe.IsMainThread )
		{
			MainThread.Queue( () => ShaderCompiled( path, compiled ) );
			return;
		}

		FromMain();
		try
		{
			if ( CompiledShaderFormat.IsSlang( compiled ) )
			{
				// Slang modules load by filename. The next lookup will pick up the new
				// file and replace the old shader's materials at the frame handoff.
				MakeSlangAvailable( path, compiled );
				shaderFileWritten( path );
				return;
			}

			if ( services.Shaders.Add( path, compiled ) )
			{
				// What other paths had stays known, so their own replacements still move their materials
				var file = ShaderPath( path );
				shaders.Clear( named => string.Equals( ShaderPath( named ), file, StringComparison.OrdinalIgnoreCase ) );
				services.ReloadMaterialsOfShader( path );
			}
		}
		catch ( Exception e ) when ( e is System.IO.InvalidDataException or System.IO.IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Borealis.Vulkan: {path} compiled, but doesn't load here: {e.Message}" );
		}
	}

	// A shader mounted only through the native filesystem has no path in managed content.
	// Keep those compiles in a device-local fallback, below real mounts in search order.
	System.IO.DirectoryInfo compiledSlang;

	void MakeSlangAvailable( string path, byte[] compiled )
	{
		var relative = path.Replace( '\\', '/' );
		if ( !relative.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) relative += "_c";
		if ( !ContentFiles.IsContainedName( relative ) || !relative.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) )
			throw new System.IO.InvalidDataException( "Expected a relative shader resource name." );

		var existing = files.Find( relative, out _ );
		if ( existing is not null && (compiledSlang is null || !existing.StartsWith( compiledSlang.FullName + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal )) )
			return;

		if ( compiledSlang is null )
		{
			compiledSlang = System.IO.Directory.CreateTempSubdirectory( "sbox-slang-" );
			files.AddFallback( compiledSlang.FullName );
		}

		OfflineShaders.WriteAtomic( System.IO.Path.Combine( compiledSlang.FullName, relative ), compiled );
	}

	/// <summary>
	/// Prepare incompatible package shaders while this loading screen is visible. Queued jobs expire
	/// when it closes, even if another load starts before they run.
	/// </summary>
	public override bool CompilePackageShaders( string package, IReadOnlyList<string> files )
	{
		var screen = LoadingScreen.Changes;
		if ( !services.Passes.FromEmbeddedSource || !LoadingScreen.CanCompileShaders( screen ) ) return false;
		_ = services.Passes.CompileMounted( package, files, () => LoadingScreen.CanCompileShaders( screen ),
			() => LoadingScreen.BeginShaderUpdate( screen ) ).ContinueWith( t =>
		{
			if ( t.IsFaulted ) Log.Warning( t.Exception, $"Borealis.Vulkan: {package}: compiling its shaders on mount failed: {t.Exception?.InnerException?.Message}" );
			else if ( t.Result is { Modules: > 0 } r ) Log.Info( $"Borealis.Vulkan: {package}: prepared {r.Stages - r.Failed} of {r.Stages} stages of {r.Modules} package shaders on mount in {r.Elapsed.TotalSeconds:F1} s{(r.Failed > 0 ? $", {r.Failed} failed" : "")}{(r.NoModule > 0 ? $", {r.NoModule} without a module" : "")}" );
		}, System.Threading.Tasks.TaskScheduler.Default );
		return true;
	}

	/// <summary>Learn the attribute and combo names a shader reads, so tokens can be turned back into them.</summary>
	ShaderFile AddNames( ShaderFile shader )
	{
		foreach ( var type in (ProgramType[])[ProgramType.Features, ProgramType.Vertex, ProgramType.Pixel, ProgramType.Compute] )
		{
			if ( shader[type] is not { } program ) continue;
			foreach ( var variable in program.Variables )
			{
				if ( !string.IsNullOrEmpty( variable.Name ) ) names.TryAdd( new StringToken( variable.Name ).Value, variable.Name );
				if ( !string.IsNullOrEmpty( variable.Attribute ) ) names.TryAdd( new StringToken( variable.Attribute ).Value, variable.Attribute );
			}

			foreach ( var combo in program.DynamicCombos ) names.TryAdd( new StringToken( combo.Name ).Value, combo.Name );
		}

		// A shader only its module describes has no compiled variables: the module's names instead
		if ( shader is { ModuleOnly: true } && drawer.Shaders.Modules is { } modules )
		{
			foreach ( var name in modules.BindingNames( shader ) ) names.TryAdd( new StringToken( name ).Value, name );
		}

		return shader;
	}

	string Name( uint token ) => names.TryGetValue( token, out var name ) ? name : StringToken.GetValue( token );

	// Lowering a token's value: its name, attribute id (no per-draw hashing) and its buffer's hidden counter id (-1 until lowered)
	sealed class TokenBinding( string name, int id )
	{
		public readonly string Name = name;
		public readonly int Id = id;
		public int CounterId = -1;
	}

	readonly Dictionary<uint, TokenBinding> tokenBindings = new();

	TokenBinding BindingOf( uint token )
	{
		if ( tokenBindings.TryGetValue( token, out var known ) ) return known;
		return Name( token ) is { } name ? tokenBindings[token] = new TokenBinding( name, AttributeIds.Of( name ) ) : null;
	}

	// Whether the attributes being lowered are a dispatch's (LowerForDispatch)
	bool loweringDispatch;

	/// <summary>
	/// Dispatches bind writable engine copies. <see cref="EngineWrites"/> preserves the latest view contents before the
	/// first write.
	/// </summary>
	ShaderAttributes LowerForDispatch( RenderAttributes attributes ) => LoweredFor( attributes, default, false, pending: false, dispatch: true );

	/// <summary>Lower managed attributes into what <see cref="ShaderDrawer"/> binds by name.</summary>
	ShaderAttributes Lower( RenderAttributes attributes )
	{
		lowered.Clear();

		// A native set that keeps a managed copy (a custom or dynamic object's) draws with the copy
		if ( attributes?.Managed is null && attributes?.ShadowSet is { } copy ) attributes = copy;
		if ( attributes?.Managed is null )
			throw new NotSupportedException( "Native render attributes can't be drawn with on Borealis.Vulkan" );

		// A lent frame's transforms under everything, then a draw's attributes over the block's: a post process's blit reads
		// the frame grab its command list set on the block. The block's lowered set shows through under the draw's, not copied
		if ( blockAttributes?.Managed is { } block && !ReferenceEquals( block, attributes.Managed ) ) lowered.Under = LoweredBlock( block );
		else if ( lentTransforms.IsValid ) lowered.SetById( TransformBufferId, lentTransforms );
		Lower( attributes.Managed );
		return lowered;
	}

	// The block's attributes lowered once and shown under each draw's: lowered again only when the set changes (its version),
	// in a new device frame (streamed textures swap their images), or when the lent transforms or a backing change.
	readonly ShaderAttributes loweredBlock = new();
	(ManagedRenderAttributes Set, int Version, ulong Frame, BufferHandle Transforms, int Backings, int ViewDraws) loweredBlockKey;
	int backingsVersion;

	/// <summary>Changes when an engine resource's backing on the device does (a texture taken back from a view, a resource freed, a counter made).</summary>
	internal int BackingsVersion => backingsVersion;

	ShaderAttributes LoweredBlock( ManagedRenderAttributes block )
	{
		var key = (block, block.Version, gpu.FrameNumber, lentTransforms, backingsVersion, Texture.ViewDraws);
		if ( loweredBlockKey == key ) return loweredBlock;

		loweredBlock.Clear();
		if ( lentTransforms.IsValid ) loweredBlock.SetById( TransformBufferId, lentTransforms );
		Lower( block, loweredBlock );

		// Lowering may make backings (a texture's first use, an append buffer's counter): keyed after them
		loweredBlockKey = (block, block.Version, gpu.FrameNumber, lentTransforms, backingsVersion, Texture.ViewDraws);
		return loweredBlock;
	}

	void Lower( ManagedRenderAttributes managed ) => Lower( managed, lowered );

	/// <summary>Lower <paramref name="managed"/>'s values and combos set after its <see cref="ManagedRenderAttributes.Version"/> was <paramref name="since"/> (all of them by default).</summary>
	void Lower( ManagedRenderAttributes managed, ShaderAttributes lowered, int since = int.MinValue )
	{
		foreach ( var (token, value) in managed.ValuesSince( since ) )
		{
			if ( value is null || BindingOf( token ) is not { } binding ) continue;

			// Exact types first: a pattern switch over arrays and classes goes through cast helpers per value
			var type = value.GetType();
			if ( type == typeof( float[] ) || type == typeof( byte[] ) ) lowered.SetById( binding.Id, value );
			else if ( type == typeof( ManagedRenderAttributes.TextureValue ) ) LowerTexture( binding, (ManagedRenderAttributes.TextureValue)value, lowered );
			else if ( value is GpuBuffer buffer ) LowerBuffer( binding, buffer, lowered );
		}

		foreach ( var (token, value) in managed.CombosSince( since ) )
		{
			if ( BindingOf( token ) is { } binding ) lowered.SetComboById( binding.Id, value );
		}
	}

	/// <summary>Lower <paramref name="managed"/>'s textures again: the same texture can be backed by another image since (streaming, a view's drawing).</summary>
	void LowerTextures( ManagedRenderAttributes managed, ShaderAttributes lowered )
	{
		foreach ( var (token, value) in managed.Values )
		{
			if ( value is not null && value.GetType() == typeof( ManagedRenderAttributes.TextureValue ) && BindingOf( token ) is { } binding )
				LowerTexture( binding, (ManagedRenderAttributes.TextureValue)value, lowered );
		}
	}

	void LowerTexture( TokenBinding binding, ManagedRenderAttributes.TextureValue value, ShaderAttributes lowered )
	{
		var (texture, mip) = value;
		if ( texture is null ) return;
		loweredTextures++;
		var bound = BoundTextureOf( texture );
		if ( mip < 0 ) lowered.SetById( binding.Id, bound );
		else lowered.SetById( binding.Id, context.View( bound, Math.Min( mip, Math.Max( gpu.InfoOf( bound ).Mips, 1 ) - 1 ) ) );
	}

	ShaderFile Require( Material material ) => ShaderOf( material ) ?? throw new NotSupportedException( $"{material} has no compiled shader Borealis.Vulkan can load" );

	/// <summary>The shader to draw <paramref name="material"/> with, or for a surface-only material the scene's surface material. Throws as <see cref="Require"/> when it has neither.</summary>
	internal (ShaderFile Shader, SurfaceMaterial Surface) PrepareDraw( Material material )
	{
		var shader = ShaderOf( material );
		if ( shader is null || shader[global::Borealis.Shaders.ShaderProgramType.Vertex] is null )
		{
			if ( SurfaceOf( material ) is { } surface )
			{
				AskWhole( surface );
				return (null, surface);
			}
		}

		shader ??= Require( material );
		var values = MaterialValues ? MaterialFile( material ) : null;
		drawer.Material = values is not null && ReferenceEquals( values.Shader, shader ) ? values : null;
		AskWhole( drawer.Material as global::Borealis.GpuMaterial );
		return (shader, null);
	}

	/// <summary>Game draws have no projected texture size, so their material requests every mip.</summary>
	void AskWhole( global::Borealis.GpuMaterial material )
	{
		if ( material is not null ) services.AskTextures( material, global::Borealis.TextureSizes.All );
	}

	/// <summary>
	/// The material the scene draws for an engine material on this device (<c>MirrorContent.Material</c>: its compiled file,
	/// or for one made or changed in code a material of its own with what code set on it, following later sets). Null when
	/// the scene has none on this device. Set by Sandbox.Rendering.
	/// </summary>
	internal static Func<BorealisVulkanRenderBackend, Material, global::Borealis.GpuMaterial> SceneMaterial { get; set; }

	/// <summary>
	/// The surface a material's draws use where its shader is a surface alone: the very material the scene draws it with
	/// (<see cref="SceneMaterial"/>), so code's values, textures and features reach both alike. Null when it isn't one.
	/// </summary>
	SurfaceMaterial SurfaceOf( Material material ) => material is null ? null : SceneMaterial?.Invoke( this, material ) as SurfaceMaterial;

	/// <summary>Draw with materials' compiled values (the default); off draws their shaders' defaults, for comparisons.</summary>
	internal static bool MaterialValues { get; set; } = true;

	// A material's file as the drawer takes it, and with what code set on it, the version of those sets it has
	sealed class MaterialBacking
	{
		public BackendMaterial File;
		public int Version;

		/// <summary>The material's <see cref="Material.ShaderVersion"/> it was made at: a shader set since (or a reload) makes it again.</summary>
		public int ShaderVersion;

		/// <summary>The features set in code it last took.</summary>
		public IReadOnlyDictionary<string, int> Features;

		/// <summary>The textures set in code it took: one cleared since makes it again (<see cref="TextureCleared"/>).</summary>
		public HashSet<string> Textures;

		/// <summary>
		/// What this device made for this material alone (its <see cref="File"/>, or the surface it's the fallback of), freed
		/// once the material is collected or made again; null for a shared or borrowed file (the <c>.shader</c>'s, the scene's,
		/// which their owners free).
		/// </summary>
		public Borealis.Backend.OwnedMaterial Owned;
	}

	/// <summary>The names code set textures for on a material, as a backing made from it takes them; null for none.</summary>
	static HashSet<string> TexturesSet( Material material )
	{
		if ( material.SetInCode is not { } set ) return null;
		HashSet<string> names = null;
		foreach ( var (name, value) in set )
		{
			if ( value is Texture ) (names ??= new( StringComparer.OrdinalIgnoreCase )).Add( name );
		}

		return names;
	}

	/// <summary>Whether a texture code set on a material that <paramref name="known"/> took has been cleared since.</summary>
	static bool TextureCleared( MaterialBacking known, Material material )
	{
		if ( known.Textures is not { Count: > 0 } textures ) return false;
		var set = material.SetInCode;
		foreach ( var name in textures )
		{
			if ( set is null || !set.TryGetValue( name, out var value ) || value is not Texture ) return true;
		}

		return false;
	}

	readonly ConditionalWeakTable<Material, MaterialBacking> materialFiles = new();
	readonly Material[] backingKeys = new Material[4];
	readonly MaterialBacking[] backingValues = new MaterialBacking[4];
	int backingNext;

	internal BackendMaterial MaterialFile( Material material )
	{
		if ( material is null ) return null;
		MaterialBacking known = null;
		for ( int i = 0; i < backingKeys.Length; i++ )
		{
			if ( ReferenceEquals( backingKeys[i], material ) ) { known = backingValues[i]; break; }
		}

		if ( known is null && materialFiles.TryGetValue( material, out known ) )
		{
			(backingKeys[backingNext], backingValues[backingNext]) = (material, known);
			backingNext = (backingNext + 1) & 3;
		}

		// Its shader set in code since (or its file reloaded), or a texture code set on it cleared: made again below, on the
		// shader it names now, from its file and what code still sets
		if ( known is not null && (known.ShaderVersion != material.ShaderVersion || known.Version != material.SetInCodeVersion && TextureCleared( known, material )) )
		{
			for ( int i = 0; i < backingKeys.Length; i++ )
			{
				if ( ReferenceEquals( backingKeys[i], material ) ) (backingKeys[i], backingValues[i]) = (null, null);
			}

			// What it made for this material alone goes with it
			known.Owned?.Release();
			materialFiles.Remove( material );
			known = null;
		}

		if ( known is not null )
		{
			// Code set more on it since: its own copy of the file takes the new values and features
			if ( known.Version != material.SetInCodeVersion && known.File is not null )
			{
				// Each value and texture on its own, without lowering the set into dictionaries: code that animates a value
				// changes it every frame
				if ( material.SetInCode is Dictionary<string, object> changed )
				{
					foreach ( var (name, value) in changed )
					{
						if ( value is Vector4 v ) services.SetValueOnMaterial( known.File, name, [v.x, v.y, v.z, v.w] );
						else if ( value is int i ) services.SetIntOnMaterial( known.File, name, i );
						else if ( value is Texture { IsValid: true } texture )
						{
							services.SetTextureOnMaterial( known.File, name, BorealisViewOf( texture ) );
							(known.Textures ??= new( StringComparer.OrdinalIgnoreCase )).Add( name );
						}
					}
				}

				// Features only when they changed: each change replaces them whole
				if ( !ReferenceEquals( known.Features, material.FeaturesSetInCode ) ) services.SetFeaturesOnMaterial( known.File, material.FeaturesSetInCode );
				known.Features = material.FeaturesSetInCode;
				known.Version = material.SetInCodeVersion;
			}

			return known.File;
		}

		// A copy's path is its original's file (FilePath); as the .shader draws it, also where a surface stands in for its shader in
		// the scene. One with values or features set in code is a file of its own with them over the file's; one made in code from
		// a shader is that shader's defaults with them over
		var path = material.FilePath;
		BackendMaterial file = null;
		Borealis.GpuMaterial owned = null;
		if ( material.MadeFromShader is { } shader )
		{
			// A material created in code owns its values even when its shader cannot be resolved.
			owned = ShaderOf( material ) is { } drawn ? services.CreateMaterial( material.Name ?? path ?? shader, drawn ) : ((Borealis.GpuDevice)services).CreateMaterial( material.Name ?? path ?? shader, ShaderPath( shader ) );
			file = owned as BackendMaterial;
			if ( file?.Shader is null ) file = null;
			if ( file is not null && material.SetInCode is { Count: > 0 } set )
			{
				var (values, textures) = LowerSetInCode( set );
				services.SetOnMaterial( file, values, textures );
			}

			services.SetFeaturesOnMaterial( file, material.FeaturesSetInCode );
		}
		else if ( !string.IsNullOrEmpty( path ) && files.Find( path ) is not null )
		{
			// The very material the scene draws it with (the file on the shader code set, with code's values and features), as
			// its .shader draws it: a surface's .shader material where it has one. Made here the same way on a device the scene
			// doesn't draw on
			if ( material.ShaderSetInCode is not null || material.SetInCode is { Count: > 0 } || material.FeaturesSetInCode is { Count: > 0 } )
			{
				// The scene's is the scene's own (borrowed); one loaded here is this material's alone, the surface whole when its
				// fallback is what draws
				var loaded = SceneMaterial?.Invoke( this, material );
				if ( loaded is null )
				{
					var (values, textures) = LowerSetInCode( material.SetInCode );
					loaded = services.LoadMaterial( path, values, textures, $"{path} (set in code)", material.ShaderSetInCode is { } shaderSet ? ShaderPath( shaderSet ) : null );
					services.SetFeaturesOnMaterial( loaded, material.FeaturesSetInCode );
					owned = loaded;
				}

				file = (loaded as SurfaceMaterial)?.Fallback ?? loaded as BackendMaterial;
			}
			else file = services.ShaderMaterial( path );
		}

		materialFiles.AddOrUpdate( material, new MaterialBacking { File = file, Version = material.SetInCodeVersion, Features = material.FeaturesSetInCode, ShaderVersion = material.ShaderVersion, Textures = TexturesSet( material ), Owned = owned is null ? null : new Borealis.Backend.OwnedMaterial( services, owned ) } );
		return file;
	}

	/// <summary>
	/// Reads the shader declaration for off-surface sun shadow sampling while recording a command list. Lookup can run on
	/// any thread and bypasses the draw caches.
	/// </summary>
	bool ReadsSunShadowsOffSurfaces( Material material )
	{
		var path = material.ShaderNameFromCode ?? Material.FileShaderName( files, material.FilePath, reread: false ) ?? material.native.GetString( "shader", "" );
		if ( string.IsNullOrEmpty( path ) ) return false;
		var file = ShaderPath( path );
		var shader = drawer.Shaders.Load( file ) ?? (file.StartsWith( "shaders/", StringComparison.OrdinalIgnoreCase ) ? null : drawer.Shaders.Load( "shaders/" + file ));
		return ShaderDeclarations.ReadsSunShadows( shader );
	}

	/// <summary>
	/// Records unplanned shadow reads so receiver masks retain all casters. Planned command lists declare these reads
	/// through <see cref="StageInputs.SunShadows"/>.
	/// </summary>
	void NoteSunShadowReads( ShaderFile shader )
	{
		if ( !Sandbox.Rendering.CommandList.ReplayingPlanned && ShaderDeclarations.ReadsSunShadows( shader ) ) services.NoteSunShadowRead();
	}

	/// <summary>A material's shader name as a loadable shader path.</summary>
	internal static string ShaderPath( string shader )
	{
		if ( string.IsNullOrWhiteSpace( shader ) ) return "";
		shader = shader.Replace( '\\', '/' ).TrimStart( '/' );
		if ( shader.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) shader = shader[..^2];
		if ( shader.EndsWith( ".vfx", StringComparison.OrdinalIgnoreCase ) ) shader = shader[..^4] + ".shader";
		if ( !shader.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ) shader += ".shader";
		return shader.Contains( '/' ) ? shader : $"shaders/{shader}";
	}

	/// <summary>Values set on a material in code as shader variables: vectors, and textures as this device's.</summary>
	(Dictionary<string, float[]> Values, Dictionary<string, Borealis.GpuTexture> Textures) LowerSetInCode( IReadOnlyDictionary<string, object> set )
	{
		var values = new Dictionary<string, float[]>( StringComparer.OrdinalIgnoreCase );
		var textures = new Dictionary<string, Borealis.GpuTexture>( StringComparer.OrdinalIgnoreCase );
		if ( set is null ) return (values, textures);
		foreach ( var (name, value) in set )
		{
			if ( value is Vector4 v ) values[name] = [v.x, v.y, v.z, v.w];
			else if ( value is int i ) values[name] = [i, 0, 0, 0];
			else if ( value is Texture { IsValid: true } texture ) textures[name] = BorealisViewOf( texture );
		}

		return (values, textures);
	}

	/// <summary>Called on the main thread with no block open: work that runs at once on Source 2's device gets a block of its own.</summary>
	bool OutsideBlock
	{
		get
		{
			FromMain();
			return list is null && !Graphics.IsActive && ThreadSafe.IsMainThread;
		}
	}

	/// <summary>
	/// The block's list, for work about to record into it: game draws queued to go GPU-driven (<see cref="FlushGameDraws"/>)
	/// go first, so everything lands in the order game code asked for it.
	/// </summary>
	GpuCommandList Recording
	{
		get
		{
			if ( queuedCount > 0 ) FlushGameDraws();
			return list ?? throw new InvalidOperationException( "Borealis.Vulkan draws need a render block (Graphics.Scope.CreateOn)." );
		}
	}

	//
	// Targets and viewport
	//

	public override RenderViewport GetViewport()
	{
		var v = context.Viewport;
		return new RenderViewport( new Rect( v.X, v.Y, v.Z, v.W ), DepthRange.Min, DepthRange.Max );
	}

	/// <summary>The rectangle, and the depth range draws map to (none given: 0 to 1), as Source 2's viewport has both.</summary>
	public override void SetViewport( in RenderViewport viewport )
	{
		SetViewport( viewport.Rect );
		DepthRange = viewport.MaxZ > viewport.MinZ ? (viewport.MinZ, viewport.MaxZ) : (0, 1);
	}

	public override void SetViewport( Rect rect ) => context.Viewport = new Num.Vector4( rect.Left, rect.Top, rect.Width, rect.Height );

	/// <summary>Keep draws into <paramref name="target"/> inside <paramref name="rect"/> until <see cref="Unclip"/>.</summary>
	internal void ClipTo( Texture target, Rect rect )
	{
		_ = Recording;
		context.ClipTo( TextureOf( target ), new Num.Vector4( rect.Left, rect.Top, rect.Width, rect.Height ) );
	}

	/// <summary>End what <see cref="ClipTo"/> began.</summary>
	internal void Unclip() => context?.Unclip();

	public override void BindRenderTarget( RenderTarget target ) => BindRenderTarget( target, false );

	/// <summary>
	/// Bind <paramref name="target"/>, its colour written through its sRGB view when <paramref name="srgbWrite"/> (and its
	/// format has one), as Source 2 writes an 8-bit texture a camera renders into.
	/// </summary>
	internal void BindRenderTarget( RenderTarget target, bool srgbWrite ) => BindRenderTarget( target, srgbWrite, 0 );

	/// <summary>
	/// <see cref="BindRenderTarget(RenderTarget, bool)"/>, drawing into layer <paramref name="depthSlice"/> of its depth. A target
	/// with no colour draws into its depth alone (a shadow map's slice).
	/// </summary>
	internal void BindRenderTarget( RenderTarget target, bool srgbWrite, int depthSlice )
	{
		var color = target.ColorTarget is { } colorTarget ? TextureOf( colorTarget ) : default;
		var depth = target.DepthTarget is { } depthTarget ? TextureOf( depthTarget ) : default;

		// The target bound already (a run's objects each bind their view's) records nothing: game draws queued stay queued.
		// A copy of a view's drawing into either (EngineWrites, below) draws them first
		if ( queuedCount == 0 || !context.Binds( color, depth, srgbWrite, depthSlice ) ) _ = Recording;
		else if ( list is null ) _ = Recording;

		EngineWrites( target.ColorTarget );
		EngineWrites( target.DepthTarget );
		context.SetTarget( color, depth, srgbWrite, depthSlice );
	}

	public override void Clear( Color color, bool clearColor, bool clearDepth, bool clearStencil )
	{
		_ = Recording;
		if ( clearColor ) context.Clear( new Num.Vector4( color.r, color.g, color.b, color.a ) );
		if ( clearDepth || clearStencil ) context.ClearDepth();
	}

	public override void ClearTexture( Texture texture, Color color )
	{
		_ = Recording;
		EngineWrites( texture, whole: true );
		context.ClearTexture( TextureOf( texture ), new Num.Vector4( color.r, color.g, color.b, color.a ) );
	}

	//
	// Draws
	//

	/// <summary>The fewest indices a draw of <paramref name="type"/> draws anything with: a point one, a line two, a triangle three.</summary>
	internal static int MinimumIndices( Graphics.PrimitiveType type ) => type switch
	{
		Graphics.PrimitiveType.Points => 1,
		Graphics.PrimitiveType.Lines or Graphics.PrimitiveType.LineStrip => 2,
		_ => 3,
	};

	static PrimitiveTopology Topology( Graphics.PrimitiveType type ) => type switch
	{
		Graphics.PrimitiveType.Points => PrimitiveTopology.PointList,
		Graphics.PrimitiveType.Lines => PrimitiveTopology.LineList,
		Graphics.PrimitiveType.LineStrip => PrimitiveTopology.LineStrip,
		Graphics.PrimitiveType.Triangles => PrimitiveTopology.TriangleList,
		Graphics.PrimitiveType.TriangleStrip => PrimitiveTopology.TriangleStrip,
		_ => throw new NotSupportedException( $"{type} on Borealis.Vulkan" ),
	};

	public override unsafe void DrawVertices( Type vertexType, int vertexSize, IntPtr vertices, int vertexCount, IntPtr indices, int indexCount, Material material, RenderAttributes attributes, Graphics.PrimitiveType primitiveType )
	{
		_ = Recording;
		var layout = LayoutOf( vertexType );
		if ( layout.Stride > vertexSize ) throw new ArgumentException( $"{vertexType} vertex layout is larger than the vertex type" );

		var (shader, surface) = PrepareDraw( material );
		NoteSunShadowReads( shader );

		// A frame block whose depth is left to the draws that need it: this one's variant tests or writes depth, so the frame's
		// depth is bound first, whatever the view's plan foresaw (a combo the plan couldn't see)
		if ( DeferredDepth is { } deferred && !context.Depth.IsValid && deferred.DrawsIntoFrame() )
		{
			var uses = surface is not null ? surface.RenderState.DepthTest || surface.RenderState.DepthWrite : context.WouldUseDepth( shader, LoweredForPending( attributes ) );
			if ( uses )
			{
				DeferredDepth = null;
				deferred.BindDepthNow();
			}
		}

		var bytes = new ReadOnlySpan<byte>( (void*)vertices, vertexSize * vertexCount );
		// CPU vertices hold plain normals and tangents, as a native view tells its draws (UncompressedTangentFrame)
		var lowered = LoweredForPending( attributes );
		if ( indices == IntPtr.Zero )
		{
			if ( surface is not null ) context.DrawSurfaceVertices( surface, lowered, bytes, layout, vertexCount, Topology( primitiveType ) );
			else context.DrawVertices( shader, lowered, bytes, layout, vertexCount, Topology( primitiveType ) );
			NoteDepthUse( material );
			return;
		}

		// Indexed: the vertices and 16-bit indices in this frame's upload memory
		var vertexUpload = list.AllocateUpload( bytes.Length, 16 );
		bytes.CopyTo( vertexUpload.Data );
		var indexBytes = new ReadOnlySpan<byte>( (void*)indices, indexCount * sizeof( ushort ) );
		var indexUpload = list.AllocateUpload( indexBytes.Length, 16 );
		indexBytes.CopyTo( indexUpload.Data );
		var geometry = new GeometryDraw
		{
			Vertices = vertexUpload.Buffer,
			VertexOffset = vertexUpload.Offset,
			Layout = layout,
			Indices = indexUpload.Buffer,
			IndexOffset = indexUpload.Offset,
			IndexFormat = IndexFormat.UInt16,
			Topology = Topology( primitiveType ),
			Count = indexCount,
		};
		if ( surface is not null ) context.DrawSurface( surface, lowered, geometry );
		else context.Draw( shader, lowered, geometry );
	}

	public override bool SetRenderState( Material material, RenderAttributes attributes, Type vertexType )
	{
		_ = Recording;
		pendingLayout = vertexType is null ? null : LayoutOf( vertexType );
		pendingMaterial = material;
		pendingShader = PrepareDraw( material ).Shader;
		pendingAttributes = attributes;
		return true;
	}

	/// <summary>
	/// The frame block being recorded whose multisampled depth isn't bound yet (<see cref="BorealisVulkanFrame.Begin(BorealisVulkanView, bool)"/>
	/// without depth): a blit or quad drawn into it whose variant uses depth binds it first. Null otherwise. On the recording thread.
	/// </summary>
	internal IDeferredFrameDepth DeferredDepth { get; set; }

	/// <summary>
	/// Tracks depth tests and writes even when depth is unbound, so the next frame can plan depth for a changed material.
	/// </summary>
	internal bool NotesDepthUse
	{
		get => context.NotesDepthUse;
		set => context.NotesDepthUse = value;
	}

	// The last material told, and what it showed: most stages blit the same few
	Material notedMaterial;
	bool notedUses;
	int notedVersion;

	void NoteDepthUse( Material material )
	{
		if ( !context.NotesDepthUse || material is null ) return;
		var uses = context.LastDrawUsesDepth;
		if ( ReferenceEquals( material, notedMaterial ) && notedUses == uses && notedVersion == material.ShaderVersion ) return;
		(notedMaterial, notedUses, notedVersion) = (material, uses, material.ShaderVersion);
		Sandbox.Rendering.MaterialDepthUse.Observe( material, uses );
	}

	public override void DrawIndexedInstanced( GpuBuffer indexBuffer, Graphics.PrimitiveType primitiveType, int instanceCount ) => DrawPending( new GeometryDraw
	{
		Indices = BufferOf( indexBuffer ),
		IndexFormat = IndexFormatOf( indexBuffer ),
		Topology = Topology( primitiveType ),
		Count = indexBuffer.ElementCount,
		Instances = instanceCount,
	} );

	public override void Draw( GpuBuffer vertexBuffer, Graphics.PrimitiveType primitiveType, int startVertex, int vertexCount ) => DrawPending( new GeometryDraw
	{
		Vertices = BufferOf( vertexBuffer ),
		Layout = pendingLayout,
		Topology = Topology( primitiveType ),
		First = startVertex,
		Count = vertexCount,
	} );

	public override void DrawIndexed( GpuBuffer vertexBuffer, GpuBuffer indexBuffer, Graphics.PrimitiveType primitiveType, int startIndex, int indexCount ) => DrawPending( new GeometryDraw
	{
		Vertices = BufferOf( vertexBuffer ),
		Layout = pendingLayout,
		Indices = BufferOf( indexBuffer ),
		IndexFormat = IndexFormatOf( indexBuffer ),
		Topology = Topology( primitiveType ),
		First = startIndex,
		Count = indexCount,
	} );

	public override void DrawInstancedIndirect( GpuBuffer vertexBuffer, Graphics.PrimitiveType primitiveType, GpuBuffer indirectBuffer, uint bufferOffset, uint drawCount, uint stride ) => DrawPending( new GeometryDraw
	{
		Vertices = vertexBuffer is null ? default : BufferOf( vertexBuffer ),
		Layout = vertexBuffer is null ? null : pendingLayout,
		Topology = Topology( primitiveType ),
		Arguments = BufferOf( indirectBuffer ),
		ArgumentsOffset = bufferOffset,
		DrawCount = (int)drawCount,
		Stride = (int)stride,
	} );

	public override void DrawIndexedInstancedIndirect( GpuBuffer vertexBuffer, GpuBuffer indexBuffer, Graphics.PrimitiveType primitiveType, GpuBuffer indirectBuffer, uint bufferOffset, uint drawCount, uint stride ) => DrawPending( new GeometryDraw
	{
		Vertices = vertexBuffer is null ? default : BufferOf( vertexBuffer ),
		Layout = vertexBuffer is null ? null : pendingLayout,
		Indices = BufferOf( indexBuffer ),
		IndexFormat = IndexFormatOf( indexBuffer ),
		Topology = Topology( primitiveType ),
		Arguments = BufferOf( indirectBuffer ),
		ArgumentsOffset = bufferOffset,
		DrawCount = (int)drawCount,
		Stride = (int)stride,
	} );

	//
	// Models
	//

	/// <summary>
	/// A model at a LOD (0 with none), an instance per transform: the transforms written as native writes them into the
	/// frame's transform buffer, which the model's shaders read through their instance ids.
	/// </summary>
	public override void DrawModel( Model model, ReadOnlySpan<Transform> transforms, int? lodLevel, RenderAttributes attributes )
	{
		if ( list is null ) _ = Recording;
		if ( transforms.IsEmpty ) return;
		var geometry = GeometryOf( model, lodLevel ?? 0 );
		if ( geometry.Draws.Length == 0 ) return;

		// GPU-driven in a block that draws game draws that way (a custom object's), queued with the draws around it
		if ( TryQueueGameDraw( geometry, transforms, attributes, out var why ) ) return;

		var (buffer, ids) = UploadTransforms( transforms );
		if ( CullView is { } view && DrawCulled( model, geometry, attributes, view, buffer, (int)(ids.Offset / sizeof( uint )), transforms.Length, why ) ) return;
		DrawModelGeometry( geometry, attributes, transforms.Length, transforms: buffer, ids: ids, kind: why );
	}

	/// <summary>
	/// <paramref name="count"/> instances of each of the model's LOD 0 draw calls, every mesh group, with its material's
	/// shader: what the terrain clipmap draws its meshlets with, its shaders reading <c>SV_InstanceID</c>; the instance ids the
	/// block has bound (a custom object's, its own transform's first).
	/// </summary>
	public override void DrawModel( Model model, int count, RenderAttributes attributes )
	{
		if ( list is null ) _ = Recording;
		var geometry = GeometryOf( model, 0 );
		if ( geometry.Draws.Length == 0 ) return;
		if ( TryQueueGameDraw( geometry, default, attributes, out var why, count ) ) return;

		// CPU-driven: after what's queued (recording draws the queue first), every instance the object's (else, outside an
		// object's block, the block's instance ids as they are)
		_ = Recording;
		DrawModelGeometry( geometry, attributes, count, ids: ObjectSlot() is { } slot ? RepeatedIds( slot, count ) : default, kind: why );
	}

	/// <summary>The model's LOD 0 draw calls, each drawn with its indirect arguments, its shaders reading <c>SV_InstanceID</c>.</summary>
	public override void DrawModelIndirect( Model model, GpuBuffer arguments, int argumentsOffset, RenderAttributes attributes )
	{
		_ = Recording;
		DrawModelGeometry( GeometryOf( model, 0 ), attributes, 1, BufferOf( arguments ), argumentsOffset );
	}

	/// <summary>
	/// The model's draw calls at a LOD, each drawn with its indirect arguments, instance i reading transform i of
	/// <paramref name="transforms"/> as <c>g_TransformBuffer</c>.
	/// </summary>
	public override void DrawModelIndirect( Model model, GpuBuffer transforms, GpuBuffer arguments, int argumentsOffset, int lodLevel, RenderAttributes attributes )
	{
		_ = Recording;
		var geometry = GeometryOf( model, lodLevel );
		if ( geometry.Draws.Length == 0 ) return;
		DrawModelGeometry( geometry, attributes, 1, BufferOf( arguments ), argumentsOffset, BufferOf( transforms ), InstanceIds( 0, transforms.ElementCount ) );
	}

	//
	// Copies, grabs and mips
	//

	public override void CopyTexture( Texture source, Texture destination, int sourceMip, int sourceSlice, int destinationMip, int destinationSlice )
	{
		if ( OutsideBlock )
		{
			// Outside a render block a copy is recorded with the update's uploads, before the next block draws
			using ( BeginUpdateWork() ) CopyTexture( source, destination, sourceMip, sourceSlice, destinationMip, destinationSlice );
			return;
		}

		_ = Recording;
		if ( source == destination && sourceMip == destinationMip && sourceSlice == destinationSlice ) return;
		CopyLevel( source, sourceMip, sourceSlice, destination, destinationMip, destinationSlice );
	}

	public override void ResolveColor( Texture destination, Rect viewport )
	{
		_ = Recording;
		EngineWrites( destination );
		var saved = context.Viewport;
		SetViewport( viewport );
		context.CopyTarget( TextureOf( destination ) );
		context.Viewport = saved;
	}

	/// <summary>
	/// Resolve multisampled HDR colour the next draws resolve (<see cref="ResolveColor"/>, a draw sampling its own target) weighted
	/// by each sample's tonemapped brightness at <paramref name="viewConstants"/>' exposure, as Borealis resolves the frame
	/// (<see cref="GraphicsContext.WeightedResolve"/>): a block's view constants inside it, null outside, where they average.
	/// </summary>
	internal void WeightResolves( byte[] viewConstants )
	{
		context.WeightedResolve = viewConstants is null ? null : Shader( "shaders/passes/frame/msaa_resolve_cs.shader" );
		context.ResolveViewConstants = viewConstants;
	}

	[ThreadStatic] static Texture outputDepth;

	/// <summary>
	/// The finished frame's depth while the stages that draw over its output run, whose target has none: what
	/// <see cref="ResolveDepth"/> grabs on this thread (a game's own post processing at <c>AfterPostProcess</c>). Null otherwise.
	/// </summary>
	internal Texture OutputDepth
	{
		get => outputDepth;
		set => outputDepth = value;
	}

	/// <summary>
	/// The grabbed depth's own format, which is all it copies into: a scene's depth has a stencil only once something drawn
	/// needs one.
	/// </summary>
	public override ImageFormat GrabDepthFormat
	{
		get
		{
			_ = Recording;
			var depth = !context.Depth.IsValid && OutputDepth is { } frameDepth ? TextureOf( frameDepth ) : context.Depth;
			if ( !depth.IsValid ) return ImageFormat.Default;

			return gpu.InfoOf( depth ).Format switch
			{
				GpuFormat.D32Float => ImageFormat.D32,
				GpuFormat.D16Unorm => ImageFormat.D16,
				_ => ImageFormat.Default,
			};
		}
	}

	/// <summary>
	/// Copy the viewport's part of the bound depth into <paramref name="destination"/>, as native resolves it. Multisampled depth
	/// into a single-sampled texture is resolved whole.
	/// </summary>
	public override void ResolveDepth( Texture destination, Rect viewport )
	{
		_ = Recording;
		EngineWrites( destination );
		var to = TextureOf( destination );

		// Over a frame's output (AfterPostProcess, AfterUI) no depth is bound: the frame's, as native's view still has it
		if ( !context.Depth.IsValid && OutputDepth is { } frameDepth )
		{
			var from = TextureOf( frameDepth );
			if ( !context.CopyDepth( from, to, new System.Numerics.Vector4( 0, 0, frameDepth.Width, frameDepth.Height ) ) ) throw CannotCopyDepth( from, to );
			return;
		}

		var saved = context.Viewport;
		SetViewport( viewport );
		var copied = context.CopyDepth( to );
		context.Viewport = saved;
		if ( !copied ) throw CannotCopyDepth( context.Depth, to );
	}

	NotSupportedException CannotCopyDepth( TextureHandle source, TextureHandle destination )
	{
		var a = gpu.InfoOf( source );
		var b = gpu.InfoOf( destination );
		return new NotSupportedException( $"Copying depth ({a.Format} x{a.Samples} {a.Width}x{a.Height}) into {b.Format} x{b.Samples} {b.Width}x{b.Height} on Borealis.Vulkan" );
	}

	public override void GenerateMipMaps( Texture texture, Graphics.DownsampleMethod method, int initialMip )
	{
		if ( OutsideBlock )
		{
			using ( BeginUpdateWork() ) GenerateMipMaps( texture, method, initialMip );
			return;
		}

		_ = Recording;
		EngineWrites( texture );
		switch ( method )
		{
			// Gaussian and GGX: downsample_cs, a mip a pass, its kernel by the method
			case Graphics.DownsampleMethod.GaussianBlur or Graphics.DownsampleMethod.GaussianBorder or Graphics.DownsampleMethod.GGX:
				context.GenerateMips( TextureOf( texture ), Shader( "shaders/passes/frame/downsample_cs.shader" ), (int)method, initialMip );
				break;

			// Box, min, max and min-max: downsample_spd, six mips a pass, as Source 2 runs them
			default:
				context.DownsampleSpd( TextureOf( texture ), Shader( "shaders/passes/frame/downsample_spd.shader" ), (int)method, initialMip );
				break;
		}
	}

	//
	// Compute
	//

	public override void Dispatch( Material computeMaterial, RenderAttributes attributes, int threadsX, int threadsY, int threadsZ )
	{
		if ( DefersDispatch )
		{
			DeferDispatch( computeMaterial, attributes, threadsX, threadsY, threadsZ, null, 0 );
			return;
		}

		if ( OutsideBlock )
		{
			// Outside a render block a dispatch is recorded with the update's uploads (gizmo text from layout), before the next block
			using ( BeginUpdateWork() ) Dispatch( computeMaterial, attributes, threadsX, threadsY, threadsZ );
			return;
		}

		_ = Recording;
		drawer.Material = null;
		// Skipped while its variant is made or compiled (a scene object's, made on a worker), as a draw is; it runs once made
		var computeShader = Require( computeMaterial );
		NoteSunShadowReads( computeShader );
		if ( !context.Dispatch( computeShader, LowerForDispatch( attributes ), threadsX, threadsY, threadsZ ) && !context.DispatchPending )
			throw new InvalidOperationException( $"{computeMaterial} didn't dispatch on Borealis.Vulkan" );
	}

	public override void DispatchIndirect( Material computeMaterial, RenderAttributes attributes, GpuBuffer indirectBuffer, uint bufferOffset )
	{
		if ( DefersDispatch )
		{
			DeferDispatch( computeMaterial, attributes, 0, 0, 0, indirectBuffer, bufferOffset );
			return;
		}

		if ( OutsideBlock )
		{
			using ( BeginUpdateWork() ) DispatchIndirect( computeMaterial, attributes, indirectBuffer, bufferOffset );
			return;
		}

		_ = Recording;
		drawer.Material = null;
		var computeShader = Require( computeMaterial );
		NoteSunShadowReads( computeShader );
		if ( !context.DispatchIndirect( computeShader, LowerForDispatch( attributes ), BufferOf( indirectBuffer ), bufferOffset ) && !context.DispatchPending )
			throw new InvalidOperationException( $"{computeMaterial} didn't dispatch on Borealis.Vulkan" );
	}

	/// <summary>
	/// During overlap the render thread owns the recording state. Copy main-thread dispatch attributes and replay the
	/// dispatch in write order at the join.
	/// </summary>
	bool DefersDispatch => Overlapping && !Graphics.IsActive;

	// Kept dispatches, reused: each with its attributes' copy and the delegate that records it, so deferring allocates nothing
	readonly Stack<DeferredDispatch> deferredDispatches = new();

	void DeferDispatch( Material computeMaterial, RenderAttributes attributes, int threadsX, int threadsY, int threadsZ, GpuBuffer indirectBuffer, uint bufferOffset )
	{
		var deferred = deferredDispatches.Count > 0 ? deferredDispatches.Pop() : new DeferredDispatch( this );
		attributes.MergeTo( deferred.Attributes );
		deferred.Material = computeMaterial;
		deferred.X = threadsX;
		deferred.Y = threadsY;
		deferred.Z = threadsZ;
		deferred.Indirect = indirectBuffer;
		deferred.Offset = bufferOffset;
		DeferUpdateWork( deferred.Run );
	}

	sealed class DeferredDispatch
	{
		readonly BorealisVulkanRenderBackend backend;
		public readonly RenderAttributes Attributes = new();
		public readonly Action Run;
		public Material Material;
		public GpuBuffer Indirect;
		public uint Offset;
		public int X, Y, Z;

		public DeferredDispatch( BorealisVulkanRenderBackend backend )
		{
			this.backend = backend;
			Run = Record;
		}

		void Record()
		{
			try
			{
				// What it reads may have gone since it was asked for
				if ( Indirect is null ) backend.Dispatch( Material, Attributes, X, Y, Z );
				else if ( Indirect.IsValid() ) backend.DispatchIndirect( Material, Attributes, Indirect, Offset );
			}
			finally
			{
				Attributes.Clear();
				Material = null;
				Indirect = null;
				backend.deferredDispatches.Push( this );
			}
		}
	}

	/// <summary>
	/// Build a view's depth chain from <paramref name="depth"/> into <paramref name="chain"/> (RG32F with mips, made for
	/// compute) in the block being recorded, as Borealis's depth chain layer builds one on Source 2.
	/// </summary>
	internal void BuildDepthChain( Texture depth, Texture chain )
	{
		_ = Recording;
		context.BuildDepthChain( TextureOf( depth ), TextureOf( chain ), Shader( "shaders/passes/frame/downsample_spd.shader" ) );
	}

	/// <summary>
	/// <see cref="BuildDepthChain"/> once something in the block being recorded reads <paramref name="chain"/> or writes
	/// <paramref name="depth"/> (<see cref="GraphicsContext.DeferDepthChain"/>); not at all in a block where nothing does.
	/// </summary>
	internal void DeferDepthChain( Texture depth, Texture chain )
	{
		_ = Recording;
		context.DeferDepthChain( TextureOf( depth ), TextureOf( chain ), Shader( "shaders/passes/frame/downsample_spd.shader" ) );
	}

	//
	// Auto exposure
	//

	/// <summary>Auto exposure on this device: native's tonemap system, ported (<see cref="AutoExposure"/>).</summary>
	internal AutoExposure CreateExposure() => new( gpu );

	/// <summary>A camera's tonemap settings (<see cref="TonemapSystem"/>) as <see cref="AutoExposure"/> takes them.</summary>
	internal static AutoExposure.Settings Settings( in SceneTonemapParameters_t p ) => new()
	{
		Min = p.m_flAutoExposureMin,
		Max = p.m_flAutoExposureMax,
		Compensation = p.m_flExposureCompensationScalar,
		PercentTarget = p.m_flTonemapPercentTarget,
		PercentBrightPixels = p.m_flTonemapPercentBrightPixels,
		MinAverageLuminance = p.m_flTonemapMinAvgLum,
		Rate = p.m_flRate,
		AccelerateDown = p.m_flAccelerateExposureDown,
		SpeedUp = p.m_flExposureAdaptationSpeedUp,
		SpeedDown = p.m_flExposureAdaptationSpeedDown,
		EvSmoothingRange = p.m_flTonemapEVSmoothingRange,
	};

	/// <summary>
	/// Counts the reserved luminance bucket over the HDR viewport before tonemapping. The bound colour target determines the
	/// counting size and receives no writes.
	/// </summary>
	internal void CountExposure( AutoExposure exposure, Texture color, Rect viewport, int samples = 1, int bucket = -1 )
	{
		_ = Recording;
		exposure.Draw( context, Shader( "shaders/passes/frame/tonemap_query.shader" ), TextureOf( color ), (int)viewport.Left, (int)viewport.Top, (int)viewport.Width, (int)viewport.Height, samples, bucket );
	}

	/// <summary>
	/// <see cref="CountExposure(AutoExposure, Texture, Rect, int, int)"/> for a frame of one colour everywhere (<paramref name="uniform"/>, as its texels hold it): counted
	/// without drawing where that's sure (<see cref="AutoExposure.CountUniform"/>), else drawn.
	/// </summary>
	internal void CountExposure( AutoExposure exposure, Color uniform, Texture color, Rect viewport, int samples, int bucket )
	{
		if ( exposure.CountUniform( new Num.Vector4( uniform.r, uniform.g, uniform.b, uniform.a ), (int)viewport.Width, (int)viewport.Height, samples, bucket ) ) return;
		CountExposure( exposure, color, viewport, samples, bucket );
	}

	//
	// Barriers: layouts are tracked, so a transition only orders memory
	//

	public override void ResourceBarrierTransition( Texture texture, ResourceState state, int mip ) => Barrier();
	public override void ResourceBarrierTransition( GpuBuffer buffer, ResourceState state ) => Barrier();
	public override void ResourceBarrierTransition( GpuBuffer buffer, ResourceState before, ResourceState after ) => Barrier();
	public override void UavBarrier( Texture texture ) => Barrier();
	public override void UavBarrier( GpuBuffer buffer ) => Barrier();

	void Barrier()
	{
		_ = Recording;
		context.MemoryBarrier();
	}

	//
	// Buffers
	//

	public override unsafe void SetBufferData( GpuBuffer buffer, IntPtr data, int size, int offset )
	{
		// The main thread's write while the render thread draws doesn't wait for it (it may hold a lock the frame's drawing
		// takes): its bytes are kept and written, in order, once the frame is drawn
		if ( drawing && ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread )
		{
			StageBufferData( buffer, new ReadOnlySpan<byte>( (void*)data, size ), offset );
			return;
		}

		FromMain();
		WriteBufferData( buffer, new ReadOnlySpan<byte>( (void*)data, size ), offset );
	}

	void WriteBufferData( GpuBuffer buffer, ReadOnlySpan<byte> bytes, int offset )
	{
		var handle = BufferOf( buffer );

		// In a block, in order with its draws
		if ( list is not null )
		{
			// After the game draws queued before it, which may read the old values
			FlushGameDraws();
			context.UpdateBuffer( handle, bytes, offset );
			return;
		}

		// Batch writes outside a block into the upload list submitted before the next block.
		DropStaleUploads();
		if ( uploads is null ) BeginUploads();

		// A second write to a buffer waits for the first, in case they overlap
		if ( !written.Add( handle ) )
		{
			uploads.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			written.Clear();
			written.Add( handle );
		}

		uploads.UpdateBuffer( handle, bytes, offset );
		UploadsRecorded++;
	}

	GpuCommandList uploads;
	readonly HashSet<BufferHandle> written = new();

	/// <summary>Buffer writes recorded outside blocks, for tests.</summary>
	public int UploadsRecorded { get; private set; }

	/// <summary>
	/// Begins the upload list in the current device frame. During handover only the slot switch must finish before uploads
	/// start.
	/// </summary>
	void BeginUploads()
	{
		// The render thread records in the frame it draws; the main thread's waits for the next frame's switch
		if ( FrameAhead && !ThreadSafe.IsRenderThread ) WaitForAheadSwitch();
		else FollowFrame();

		// Following the frame can record uploads of its own: joining the frame thread releases and adopts textures the game let
		// go of while it drew (ReleaseDeferred, a copy each) and writes what was staged. Those began a list already; replacing it
		// would leave it recording, unreferenced, and every resource destroyed after it waiting for it forever.
		DropStaleUploads();
		if ( uploads is not null ) return;

		// Waiting for the frame switch or a relocation can pump game continuations. A texture update
		// there would start a second list, which this assignment would orphan when the wait ends.
		using var noContext = NoSyncContext.Enter();
		uploads = gpu.BeginCommandList( QueueType.Graphics, "Engine uploads" );
		uploadsFrame = uploads.BeganInFrame;
		written.Clear();

		// Its writes wait for what was submitted before it: a buffer the game writes every update is still being read by the
		// last frame's draws, or written by its dispatches
		uploads.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
	}

	// The device frame the list of uploads began in: a list the device recycled and began again for someone else began later
	ulong uploadsFrame;

	/// <summary>Lists of uploads given up for the device having recycled them unsubmitted (<see cref="DropStaleUploads"/>), for tests.</summary>
	internal int StaleUploadLists { get; private set; }

	/// <summary>
	/// Discards uploads if the device recycled their slot before submission. The list may already belong to another recorder.
	/// </summary>
	void DropStaleUploads()
	{
		if ( uploads is null || (uploads.IsRecording && uploads.BeganInFrame == uploadsFrame) ) return;

		StaleUploadLists++;
		if ( StaleUploadLists == 1 )
		{
			Log.Warning( $"Borealis.Vulkan: the list of uploads begun in device frame {uploadsFrame} went unsubmitted until the device recycled it " +
				$"(found in frame {gpu.FrameNumber} on {(ThreadSafe.IsRenderThread ? "the render thread" : ThreadSafe.IsMainThread ? "the main thread" : "a worker")}, " +
				$"engine frame {Application.FrameCount}, {(drawing ? "while the render thread draws" : "nothing drawing")}); its writes and " +
				$"{uploadReadbacks.Count} readbacks are lost and a new list begins" );
		}

		// Its readbacks' copies went with it: their callbacks never come, and their buffers go back as a read one's do
		foreach ( var readback in uploadReadbacks ) readback.ReturnTo.Enqueue( readback.Buffer );
		uploadReadbacks.Clear();

		if ( ReferenceEquals( lendNext, uploads ) )
		{
			lendNext = null;
			inUploads = false;
		}

		uploads = null;
		written.Clear();
	}

	/// <summary>
	/// Submits writes before an operation that depends on them. With <paramref name="later"/>, the next queue submission
	/// includes them in order.
	/// </summary>
	void SubmitUploads( bool later = false )
	{
		DropStaleUploads();
		if ( uploads is null ) return;
		var list = uploads;
		uploads = null;
		try
		{
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
		}
		catch
		{
			list.Discard();
			throw;
		}
		SubmittedReadbacks( uploadReadbacks, later ? gpu.SubmitLater( list ) : gpu.Submit( list ) );
	}

	/// <summary>Read a buffer's backing, after everything submitted so far. Not inside a block, which hasn't been submitted.</summary>
	public override void ReadBuffer( GpuBuffer buffer, Span<byte> data, long offset )
	{
		FromMain();
		if ( list is not null ) throw new NotSupportedException( "Buffer reads inside a render block on Borealis.Vulkan" );
		if ( data.IsEmpty ) return;

		var handle = BufferOf( buffer );
		SubmitUploads();
		var readback = gpu.CreateBuffer( new BufferInfo { Size = data.Length, Memory = MemoryLocation.Readback, Name = "Readback" } );
		try
		{
			var copy = gpu.BeginCommandList( QueueType.Graphics, "Readback" );
			copy.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
			copy.CopyBuffer( handle, offset, readback, 0, data.Length );
			copy.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
			using ( RenderSync.Readback( "GpuBuffer.GetData" ) ) gpu.Wait( gpu.Submit( copy ) );
			gpu.Map( readback )[..data.Length].CopyTo( data );
		}
		finally
		{
			gpu.Destroy( readback );
		}
	}

	//
	// Readback
	//

	/// <summary>
	/// A mip of a texture's backing as bytes (every slice of a volume's, one after another), in its Borealis.Vulkan format, after
	/// everything submitted so far.
	/// </summary>
	public byte[] ReadBytes( Texture texture, int mip = 0 )
	{
		ReadFromMain();
		var (handle, viewLayout) = ReadSourceOf( texture );
		var info = gpu.InfoOf( handle );
		if ( ReadbackBytes( info, mip ) is not { } size ) throw new NotSupportedException( $"Reading back {info.Width}x{info.Height}x{info.Depth} {info.Format}: past what one readback holds" );
		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			return ReadTextureToBuffer( handle, readback, mip, 0, viewLayout )[..size].ToArray();
		}
		finally
		{
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	/// <summary>The engine form of a backing's format, for converting what's read back, or null.</summary>
	internal static ImageFormat? ImageFormatOf( GpuFormat format ) => format.Linear() switch
	{
		GpuFormat.RGBA8Unorm => ImageFormat.RGBA8888,
		GpuFormat.BGRA8Unorm => ImageFormat.BGRA8888,
		GpuFormat.R8Unorm => ImageFormat.I8,
		GpuFormat.RG8Unorm => ImageFormat.IA88,
		GpuFormat.BGR10A2Unorm => ImageFormat.BGRA1010102,
		GpuFormat.RG32Uint => ImageFormat.RG3232,
		GpuFormat.RGBA32Uint => ImageFormat.RGBA32323232,
		GpuFormat.RGBA16Float => ImageFormat.RGBA16161616F,
		GpuFormat.RGBA16Unorm => ImageFormat.RGBA16161616,
		GpuFormat.RG16Float => ImageFormat.RG1616F,
		GpuFormat.R16Float => ImageFormat.R16F,
		GpuFormat.R16Unorm => ImageFormat.R16,
		GpuFormat.RG16Unorm => ImageFormat.RG1616,
		GpuFormat.R32Float => ImageFormat.R32F,
		GpuFormat.RG32Float => ImageFormat.RG3232F,
		GpuFormat.RGBA32Float => ImageFormat.RGBA32323232F,
		GpuFormat.R32Uint => ImageFormat.R32_UINT,
		GpuFormat.RGB10A2Unorm => ImageFormat.RGBA1010102,
		GpuFormat.RG11B10Float => ImageFormat.R11G11B10F,
		GpuFormat.BC1Unorm => ImageFormat.DXT1,
		GpuFormat.BC2Unorm => ImageFormat.DXT3,
		GpuFormat.BC3Unorm => ImageFormat.DXT5,
		GpuFormat.BC4Unorm => ImageFormat.ATI1N,
		GpuFormat.BC5Unorm => ImageFormat.ATI2N,
		GpuFormat.BC6HUfloat => ImageFormat.BC6H,
		GpuFormat.BC7Unorm => ImageFormat.BC7,
		_ => null,
	};

	/// <summary>
	/// Mip 0 of an RGBA8 texture's backing, after everything submitted so far: what the device drew into it.
	/// </summary>
	public Color32[] ReadPixels( Texture texture )
	{
		ReadFromMain();
		var handle = TextureOf( texture );
		var info = gpu.InfoOf( handle );
		if ( info.Format is not (GpuFormat.RGBA8Unorm or GpuFormat.RGBA8Srgb) ) throw new NotSupportedException( $"Reading {info.Format} back" );

		// The copy writes every slice of a volume: the buffer holds them, the first is read
		if ( ReadbackBytes( info ) is not { } size ) throw new NotSupportedException( $"Reading back {info.Width}x{info.Height}x{info.Depth} {info.Format}: past what one readback holds" );
		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			var bytes = ReadTextureToBuffer( handle, readback );
			var pixels = new Color32[info.Width * info.Height];
			var destination = MemoryMarshal.AsBytes( pixels.AsSpan() );
			bytes[..destination.Length].CopyTo( destination );
			return pixels;
		}
		finally
		{
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	/// <summary>
	/// Start the device's next frame: what the frames before the last one used is recycled, and destroyed backings freed.
	/// </summary>
	public void NextFrame()
	{
		SubmitUploads();
		services.BeginFrame();
		PublishCopies();
		PollReadbacks();
		FreeCollectedBackings();
		TakeReplacedShaders();
	}

	/// <summary>The renderer services' frame, which every device frame moves on: GPU-driven drawing recycles its per-frame memory by it.</summary>
	internal uint ServicesFrame => services.GpuDrivenFrame;

	readonly Action<string> shaderFileWritten;

	public void Dispose()
	{
		System.Threading.Interlocked.Exchange( ref pipelineCacheSave, null )?.Wait();
		if ( MaterialSunShadows.Resolve?.Target == this ) MaterialSunShadows.Resolve = null;
		if ( MaterialStencil.Resolve?.Target == this ) MaterialStencil.Resolve = null;
		BaseFileSystem.FileWritten -= shaderFileWritten;
		StopFrameThread();
		foreach ( var texture in pendingCopies.Keys ) CancelCopy( texture );
		BorealisVulkanFrameLatency.Forget( gpu );
		Unregister( this );
		while ( workerUpdates.TryDequeue( out var update ) ) ArrayPool<byte>.Shared.Return( update.Data );
		if ( !lent ) list?.Discard();
		list = null;
		SubmitUploads();
		gpu.WaitIdle();
		DestroyReadbacks();

		CloseViews();
		foreach ( var handle in ownedBuffers ) gpu.Destroy( handle );
		if ( errorTexture.IsValid )
		{
			context.Forget( errorTexture );
			gpu.Destroy( errorTexture );
			errorTexture = default;
		}
		DestroyModelGeometry();
		FinishBusyRead();
		if ( services.PassTimer == busyTimer ) services.PassTimer = null;
		busyTimer?.Dispose();
		busyTimer = null;
		gpu.Destroy( pipelineTextures );
		foreach ( var package in mapVpks ) package.Dispose();
		mapVpks.Clear();
		foreach ( var (sampler, _) in samplers.Values ) gpu.Destroy( sampler );
		ownedBuffers.Clear();
		samplers.Clear();
		textures.Clear();
		buffers.Clear();

		context.Release();
		drawer.Dispose();
		services.Dispose();
		if ( ownsDevice ) gpu.Dispose();
		try { compiledSlang?.Delete( recursive: true ); }
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Borealis.Vulkan: couldn't remove temporary shader files: {e.Message}" );
		}
	}
}

/// <summary>A frame block that binds its depth only when a draw needs it (<see cref="BorealisVulkanRenderBackend.DeferredDepth"/>).</summary>
internal interface IDeferredFrameDepth
{
	/// <summary>Whether what's bound now is the frame's own target (not a render target of a stage's own).</summary>
	bool DrawsIntoFrame();

	/// <summary>Bind the frame's depth with its colour from now on, resolving it first.</summary>
	void BindDepthNow();
}
