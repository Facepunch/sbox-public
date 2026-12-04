using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace Sandbox.VR.OpenXR;

/// <summary>
/// The OpenXR loader (<see cref="LoaderName"/>, shipped beside the engine) and its function table. Entry points resolve
/// through <c>xrGetInstanceProcAddr</c>, as Borealis.Vulkan does for Vulkan, so there's no binding library in between.
/// </summary>
internal static unsafe class Xr
{
	static nint library;
	static delegate* unmanaged< ulong, byte*, nint*, XrResult > getInstanceProcAddr;

	public static delegate* unmanaged< byte*, uint, uint*, XrExtensionProperties*, XrResult > xrEnumerateInstanceExtensionProperties;
	public static delegate* unmanaged< XrInstanceCreateInfo*, ulong*, XrResult > xrCreateInstance;

	/// <summary>The loader's file name on this platform, in the engine's native folder.</summary>
	public static string LoaderName { get; } = Interop.GetNativeLibraryName( "openxr_loader" );

	/// <summary>Loads the loader and its global entry points. False when it isn't there, which means no VR.</summary>
	public static bool TryLoad()
	{
		if ( library != 0 ) return true;

		// The engine's own, then one on the system's search path (Linux distributions install it by its soname)
		string[] paths = OperatingSystem.IsLinux()
			? [Path.GetFullPath( Path.Combine( NetCore.NativeDllPath, LoaderName ) ), LoaderName, "libopenxr_loader.so.1"]
			: [Path.GetFullPath( Path.Combine( NetCore.NativeDllPath, LoaderName ) ), LoaderName];

		nint handle = 0;
		foreach ( var path in paths )
		{
			if ( NativeLibrary.TryLoad( path, out handle ) ) break;
		}

		if ( handle == 0 || !NativeLibrary.TryGetExport( handle, "xrGetInstanceProcAddr", out var proc ) )
			return false;

		library = handle;
		getInstanceProcAddr = (delegate* unmanaged< ulong, byte*, nint*, XrResult >)proc;

		xrEnumerateInstanceExtensionProperties = (delegate* unmanaged< byte*, uint, uint*, XrExtensionProperties*, XrResult >)GetProc( 0, "xrEnumerateInstanceExtensionProperties" );
		xrCreateInstance = (delegate* unmanaged< XrInstanceCreateInfo*, ulong*, XrResult >)GetProc( 0, "xrCreateInstance" );

		return xrCreateInstance != null;
	}

	/// <summary>An entry point, or zero when the runtime doesn't have it (an extension that isn't enabled).</summary>
	public static nint GetProc( ulong instance, string name )
	{
		Span<byte> utf8 = stackalloc byte[128];
		var length = Encoding.UTF8.GetBytes( name, utf8 );
		utf8[length] = 0;

		nint function = 0;
		fixed ( byte* p = utf8 )
		{
			if ( getInstanceProcAddr( instance, p, &function ) < 0 ) return 0;
		}

		return function;
	}

	/// <summary>
	/// Copies a string into a zeroed, fixed-size buffer, cut to fit on a whole character and leaving the terminator.
	/// </summary>
	public static void WriteString( string value, byte* buffer, int size )
	{
		Utf8.FromUtf16( value, new Span<byte>( buffer, size - 1 ), out _, out _ );
	}

	public static string ReadString( byte* buffer, int size )
	{
		var length = 0;
		while ( length < size && buffer[length] != 0 ) length++;
		return Encoding.UTF8.GetString( buffer, length );
	}

	public static bool Succeeded( this XrResult result ) => result >= 0;

	/// <summary>
	/// Throws an <see cref="XrException"/> for a failed call, where the runtime can't carry on without it.
	/// </summary>
	public static void Check( this XrResult result, string call )
	{
		if ( !result.Succeeded() ) throw new XrException( call, result );
	}

	/// <summary>
	/// A per-frame call's result: a failure is logged, as fpxr did, rather than thrown out of the frame. Losing the session
	/// or the instance goes to <see cref="VRSystem.OnRuntimeLost"/>, which shuts VR down.
	/// </summary>
	public static bool Report( this XrResult result, string call )
	{
		if ( result is XrResult.SessionLossPending or XrResult.ErrorSessionLost or XrResult.ErrorInstanceLost )
		{
			VRSystem.OnRuntimeLost( call, result );
			return false;
		}

		if ( result.Succeeded() ) return true;

		VRSystem.ReportFailure( call, result );
		return false;
	}
}

