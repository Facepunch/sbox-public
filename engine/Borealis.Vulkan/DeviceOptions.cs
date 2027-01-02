namespace Borealis.Vulkan;

/// <summary>
/// How to create a <see cref="Device"/>.
/// </summary>
public sealed class DeviceOptions
{
	/// <summary>
	/// Optional profiler for device creation and subsequent device operations.
	/// </summary>
	public IDeviceProfiler Profiler { get; init; }

	/// <summary>The application's name, which drivers and tools see.</summary>
	public string ApplicationName { get; init; } = "Borealis";

	/// <summary>
	/// Engine name exposed to drivers and tools. Drivers use it with <see cref="ApplicationName"/> to select profiles
	/// that can affect rendering, including AMD trilinear filtering.
	/// </summary>
	public string EngineName { get; init; } = "Borealis";

	/// <summary>
	/// Turn on the Khronos validation layer, when it's installed, and route its messages to <see cref="Message"/>.
	/// </summary>
	public bool Validation { get; init; }

	/// <summary>
	/// With <see cref="Validation"/>, also check synchronisation (barriers, queue ordering). Slower.
	/// </summary>
	public bool SynchronizationValidation { get; init; }

	/// <summary>Enable best-practices warnings in the validation layer.</summary>
	internal bool BestPracticesValidation { get; init; }

	/// <summary>
	/// Instrument shaders to detect invalid descriptor and buffer accesses on the GPU. Requires <see cref="Validation"/>
	/// and adds execution overhead.
	/// </summary>
	public bool GpuAssistedValidation { get; init; }

	/// <summary>
	/// Check descriptor indices, resource lifetime and buffer bounds in shaders during GPU-assisted validation.
	/// Disabling this avoids driver resets on some AMD GPUs while retaining post-submission checks of recorded descriptor accesses.
	/// </summary>
	public bool GpuAssistedDescriptorChecks { get; init; } = true;

	/// <summary>
	/// Write host-visible list start and end markers using VK_AMD_buffer_marker where supported.
	/// <see cref="Device.DescribeRecentSubmissions"/> uses them to locate a GPU stall.
	/// </summary>
	public bool ProgressMarkers { get; init; }

	/// <summary>
	/// With <see cref="ProgressMarkers"/>, mark the start and end of each label to identify a stalled pass. Disabled by
	/// default.
	/// </summary>
	public bool PassProgressMarkers { get; init; }

	/// <summary>
	/// Receives diagnostic tags and breadcrumbs, startup failures and device-loss reports. Null disables reporting.
	/// </summary>
	public ICrashReporter CrashReporter { get; init; }

	/// <summary>Simulate startup with no compatible adapter.</summary>
	internal bool RejectAdaptersForTests { get; init; }

	/// <summary>
	/// Simulate a startup failure at a stage, as its call would fail there: <c>loader</c> (no Vulkan loader found),
	/// <c>instance</c> (vkCreateInstance returning VK_ERROR_INCOMPATIBLE_DRIVER), <c>device</c> (vkCreateDevice returning
	/// VK_ERROR_INITIALIZATION_FAILED) or <c>setup</c> (vkAllocateMemory returning VK_ERROR_OUT_OF_DEVICE_MEMORY).
	/// </summary>
	internal string FailStartupForTests { get; init; }

	/// <summary>
	/// Enable Aftermath shader debug information, resource tracking and automatic checkpoints through
	/// VK_NV_device_diagnostics_config.
	/// Crash dumps and progress markers work independently.
	/// </summary>
	public bool GpuDiagnostics { get; init; }

	/// <summary>
	/// Root folder for driver fault data in <c>gpu_crash_dumps</c> and Aftermath data in <c>aftermath_dumps</c>. Null
	/// disables dump files.
	/// </summary>
	public string CrashDumpFolder { get; init; }

	/// <summary>
	/// Monitor frame progress on a dedicated thread. For frames over one second, record the frame thread's device call
	/// and queue progress and warn when the frame ends.
	/// </summary>
	public bool HangWatch { get; init; }

	/// <summary>
	/// Collect per-executable shader statistics in <see cref="Device.ShaderStatistics"/> when
	/// VK_KHR_pipeline_executable_properties is available.
	/// </summary>
	public bool ShaderStatistics { get; init; }

	/// <summary>
	/// Artificial video memory budget in bytes for exercising allocation failures and system-memory fallback. Zero uses
	/// the driver's budget.
	/// <c>-borealisvulkan-vrambudget &lt;MiB&gt;</c> and <c>BOREALIS_VULKAN_MEMORY_BUDGET</c> specify the budget in MiB.
	/// </summary>
	public long MemoryBudgetBytes { get; init; } = MemoryBudgetSwitch();

