using System.Runtime.InteropServices;
using static Facepunch.XR.OpenXR;

namespace Facepunch.XR;

/// <summary>
/// The OpenXR runtime, with the controller actions made. It's made before the renderer's device, because the runtime decides
/// which GPU and Vulkan extensions that uses; sessions are made on the device afterwards (<see cref="XRSession"/>).
/// </summary>
internal sealed unsafe partial class XRInstance : IDisposable
{
	// Borealis.Vulkan makes a Vulkan 1.3 instance
	static readonly ulong MaxVulkanVersion = MakeVersion( 1, 3, 0 );

	// What a session works without
	static readonly string[] OptionalExtensions =
	[
		"XR_EXT_hand_tracking",
		"XR_EXT_hand_joints_motion_range",
		"XR_EXT_hand_tracking_data_source",
	];

	internal nint Handle;
	internal ulong SystemId;

	/// <summary>
	/// What the runtime needs of the Vulkan instance and device.
	/// </summary>
	public string[] InstanceExtensions { get; private set; }
	public string[] DeviceExtensions { get; private set; }

	/// <summary>
	/// Whether the runtime can track hands (a session may still not).
	/// </summary>
	internal bool HandTracking;

	// Functions of extensions, found by name
	delegate* unmanaged< nint, ulong, XrGraphicsRequirementsVulkanKHR*, XrResult > getVulkanGraphicsRequirements;
	delegate* unmanaged< nint, ulong, nint, nint*, XrResult > getVulkanGraphicsDevice;
	internal delegate* unmanaged< nint, XrHandTrackerCreateInfoEXT*, nint*, XrResult > CreateHandTracker;
	internal delegate* unmanaged< nint, XrHandJointsLocateInfoEXT*, XrHandJointLocationsEXT*, XrResult > LocateHandJoints;

	XRInstance() { }

	/// <summary>
	/// Whether a headset is connected, without the work of a whole instance.
	/// </summary>
	public static bool HasHeadset()
	{
		var createInfo = new XrInstanceCreateInfo();
		Write( createInfo.applicationInfo.applicationName, 128, "s&box" );
		createInfo.applicationInfo.apiVersion = MakeVersion( 1, 0, 0 );

		nint instance;
		if ( xrCreateInstance( &createInfo, &instance ) < 0 )
			return false;

		var found = GetSystem( instance, out _ );
		xrDestroyInstance( instance );
		return found;
	}

	static bool GetSystem( nint instance, out ulong systemId )
	{
		var info = new XrSystemGetInfo { formFactor = XrConstants.FormFactorHeadMountedDisplay };
		ulong id;
		var result = xrGetSystem( instance, &info, &id );

		systemId = id;
		return result >= 0 && id != 0;
	}

	/// <summary>
	/// Start OpenXR, and load the controller actions from <paramref name="actionManifest"/> in the core content. Null, with
	/// the reason logged, when that can't be done.
	/// </summary>
	public static XRInstance Create( string appName, string actionManifest, bool debug )
	{
		var instance = new XRInstance();

		if ( !instance.Initialize( appName, actionManifest, debug ) )
		{
			instance.Dispose();
			return null;
		}

		return instance;
	}

	bool Initialize( string appName, string actionManifest, bool debug )
	{
		var extensions = GetEnabledExtensions( debug );
		if ( extensions is null )
			return false;

		var createInfo = new XrInstanceCreateInfo();
		Write( createInfo.applicationInfo.applicationName, 128, appName );
		createInfo.applicationInfo.applicationVersion = 1;
		createInfo.applicationInfo.apiVersion = MakeVersion( 1, 0, 0 );

		// The names as C strings
		var names = new nint[extensions.Count];
		for ( int i = 0; i < names.Length; i++ )
			names[i] = Marshal.StringToCoTaskMemUTF8( extensions[i] );

		XrResult result;
		nint handle;

		try
		{
			fixed ( nint* pNames = names )
			{
				createInfo.enabledExtensionCount = (uint)names.Length;
				createInfo.enabledExtensionNames = (byte**)pNames;
				result = xrCreateInstance( &createInfo, &handle );
			}
		}
		finally
		{
			foreach ( var name in names )
				Marshal.FreeCoTaskMem( name );
		}

		if ( !Check( result, "Failed to create the OpenXR instance" ) )
			return false;

		Handle = handle;
		HandTracking = extensions.Contains( "XR_EXT_hand_tracking" );
		CreateHandTracker = (delegate* unmanaged< nint, XrHandTrackerCreateInfoEXT*, nint*, XrResult >)GetProc( "xrCreateHandTrackerEXT" );
		LocateHandJoints = (delegate* unmanaged< nint, XrHandJointsLocateInfoEXT*, XrHandJointLocationsEXT*, XrResult >)GetProc( "xrLocateHandJointsEXT" );
		HandTracking &= CreateHandTracker != null && LocateHandJoints != null;

		if ( debug )
			CreateDebugMessenger();

		if ( !GetSystem( Handle, out SystemId ) )
		{
			XrLog.Warning( "The runtime has no headset" );
			return false;
		}

		getVulkanGraphicsRequirements = (delegate* unmanaged< nint, ulong, XrGraphicsRequirementsVulkanKHR*, XrResult >)GetProc( "xrGetVulkanGraphicsRequirementsKHR" );
		getVulkanGraphicsDevice = (delegate* unmanaged< nint, ulong, nint, nint*, XrResult >)GetProc( "xrGetVulkanGraphicsDeviceKHR" );

		InstanceExtensions = GetVulkanExtensions( "xrGetVulkanInstanceExtensionsKHR" );
		DeviceExtensions = GetVulkanExtensions( "xrGetVulkanDeviceExtensionsKHR" );

		return InstanceExtensions is not null && DeviceExtensions is not null && LoadBindings( actionManifest );
	}