/// <summary>
/// An XR call that failed. Thrown where the runtime can't carry on (instance or session creation); per-frame calls log
/// instead, as fpxr did.
/// </summary>
internal sealed class XrException : Exception
{
	public XrResult Result { get; }

	public XrException( string call, XrResult result ) : base( $"{call} failed: {result}" )
	{
		Result = result;
	}
}

/// <summary>
/// The entry points of an <c>XrInstance</c>, including the extensions the engine enables. An extension's entry points
/// are null when the runtime doesn't support it.
/// </summary>
internal sealed unsafe class XrInstanceApi
{
	public readonly ulong Instance;

	public readonly delegate* unmanaged< ulong, XrResult > xrDestroyInstance;
	public readonly delegate* unmanaged< ulong, XrInstanceProperties*, XrResult > xrGetInstanceProperties;
	public readonly delegate* unmanaged< ulong, XrEventDataBuffer*, XrResult > xrPollEvent;
	public readonly delegate* unmanaged< ulong, byte*, ulong*, XrResult > xrStringToPath;
	public readonly delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult > xrPathToString;
	public readonly delegate* unmanaged< ulong, XrSystemGetInfo*, ulong*, XrResult > xrGetSystem;
	public readonly delegate* unmanaged< ulong, ulong, XrSystemProperties*, XrResult > xrGetSystemProperties;
	public readonly delegate* unmanaged< ulong, ulong, XrViewConfigurationType, uint, uint*, XrViewConfigurationView*, XrResult > xrEnumerateViewConfigurationViews;

	public readonly delegate* unmanaged< ulong, XrSessionCreateInfo*, ulong*, XrResult > xrCreateSession;
	public readonly delegate* unmanaged< ulong, XrResult > xrDestroySession;
	public readonly delegate* unmanaged< ulong, XrSessionBeginInfo*, XrResult > xrBeginSession;
	public readonly delegate* unmanaged< ulong, XrResult > xrEndSession;
	public readonly delegate* unmanaged< ulong, XrResult > xrRequestExitSession;
	public readonly delegate* unmanaged< ulong, uint, uint*, XrReferenceSpaceType*, XrResult > xrEnumerateReferenceSpaces;
	public readonly delegate* unmanaged< ulong, XrReferenceSpaceCreateInfo*, ulong*, XrResult > xrCreateReferenceSpace;
	public readonly delegate* unmanaged< ulong, XrResult > xrDestroySpace;
	public readonly delegate* unmanaged< ulong, ulong, long, XrSpaceLocation*, XrResult > xrLocateSpace;

	public readonly delegate* unmanaged< ulong, uint, uint*, long*, XrResult > xrEnumerateSwapchainFormats;
	public readonly delegate* unmanaged< ulong, XrSwapchainCreateInfo*, ulong*, XrResult > xrCreateSwapchain;
	public readonly delegate* unmanaged< ulong, XrResult > xrDestroySwapchain;
	public readonly delegate* unmanaged< ulong, uint, uint*, XrSwapchainImageVulkanKHR*, XrResult > xrEnumerateSwapchainImages;
	public readonly delegate* unmanaged< ulong, XrSwapchainImageAcquireInfo*, uint*, XrResult > xrAcquireSwapchainImage;
	public readonly delegate* unmanaged< ulong, XrSwapchainImageWaitInfo*, XrResult > xrWaitSwapchainImage;
	public readonly delegate* unmanaged< ulong, XrSwapchainImageReleaseInfo*, XrResult > xrReleaseSwapchainImage;

	public readonly delegate* unmanaged< ulong, XrFrameWaitInfo*, XrFrameState*, XrResult > xrWaitFrame;
	public readonly delegate* unmanaged< ulong, XrFrameBeginInfo*, XrResult > xrBeginFrame;
	public readonly delegate* unmanaged< ulong, XrFrameEndInfo*, XrResult > xrEndFrame;
	public readonly delegate* unmanaged< ulong, XrViewLocateInfo*, XrViewState*, uint, uint*, XrView*, XrResult > xrLocateViews;