	/// <summary>
	/// Track GPU addresses of live and recently freed buffers for device-loss reports when drivers only report image bindings.
	/// Enable with <c>-borealisvulkan-bufferaddresses</c> or <c>BOREALIS_VULKAN_BUFFER_ADDRESSES=1</c>.
	/// </summary>
	public bool BufferAddresses { get; init; } = Environment.GetCommandLineArgs().Contains( "-borealisvulkan-bufferaddresses", StringComparer.OrdinalIgnoreCase )
		|| Environment.GetEnvironmentVariable( "BOREALIS_VULKAN_BUFFER_ADDRESSES" ) == "1";

	static long MemoryBudgetSwitch()
	{
		var args = Environment.GetCommandLineArgs();
		var at = Array.FindIndex( args, a => a.Equals( "-borealisvulkan-vrambudget", StringComparison.OrdinalIgnoreCase ) );
		var text = at >= 0 && at + 1 < args.Length ? args[at + 1] : Environment.GetEnvironmentVariable( "BOREALIS_VULKAN_MEMORY_BUDGET" );
		return long.TryParse( text, out var mebibytes ) && mebibytes > 0 ? mebibytes << 20 : 0;
	}

	/// <summary>
	/// Hardware performance counters per GPU scope (<see cref="Device.Counters"/>, AMD's GPUPerfAPI on AMD GPUs): a preset
	/// (<see cref="GpuCounters.Presets"/>), counter names, or both, separated by commas; <c>list</c> also lists every counter
	/// the device has. Null leaves them off: no library is loaded and nothing is added to the device. From
	/// <c>-gpucounters [selection]</c> or <c>BOREALIS_VULKAN_COUNTERS</c>. See docs/reference/gpu-counters.md.
	/// </summary>
	public string GpuCounters { get; init; } = GpuCountersSwitch();

	static string GpuCountersSwitch()
	{
		var args = Environment.GetCommandLineArgs();
		var at = Array.FindIndex( args, a => a.Equals( "-gpucounters", StringComparison.OrdinalIgnoreCase ) );
		if ( at < 0 ) return Environment.GetEnvironmentVariable( "BOREALIS_VULKAN_COUNTERS" ) is { Length: > 0 } text && text != "0" ? text : null;
		return at + 1 < args.Length && !args[at + 1].StartsWith( '-' ) && !args[at + 1].StartsWith( '+' ) ? args[at + 1] : "default";
	}

	/// <summary>Frames the CPU may record ahead of the GPU.</summary>
	public int FramesInFlight { get; init; } = 2;

	/// <summary>Enable task and mesh shaders (VK_EXT_mesh_shader) where the device has them; off leaves them out.</summary>
	public bool MeshShaders { get; init; } = true;

	/// <summary>
	/// Allow update-after-bind for bindless storage buffers when supported. Disable to exercise the update-while-unused
	/// fallback.
	/// </summary>
	internal bool StorageBufferUpdateAfterBind { get; init; } = true;

	/// <summary>
	/// Use fast graphics pipeline libraries where supported. Disable with <c>-no-pipeline-library</c> or
	/// <c>BOREALIS_PIPELINE_LIBRARY=0</c>.
	/// </summary>
	public bool PipelineLibraries { get; init; } = !Environment.GetCommandLineArgs().Contains( "-no-pipeline-library", StringComparer.OrdinalIgnoreCase )
		&& Environment.GetEnvironmentVariable( "BOREALIS_PIPELINE_LIBRARY" ) != "0";

	/// <summary>
	/// Save linked parts in <c>pipeline-parts.txt</c> under <see cref="PipelineCacheFolder"/> and prebuild them as their
	/// shaders become available next run.
	/// Requires pipeline libraries. Disable with <c>-no-part-manifest</c> or <c>BOREALIS_PART_MANIFEST=0</c>.
	/// </summary>
	public bool PipelinePartManifest { get; init; } = !Environment.GetCommandLineArgs().Contains( "-no-part-manifest", StringComparer.OrdinalIgnoreCase )
		&& Environment.GetEnvironmentVariable( "BOREALIS_PART_MANIFEST" ) != "0";

	/// <summary>Replay a shader's parts when it appears. Use a separate menu cache until
	/// <see cref="Device.PrewarmRecordedShaders"/> loads the game cache and the remaining recorded shaders.</summary>
	public bool DeferRecordedShaders { get; init; }

	/// <summary>Part of the adapter's name to prefer, or null for the first discrete GPU.</summary>
	public string PreferredAdapter { get; init; }

	/// <summary>
	/// Select a required <c>VkPhysicalDevice</c> for the newly created <c>VkInstance</c>, as required by an external
	/// runtime such as OpenXR. The returned handle must belong to that instance and meet Borealis's requirements;
	/// zero or an incompatible device fails creation. Takes precedence over <see cref="PreferredAdapter"/>.
	/// </summary>
	public Func<nint, nint> RequiredPhysicalDevice { get; init; }

