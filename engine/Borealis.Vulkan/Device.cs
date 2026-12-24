using Borealis.Vulkan.Memory;
using Borealis.Vulkan.Bindings;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// Owns the Vulkan queues and resources for a device. Destroying a resource by handle defers its release until the
/// GPU finishes using it.
/// </summary>
public sealed unsafe partial class Device : IDisposable
{
	internal readonly VkInstanceApi Instance;
	internal readonly VkDeviceApi Vk;
	internal readonly nint PhysicalDevice;
	internal readonly MemoryAllocator Allocator;
	internal readonly VkPhysicalDeviceLimits Limits;

	readonly (uint X, uint Y, uint Z) maxGroups;

	/// <summary>Vulkan interprets negative counts as unsigned. Reject out-of-range dispatches before they reach the GPU.</summary>
	internal void CheckGroupCounts( int x, int y, int z )
	{
		if ( x < 0 || y < 0 || z < 0 || (uint)x > maxGroups.X || (uint)y > maxGroups.Y || (uint)z > maxGroups.Z )
			throw new ArgumentOutOfRangeException( nameof( x ), $"A dispatch of {x} x {y} x {z} groups is outside the device's range ({maxGroups.X} x {maxGroups.Y} x {maxGroups.Z})" );
	}

	readonly ulong messenger;
	readonly GCHandle self;
	readonly Action<DeviceMessage> message;
	readonly HashSet<string> deviceExtensions;
	int validationErrors;
	bool disposed;

	/// <summary>The GPU it runs on.</summary>
	public AdapterInfo Adapter { get; }

	/// <summary>What it can do beyond the baseline.</summary>
	public DeviceCapabilities Capabilities { get; }

	/// <summary>
	/// Shader stages used by Borealis. Exposing push constants to unused geometry or tessellation stages can corrupt
	/// reads on AMD drivers.
	/// </summary>
	internal uint StageAll { get; }

	/// <summary>
	/// Whether graphics pipeline layouts set <c>VK_PIPELINE_LAYOUT_CREATE_INDEPENDENT_SETS_BIT_EXT</c>: needed on AMD
	/// when pipeline libraries are enabled so push constants read right, and omitted on NVIDIA where R615+ drivers
	/// mis-rank per-draw sets against task-visible bindless/view sets under that flag.
	/// </summary>
	readonly bool independentSets;

	/// <summary>
	/// Use distinct compute push-constant layouts with and without pipeline libraries. AMD's shader cache keys on the layout
	/// but can reuse incompatible push-constant offsets across these configurations.
	/// </summary>
	internal uint ComputePushStages { get; }

	/// <summary>The stages push constants are visible to in the layouts of pipelines bound at <paramref name="bindPoint"/>.</summary>
	internal uint PushStages( int bindPoint ) => bindPoint == Bindings.Vk.BindPointCompute ? ComputePushStages : StageAll;

	/// <summary>Frames the CPU may record ahead of the GPU.</summary>
	public int FramesInFlight { get; }

	/// <summary>Number of errors reported by the validation layer.</summary>
	public int ValidationErrors => validationErrors;

	/// <summary>Whether the validation layer is on.</summary>
	public bool ValidationEnabled { get; }

	/// <summary>
	/// Reuse the last transient descriptor set when <see cref="CommandList.SetBindings"/> receives identical bindings.
	/// </summary>
	public bool ReusesTransientSets { get; set; } = true;

	/// <summary>Whether a Vulkan loader is installed, without creating anything.</summary>
	public static bool IsSupported => VkLoader.IsAvailable;

	// The loader can be older than the API we request from the driver. Vulkan 1.0 has no version query.
	internal static void CheckLoaderVersion( delegate* unmanaged< uint*, VkResult > enumerateVersion )
	{
		uint version = Bindings.Vk.ApiVersion10;
		if ( enumerateVersion != null )
		{
			var result = enumerateVersion( &version );
			if ( result != VkResult.Success ) throw new GpuException( "vkEnumerateInstanceVersion", result ) { Stage = "loader" };
		}

		if ( version < Bindings.Vk.ApiVersion12 )
			throw new GpuException( $"The Vulkan loader is {Bindings.Vk.ApiMajor( version )}.{Bindings.Vk.ApiMinor( version )}. Borealis.Vulkan needs a Vulkan 1.2 or newer loader." ) { Stage = "loader", Call = "vkEnumerateInstanceVersion" };
	}