	public readonly delegate* unmanaged< ulong, XrActionSetCreateInfo*, ulong*, XrResult > xrCreateActionSet;
	public readonly delegate* unmanaged< ulong, XrResult > xrDestroyActionSet;
	public readonly delegate* unmanaged< ulong, XrActionCreateInfo*, ulong*, XrResult > xrCreateAction;
	public readonly delegate* unmanaged< ulong, XrInteractionProfileSuggestedBinding*, XrResult > xrSuggestInteractionProfileBindings;
	public readonly delegate* unmanaged< ulong, XrSessionActionSetsAttachInfo*, XrResult > xrAttachSessionActionSets;
	public readonly delegate* unmanaged< ulong, ulong, XrInteractionProfileState*, XrResult > xrGetCurrentInteractionProfile;
	public readonly delegate* unmanaged< ulong, XrActionsSyncInfo*, XrResult > xrSyncActions;
	public readonly delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStateBoolean*, XrResult > xrGetActionStateBoolean;
	public readonly delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStateFloat*, XrResult > xrGetActionStateFloat;
	public readonly delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStateVector2f*, XrResult > xrGetActionStateVector2f;
	public readonly delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStatePose*, XrResult > xrGetActionStatePose;
	public readonly delegate* unmanaged< ulong, XrActionSpaceCreateInfo*, ulong*, XrResult > xrCreateActionSpace;
	public readonly delegate* unmanaged< ulong, XrHapticActionInfo*, XrHapticVibration*, XrResult > xrApplyHapticFeedback;

	// XR_KHR_vulkan_enable
	public readonly delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult > xrGetVulkanInstanceExtensionsKHR;
	public readonly delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult > xrGetVulkanDeviceExtensionsKHR;
	public readonly delegate* unmanaged< ulong, ulong, nint, nint*, XrResult > xrGetVulkanGraphicsDeviceKHR;
	public readonly delegate* unmanaged< ulong, ulong, XrGraphicsRequirementsVulkanKHR*, XrResult > xrGetVulkanGraphicsRequirementsKHR;

	// XR_EXT_debug_utils
	public readonly delegate* unmanaged< ulong, XrDebugUtilsMessengerCreateInfoEXT*, ulong*, XrResult > xrCreateDebugUtilsMessengerEXT;
	public readonly delegate* unmanaged< ulong, XrResult > xrDestroyDebugUtilsMessengerEXT;

	// XR_EXT_hand_tracking
	public readonly delegate* unmanaged< ulong, XrHandTrackerCreateInfoEXT*, ulong*, XrResult > xrCreateHandTrackerEXT;
	public readonly delegate* unmanaged< ulong, XrResult > xrDestroyHandTrackerEXT;
	public readonly delegate* unmanaged< ulong, XrHandJointsLocateInfoEXT*, XrHandJointLocationsEXT*, XrResult > xrLocateHandJointsEXT;

	// XR_FB_display_refresh_rate
	public readonly delegate* unmanaged< ulong, float*, XrResult > xrGetDisplayRefreshRateFB;
	public readonly delegate* unmanaged< ulong, uint, uint*, float*, XrResult > xrEnumerateDisplayRefreshRatesFB;
	public readonly delegate* unmanaged< ulong, float, XrResult > xrRequestDisplayRefreshRateFB;

