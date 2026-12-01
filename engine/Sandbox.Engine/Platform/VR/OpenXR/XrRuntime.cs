using System.Runtime.InteropServices;

namespace Sandbox.VR.OpenXR;

/// <summary>
/// An <c>XrInstance</c> and the headset's <c>XrSystemId</c>: what fpxr's <c>Instance</c> was. Made before the Vulkan device,
/// which takes the runtime's extensions and GPU from it (<c>XR_KHR_vulkan_enable</c>).
/// </summary>
internal sealed unsafe class XrRuntime : IDisposable
{
	const string VulkanEnable = "XR_KHR_vulkan_enable";
	const string DebugUtils = "XR_EXT_debug_utils";
	const string HandTracking = "XR_EXT_hand_tracking";
	const string HandJointsMotionRange = "XR_EXT_hand_joints_motion_range";
	const string DisplayRefreshRate = "XR_FB_display_refresh_rate";
	const string LocalFloor = "XR_EXT_local_floor";
	const string CompositionLayerDepth = "XR_KHR_composition_layer_depth";

	public XrInstanceApi Api { get; }
	public ulong Instance => Api.Instance;
	public ulong SystemId { get; }
	public string RuntimeName { get; }
	public string SystemName { get; }
	public bool SupportsHandTracking { get; }
	public bool SupportsMotionRange => enabled.Contains( HandJointsMotionRange );
	public bool SupportsRefreshRate => enabled.Contains( DisplayRefreshRate );
	public bool SupportsLocalFloor => enabled.Contains( LocalFloor );
	public bool SupportsDepthLayer => enabled.Contains( CompositionLayerDepth );

	/// <summary>The Vulkan versions the runtime was tested with (<c>XrGraphicsRequirementsVulkanKHR</c>).</summary>
	public (ulong Min, ulong Max) VulkanVersions { get; }

	public IReadOnlyList<string> VulkanInstanceExtensions { get; }
	public IReadOnlyList<string> VulkanDeviceExtensions { get; }

	readonly HashSet<string> enabled;
	ulong messenger;

	/// <summary>Debug messages from the runtime and the loader, with <c>-vrdebug</c>.</summary>
	static Action<ulong, string> debugMessage;

	XrRuntime( XrInstanceApi api, ulong systemId, HashSet<string> enabled )
	{
		Api = api;
		SystemId = systemId;
		this.enabled = enabled;

		var instanceProperties = new XrInstanceProperties { type = XrStructureType.InstanceProperties };
		if ( Api.xrGetInstanceProperties( Instance, &instanceProperties ).Succeeded() )
			RuntimeName = Xr.ReadString( instanceProperties.runtimeName, XrConst.MaxRuntimeNameSize );

		var hands = new XrSystemHandTrackingPropertiesEXT { type = XrStructureType.SystemHandTrackingPropertiesEXT };
		var systemProperties = new XrSystemProperties { type = XrStructureType.SystemProperties, next = enabled.Contains( HandTracking ) ? &hands : null };
		if ( Api.xrGetSystemProperties( Instance, systemId, &systemProperties ).Succeeded() )
		{
			SystemName = Xr.ReadString( systemProperties.systemName, XrConst.MaxSystemNameSize );
			SupportsHandTracking = enabled.Contains( HandTracking ) && hands.supportsHandTracking != 0;
		}

		// Must be asked before a session is made, whatever it answers
		var requirements = new XrGraphicsRequirementsVulkanKHR { type = XrStructureType.GraphicsRequirementsVulkanKHR };
		var result = Api.xrGetVulkanGraphicsRequirementsKHR( Instance, systemId, &requirements );
		if ( !result.Succeeded() ) throw new XrException( "xrGetVulkanGraphicsRequirementsKHR", result );
		VulkanVersions = (requirements.minApiVersionSupported, requirements.maxApiVersionSupported);

		VulkanInstanceExtensions = ExtensionList( Api.xrGetVulkanInstanceExtensionsKHR );
		VulkanDeviceExtensions = ExtensionList( Api.xrGetVulkanDeviceExtensionsKHR );
	}

	/// <summary>
	/// The runtime and its headset, or null with the reason when there's no runtime installed, no headset plugged in, or
	/// no Vulkan support.
	/// </summary>
	public static XrRuntime Create( string applicationName, Action<ulong, string> debug, out string failure )
	{
		failure = null;

		if ( !Xr.TryLoad() )
		{
			failure = $"the OpenXR loader ({Xr.LoaderName}) isn't there";
			return null;
		}

		var available = AvailableExtensions();
		if ( !available.Contains( VulkanEnable ) )
		{
			failure = available.Count == 0 ? "no OpenXR runtime is installed or active" : $"the OpenXR runtime has no {VulkanEnable}";
			return null;
		}

		var enabled = new HashSet<string> { VulkanEnable };
		foreach ( var optional in new[] { HandTracking, HandJointsMotionRange, DisplayRefreshRate, LocalFloor, CompositionLayerDepth } )
		{
			if ( available.Contains( optional ) ) enabled.Add( optional );
		}

		if ( debug is not null && available.Contains( DebugUtils ) ) enabled.Add( DebugUtils );

		var instance = CreateInstance( applicationName, enabled, out var result );
		if ( instance == 0 )
		{
			failure = $"xrCreateInstance failed: {result}";
			return null;
		}

		var api = new XrInstanceApi( instance );
		ulong messenger = 0;
		if ( enabled.Contains( DebugUtils ) && api.xrCreateDebugUtilsMessengerEXT != null )
		{
			debugMessage = debug;
			var info = new XrDebugUtilsMessengerCreateInfoEXT
			{
				type = XrStructureType.DebugUtilsMessengerCreateInfoEXT,
				messageSeverities = XrConst.DebugSeverityVerbose | XrConst.DebugSeverityInfo | XrConst.DebugSeverityWarning | XrConst.DebugSeverityError,
				messageTypes = XrConst.DebugTypeAll,
				userCallback = &DebugCallback,
			};

			api.xrCreateDebugUtilsMessengerEXT( instance, &info, &messenger );
		}

		var systemInfo = new XrSystemGetInfo { type = XrStructureType.SystemGetInfo, formFactor = XrFormFactor.HeadMountedDisplay };
		ulong systemId = 0;
		result = api.xrGetSystem( instance, &systemInfo, &systemId );
		if ( !result.Succeeded() )
		{
			failure = result == XrResult.ErrorFormFactorUnavailable ? "no headset is connected" : $"xrGetSystem failed: {result}";
			if ( messenger != 0 ) api.xrDestroyDebugUtilsMessengerEXT( messenger );
			api.xrDestroyInstance( instance );
			return null;
		}

		try
		{
			return new XrRuntime( api, systemId, enabled ) { messenger = messenger };
		}
		catch ( XrException e )
		{
			failure = e.Message;
			if ( messenger != 0 ) api.xrDestroyDebugUtilsMessengerEXT( messenger );
			api.xrDestroyInstance( instance );
			return null;
		}
	}