	Device( DeviceOptions options )
	{
		Profiler = options.Profiler;
		using var timing = Enter( "Device" );

		try
		{
			using var loader = Enter( "Load Vulkan" );

			if ( options.FailStartupForTests == "loader" ) throw new GpuException( "No Vulkan loader was found (simulated for a test)" );
			VkGlobal.Load();
			CheckLoaderVersion( VkGlobal.vkEnumerateInstanceVersion );
		}
		catch ( GpuException e )
		{
			e.Stage ??= "loader";
			e.Call ??= "vulkan-1";
			throw;
		}

		message = options.Message;
		crashReporter = options.CrashReporter;
		crashDumpFolder = options.CrashDumpFolder;
		WatchStaleHandles();
		FramesInFlight = Math.Clamp( options.FramesInFlight, 1, 4 );

		// GPUPerfAPI must request extensions before instance creation.
		var counterSelection = options.GpuCounters;
		if ( counterSelection is not null && GpuCounters.Prepare() is { } noCounters )
		{
			options.Message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.Counters", $"GPU counters are off: {noCounters}" ) );
			counterSelection = null;
		}

		countersPrepared = counterSelection is not null;

		var available = InstanceExtensions();
		var extensions = new List<string>();
		if ( countersPrepared && available.Contains( Gpa.InstanceExtension ) ) extensions.Add( Gpa.InstanceExtension );
		var debugUtils = available.Contains( "VK_EXT_debug_utils" );
		if ( debugUtils ) extensions.Add( "VK_EXT_debug_utils" );
		if ( options.Presentation )
		{
			foreach ( var name in SurfaceSource.InstanceExtensions )
			{
				if ( available.Contains( name ) ) extensions.Add( name );
			}
		}

		foreach ( var name in options.InstanceExtensions ?? [] )
		{
			if ( !available.Contains( name ) ) throw new GpuException( $"The Vulkan instance has no required extension {name}" ) { Stage = "instance", Call = "vkEnumerateInstanceExtensionProperties" };
			if ( !extensions.Contains( name ) ) extensions.Add( name );
		}

		foreach ( var name in options.OptionalInstanceExtensions ?? [] )
		{
			if ( available.Contains( name ) && !extensions.Contains( name ) ) extensions.Add( name );
		}

		var layers = new List<string>();
		checkBarrierLayouts = options.Validation;
		if ( options.Validation && InstanceLayers().Contains( "VK_LAYER_KHRONOS_validation" ) )
		{
			layers.Add( "VK_LAYER_KHRONOS_validation" );
			ValidationEnabled = true;
		}

		using var strings = new NativeStrings();
		var appName = strings.Add( options.ApplicationName ?? "Borealis" );
		var engineName = strings.Add( options.EngineName ?? "Borealis" );
		var app = new VkApplicationInfo
		{
			sType = VkStructureType.ApplicationInfo,
			pApplicationName = appName,
			pEngineName = engineName,
			engineVersion = 1,
			apiVersion = Bindings.Vk.ApiVersion13,
		};

		self = GCHandle.Alloc( this, GCHandleType.Weak );

		var messengerInfo = new VkDebugUtilsMessengerCreateInfoEXT
		{
			sType = VkStructureType.DebugUtilsMessengerCreateInfoExt,
			messageSeverity = Bindings.Vk.SeverityWarning | Bindings.Vk.SeverityError,
			messageType = Bindings.Vk.MessageGeneral | Bindings.Vk.MessageValidation | Bindings.Vk.MessagePerformance,
			pfnUserCallback = &DebugCallback,
			pUserData = (void*)GCHandle.ToIntPtr( self ),
		};

		// VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT, VK_VALIDATION_FEATURE_ENABLE_GPU_ASSISTED_EXT,
		// VK_VALIDATION_FEATURE_ENABLE_BEST_PRACTICES_EXT
		var enabledValidation = stackalloc int[3];
		var enabledValidationCount = 0u;
		if ( options.SynchronizationValidation ) enabledValidation[enabledValidationCount++] = 4;
		if ( options.GpuAssistedValidation ) enabledValidation[enabledValidationCount++] = 0;
		if ( options.BestPracticesValidation ) enabledValidation[enabledValidationCount++] = 2;
		var validationFeatures = new VkValidationFeaturesEXT
		{
			sType = VkStructureType.ValidationFeaturesExt,
			enabledValidationFeatureCount = enabledValidationCount,
			pEnabledValidationFeatures = enabledValidation,
		};

		void* instanceNext = null;
		if ( debugUtils )
		{
			messengerInfo.pNext = instanceNext;
			instanceNext = &messengerInfo;
		}

		if ( ValidationEnabled && enabledValidationCount > 0 )
		{
			validationFeatures.pNext = instanceNext;
			instanceNext = &validationFeatures;
		}

		// GPU-assisted validation without its in-shader descriptor checks (DeviceOptions.GpuAssistedDescriptorChecks)
		uint off = 0;
		var setting = new VkLayerSettingEXT { pLayerName = strings.Add( "VK_LAYER_KHRONOS_validation" ), pSettingName = strings.Add( "gpuav_descriptor_checks" ), type = 0, valueCount = 1, pValues = &off };
		var layerSettings = new VkLayerSettingsCreateInfoEXT { sType = VkStructureType.LayerSettingsCreateInfoExt, settingCount = 1, pSettings = &setting };
		if ( ValidationEnabled && options.GpuAssistedValidation && !options.GpuAssistedDescriptorChecks )
		{
			if ( InstanceExtensions( "VK_LAYER_KHRONOS_validation" ).Contains( "VK_EXT_layer_settings" ) && !extensions.Contains( "VK_EXT_layer_settings" ) ) extensions.Add( "VK_EXT_layer_settings" );
			layerSettings.pNext = instanceNext;
			instanceNext = &layerSettings;
		}

		var instanceInfo = new VkInstanceCreateInfo
		{
			sType = VkStructureType.InstanceCreateInfo,
			pNext = instanceNext,
			pApplicationInfo = &app,
			enabledLayerCount = (uint)layers.Count,
			ppEnabledLayerNames = strings.Array( layers ),
			enabledExtensionCount = (uint)extensions.Count,
			ppEnabledExtensionNames = strings.Array( extensions ),
		};

		nint instance = 0;
		using ( Enter( "Create Instance" ) )
		{
			var created = options.FailStartupForTests == "instance" ? VkResult.ErrorIncompatibleDriver : VkGlobal.vkCreateInstance( &instanceInfo, null, &instance );
			if ( created != VkResult.Success ) throw new GpuException( "vkCreateInstance", created ) { Stage = "instance" };
			Instance = new VkInstanceApi( instance );
		}

		if ( debugUtils && Instance.vkCreateDebugUtilsMessengerEXT != null )
		{
			messengerInfo.pNext = null;
			ulong handle;
			var made = Instance.vkCreateDebugUtilsMessengerEXT( instance, &messengerInfo, null, &handle );
			if ( made < 0 )
			{
				DestroyInstance();
				throw new GpuException( "vkCreateDebugUtilsMessengerEXT", made ) { Stage = "instance" };
			}

			messenger = handle;
		}

		var surfaceCapabilities2 = extensions.Contains( "VK_KHR_get_surface_capabilities2" );

		try
		{
			rejectAdapters = options.RejectAdaptersForTests;
			PhysicalDevice = ChooseAdapter( options.PreferredAdapter, options.RequiredPhysicalDevice, out var properties );
			Limits = properties.limits;
			maxGroups = (properties.limits.maxComputeWorkGroupCount[0], properties.limits.maxComputeWorkGroupCount[1], properties.limits.maxComputeWorkGroupCount[2]);
			VkPhysicalDeviceMemoryProperties memory;
			Instance.vkGetPhysicalDeviceMemoryProperties( PhysicalDevice, &memory );
			ulong deviceLocal = 0;
			for ( int i = 0; i < memory.memoryHeapCount; i++ )
				if ( (memory.Heap( i ).flags & Bindings.Vk.HeapDeviceLocal) != 0 ) deviceLocal += memory.Heap( i ).size;
			var hostHidden = false;
			for ( int i = 0; i < memory.memoryTypeCount; i++ )
				hostHidden |= (memory.Type( i ).propertyFlags & (Bindings.Vk.MemoryDeviceLocal | Bindings.Vk.MemoryHostVisible)) == Bindings.Vk.MemoryDeviceLocal;
			Adapter = new AdapterInfo
			{
				Name = Utf8( properties.deviceName, 256 ),
				VendorId = properties.vendorID,
				DeviceId = properties.deviceID,
				Discrete = properties.deviceType == 2,
				Integrated = properties.deviceType == 1,
				Software = properties.deviceType == 4,
				ApiVersion = $"{Bindings.Vk.ApiMajor( properties.apiVersion )}.{Bindings.Vk.ApiMinor( properties.apiVersion )}.{Bindings.Vk.ApiPatch( properties.apiVersion )}",
				DriverVersion = AdapterInfo.DecodeDriverVersion( properties.vendorID, properties.driverVersion ),
				DeviceLocalBytes = deviceLocal,
				HostHiddenMemory = hostHidden,
			};

			deviceExtensions = DeviceExtensions( PhysicalDevice );
			crashReporter?.SetTag( "gpu_vendor", VendorTag( Adapter.VendorId ) );

			// Enable Aftermath before creating the NVIDIA device so it can observe creation.
			if ( crashReporter is not null )
			{
				aftermath = Aftermath.ForProcess( Adapter.VendorId, crashDumpFolder, options.ApplicationName, options.GpuDiagnostics, out var noAftermath );
				if ( aftermath is null && Adapter.VendorId == 0x10DE ) message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Vulkan.Aftermath", $"Aftermath GPU crash dumps are off: {noAftermath}" ) );
			}

			Vk = CreateLogicalDevice( options, surfaceCapabilities2, out var features, out var computeFamily );
			StageAll = Bindings.Vk.StageVertex | Bindings.Vk.StageFragment | Bindings.Vk.StageCompute | (features.meshShaders ? Bindings.Vk.StageTask | Bindings.Vk.StageMesh : 0);
			independentSets = pipelineLibraries && Adapter.VendorId != 0x10DE;
			// Intel's Windows Vulkan driver (igvk64.dll) access-violates when vkGetPipelineCacheData runs
			// concurrently with vkCreateGraphicsPipelines or vkCreateComputePipelines on the same cache.
			SyncPipelineCache = OperatingSystem.IsWindows() && Adapter.VendorId == 0x8086;
			ComputePushStages = pipelineLibraries ? StageAll : Bindings.Vk.StageCompute;
			graphicsQueue = new DeviceQueue( this, Vk, queueFamilies[0], QueueType.Graphics );
			computeQueue = computeFamily ? new DeviceQueue( this, Vk, queueFamilies[1], QueueType.Compute ) : graphicsQueue;
			if ( options.FailStartupForTests == "setup" ) throw new GpuException( "vkAllocateMemory", VkResult.ErrorOutOfDeviceMemory );
			if ( AddressReports ) ListenForAddressBindings();

			var driver = new VkPhysicalDeviceDriverProperties { sType = VkStructureType.PhysicalDeviceDriverProperties };
			var subgroupSizes = new VkPhysicalDeviceSubgroupSizeControlProperties { sType = VkStructureType.PhysicalDeviceSubgroupSizeControlProperties, pNext = &driver };
			var subgroups = new VkPhysicalDeviceSubgroupProperties { sType = VkStructureType.PhysicalDeviceSubgroupProperties, pNext = &subgroupSizes };
			var indexing = new VkPhysicalDeviceDescriptorIndexingProperties { sType = VkStructureType.PhysicalDeviceDescriptorIndexingProperties, pNext = &subgroups };
			var properties2 = new VkPhysicalDeviceProperties2 { sType = VkStructureType.PhysicalDeviceProperties2, pNext = &indexing };
			Instance.vkGetPhysicalDeviceProperties2( PhysicalDevice, &properties2 );

			// VK_DRIVER_ID_AMD_PROPRIETARY and _AMD_OPEN_SOURCE: fast links draw what a pixel shader discards
			LinksDiscardsOptimised = pipelineLibraries && driver.driverID is 1 or 2 && Environment.GetEnvironmentVariable( "BOREALIS_DISCARD_FAST_LINKS" ) != "1";

			using ( Enter( "Create Memory Allocator" ) )
			{
				Allocator = new MemoryAllocator( Vk, memory, Adapter.Integrated )
				{
					Owner = this,
					BudgetLimit = options.MemoryBudgetBytes,
					HoldToBudget = MemoryAllocator.ShouldHoldToBudget( Adapter.VendorId, Adapter.Discrete, PageableMemory ),
					SpareSeconds = MemoryAllocator.DeviceSpareSeconds,
					RelaxedSpareSeconds = MemoryAllocator.DeviceRelaxedSpareSeconds,
					DeviceAddresses = BufferAddresses,
					OwnBigContentImages = MemoryAllocator.BigContentImagesOwn,
					MakeDrainBlocksAhead = MemoryAllocator.DrainBlocksAheadDefault,
					SparesFreedPerTrim = MemoryAllocator.DeviceSparesFreedPerTrim,
					PaceFrees = MemoryAllocator.DevicePacesFrees,
					ReuseImageAllocations = MemoryAllocator.ImageAllocationReuse
				};
				Allocator.Warn = text => message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.MemoryBudget", text ) );
				RefreshMemoryBudget();
			}

			if ( options.MemoryBudgetBytes > 0 ) message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.MemoryBudget", $"video memory budget capped at {options.MemoryBudgetBytes >> 20} MiB" ) );

			StorageBuffersPerLayout = StorageBufferLimit( indexing );
			var bindlessTextures = (int)Math.Min( 65536u, Math.Min( indexing.maxDescriptorSetUpdateAfterBindSampledImages, indexing.maxPerStageDescriptorUpdateAfterBindSampledImages ) / 2 * 2 );
			var bindlessSamplers = (int)Math.Min( 2048u, Math.Min( indexing.maxDescriptorSetUpdateAfterBindSamplers, indexing.maxPerStageDescriptorUpdateAfterBindSamplers ) );
			var bindlessStorage = (int)Math.Min( 4096u, Math.Min( indexing.maxDescriptorSetUpdateAfterBindStorageImages, indexing.maxPerStageDescriptorUpdateAfterBindStorageImages ) );

			Capabilities = new DeviceCapabilities
			{
				AsyncCompute = computeFamily,
				DrawIndirectCount = features.drawIndirectCount,
				CountedDrawsUnrolled = features.drawIndirectCount && UnrollsCountedDraws( driver.driverID ),
				TextureCompressionBC = features.bc,
				MaxAnisotropy = features.anisotropy ? Limits.maxSamplerAnisotropy : 1,
				Timestamps = Limits.timestampComputeAndGraphics != 0,
				PreciseOcclusion = features.preciseOcclusion,
				PipelineStatistics = features.pipelineStatistics,
				HostQueryReset = features.hostQueryReset,
				TimestampPeriod = Limits.timestampPeriod,
				MaxTextureSize = (int)Limits.maxImageDimension2D,
				ColorSampleCounts = (int)Limits.framebufferColorSampleCounts,
				UniformAlignment = (int)Limits.minUniformBufferOffsetAlignment,
				MaxDynamicUniformBuffers = (int)Limits.maxDescriptorSetUniformBuffersDynamic,
				MaxComputeGroups = (maxGroups.X, maxGroups.Y),
				StorageAlignment = (int)Limits.minStorageBufferOffsetAlignment,
				BindlessTextures = bindlessTextures,
				BindlessSamplers = bindlessSamplers,
				BindlessStorageTextures = bindlessStorage,
				MeshShaders = features.meshShaders,
				PipelineLibraries = pipelineLibraries,
				// VK_SHADER_STAGE_VERTEX_BIT, and the vote (2), arithmetic (4: ClusterForEach's WaveActiveMin and WaveActiveBitOr) and
				// ballot (8) operations wave-uniform vertex code uses
				VertexWaveOps = (subgroups.supportedStages & 1) != 0 && (subgroups.supportedOperations & 0xE) == 0xE,
				FragmentWave32 = features.subgroupSizeControl && (subgroupSizes.requiredSubgroupSizeStages & Bindings.Vk.StageFragment) != 0
					&& subgroupSizes.minSubgroupSize <= 32 && subgroupSizes.maxSubgroupSize >= 32,
			};

			using ( Enter( "Create Bindless Table" ) )
			{
				Bindless = new BindlessTable( this, bindlessTextures, bindlessSamplers, bindlessStorage, RawBuffersFor( StorageBuffersPerLayout ), features.storageBufferUpdateAfterBind );
			}

			fixedStorageBuffers = Bindless.BufferCount + FixedSingleBuffers;
			if ( options.PipelineCacheFolder is { } folder ) pipelineCachePath = PipelineCacheFile.PathFor( folder, properties.vendorID, properties.deviceID, properties.driverVersion, new ReadOnlySpan<byte>( properties.pipelineCacheUUID, 16 ) );

			pipelineCacheGeneration = options.PipelineCacheGeneration;
			CreatePipelineLayouts();
			if ( options.DeferRecordedShaders && pipelineCachePath is not null )
			{
				gameCachePath = pipelineCachePath;
				pipelineCachePath += ".menu";
			}
			LoadPipelineCache( pipelineCachePath, options.PipelineCacheData );
			using ( Enter( "Create Frames" ) ) CreateFrames();
			using ( Enter( "Create Markers" ) ) CreateMarkers( options.ProgressMarkers );
			using ( Enter( "Create Default View Set" ) ) CreateDefaultViewSet();
			using ( Enter( "Create Bindless Defaults" ) ) CreateBindlessDefaults();
			using ( Enter( "Create Indirect Counts" ) ) CreateIndirectCounts( driver.driverID, features.drawIndirectCount );
			using ( Enter( "Load Part Manifest" ) ) LoadPartManifest( options );

			if ( options.HangWatch ) StartWatch();
			if ( countersPrepared ) OpenCounters( counterSelection );
		}
		catch ( Exception e )
		{
			if ( e is GpuException { Stage: null } failed && Adapter is { } chosen )
			{
				failed.Stage = Vk is null ? "device" : "setup";
				failed.Adapters = [new GpuAdapterProblem( chosen.Name, chosen.VendorId, chosen.DeviceId, chosen.DriverVersion, chosen.ApiVersion, e.Message )];
			}
			else if ( e is GpuException { Stage: null } listing )
			{
				// Before a GPU was chosen: listing them failed (a driver that can't start says so here)
				listing.Stage = "adapter";
			}

			if ( Vk is not null )
			{
				Vk.vkDeviceWaitIdle( Vk.Device );
				graphicsQueue?.Dispose();
				if ( computeQueue != graphicsQueue ) computeQueue?.Dispose();
				Vk.vkDestroyDevice( Vk.Device, null );
			}

			pipelineCacheUse.Dispose();
			DestroyInstance();
			throw;
		}
	}