	public XrInstanceApi( ulong instance )
	{
		Instance = instance;

		xrDestroyInstance = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroyInstance" );
		xrGetInstanceProperties = (delegate* unmanaged< ulong, XrInstanceProperties*, XrResult >)Xr.GetProc( instance, "xrGetInstanceProperties" );
		xrPollEvent = (delegate* unmanaged< ulong, XrEventDataBuffer*, XrResult >)Xr.GetProc( instance, "xrPollEvent" );
		xrStringToPath = (delegate* unmanaged< ulong, byte*, ulong*, XrResult >)Xr.GetProc( instance, "xrStringToPath" );
		xrPathToString = (delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult >)Xr.GetProc( instance, "xrPathToString" );
		xrGetSystem = (delegate* unmanaged< ulong, XrSystemGetInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrGetSystem" );
		xrGetSystemProperties = (delegate* unmanaged< ulong, ulong, XrSystemProperties*, XrResult >)Xr.GetProc( instance, "xrGetSystemProperties" );
		xrEnumerateViewConfigurationViews = (delegate* unmanaged< ulong, ulong, XrViewConfigurationType, uint, uint*, XrViewConfigurationView*, XrResult >)Xr.GetProc( instance, "xrEnumerateViewConfigurationViews" );

		xrCreateSession = (delegate* unmanaged< ulong, XrSessionCreateInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateSession" );
		xrDestroySession = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroySession" );
		xrBeginSession = (delegate* unmanaged< ulong, XrSessionBeginInfo*, XrResult >)Xr.GetProc( instance, "xrBeginSession" );
		xrEndSession = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrEndSession" );
		xrRequestExitSession = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrRequestExitSession" );
		xrEnumerateReferenceSpaces = (delegate* unmanaged< ulong, uint, uint*, XrReferenceSpaceType*, XrResult >)Xr.GetProc( instance, "xrEnumerateReferenceSpaces" );
		xrCreateReferenceSpace = (delegate* unmanaged< ulong, XrReferenceSpaceCreateInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateReferenceSpace" );
		xrDestroySpace = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroySpace" );
		xrLocateSpace = (delegate* unmanaged< ulong, ulong, long, XrSpaceLocation*, XrResult >)Xr.GetProc( instance, "xrLocateSpace" );

		xrEnumerateSwapchainFormats = (delegate* unmanaged< ulong, uint, uint*, long*, XrResult >)Xr.GetProc( instance, "xrEnumerateSwapchainFormats" );
		xrCreateSwapchain = (delegate* unmanaged< ulong, XrSwapchainCreateInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateSwapchain" );
		xrDestroySwapchain = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroySwapchain" );
		xrEnumerateSwapchainImages = (delegate* unmanaged< ulong, uint, uint*, XrSwapchainImageVulkanKHR*, XrResult >)Xr.GetProc( instance, "xrEnumerateSwapchainImages" );
		xrAcquireSwapchainImage = (delegate* unmanaged< ulong, XrSwapchainImageAcquireInfo*, uint*, XrResult >)Xr.GetProc( instance, "xrAcquireSwapchainImage" );
		xrWaitSwapchainImage = (delegate* unmanaged< ulong, XrSwapchainImageWaitInfo*, XrResult >)Xr.GetProc( instance, "xrWaitSwapchainImage" );
		xrReleaseSwapchainImage = (delegate* unmanaged< ulong, XrSwapchainImageReleaseInfo*, XrResult >)Xr.GetProc( instance, "xrReleaseSwapchainImage" );

		xrWaitFrame = (delegate* unmanaged< ulong, XrFrameWaitInfo*, XrFrameState*, XrResult >)Xr.GetProc( instance, "xrWaitFrame" );
		xrBeginFrame = (delegate* unmanaged< ulong, XrFrameBeginInfo*, XrResult >)Xr.GetProc( instance, "xrBeginFrame" );
		xrEndFrame = (delegate* unmanaged< ulong, XrFrameEndInfo*, XrResult >)Xr.GetProc( instance, "xrEndFrame" );
		xrLocateViews = (delegate* unmanaged< ulong, XrViewLocateInfo*, XrViewState*, uint, uint*, XrView*, XrResult >)Xr.GetProc( instance, "xrLocateViews" );

		xrCreateActionSet = (delegate* unmanaged< ulong, XrActionSetCreateInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateActionSet" );
		xrDestroyActionSet = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroyActionSet" );
		xrCreateAction = (delegate* unmanaged< ulong, XrActionCreateInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateAction" );
		xrSuggestInteractionProfileBindings = (delegate* unmanaged< ulong, XrInteractionProfileSuggestedBinding*, XrResult >)Xr.GetProc( instance, "xrSuggestInteractionProfileBindings" );
		xrAttachSessionActionSets = (delegate* unmanaged< ulong, XrSessionActionSetsAttachInfo*, XrResult >)Xr.GetProc( instance, "xrAttachSessionActionSets" );
		xrGetCurrentInteractionProfile = (delegate* unmanaged< ulong, ulong, XrInteractionProfileState*, XrResult >)Xr.GetProc( instance, "xrGetCurrentInteractionProfile" );
		xrSyncActions = (delegate* unmanaged< ulong, XrActionsSyncInfo*, XrResult >)Xr.GetProc( instance, "xrSyncActions" );
		xrGetActionStateBoolean = (delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStateBoolean*, XrResult >)Xr.GetProc( instance, "xrGetActionStateBoolean" );
		xrGetActionStateFloat = (delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStateFloat*, XrResult >)Xr.GetProc( instance, "xrGetActionStateFloat" );
		xrGetActionStateVector2f = (delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStateVector2f*, XrResult >)Xr.GetProc( instance, "xrGetActionStateVector2f" );
		xrGetActionStatePose = (delegate* unmanaged< ulong, XrActionStateGetInfo*, XrActionStatePose*, XrResult >)Xr.GetProc( instance, "xrGetActionStatePose" );
		xrCreateActionSpace = (delegate* unmanaged< ulong, XrActionSpaceCreateInfo*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateActionSpace" );
		xrApplyHapticFeedback = (delegate* unmanaged< ulong, XrHapticActionInfo*, XrHapticVibration*, XrResult >)Xr.GetProc( instance, "xrApplyHapticFeedback" );

		xrGetVulkanInstanceExtensionsKHR = (delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult >)Xr.GetProc( instance, "xrGetVulkanInstanceExtensionsKHR" );
		xrGetVulkanDeviceExtensionsKHR = (delegate* unmanaged< ulong, ulong, uint, uint*, byte*, XrResult >)Xr.GetProc( instance, "xrGetVulkanDeviceExtensionsKHR" );
		xrGetVulkanGraphicsDeviceKHR = (delegate* unmanaged< ulong, ulong, nint, nint*, XrResult >)Xr.GetProc( instance, "xrGetVulkanGraphicsDeviceKHR" );
		xrGetVulkanGraphicsRequirementsKHR = (delegate* unmanaged< ulong, ulong, XrGraphicsRequirementsVulkanKHR*, XrResult >)Xr.GetProc( instance, "xrGetVulkanGraphicsRequirementsKHR" );

		xrCreateDebugUtilsMessengerEXT = (delegate* unmanaged< ulong, XrDebugUtilsMessengerCreateInfoEXT*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateDebugUtilsMessengerEXT" );
		xrDestroyDebugUtilsMessengerEXT = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroyDebugUtilsMessengerEXT" );

		xrCreateHandTrackerEXT = (delegate* unmanaged< ulong, XrHandTrackerCreateInfoEXT*, ulong*, XrResult >)Xr.GetProc( instance, "xrCreateHandTrackerEXT" );
		xrDestroyHandTrackerEXT = (delegate* unmanaged< ulong, XrResult >)Xr.GetProc( instance, "xrDestroyHandTrackerEXT" );
		xrLocateHandJointsEXT = (delegate* unmanaged< ulong, XrHandJointsLocateInfoEXT*, XrHandJointLocationsEXT*, XrResult >)Xr.GetProc( instance, "xrLocateHandJointsEXT" );

		xrGetDisplayRefreshRateFB = (delegate* unmanaged< ulong, float*, XrResult >)Xr.GetProc( instance, "xrGetDisplayRefreshRateFB" );
		xrEnumerateDisplayRefreshRatesFB = (delegate* unmanaged< ulong, uint, uint*, float*, XrResult >)Xr.GetProc( instance, "xrEnumerateDisplayRefreshRatesFB" );
		xrRequestDisplayRefreshRateFB = (delegate* unmanaged< ulong, float, XrResult >)Xr.GetProc( instance, "xrRequestDisplayRefreshRateFB" );
	}

	public ulong StringToPath( string path )
	{
		Span<byte> utf8 = stackalloc byte[256];
		var length = Encoding.UTF8.GetBytes( path, utf8 );
		utf8[length] = 0;

		ulong result = 0;
		fixed ( byte* p = utf8 )
		{
			xrStringToPath( Instance, p, &result ).Check( $"xrStringToPath( \"{path}\" )" );
		}

		return result;
	}

	public string PathToString( ulong path )
	{
		if ( path == XrConst.NullPath ) return null;

		uint count = 0;
		if ( !xrPathToString( Instance, path, 0, &count, null ).Succeeded() || count == 0 ) return null;

		var buffer = stackalloc byte[(int)count];
		if ( !xrPathToString( Instance, path, count, &count, buffer ).Succeeded() ) return null;

		return Xr.ReadString( buffer, (int)count );
	}
}