	static ulong CreateInstance( string applicationName, HashSet<string> extensions, out XrResult result )
	{
		var names = extensions.Select( e => Marshal.StringToCoTaskMemUTF8( e ) ).ToArray();
		try
		{
			var info = new XrInstanceCreateInfo { type = XrStructureType.InstanceCreateInfo };
			Xr.WriteString( applicationName, info.applicationInfo.applicationName, XrConst.MaxApplicationNameSize );
			Xr.WriteString( "s&box", info.applicationInfo.engineName, XrConst.MaxEngineNameSize );
			// 1.0 rather than the loader's own 1.1: what every runtime takes, and all the engine uses
			info.applicationInfo.apiVersion = XrConst.MakeVersion( 1, 0, 0 );

			ulong instance = 0;
			fixed ( nint* pNames = names )
			{
				info.enabledExtensionCount = (uint)names.Length;
				info.enabledExtensionNames = (byte**)pNames;
				result = Xr.xrCreateInstance( &info, &instance );
			}

			return result.Succeeded() ? instance : 0;
		}
		finally
		{
			foreach ( var name in names ) Marshal.FreeCoTaskMem( name );
		}
	}

	static HashSet<string> AvailableExtensions()
	{
		var names = new HashSet<string>();

		uint count = 0;
		if ( !Xr.xrEnumerateInstanceExtensionProperties( null, 0, &count, null ).Succeeded() || count == 0 ) return names;

		var properties = new XrExtensionProperties[count];
		for ( var i = 0; i < count; i++ ) properties[i].type = XrStructureType.ExtensionProperties;

		fixed ( XrExtensionProperties* p = properties )
		{
			if ( !Xr.xrEnumerateInstanceExtensionProperties( null, count, &count, p ).Succeeded() ) return names;

			for ( var i = 0; i < count; i++ ) names.Add( Xr.ReadString( p[i].extensionName, XrConst.MaxExtensionNameSize ) );
		}

		return names;
	}

	/// <summary>A space-separated extension list, as <c>xrGetVulkan*ExtensionsKHR</c> gives it.</summary>
	IReadOnlyList<string> ExtensionList( delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult > get )
	{
		uint count = 0;
		if ( !get( Instance, SystemId, 0, &count, null ).Succeeded() || count == 0 ) return [];

		var buffer = new byte[count];
		fixed ( byte* p = buffer )
		{
			if ( !get( Instance, SystemId, count, &count, p ).Succeeded() ) return [];
			return SplitExtensions( Xr.ReadString( p, (int)count ) );
		}
	}

	internal static IReadOnlyList<string> SplitExtensions( string list ) => list.Split( ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );

	/// <summary>The GPU the headset is on, which the Vulkan device must use.</summary>
	public nint GraphicsDevice( nint vkInstance )
	{
		nint physicalDevice = 0;
		var result = Api.xrGetVulkanGraphicsDeviceKHR( Instance, SystemId, vkInstance, &physicalDevice );
		if ( !result.Succeeded() ) throw new XrException( "xrGetVulkanGraphicsDeviceKHR", result );
		return physicalDevice;
	}

	/// <summary>The next event, or false when there's none left.</summary>
	public bool PollEvent( out XrEventDataBuffer buffer )
	{
		buffer = new XrEventDataBuffer { type = XrStructureType.EventDataBuffer };
		fixed ( XrEventDataBuffer* p = &buffer )
		{
			return Api.xrPollEvent( Instance, p ) == XrResult.Success;
		}
	}

	[UnmanagedCallersOnly]
	static uint DebugCallback( ulong severity, ulong types, XrDebugUtilsMessengerCallbackDataEXT* data, void* user )
	{
		try
		{
			var message = data->message is null ? "" : Marshal.PtrToStringUTF8( (nint)data->message );
			var function = data->functionName is null ? null : Marshal.PtrToStringUTF8( (nint)data->functionName );
			debugMessage?.Invoke( severity, function is null ? message : $"{function}: {message}" );
		}
		catch
		{
			// Never unwind into the runtime
		}

		return 0;
	}

	public void Dispose()
	{
		if ( messenger != 0 )
		{
			Api.xrDestroyDebugUtilsMessengerEXT( messenger );
			messenger = 0;
		}

		Api.xrDestroyInstance( Instance );
	}
}