	/// <summary>
	/// Create a device. Throws <see cref="GpuException"/> if there's no Vulkan 1.3 GPU.
	/// </summary>
	public static Device Create( DeviceOptions options = null )
	{
		lock ( Lifetimes ) return new( options ?? new DeviceOptions() );
	}

	/// <summary>
	/// Serialize device creation and teardown across the process. Some AMD drivers crash when setup calls overlap another
	/// device's creation or teardown.
	/// </summary>
	static readonly Lock Lifetimes = new();

	internal readonly struct Features
	{
		public bool drawIndirectCount { get; init; }
		public bool bc { get; init; }
		public bool anisotropy { get; init; }
		public bool preciseOcclusion { get; init; }
		public bool pipelineStatistics { get; init; }
		public bool hostQueryReset { get; init; }
		public bool storageBufferUpdateAfterBind { get; init; }
		public bool subgroupSizeControl { get; init; }
		public bool meshShaders { get; init; }
	}

	/// <summary>The instance extensions the loader and drivers have, or those <paramref name="layer"/> has.</summary>
	static HashSet<string> InstanceExtensions( string layer = null )
	{
		using var strings = new NativeStrings();
		var layerName = layer is null ? null : strings.Add( layer );
		// Other threads can load layers between enumeration calls. Retry if the result outgrows the array.
		uint count;
		VkExtensionProperties[] props;
		VkResult result;
		do
		{
			VkGlobal.vkEnumerateInstanceExtensionProperties( layerName, &count, null ).Check( "vkEnumerateInstanceExtensionProperties" );
			props = new VkExtensionProperties[count];
			fixed ( VkExtensionProperties* p = props ) result = VkGlobal.vkEnumerateInstanceExtensionProperties( layerName, &count, p );
			result.Check( "vkEnumerateInstanceExtensionProperties" );
		}
		while ( result == VkResult.Incomplete );

		var names = new HashSet<string>();
		for ( int i = 0; i < Math.Min( count, (uint)props.Length ); i++ )
		{
			fixed ( byte* name = props[i].extensionName ) names.Add( Utf8( name, 256 ) );
		}

		return names;
	}

	static HashSet<string> InstanceLayers()
	{
		uint count;
		VkGlobal.vkEnumerateInstanceLayerProperties( &count, null ).Check( "vkEnumerateInstanceLayerProperties" );
		var props = new VkLayerProperties[count];
		fixed ( VkLayerProperties* p = props ) VkGlobal.vkEnumerateInstanceLayerProperties( &count, p ).Check( "vkEnumerateInstanceLayerProperties" );

		var names = new HashSet<string>();
		for ( int i = 0; i < count; i++ )
		{
			fixed ( byte* name = props[i].layerName ) names.Add( Utf8( name, 256 ) );
		}

		return names;
	}

	HashSet<string> DeviceExtensions( nint physicalDevice )
	{
		uint count;
		Instance.vkEnumerateDeviceExtensionProperties( physicalDevice, null, &count, null ).Check( "vkEnumerateDeviceExtensionProperties" );
		var props = new VkExtensionProperties[count];
		fixed ( VkExtensionProperties* p = props ) Instance.vkEnumerateDeviceExtensionProperties( physicalDevice, null, &count, p ).Check( "vkEnumerateDeviceExtensionProperties" );

		var names = new HashSet<string>();
		for ( int i = 0; i < count; i++ )
		{
			fixed ( byte* name = props[i].extensionName ) names.Add( Utf8( name, 256 ) );
		}

		return names;
	}

	bool rejectAdapters;

	/// <summary>Only rank a complete list. A layer can report fewer GPUs on the count query than on the fill.</summary>
	internal static ReadOnlySpan<nint> EnumeratePhysicalDevices( nint instance, delegate* unmanaged< nint, uint*, nint*, VkResult > enumerate, Action<DeviceMessage> message = null )
	{
		uint count;
		enumerate( instance, &count, null ).Check( "vkEnumeratePhysicalDevices" );
		if ( count == 0 ) return [];

		// Grow even if another count query would report the same size. Bound retries for a broken driver.
		for ( int attempt = 0; attempt < 8; attempt++ )
		{
			var devices = new nint[count];
			var written = count;
			VkResult result;
			fixed ( nint* p = devices ) result = enumerate( instance, &written, p );
			if ( result == VkResult.Success ) return devices.AsSpan( 0, (int)written );
			if ( result != VkResult.Incomplete ) throw new GpuException( "vkEnumeratePhysicalDevices", result );
			if ( attempt == 0 )
				message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Vulkan.Adapter", "Vulkan returned an incomplete GPU list. Retrying with more space." ) );
			count *= 2;
		}

		throw new GpuException( "vkEnumeratePhysicalDevices", VkResult.Incomplete );
	}