	/// <summary>Whether swap chains will be made: enables the surface extensions. Offscreen devices can leave it off.</summary>
	public bool Presentation { get; init; } = true;

	/// <summary>
	/// More required instance extensions, for example those requested by a window system or external runtime.
	/// Creating the device fails if one isn't available.
	/// </summary>
	public IReadOnlyList<string> InstanceExtensions { get; init; }

	/// <summary>
	/// Instance extensions to enable where the loader has them, and leave out where it doesn't: what a library working on the
	/// device would like (a vendor upscaler, <see cref="Device.Native"/>).
	/// </summary>
	public IReadOnlyList<string> OptionalInstanceExtensions { get; init; }

	/// <summary>
	/// More required device extensions, for example those requested by an external runtime. Creating the device fails
	/// if the chosen physical device does not support one.
	/// </summary>
	public IReadOnlyList<string> DeviceExtensions { get; init; }

	/// <summary>
	/// Device extensions to enable where the device has them, asked for once the adapter is chosen: given the
	/// <c>VkInstance</c> and <c>VkPhysicalDevice</c>, as a vendor upscaler asks for its own. Null for none.
	/// </summary>
	public Func<nint, nint, IReadOnlyList<string>> OptionalDeviceExtensions { get; init; }

	/// <summary>Pipeline cache data saved from <see cref="Device.GetPipelineCacheData"/>, or null.</summary>
	public byte[] PipelineCacheData { get; init; }

	/// <summary>
	/// A folder to keep the pipeline cache in, or null for none: the file for this GPU and driver is loaded when the device
	/// is made (in place of <see cref="PipelineCacheData"/>), and saved by <see cref="Device.SavePipelineCache"/> and when
	/// the device is disposed, if pipelines were made since.
	/// </summary>
	public string PipelineCacheFolder { get; init; }

	/// <summary>Change when shader code generation changes to retire the driver's old compiled pipelines.</summary>
	public int PipelineCacheGeneration { get; init; }

	/// <summary>Validation and driver messages. Called on any thread. Errors are also counted in <see cref="Device.ValidationErrors"/>.</summary>
	public Action<DeviceMessage> Message { get; init; }

	/// <summary>Test hook called after module creation and before its recorded parts are queued, on the creating thread.</summary>
	internal Action<UInt128> QueueingRecordedParts { get; init; }
}

/// <summary>
/// How serious a <see cref="DeviceMessage"/> is.
/// </summary>
public enum MessageSeverity
{
	/// <summary>Diagnostic detail.</summary>
	Verbose,

	/// <summary>Information.</summary>
	Info,

	/// <summary>Probably a mistake, or slow.</summary>
	Warning,

	/// <summary>Invalid use of the API.</summary>
	Error,
}

/// <summary>
/// A message from the validation layer or the driver.
/// </summary>
public readonly record struct DeviceMessage( MessageSeverity Severity, string Id, string Text );

/// <summary>
/// The GPU a device runs on.
/// </summary>
public sealed class AdapterInfo
{
	/// <summary>Its name.</summary>
	public string Name { get; init; }

	/// <summary>PCI vendor id: 0x10DE NVIDIA, 0x1002 AMD, 0x8086 Intel...</summary>
	public uint VendorId { get; init; }

	/// <summary>PCI device id.</summary>
	public uint DeviceId { get; init; }

	/// <summary>Whether it's a discrete GPU.</summary>
	public bool Discrete { get; init; }

	/// <summary>Whether the GPU shares system memory with the CPU.</summary>
	public bool Integrated { get; init; }

	/// <summary>Whether it's a software rasteriser (Lavapipe, SwiftShader).</summary>
	public bool Software { get; init; }

	/// <summary>The Vulkan version it supports, as major.minor.patch.</summary>
	public string ApiVersion { get; init; }

	/// <summary>The driver's version, decoded as Source 2 reports it.</summary>
	public string DriverVersion { get; init; }

	/// <summary>The size of its device-local memory heaps together, in bytes.</summary>
	public ulong DeviceLocalBytes { get; init; }

	/// <summary>
	/// Whether any device-local memory type is inaccessible to the host. Software rasterisers can expose only
	/// host-visible memory.
	/// </summary>
	public bool HostHiddenMemory { get; init; }