	/// <summary>
	/// The extensions to enable, or null if the runtime can't do Vulkan.
	/// </summary>
	static List<string> GetEnabledExtensions( bool debug )
	{
		uint count = 0;
		if ( !Check( xrEnumerateInstanceExtensionProperties( null, 0, &count, null ), "Failed to count the OpenXR extensions" ) )
			return null;

		var properties = new XrExtensionProperties[count];
		Array.Fill( properties, new XrExtensionProperties() );

		fixed ( XrExtensionProperties* p = properties )
		{
			if ( !Check( xrEnumerateInstanceExtensionProperties( null, count, &count, p ), "Failed to list the OpenXR extensions" ) )
				return null;
		}

		var available = new HashSet<string>();
		for ( int i = 0; i < count; i++ )
		{
			fixed ( byte* name = properties[i].extensionName )
				available.Add( Marshal.PtrToStringUTF8( (nint)name ) );
		}

		if ( !available.Contains( "XR_KHR_vulkan_enable" ) )
		{
			XrLog.Warning( "The OpenXR runtime doesn't support Vulkan" );
			return null;
		}

		var enabled = new List<string> { "XR_KHR_vulkan_enable" };
		enabled.AddRange( OptionalExtensions.Where( available.Contains ) );

		if ( debug && available.Contains( "XR_EXT_debug_utils" ) )
			enabled.Add( "XR_EXT_debug_utils" );

		return enabled;
	}

	nint GetProc( string name )
	{
		nint function = 0;
		return xrGetInstanceProcAddr( Handle, name, &function ) >= 0 ? function : 0;
	}

	void CreateDebugMessenger()
	{
		var create = (delegate* unmanaged< nint, XrDebugUtilsMessengerCreateInfoEXT*, nint*, XrResult >)GetProc( "xrCreateDebugUtilsMessengerEXT" );
		if ( create == null )
			return;

		// Destroyed with the instance
		var info = new XrDebugUtilsMessengerCreateInfoEXT
		{
			messageSeverities = XrConstants.DebugSeverityAll,
			messageTypes = XrConstants.DebugTypeAll,
			userCallback = &OnDebugMessage,
		};

		nint messenger;
		create( Handle, &info, &messenger );
	}

	[UnmanagedCallersOnly]
	static uint OnDebugMessage( ulong severity, ulong types, XrDebugUtilsMessengerCallbackDataEXT* data, void* userData )
	{
		if ( data == null || data->message == null )
			return 0;

		var message = $"OpenXR: {Marshal.PtrToStringUTF8( (nint)data->message )}";

		if ( severity == XrConstants.DebugSeverityError ) XrLog.Error( message );
		else if ( severity == XrConstants.DebugSeverityWarning ) XrLog.Warning( message );
		else XrLog.Trace( message );

		return 0;
	}

	/// <summary>
	/// What the runtime needs of the Vulkan instance or device, asked for by the name of the function that gives it.
	/// </summary>
	string[] GetVulkanExtensions( string function )
	{
		var get = (delegate* unmanaged< nint, ulong, uint, uint*, byte*, XrResult >)GetProc( function );
		if ( get == null )
		{
			XrLog.Warning( $"The OpenXR runtime has no {function}" );
			return null;
		}

		// The size counts the terminator
		uint size = 0;
		if ( !Check( get( Handle, SystemId, 0, &size, null ), $"{function} failed" ) )
			return null;

		var buffer = new byte[size + 1];

		fixed ( byte* p = buffer )
		{
			if ( !Check( get( Handle, SystemId, size, &size, p ), $"{function} failed" ) )
				return null;

			return Marshal.PtrToStringUTF8( (nint)p ).Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		}
	}

	/// <summary>
	/// The requirements have to be asked for before a Vulkan device or session is made.
	/// </summary>
	internal bool GetGraphicsRequirements( out XrGraphicsRequirementsVulkanKHR requirements )
	{
		requirements = new XrGraphicsRequirementsVulkanKHR();

		if ( getVulkanGraphicsRequirements == null )
			return false;

		fixed ( XrGraphicsRequirementsVulkanKHR* p = &requirements )
			return Check( getVulkanGraphicsRequirements( Handle, SystemId, p ), "Failed to get the Vulkan requirements" );
	}

	/// <summary>
	/// The physical device the runtime requires for a VkInstance made with the required instance extensions, or zero if the
	/// runtime has none or needs a newer Vulkan than 1.3.
	/// </summary>
	public nint GetVulkanPhysicalDevice( nint vkInstance )
	{
		if ( vkInstance == 0 || getVulkanGraphicsDevice == null || !GetGraphicsRequirements( out var requirements ) )
			return 0;

		if ( requirements.minApiVersionSupported > MaxVulkanVersion )
		{
			XrLog.Warning( "The OpenXR runtime needs a newer Vulkan than 1.3" );
			return 0;
		}

		nint physicalDevice = 0;
		return Check( getVulkanGraphicsDevice( Handle, SystemId, vkInstance, &physicalDevice ), "Failed to get the headset's GPU" ) ? physicalDevice : 0;
	}

	internal ulong GetPath( string path )
	{
		ulong result = 0;
		return Check( xrStringToPath( Handle, path, &result ), $"Invalid path {path}" ) ? result : 0;
	}

	/// <summary>
	/// Everything made from the instance goes with it: sessions have to be destroyed first.
	/// </summary>
	public void Dispose()
	{
		if ( Handle != 0 )
			xrDestroyInstance( Handle );

		Handle = 0;
	}
}