	nint ChooseAdapter( string preferred, Func<nint, nint> selectRequired, out VkPhysicalDeviceProperties chosen )
	{
		using var timing = Enter( "Choose Adapter" );

		var devices = EnumeratePhysicalDevices( Instance.Instance, Instance.vkEnumeratePhysicalDevices, message );

		// An external runtime can require one device; then it's the only one considered
		nint requiredDevice = 0;
		if ( selectRequired is not null )
		{
			requiredDevice = selectRequired( Instance.Instance );
			if ( requiredDevice == 0 || !devices.Contains( requiredDevice ) )
				throw new GpuException( "The required Vulkan physical device was not returned by this instance" ) { Stage = "adapter", Call = "vkEnumeratePhysicalDevices" };
		}

		nint best = 0;
		var bestScore = int.MinValue;
		chosen = default;
		var rejected = new StringBuilder();
		var problems = new List<GpuAdapterProblem>();

		foreach ( var device in devices )
		{
			if ( requiredDevice != 0 && device != requiredDevice ) continue;

			VkPhysicalDeviceProperties properties;
			Instance.vkGetPhysicalDeviceProperties( device, &properties );
			var name = Utf8( properties.deviceName, 256 );

			var (vendor, deviceId, driverVersion, apiVersion) = (properties.vendorID, properties.deviceID, properties.driverVersion, properties.apiVersion);
			GpuAdapterProblem Problem( string missing ) => new( name, vendor, deviceId, AdapterInfo.DecodeDriverVersion( vendor, driverVersion ),
				$"{Bindings.Vk.ApiMajor( apiVersion )}.{Bindings.Vk.ApiMinor( apiVersion )}.{Bindings.Vk.ApiPatch( apiVersion )}", missing );

			if ( rejectAdapters )
			{
				rejected.Append( $" {name}: rejected for a test." );
				problems.Add( Problem( "rejected for a test" ) );
				continue;
			}

			if ( properties.apiVersion < Bindings.Vk.ApiVersion13 || MissingFeatures( device ) is { Length: > 0 } )
			{
				var missing = properties.apiVersion < Bindings.Vk.ApiVersion13 ? "Vulkan 1.3" : MissingFeatures( device );
				rejected.Append( $" {name}: no Vulkan 1.3 with dynamic rendering, synchronization2, timeline semaphores and descriptor indexing (missing {missing})." );
				problems.Add( Problem( missing ) );
				continue;
			}

			var indexing = new VkPhysicalDeviceDescriptorIndexingProperties { sType = VkStructureType.PhysicalDeviceDescriptorIndexingProperties };
			var properties2 = new VkPhysicalDeviceProperties2 { sType = VkStructureType.PhysicalDeviceProperties2, pNext = &indexing };
			Instance.vkGetPhysicalDeviceProperties2( device, &properties2 );
			var limit = properties.limits.maxBoundDescriptorSets < ShaderAbi.SetCount
				? $"maxBoundDescriptorSets {properties.limits.maxBoundDescriptorSets} < {ShaderAbi.SetCount}"
				: BindlessLimitProblem( indexing );
			if ( limit is not null )
			{
				rejected.Append( $" {name}: {limit}." );
				problems.Add( Problem( limit ) );
				continue;
			}

			var score = properties.deviceType switch { 2 => 300, 1 => 200, 3 => 100, _ => 0 };
			if ( preferred is not null && name.Contains( preferred, StringComparison.OrdinalIgnoreCase ) ) score += 1000;
			if ( score > bestScore )
			{
				bestScore = score;
				best = device;
				chosen = properties;
			}
		}

		if ( best != 0 )
		{
			if ( chosen.deviceType == 1 && requiredDevice == 0 )
				message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Vulkan.Adapter",
					$"Selected an integrated GPU. Vulkan reported {devices.Length} {(devices.Length == 1 ? "adapter" : "adapters")}.{rejected}" ) );
			return best;
		}

		var reason = devices.Length == 0 ? "No GPU has a Vulkan driver"
			: requiredDevice != 0 ? $"The required GPU does not support what Borealis.Vulkan needs.{rejected}"
			: $"No GPU supports what Borealis.Vulkan needs.{rejected}";
		throw new GpuException( reason ) { Stage = "adapter", Call = "vkEnumeratePhysicalDevices", Adapters = problems };
	}

	/// <summary>The fewest raw buffers the bindless set's array holds (<see cref="RawBuffersFor"/>), what a device must have room for.</summary>
	internal const int MinRawBuffers = 1024;

	/// <summary>The most raw buffers the bindless set's array holds, on a device with room for them.</summary>
	internal const int MaxRawBuffers = 16384;

	/// <summary>Storage buffers of a device's per-layout limit left to pipelines' own sets when the raw buffer array is sized from it.</summary>
	internal const int RawBufferPipelineRoom = 1024;

	/// <summary>The bindless set's two single buffers and the view set's storage buffers (<see cref="ShaderAbi.ViewSetBindings"/>).</summary>
	static readonly int FixedSingleBuffers = 2 + System.Linq.Enumerable.Count( ShaderAbi.ViewSetBindings, b => b.Type == BindingType.StorageBuffer );

	/// <summary>
	/// Storage buffers every pipeline layout holds before its own at the least: the bindless set's raw buffer array at
	/// <see cref="MinRawBuffers"/>, its two single buffers, and the view set's (<see cref="ShaderAbi.ViewSetBindings"/>).
	/// </summary>
	internal static readonly int FixedStorageBuffers = MinRawBuffers + FixedSingleBuffers;

	/// <summary>Reserve storage buffer slots for fixed bindings and per-pipeline sets before sizing the raw buffer array.</summary>
	internal static int RawBuffersFor( uint limit ) => (int)Math.Clamp( (long)limit - FixedSingleBuffers - RawBufferPipelineRoom, MinRawBuffers, MaxRawBuffers );

	/// <summary>Storage buffers this device's pipeline layouts hold before their own: <see cref="FixedStorageBuffers"/> with its raw buffer array's size.</summary>
	int fixedStorageBuffers = FixedStorageBuffers;

	/// <summary>
	/// Check fixed sampler and storage buffer requirements against the update-after-bind limits. Those limits apply to
	/// the entire bindless layout, including bindings that cannot update after binding.
	/// </summary>
	internal static string BindlessLimitProblem( in VkPhysicalDeviceDescriptorIndexingProperties indexing )
	{
		const uint Samplers = 2048;
		var buffers = StorageBufferLimit( indexing );
		if ( buffers < FixedStorageBuffers ) return $"binds {buffers} storage buffers in a pipeline layout, and its bindless and view sets hold {FixedStorageBuffers}";
		var samplers = Math.Min( indexing.maxPerStageDescriptorUpdateAfterBindSamplers, indexing.maxDescriptorSetUpdateAfterBindSamplers );
		if ( samplers < Samplers ) return $"binds {samplers} samplers in its bindless set, which s&box's shaders declare {Samplers} of";
		return null;
	}

	static uint StorageBufferLimit( in VkPhysicalDeviceDescriptorIndexingProperties indexing ) => Math.Min( indexing.maxPerStageDescriptorUpdateAfterBindStorageBuffers, indexing.maxDescriptorSetUpdateAfterBindStorageBuffers );

	/// <summary>
	/// Return the storage buffer limit violation for the combined fixed and per-pipeline sets, or null if they fit.
	/// </summary>
	internal static string PipelineStorageBufferProblem( int own, uint limit, int fixedBuffers = -1 )
	{
		if ( fixedBuffers < 0 ) fixedBuffers = FixedStorageBuffers;
		return fixedBuffers + own > limit ? $"its sets bind {own} storage buffers, and the device has room for {Math.Max( (long)limit - fixedBuffers, 0 )} beside the bindless and view sets' {fixedBuffers}" : null;
	}

	/// <summary>Storage buffers a pipeline layout may hold on this device, the fixed sets' included.</summary>
	internal uint StorageBuffersPerLayout { get; private set; } = uint.MaxValue;

	/// <summary>The features Borealis.Vulkan needs that a GPU lacks, by name, comma separated: empty when it has them all.</summary>
	string MissingFeatures( nint device )
	{
		var v13 = new VkPhysicalDeviceVulkan13Features { sType = VkStructureType.PhysicalDeviceVulkan13Features };
		var v12 = new VkPhysicalDeviceVulkan12Features { sType = VkStructureType.PhysicalDeviceVulkan12Features, pNext = &v13 };
		var features = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &v12 };
		Instance.vkGetPhysicalDeviceFeatures2( device, &features );

		var missing = new List<string>();
		if ( v13.values[VkPhysicalDeviceVulkan13Features.DynamicRendering] == 0 ) missing.Add( "dynamicRendering" );
		if ( v13.values[VkPhysicalDeviceVulkan13Features.Synchronization2] == 0 ) missing.Add( "synchronization2" );
		if ( v12.values[VkPhysicalDeviceVulkan12Features.TimelineSemaphore] == 0 ) missing.Add( "timelineSemaphore" );
		if ( v12.values[VkPhysicalDeviceVulkan12Features.RuntimeDescriptorArray] == 0 ) missing.Add( "runtimeDescriptorArray" );
		if ( v12.values[VkPhysicalDeviceVulkan12Features.DescriptorBindingPartiallyBound] == 0 ) missing.Add( "descriptorBindingPartiallyBound" );
		if ( v12.values[VkPhysicalDeviceVulkan12Features.DescriptorBindingSampledImageUpdateAfterBind] == 0 ) missing.Add( "descriptorBindingSampledImageUpdateAfterBind" );
		if ( v12.values[VkPhysicalDeviceVulkan12Features.DescriptorBindingStorageImageUpdateAfterBind] == 0 ) missing.Add( "descriptorBindingStorageImageUpdateAfterBind" );
		if ( v12.values[VkPhysicalDeviceVulkan12Features.DescriptorBindingUpdateUnusedWhilePending] == 0 ) missing.Add( "descriptorBindingUpdateUnusedWhilePending" );
		return string.Join( ", ", missing );
	}

	VkDeviceApi CreateLogicalDevice( DeviceOptions options, bool surfaceCapabilities2, out Features enabled, out bool asyncCompute )
	{
		using var timing = Enter( "Create Logical Device" );

		uint familyCount;
		Instance.vkGetPhysicalDeviceQueueFamilyProperties( PhysicalDevice, &familyCount, null );
		var families = new VkQueueFamilyProperties[familyCount];
		fixed ( VkQueueFamilyProperties* p = families ) Instance.vkGetPhysicalDeviceQueueFamilyProperties( PhysicalDevice, &familyCount, p );

		int graphics = -1, compute = -1;
		for ( int i = 0; i < familyCount; i++ )
		{
			var flags = families[i].queueFlags;
			var both = Bindings.Vk.QueueGraphics | Bindings.Vk.QueueCompute;
			if ( graphics < 0 && (flags & both) == both ) graphics = i;
			if ( compute < 0 && (flags & Bindings.Vk.QueueCompute) != 0 && (flags & Bindings.Vk.QueueGraphics) == 0 ) compute = i;
		}

		if ( graphics < 0 ) throw new GpuException( $"{Adapter.Name} has no graphics queue" );
		asyncCompute = compute >= 0;

		var queuePriority = 1.0f;
		var queueInfos = stackalloc VkDeviceQueueCreateInfo[2];
		queueInfos[0] = new VkDeviceQueueCreateInfo { sType = VkStructureType.DeviceQueueCreateInfo, queueFamilyIndex = (uint)graphics, queueCount = 1, pQueuePriorities = &queuePriority };
		queueInfos[1] = new VkDeviceQueueCreateInfo { sType = VkStructureType.DeviceQueueCreateInfo, queueFamilyIndex = (uint)compute, queueCount = 1, pQueuePriorities = &queuePriority };

		var s13 = new VkPhysicalDeviceVulkan13Features { sType = VkStructureType.PhysicalDeviceVulkan13Features };
		var s12 = new VkPhysicalDeviceVulkan12Features { sType = VkStructureType.PhysicalDeviceVulkan12Features, pNext = &s13 };
		var s11 = new VkPhysicalDeviceVulkan11Features { sType = VkStructureType.PhysicalDeviceVulkan11Features, pNext = &s12 };
		var supported = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &s11 };
		Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &supported );

		var e13 = new VkPhysicalDeviceVulkan13Features { sType = VkStructureType.PhysicalDeviceVulkan13Features };
		var e12 = new VkPhysicalDeviceVulkan12Features { sType = VkStructureType.PhysicalDeviceVulkan12Features, pNext = &e13 };
		var e11 = new VkPhysicalDeviceVulkan11Features { sType = VkStructureType.PhysicalDeviceVulkan11Features, pNext = &e12 };
		var features = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &e11 };

		// SPIR-V requires the Geometry capability for fragment shaders that read SV_PrimitiveID.
		ReadOnlySpan<VkFeature> core =
		[
			VkFeature.FullDrawIndexUint32, VkFeature.ImageCubeArray, VkFeature.IndependentBlend, VkFeature.GeometryShader, VkFeature.SampleRateShading,
			VkFeature.MultiDrawIndirect, VkFeature.DrawIndirectFirstInstance, VkFeature.DepthClamp, VkFeature.DepthBiasClamp,
			VkFeature.FillModeNonSolid, VkFeature.SamplerAnisotropy, VkFeature.TextureCompressionBc, VkFeature.OcclusionQueryPrecise, VkFeature.PipelineStatisticsQuery, VkFeature.FragmentStoresAndAtomics,
			VkFeature.ShaderImageGatherExtended, VkFeature.ShaderStorageImageExtendedFormats, VkFeature.ShaderStorageImageReadWithoutFormat,
			VkFeature.ShaderStorageImageWriteWithoutFormat, VkFeature.ShaderUniformBufferArrayDynamicIndexing, VkFeature.ShaderSampledImageArrayDynamicIndexing,
			VkFeature.ShaderStorageBufferArrayDynamicIndexing, VkFeature.ShaderStorageImageArrayDynamicIndexing, VkFeature.ShaderClipDistance, VkFeature.ShaderInt64, VkFeature.ShaderInt16,
		];

		foreach ( var f in core ) features.features.values[(int)f] = supported.features.values[(int)f];

		e11.values[VkPhysicalDeviceVulkan11Features.ShaderDrawParameters] = s11.values[VkPhysicalDeviceVulkan11Features.ShaderDrawParameters];

		ReadOnlySpan<int> v12 =
		[
			VkPhysicalDeviceVulkan12Features.DrawIndirectCount, VkPhysicalDeviceVulkan12Features.ShaderFloat16, VkPhysicalDeviceVulkan12Features.ShaderInt8,
			VkPhysicalDeviceVulkan12Features.DescriptorIndexing, VkPhysicalDeviceVulkan12Features.ShaderSampledImageArrayNonUniformIndexing,
			VkPhysicalDeviceVulkan12Features.ShaderStorageBufferArrayNonUniformIndexing, VkPhysicalDeviceVulkan12Features.DescriptorBindingSampledImageUpdateAfterBind,
			VkPhysicalDeviceVulkan12Features.DescriptorBindingStorageImageUpdateAfterBind, VkPhysicalDeviceVulkan12Features.DescriptorBindingStorageBufferUpdateAfterBind,
			VkPhysicalDeviceVulkan12Features.DescriptorBindingUpdateUnusedWhilePending, VkPhysicalDeviceVulkan12Features.DescriptorBindingPartiallyBound,
			VkPhysicalDeviceVulkan12Features.RuntimeDescriptorArray, VkPhysicalDeviceVulkan12Features.ScalarBlockLayout,
			VkPhysicalDeviceVulkan12Features.UniformBufferStandardLayout, VkPhysicalDeviceVulkan12Features.SeparateDepthStencilLayouts,
			VkPhysicalDeviceVulkan12Features.HostQueryReset, VkPhysicalDeviceVulkan12Features.TimelineSemaphore, VkPhysicalDeviceVulkan12Features.VulkanMemoryModel,
			VkPhysicalDeviceVulkan12Features.VulkanMemoryModelDeviceScope,
		];

		foreach ( var f in v12 ) e12.values[f] = s12.values[f];
		if ( !options.StorageBufferUpdateAfterBind ) e12.values[VkPhysicalDeviceVulkan12Features.DescriptorBindingStorageBufferUpdateAfterBind] = 0;

		ReadOnlySpan<int> v13 =
		[
			VkPhysicalDeviceVulkan13Features.ShaderDemoteToHelperInvocation, VkPhysicalDeviceVulkan13Features.SubgroupSizeControl,
			VkPhysicalDeviceVulkan13Features.Synchronization2, VkPhysicalDeviceVulkan13Features.DynamicRendering, VkPhysicalDeviceVulkan13Features.Maintenance4,
		];

		foreach ( var f in v13 ) e13.values[f] = s13.values[f];

		enabled = new Features
		{
			drawIndirectCount = e12.values[VkPhysicalDeviceVulkan12Features.DrawIndirectCount] != 0,
			bc = features.features.values[(int)VkFeature.TextureCompressionBc] != 0,
			anisotropy = features.features.values[(int)VkFeature.SamplerAnisotropy] != 0,
			preciseOcclusion = features.features.values[(int)VkFeature.OcclusionQueryPrecise] != 0,
			pipelineStatistics = features.features.values[(int)VkFeature.PipelineStatisticsQuery] != 0,
			hostQueryReset = e12.values[VkPhysicalDeviceVulkan12Features.HostQueryReset] != 0,
			storageBufferUpdateAfterBind = e12.values[VkPhysicalDeviceVulkan12Features.DescriptorBindingStorageBufferUpdateAfterBind] != 0,
			subgroupSizeControl = e13.values[VkPhysicalDeviceVulkan13Features.SubgroupSizeControl] != 0,
		};

		var extensions = new List<string>();
		if ( options.Presentation && deviceExtensions.Contains( "VK_KHR_swapchain" ) ) extensions.Add( "VK_KHR_swapchain" );
		if ( countersPrepared ) AddCounterExtensions( extensions );

		// Slang emits Float16 for half types and f16tof32. Older AMD drivers expose it only through the extension.
		if ( e12.values[VkPhysicalDeviceVulkan12Features.ShaderFloat16] == 0 && deviceExtensions.Contains( "VK_AMD_gpu_shader_half_float" ) )
			extensions.Add( "VK_AMD_gpu_shader_half_float" );

		foreach ( var name in options.OptionalDeviceExtensions?.Invoke( Instance.Instance, PhysicalDevice ) ?? [] )
		{
			if ( deviceExtensions.Contains( name ) && !extensions.Contains( name ) ) extensions.Add( name );
		}

		// NGX allocates addressable memory when it requests this extension. Enable the Vulkan 1.2 feature
		// independently of the engine's optional tracking of its own buffer addresses.
		if ( options.BufferAddresses || extensions.Contains( "VK_KHR_buffer_device_address" ) )
			e12.values[VkPhysicalDeviceVulkan12Features.BufferDeviceAddress] = s12.values[VkPhysicalDeviceVulkan12Features.BufferDeviceAddress];

		var fault = new VkPhysicalDeviceFaultFeaturesEXT { sType = VkStructureType.PhysicalDeviceFaultFeaturesExt };
		if ( deviceExtensions.Contains( "VK_EXT_device_fault" ) )
		{
			var supportedFault = new VkPhysicalDeviceFaultFeaturesEXT { sType = VkStructureType.PhysicalDeviceFaultFeaturesExt };
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &supportedFault };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			if ( supportedFault.deviceFault != 0 )
			{
				extensions.Add( "VK_EXT_device_fault" );
				fault.deviceFault = 1;

				fault.deviceFaultVendorBinary = supportedFault.deviceFaultVendorBinary;
				e13.pNext = &fault;
			}
		}

		var addressBinding = new VkPhysicalDeviceAddressBindingReportFeaturesEXT { sType = VkStructureType.PhysicalDeviceAddressBindingReportFeaturesExt };
		if ( options.ProgressMarkers && messenger != 0 && deviceExtensions.Contains( "VK_EXT_device_address_binding_report" ) )
		{
			var supportedBinding = new VkPhysicalDeviceAddressBindingReportFeaturesEXT { sType = VkStructureType.PhysicalDeviceAddressBindingReportFeaturesExt };
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &supportedBinding };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			if ( supportedBinding.reportAddressBinding != 0 )
			{
				extensions.Add( "VK_EXT_device_address_binding_report" );
				addressBinding.reportAddressBinding = 1;
				addressBinding.pNext = e13.pNext;
				e13.pNext = &addressBinding;
			}
		}

		if ( options.ProgressMarkers && UsesBufferMarkers( Adapter.VendorId ) && deviceExtensions.Contains( "VK_AMD_buffer_marker" ) ) extensions.Add( "VK_AMD_buffer_marker" );

		if ( options.ProgressMarkers && UsesCheckpoints( Adapter.VendorId ) && deviceExtensions.Contains( "VK_NV_device_diagnostic_checkpoints" ) ) extensions.Add( "VK_NV_device_diagnostic_checkpoints" );

		var diagnosticsFeatures = new VkPhysicalDeviceDiagnosticsConfigFeaturesNV { sType = VkStructureType.PhysicalDeviceDiagnosticsConfigFeaturesNv };
		var diagnosticsConfig = new VkDeviceDiagnosticsConfigCreateInfoNV { sType = VkStructureType.DeviceDiagnosticsConfigCreateInfoNv, flags = 0x1 | 0x2 | 0x4 };
		if ( options.GpuDiagnostics && aftermath is not null && deviceExtensions.Contains( "VK_NV_device_diagnostics_config" ) )
		{
			var supportedDiagnostics = new VkPhysicalDeviceDiagnosticsConfigFeaturesNV { sType = VkStructureType.PhysicalDeviceDiagnosticsConfigFeaturesNv };
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &supportedDiagnostics };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			if ( supportedDiagnostics.diagnosticsConfig != 0 )
			{
				extensions.Add( "VK_NV_device_diagnostics_config" );
				diagnosticsFeatures.diagnosticsConfig = 1;
				diagnosticsFeatures.pNext = &diagnosticsConfig;
				diagnosticsConfig.pNext = e13.pNext;
				e13.pNext = &diagnosticsFeatures;
			}
		}

		var latestReady = new VkPhysicalDevicePresentModeFifoLatestReadyFeaturesEXT { sType = VkStructureType.PhysicalDevicePresentModeFifoLatestReadyFeaturesExt };
		if ( extensions.Contains( "VK_KHR_swapchain" ) && deviceExtensions.Contains( "VK_EXT_present_mode_fifo_latest_ready" ) )
		{
			var supportedLatest = new VkPhysicalDevicePresentModeFifoLatestReadyFeaturesEXT { sType = VkStructureType.PhysicalDevicePresentModeFifoLatestReadyFeaturesExt };
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &supportedLatest };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			if ( supportedLatest.presentModeFifoLatestReady != 0 )
			{
				extensions.Add( "VK_EXT_present_mode_fifo_latest_ready" );
				latestReady.presentModeFifoLatestReady = 1;
				latestReady.pNext = e13.pNext;
				e13.pNext = &latestReady;
				FifoLatestReady = true;
			}
		}

		if ( extensions.Contains( "VK_KHR_swapchain" ) && surfaceCapabilities2 && deviceExtensions.Contains( "VK_EXT_full_screen_exclusive" ) ) extensions.Add( "VK_EXT_full_screen_exclusive" );

		var executables = new VkPhysicalDevicePipelineExecutablePropertiesFeaturesKHR { sType = VkStructureType.PhysicalDevicePipelineExecutablePropertiesFeaturesKhr };
		if ( options.ShaderStatistics && deviceExtensions.Contains( "VK_KHR_pipeline_executable_properties" ) )
		{
			extensions.Add( "VK_KHR_pipeline_executable_properties" );
			executables.pipelineExecutableInfo = 1;
			executables.pNext = e13.pNext;
			e13.pNext = &executables;
		}

		if ( deviceExtensions.Contains( "VK_EXT_memory_budget" ) ) extensions.Add( "VK_EXT_memory_budget" );

		// As in CRenderDeviceVulkan, opt into OS paging only with the priority hints it depends on.
		var priority = new VkPhysicalDeviceMemoryPriorityFeaturesEXT { sType = VkStructureType.PhysicalDeviceMemoryPriorityFeaturesExt };
		var pageable = new VkPhysicalDevicePageableDeviceLocalMemoryFeaturesEXT { sType = VkStructureType.PhysicalDevicePageableDeviceLocalMemoryFeaturesExt };
		if ( deviceExtensions.Contains( "VK_EXT_memory_priority" ) )
		{
			if ( deviceExtensions.Contains( "VK_EXT_pageable_device_local_memory" ) ) priority.pNext = &pageable;
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &priority };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			if ( priority.memoryPriority != 0 )
			{
				if ( !extensions.Contains( "VK_EXT_memory_priority" ) ) extensions.Add( "VK_EXT_memory_priority" );
				priority.pNext = e13.pNext;
				e13.pNext = &priority;
				MemoryPriority = true;

				if ( pageable.pageableDeviceLocalMemory != 0 )
				{
					if ( !extensions.Contains( "VK_EXT_pageable_device_local_memory" ) ) extensions.Add( "VK_EXT_pageable_device_local_memory" );
					pageable.pNext = e13.pNext;
					e13.pNext = &pageable;
					PageableMemory = true;
				}
			}
		}

		var calibrationKhr = deviceExtensions.Contains( "VK_KHR_calibrated_timestamps" );
		var calibration = calibrationKhr ? "VK_KHR_calibrated_timestamps" : deviceExtensions.Contains( "VK_EXT_calibrated_timestamps" ) ? "VK_EXT_calibrated_timestamps" : null;
		if ( calibration is not null && !CanCalibrate( calibrationKhr ? Instance.vkGetPhysicalDeviceCalibrateableTimeDomainsKHR : Instance.vkGetPhysicalDeviceCalibrateableTimeDomainsEXT, PhysicalDevice ) ) calibration = null;
		if ( calibration is not null ) extensions.Add( calibration );

		var mesh = new VkPhysicalDeviceMeshShaderFeaturesEXT { sType = VkStructureType.PhysicalDeviceMeshShaderFeaturesExt };
		if ( options.MeshShaders && deviceExtensions.Contains( "VK_EXT_mesh_shader" ) )
		{
			var supportedMesh = new VkPhysicalDeviceMeshShaderFeaturesEXT { sType = VkStructureType.PhysicalDeviceMeshShaderFeaturesExt };
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &supportedMesh };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			if ( supportedMesh.taskShader != 0 && supportedMesh.meshShader != 0 )
			{
				extensions.Add( "VK_EXT_mesh_shader" );
				mesh.taskShader = 1;
				mesh.meshShader = 1;
				mesh.pNext = e13.pNext;
				e13.pNext = &mesh;
			}
		}

		var library = new VkPhysicalDeviceGraphicsPipelineLibraryFeaturesEXT { sType = VkStructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt };
		if ( options.PipelineLibraries && deviceExtensions.Contains( "VK_EXT_graphics_pipeline_library" ) && deviceExtensions.Contains( "VK_KHR_pipeline_library" ) )
		{
			var supportedLibrary = new VkPhysicalDeviceGraphicsPipelineLibraryFeaturesEXT { sType = VkStructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt };
			var query = new VkPhysicalDeviceFeatures2 { sType = VkStructureType.PhysicalDeviceFeatures2, pNext = &supportedLibrary };
			Instance.vkGetPhysicalDeviceFeatures2( PhysicalDevice, &query );
			var libraryProperties = new VkPhysicalDeviceGraphicsPipelineLibraryPropertiesEXT { sType = VkStructureType.PhysicalDeviceGraphicsPipelineLibraryPropertiesExt };
			var properties = new VkPhysicalDeviceProperties2 { sType = VkStructureType.PhysicalDeviceProperties2, pNext = &libraryProperties };
			Instance.vkGetPhysicalDeviceProperties2( PhysicalDevice, &properties );
			if ( supportedLibrary.graphicsPipelineLibrary != 0 && libraryProperties.graphicsPipelineLibraryFastLinking != 0 )
			{
				extensions.Add( "VK_KHR_pipeline_library" );
				extensions.Add( "VK_EXT_graphics_pipeline_library" );
				library.graphicsPipelineLibrary = 1;
				library.pNext = e13.pNext;
				e13.pNext = &library;
			}
		}

		foreach ( var name in options.DeviceExtensions ?? [] )
		{
			if ( !deviceExtensions.Contains( name ) ) throw new GpuException( $"The Vulkan device has no required extension {name}" ) { Stage = "device", Call = "vkEnumerateDeviceExtensionProperties" };
			if ( !extensions.Contains( name ) ) extensions.Add( name );
		}

		using var strings = new NativeStrings();
		var info = new VkDeviceCreateInfo
		{
			sType = VkStructureType.DeviceCreateInfo,
			pNext = &features,
			queueCreateInfoCount = asyncCompute ? 2u : 1u,
			pQueueCreateInfos = queueInfos,
			enabledExtensionCount = (uint)extensions.Count,
			ppEnabledExtensionNames = strings.Array( extensions ),
		};

		nint device = 0;
		using ( Enter( "vkCreateDevice" ) )
		using ( InCall( "vkCreateDevice"u8 ) )
		{
			(options.FailStartupForTests == "device" ? VkResult.ErrorInitializationFailed : Instance.vkCreateDevice( PhysicalDevice, &info, null, &device )).Check( "vkCreateDevice" );
		}

		VkDeviceApi vk;
		try
		{
			vk = new VkDeviceApi( Instance, device );
		}
		catch
		{
			Instance.DestroyDevice( device );

			throw;
		}

		Presentation = extensions.Contains( "VK_KHR_swapchain" );
		CanDisallowFullScreenExclusive = extensions.Contains( "VK_EXT_full_screen_exclusive" );
		faultReports = extensions.Contains( "VK_EXT_device_fault" );
		AddressReports = extensions.Contains( "VK_EXT_device_address_binding_report" );
		BufferAddresses = options.BufferAddresses && e12.values[VkPhysicalDeviceVulkan12Features.BufferDeviceAddress] != 0 && vk.vkGetBufferDeviceAddress != null;
		memoryBudget = extensions.Contains( "VK_EXT_memory_budget" );
		calibrate = calibration is null ? null : calibrationKhr ? vk.vkGetCalibratedTimestampsKHR : vk.vkGetCalibratedTimestampsEXT;
		timestampBits = (int)Math.Min( families[graphics].timestampValidBits, compute >= 0 ? families[compute].timestampValidBits : 64u );
		bufferMarkers = extensions.Contains( "VK_AMD_buffer_marker" ) && vk.vkCmdWriteBufferMarkerAMD != null;
		checkpoints = extensions.Contains( "VK_NV_device_diagnostic_checkpoints" ) && vk.vkCmdSetCheckpointNV != null && vk.vkGetQueueCheckpointDataNV != null;
		faultVendorBinary = fault.deviceFaultVendorBinary != 0;
		diagnosticsConfigured = extensions.Contains( "VK_NV_device_diagnostics_config" );
		passMarkers = options.PassProgressMarkers;
		shaderStatistics = extensions.Contains( "VK_KHR_pipeline_executable_properties" );
		pipelineLibraries = extensions.Contains( "VK_EXT_graphics_pipeline_library" );
		enabled = enabled with { meshShaders = extensions.Contains( "VK_EXT_mesh_shader" ) && vk.vkCmdDrawMeshTasksIndirectEXT != null && vk.vkCmdDrawMeshTasksIndirectCountEXT != null };
		queueFamilies = asyncCompute ? [(uint)graphics, (uint)compute] : [(uint)graphics];
		return vk;
	}

	/// <summary>Whether swap chains can be made.</summary>
	internal bool Presentation { get; private set; }

	/// <summary>Whether swap chains can present with <see cref="PresentMode.FifoLatestReady"/> (VK_EXT_present_mode_fifo_latest_ready).</summary>
	internal bool FifoLatestReady { get; private set; }

	/// <summary>Whether swap chains can ask the driver not to use exclusive fullscreen (VK_EXT_full_screen_exclusive).</summary>
	internal bool CanDisallowFullScreenExclusive { get; private set; }

	/// <summary>Whether the device supports fault reports through VK_EXT_device_fault.</summary>
	bool faultReports;

	/// <summary>Whether the driver's fault report includes the vendor's binary (VK_EXT_device_fault's deviceFaultVendorBinary).</summary>
	bool faultVendorBinary;

	/// <summary>Whether Aftermath instrumentation is enabled through VK_NV_device_diagnostics_config.</summary>
	bool diagnosticsConfigured;

	/// <summary>NVIDIA Aftermath's crash dumps for the process's device, or null.</summary>
	Aftermath aftermath;

	/// <summary>Whether new device memory can carry a residency priority.</summary>
	internal bool MemoryPriority { get; private set; }

	/// <summary>Whether the driver can page local memory and change its priority after allocation.</summary>
	internal bool PageableMemory { get; private set; }

	/// <summary>Whether VK_EXT_memory_budget is enabled.</summary>
	bool memoryBudget;

	/// <summary>
	/// Describe each memory heap's size and, with VK_EXT_memory_budget, the process-wide usage and current OS budget.
	/// </summary>
	public string DescribeMemory()
	{
		RefreshMemoryBudget();
		Span<MemoryHeapBudget> budgets = stackalloc MemoryHeapBudget[16];
		var count = Allocator.GetHeaps( budgets );

		var heaps = new List<string>();
		foreach ( var heap in budgets[..count] )
		{
			var kind = heap.DeviceLocal ? "device local" : "host";
			var ours = $"; Borealis.Vulkan {heap.Reserved >> 20} MiB reserved, {heap.Used >> 20} used, {heap.CachedEmpty >> 20} in empty spares, {heap.LiveSlack >> 20} free in live blocks, {heap.HostVisible >> 20} host-visible, {heap.Mapped >> 20} mapped";
			heaps.Add( memoryBudget
				? $"{kind}: process {heap.Usage >> 20} MiB, budget {heap.Budget >> 20} of {heap.Size >> 20} MiB ({(heap.Size - heap.Budget) >> 20} MiB elsewhere{(heap.DeviceLocal && Allocator.BudgetLimit > 0 ? " or capped" : "")}{(heap.DeviceLocal && Allocator.HoldToBudget ? " or held back" : "")}){ours}"
				: $"{kind}: heap {heap.Size >> 20} MiB{ours}" );
		}

		heaps.Add( $"residency: priority {MemoryPriority}, pageable {PageableMemory}, hold to budget {Allocator.HoldToBudget}" );
		if ( Allocator.OverBudgetAllocations > 0 ) heaps.Add( $"{Allocator.OverBudgetAllocations} allocations refused over budget" );

		if ( Allocator.SystemFallbackBytes > 0 ) heaps.Add( $"{Allocator.SystemFallbackBytes >> 20} MiB of device allocations in system memory" );

		if ( Allocator.DrainsBegun > 0 ) heaps.Add( $"blocks drained: {Allocator.DrainsBegun} begun, {Allocator.DrainsEmptied} emptied, {Allocator.DrainsAbandoned} given up, {Allocator.TailDrains} into a block their size" );
		if ( Relocations > 0 )
		{
			var last = RelocationFrames[(int)((Relocations - 1) & (RelocationHistory - 1))];
			heaps.Add( $"{Relocations} moves ({RelocatedBuffers} buffers, {RelocatedTextures} textures), the last in frame {last}, {FrameNumber - Math.Min( FrameNumber, last )} frames ago" );
		}

		return string.Join( ", ", heaps );
	}

	/// <summary>
	/// The largest device-local heap: how much of it this process uses (every device it has) and the budget the OS gives
	/// it, with VK_EXT_memory_budget; without it, nothing used and the heap's size.
	/// </summary>
	public (long Used, long Budget) DeviceLocalMemory()
	{
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		var count = Allocator.GetHeaps( heaps );
		(long Used, long Budget) largest = default;
		long largestSize = 0;
		foreach ( var heap in heaps[..count] )
		{
			if ( !heap.DeviceLocal || heap.Size <= largestSize ) continue;
			largestSize = heap.Size;
			largest = (heap.Usage, heap.Budget);
		}

		return largest;
	}

	/// <summary>
	/// The most the largest device-local heap's use (<see cref="DeviceLocalMemory"/>) has reached since
	/// <see cref="ResetPeakDeviceLocal"/>, counted as memory blocks are made, between frames too.
	/// </summary>
	public long PeakDeviceLocalUsed => Allocator.PeakUsage( LargestDeviceLocalHeap() );

	/// <summary>Reset <see cref="PeakDeviceLocalUsed"/> to the current usage.</summary>
	public void ResetPeakDeviceLocal() => Allocator.ResetPeaks();

	/// <summary>Let empty host and device blocks from the previous game expire at the normal paced rate.</summary>
	public void TrimAfterGameClose() => Allocator.EndRelaxedRetention();

	int LargestDeviceLocalHeap()
	{
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		var count = Allocator.GetHeaps( heaps );
		int largest = 0;
		long size = 0;
		foreach ( var heap in heaps[..count] )
		{
			if ( !heap.DeviceLocal || heap.Size <= size ) continue;
			size = heap.Size;
			largest = heap.Index;
		}

		return largest;
	}

	/// <summary>
	/// Each memory heap's budget and use, written into <paramref name="heaps"/> as far as it reaches (16 is enough for any
	/// device); the number of heaps. Allocates nothing.
	/// </summary>
	public int GetMemoryHeaps( Span<MemoryHeapBudget> heaps ) => Allocator.GetHeaps( heaps );

	/// <summary>Snapshot every allocator block and its allocations. This holds the allocator lock and allocates memory.</summary>
	public IReadOnlyList<MemoryMapBlock> MemoryMap()
	{
		var map = Allocator.Map();
		foreach ( var block in map )
		{
			var allocations = (MemoryMapAllocation[])block.Allocations;
			for ( int i = 0; i < allocations.Length; i++ )
			{
				var (name, target) = DescribeOwner( block.Owners[i], block.Images );
				allocations[i] = allocations[i] with { Name = name, Target = target };
			}
		}

		return map;
	}

	/// <summary>
	/// The artificial video memory budget in bytes (<see cref="DeviceOptions.MemoryBudgetBytes"/>), or 0 for the driver's.
	/// </summary>
	public long MemoryBudgetLimit
	{
		get => Allocator.BudgetLimit;
		set => Allocator.BudgetLimit = Math.Max( value, 0 );
	}

	/// <summary>Frames between reads of the driver's memory budget (<see cref="BeginFrame"/>).</summary>
	public const int MemoryBudgetFrames = 30;

	/// <summary>Read the driver's usage and budget per heap into the allocator (VK_EXT_memory_budget). Allocates nothing.</summary>
	internal void RefreshMemoryBudget()
	{
		if ( !memoryBudget )
		{
			Allocator.UpdateBudgetWithoutDriver();
			return;
		}

		var budget = new VkPhysicalDeviceMemoryBudgetPropertiesEXT { sType = VkStructureType.PhysicalDeviceMemoryBudgetPropertiesExt };
		var properties = new VkPhysicalDeviceMemoryProperties2 { sType = VkStructureType.PhysicalDeviceMemoryProperties2, pNext = &budget };
		Instance.vkGetPhysicalDeviceMemoryProperties2( PhysicalDevice, &properties );
		Allocator.UpdateBudget( new ReadOnlySpan<ulong>( budget.heapUsage, 16 ), new ReadOnlySpan<ulong>( budget.heapBudget, 16 ) );
	}

	/// <summary>The families resources are shared between: one, or graphics and compute.</summary>
	internal uint[] queueFamilies;

	[UnmanagedCallersOnly]
	static uint DebugCallback( uint severity, uint types, VkDebugUtilsMessengerCallbackDataEXT* data, void* user )
	{
		try
		{
			if ( GCHandle.FromIntPtr( (nint)user ).Target is not Device device ) return 0;
			if ( (types & Bindings.Vk.MessageDeviceAddressBinding) != 0 )
			{
				device.NoteAddressBinding( data );
				return 0;
			}

			// Information is asked for only for the binding reports
			if ( severity < Bindings.Vk.SeverityWarning ) return 0;

			var level = severity >= Bindings.Vk.SeverityError ? MessageSeverity.Error
				: severity >= Bindings.Vk.SeverityWarning ? MessageSeverity.Warning
				: severity >= Bindings.Vk.SeverityInfo ? MessageSeverity.Info
				: MessageSeverity.Verbose;

			var id = data->pMessageIdName != null ? Marshal.PtrToStringUTF8( (nint)data->pMessageIdName ) : "";
			var text = data->pMessage != null ? Marshal.PtrToStringUTF8( (nint)data->pMessage ) : "";
			if ( level >= MessageSeverity.Warning ) text += DescribeObjects( data );

			if ( level == MessageSeverity.Error && (types & Bindings.Vk.MessageValidation) != 0 ) Interlocked.Increment( ref device.validationErrors );
			device.message?.Invoke( new DeviceMessage( level, id, text ) );
		}
		catch
		{
			// Never throw back into the driver
		}

		return 0;
	}

	/// <summary>
	/// What a validation message is about, by the names Borealis.Vulkan gave it: the named objects it lists (the pipeline,
	/// the image) and the command-buffer labels open at the call (the pass), as the layer lists them. Empty when none is named.
	/// </summary>
	internal static string DescribeObjects( VkDebugUtilsMessengerCallbackDataEXT* data )
	{
		var names = new List<string>();
		var objects = (VkDebugUtilsObjectNameInfoEXT*)data->pObjects;
		for ( int i = 0; i < data->objectCount && objects != null; i++ )
		{
			if ( objects[i].pObjectName == null ) continue;
			names.Add( $"{objects[i].objectType} '{Marshal.PtrToStringUTF8( (nint)objects[i].pObjectName )}'" );
		}

		var labels = (VkDebugUtilsLabelEXT*)data->pCmdBufLabels;
		var open = new List<string>();
		for ( int i = 0; i < data->cmdBufLabelCount && labels != null; i++ )
		{
			if ( labels[i].pLabelName != null ) open.Add( Marshal.PtrToStringUTF8( (nint)labels[i].pLabelName ) );
		}
		if ( open.Count > 0 ) names.Add( $"labels '{string.Join( "' '", open )}'" );

		return names.Count == 0 ? "" : $" [{string.Join( ", ", names )}]";
	}

	/// <summary>
	/// Give a Vulkan object a name debuggers and validation messages show: the last 80 characters of a longer one, where a
	/// path names its file.
	/// </summary>
	internal void SetName( VkObjectType type, ulong handle, string name )
	{
		if ( name is null || Vk is null || Instance.vkSetDebugUtilsObjectNameEXT == null || handle == 0 ) return;

		Span<byte> utf8 = stackalloc byte[256];
		var length = ShortName( name, utf8 );
		utf8[length] = 0;

		fixed ( byte* p = utf8 )
		{
			var info = new VkDebugUtilsObjectNameInfoEXT { sType = VkStructureType.DebugUtilsObjectNameInfoExt, objectType = type, objectHandle = handle, pObjectName = p };
			Instance.vkSetDebugUtilsObjectNameEXT( Vk.Device, &info );
		}
	}

	/// <summary>
	/// A name as <see cref="SetName"/> gives it, in UTF-8 into <paramref name="utf8"/> (256 bytes): up to 80 characters, the
	/// end of a longer one after "...". Returns its length.
	/// </summary>
	internal static int ShortName( string name, Span<byte> utf8 )
	{
		if ( name.Length <= 80 ) return Encoding.UTF8.GetBytes( name, utf8 );
		"..."u8.CopyTo( utf8 );
		return 3 + Encoding.UTF8.GetBytes( name.AsSpan( name.Length - 77 ), utf8[3..] );
	}

	internal static string Utf8( byte* text, int max )
	{
		var length = 0;
		while ( length < max && text[length] != 0 ) length++;
		return Encoding.UTF8.GetString( text, length );
	}

	/// <summary>
	/// Wait until the GPU has finished everything submitted.
	/// </summary>
	public void WaitIdle()
	{
		using var _ = Enter( "WaitIdle" );
		Flush();
		WaitFlushed();
	}

	/// <summary>
	/// Wait for what reached the GPU, each queue's timeline first so a GPU that stopped is noticed
	/// (<see cref="HangSeconds"/>) rather than waited for forever. Nothing when the device is lost.
	/// </summary>
	void WaitFlushed()
	{
		if ( IsLost ) return;
		Waited( QueueWaitReason.Drain, graphicsQueue.Wait( Volatile.Read( ref graphicsQueue.Flushed ) ) );
		if ( computeQueue != graphicsQueue ) Waited( QueueWaitReason.Drain, computeQueue.Wait( Volatile.Read( ref computeQueue.Flushed ) ) );
		if ( IsLost ) return;

		// vkDeviceWaitIdle uses every queue, which Vulkan wants externally synchronised: a present or submission on another
		// thread goes before or after it. Taken in AskDriverIfLost's order; the loss, if any, is handled once they're let go
		VkResult result;
		lock ( graphicsQueue.HandleLock )
		{
			if ( computeQueue == graphicsQueue ) result = Vk.vkDeviceWaitIdle( Vk.Device );
			else lock ( computeQueue.HandleLock ) result = Vk.vkDeviceWaitIdle( Vk.Device );
		}

		Check( result, "vkDeviceWaitIdle" );
	}

	/// <summary>
	/// Wait for the GPU, then free everything: resources still alive, swap chains, the device and instance. Workers holding a
	/// lease (<see cref="TryLease"/>) are waited for first; when one still holds it after <see cref="WorkerWaitMilliseconds"/>,
	/// this returns and the last <see cref="EndLease"/> frees everything instead.
	/// </summary>
	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;

		// A loss nothing asked the report of yet (the process is closing on it, before its next frame would have): sent now,
		// while the device can still be asked about it
		if ( IsLost && crashReporter is not null && !LossReported )
		{
			try { ReportLoss(); }
			catch ( Exception e ) when ( e is GpuException or InvalidOperationException ) { }
		}

		if ( CloseLeases() ) Teardown();
	}

	void Teardown()
	{
		lock ( Lifetimes ) TeardownDevice();
	}

	void TeardownDevice()
	{
		StopWatch();

		// Upload pages being made ahead finish first: they allocate on this device
		while ( Volatile.Read( ref makingUploadPages ) != 0 ) Thread.Sleep( 1 );

		// Bounded: a GPU that stopped mustn't hold the process at exit
		var hungBefore = IsHung;
		try { WaitFlushed(); }
		catch ( GpuException ) { }
		try { spirvLoad?.Wait(); }
		catch ( AggregateException ) { }
		StopBuilding();
		StopOptimising();

		// Taken as lost on a host timeout (before or in the wait above), the GPU may still run what was submitted: nothing it
		// may use is freed until it's seen to finish or the driver says the device is lost, on a thread of its own (forever,
		// if neither comes: the process exits with it)
		if ( IsHung && !(hungBefore && WaitHungQueues()) )
		{
			new Thread( () =>
			{
				while ( !WaitHungQueues() ) Thread.Sleep( 10 );
				lock ( Lifetimes ) FreeDevice();
			} )
			{ IsBackground = true, Name = "Borealis.Vulkan teardown after a hang" }.Start();
			return;
		}

		FreeDevice();
	}

	/// <summary>Free everything native, once the GPU is done with it (<see cref="TeardownDevice"/>).</summary>
	void FreeDevice()
	{
		foreach ( var swapChain in swapChains.ToArray() ) swapChain.Dispose( gpuDone: true );

		// Nothing reads the table any more, and the defaults are about to go with everything else
		Bindless.ForgetDefaults();
		DestroyFrames();
		DestroyQueryPools();
		CollectGarbage( force: true );
		DestroyAllResources();
		Bindless.Dispose();
		SavePipelineCacheOnTeardown();
		PruneSpirv();
		DestroyPipelineCache();
		graphicsQueue.Dispose();
		if ( computeQueue != graphicsQueue ) computeQueue.Dispose();
		Allocator.Dispose();
		Counters?.Close();
		Vk.vkDestroyDevice( Vk.Device, null );
		DestroyInstance();
		tornDown = true;
	}

	void DestroyInstance()
	{
		if ( bindingMessenger != 0 ) Instance.vkDestroyDebugUtilsMessengerEXT( Instance.Instance, bindingMessenger, null );
		if ( messenger != 0 ) Instance.vkDestroyDebugUtilsMessengerEXT( Instance.Instance, messenger, null );
		Instance.vkDestroyInstance( Instance.Instance, null );
		if ( countersPrepared ) GpuCounters.Release();
		if ( self.IsAllocated ) self.Free();
	}
}