	/// <summary>
	/// A Vulkan driver version as Source 2 writes it: NVIDIA packs 10.8.8.6 bits, everyone else 10.10.12.
	/// </summary>
	public static string DecodeDriverVersion( uint vendorId, uint driverVersion ) => vendorId == 0x10DE
		? $"{(driverVersion >> 22) & 0x3ff}.{(driverVersion >> 14) & 0xff}.{(driverVersion >> 6) & 0xff}.{driverVersion & 0x3f}"
		: $"{driverVersion >> 22}.{(driverVersion >> 12) & 0x3ff}.{driverVersion & 0xfff}";

	/// <inheritdoc/>
	public override string ToString() => $"{Name} (Vulkan {ApiVersion})";
}

/// <summary>
/// What a device can do beyond the baseline it requires.
/// </summary>
public sealed class DeviceCapabilities
{
	/// <summary>Whether compute work can run on its own queue beside graphics.</summary>
	public bool AsyncCompute { get; init; }

	/// <summary>Whether indirect draws can take their count from a buffer (always, on Vulkan 1.3 devices that report it).</summary>
	public bool DrawIndirectCount { get; init; }

	/// <summary>
	/// Whether the driver records one indirect draw per possible draw, making recording cost proportional to the maximum
	/// draw count.
	/// </summary>
	public bool CountedDrawsUnrolled { get; init; }

	/// <summary>
	/// Whether the GPU renders in tiles, in fast memory of its own: every rendering scope loads its targets from video memory
	/// and stores them back, whatever it draws.
	/// </summary>
	public bool TileBased { get; init; }

	/// <summary>Whether BC compressed textures can be sampled.</summary>
	public bool TextureCompressionBC { get; init; }

	/// <summary>The most anisotropy a sampler can use; 1 for none.</summary>
	public float MaxAnisotropy { get; init; }

	/// <summary>Whether the graphics queue can write timestamps, and nanoseconds per tick.</summary>
	public bool Timestamps { get; init; }

	/// <summary>Whether occlusion queries count every sample that passes (<see cref="OcclusionQueries"/>), not just whether any did.</summary>
	public bool PreciseOcclusion { get; init; }

	/// <summary>Whether pipeline statistics queries (<see cref="PipelineStatistics"/>) can be made.</summary>
	public bool PipelineStatistics { get; init; }

	/// <summary>Whether queries can be reset on the CPU (<see cref="TimestampQueries.ResetOnHost"/>), not only in a command list.</summary>
	public bool HostQueryReset { get; init; }

	/// <summary>Nanoseconds per timestamp tick.</summary>
	public float TimestampPeriod { get; init; }

	/// <summary>The largest 2D texture.</summary>
	public int MaxTextureSize { get; init; }

	/// <summary>Sample counts colour targets support, as a bit mask of 1, 2, 4, 8...</summary>
	public int ColorSampleCounts { get; init; }

	/// <summary>Constant buffer offsets must be multiples of this.</summary>
	public int UniformAlignment { get; init; }

	/// <summary>How many <see cref="BindingType.UniformBufferDynamic"/> bindings a pipeline layout may have, over all its sets.</summary>
	public int MaxDynamicUniformBuffers { get; init; }

	/// <summary>The most work groups a dispatch, direct or indirect, may ask for along X and along Y.</summary>
	public (uint X, uint Y) MaxComputeGroups { get; init; }

	/// <summary>Storage buffer offsets must be multiples of this.</summary>
	public int StorageAlignment { get; init; }

	/// <summary>How many sampled textures the bindless table holds.</summary>
	public int BindlessTextures { get; init; }

	/// <summary>How many samplers the bindless table holds.</summary>
	public int BindlessSamplers { get; init; }

	/// <summary>How many storage textures the bindless table holds.</summary>
	public int BindlessStorageTextures { get; init; }

	/// <summary>
	/// Whether pipelines can have task and mesh shaders (VK_EXT_mesh_shader) in place of vertex input and a vertex shader,
	/// drawn with <see cref="CommandList.DrawMeshTasksIndirect"/>.
	/// </summary>
	public bool MeshShaders { get; init; }

	/// <summary>
	/// Whether graphics pipelines are linked from parts made once each and shared (VK_EXT_graphics_pipeline_library with
	/// fast linking): creating one is then a fast link, and an optimised link replaces it in the background
	/// (<see cref="Device.CreateGraphicsPipeline"/>, <see cref="Device.PreparePipelineParts"/>).
	/// </summary>
	public bool PipelineLibraries { get; init; }

	/// <summary>
	/// Whether vertex shaders can use wave (subgroup) vote and ballot operations. Most GPUs can; Lavapipe and some mobile
	/// GPUs only have them in fragment, compute, task and mesh shaders, and reject vertex modules that use them.
	/// </summary>
	public bool VertexWaveOps { get; init; }

	/// <summary>Whether a graphics pipeline can require 32-lane subgroups in its fragment stage.</summary>
	public bool FragmentWave32 { get; init; }
}