/// <summary>
/// UTF-8 strings and string arrays in native memory for create infos, freed together.
/// </summary>
internal sealed unsafe class NativeStrings : IDisposable
{
	readonly List<nint> strings = new();
	readonly List<nint> arrays = new();

	public byte* Add( string text )
	{
		var p = (byte*)Marshal.StringToCoTaskMemUTF8( text );
		strings.Add( (nint)p );
		return p;
	}

	public byte** Array( IReadOnlyList<string> texts )
	{
		if ( texts.Count == 0 ) return null;

		var array = (byte**)NativeMemory.Alloc( (nuint)(texts.Count * sizeof( nint )) );
		arrays.Add( (nint)array );
		for ( int i = 0; i < texts.Count; i++ ) array[i] = Add( texts[i] );
		return array;
	}

	/// <summary>Native memory freed with the strings.</summary>
	public void* Allocate( int bytes )
	{
		var p = NativeMemory.AllocZeroed( (nuint)Math.Max( bytes, 1 ) );
		arrays.Add( (nint)p );
		return p;
	}

	public void Dispose()
	{
		foreach ( var p in strings ) Marshal.FreeCoTaskMem( p );
		foreach ( var p in arrays ) NativeMemory.Free( (void*)p );
		strings.Clear();
		arrays.Clear();
	}
}
