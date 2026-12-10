using System.Runtime.InteropServices;
using System.Text;

namespace Facepunch.XR;

// Just the parts of OpenXR the engine uses, as they're named in the spec so they can be looked up there. Handles are
// pointers (nint); paths, system ids and times are 64 bit; an XrBool32 is a uint, as a bool isn't one in a struct.
// Every struct that has a type sets it when made with new().

internal enum XrResult
{
	Success = 0,
	TimeoutExpired = 1,
	SessionLossPending = 3,
	EventUnavailable = 4,
	SpaceBoundsUnavailable = 7,
	SessionNotFocused = 8,
	FrameDiscarded = 9,
	ValidationFailure = -1,
	RuntimeFailure = -2,
	OutOfMemory = -3,
	ApiVersionUnsupported = -4,
	InitializationFailed = -6,
	FunctionUnsupported = -7,
	FeatureUnsupported = -8,
	ExtensionNotPresent = -9,
	LimitReached = -10,
	SizeInsufficient = -11,
	HandleInvalid = -12,
	InstanceLost = -13,
	SessionRunning = -14,
	SessionNotRunning = -16,
	SessionLost = -17,
	SystemInvalid = -18,
	PathInvalid = -19,
	PathCountExceeded = -20,
	PathFormatInvalid = -21,
	PathUnsupported = -22,
	LayerInvalid = -23,
	LayerLimitExceeded = -24,
	SwapchainRectInvalid = -25,
	SwapchainFormatUnsupported = -26,
	ActionTypeMismatch = -27,
	SessionNotReady = -28,
	SessionNotStopping = -29,
	TimeInvalid = -30,
	ReferenceSpaceUnsupported = -31,
	FormFactorUnsupported = -34,
	FormFactorUnavailable = -35,
	CallOrderInvalid = -37,
	GraphicsDeviceInvalid = -38,
	PoseInvalid = -39,
	NameDuplicated = -44,
	NameInvalid = -45,
	ActionSetNotAttached = -46,
	ActionSetsAlreadyAttached = -47,
	LocalizedNameDuplicated = -48,
	LocalizedNameInvalid = -49,
	GraphicsRequirementsCallMissing = -50,
}

internal enum XrStructureType
{
	InstanceCreateInfo = 3,
	SystemGetInfo = 4,
	SessionCreateInfo = 8,
	SwapchainCreateInfo = 9,
	SessionBeginInfo = 10,
	ViewState = 11,
	FrameEndInfo = 12,
	HapticVibration = 13,
	EventDataBuffer = 16,
	EventDataInstanceLossPending = 17,
	EventDataSessionStateChanged = 18,
	ActionStateBoolean = 23,
	ActionStateFloat = 24,
	ActionStateVector2f = 25,
	ActionStatePose = 27,
	ActionSetCreateInfo = 28,
	ActionCreateInfo = 29,
	ExtensionProperties = 2,
	ViewLocateInfo = 6,
	View = 7,
	FrameWaitInfo = 33,
	CompositionLayerProjection = 35,
	FrameState = 44,
	FrameBeginInfo = 46,
	CompositionLayerProjectionView = 48,
	ViewConfigurationView = 41,
	SpaceLocation = 42,
	InteractionProfileSuggestedBinding = 51,
	SwapchainImageAcquireInfo = 55,
	SwapchainImageWaitInfo = 56,
	SwapchainImageReleaseInfo = 57,
	ActionStateGetInfo = 58,
	HapticActionInfo = 59,
	SessionActionSetsAttachInfo = 60,
	ActionsSyncInfo = 61,
	ReferenceSpaceCreateInfo = 37,
	ActionSpaceCreateInfo = 38,
	DebugUtilsMessengerCallbackDataExt = 1000019001,
	DebugUtilsMessengerCreateInfoExt = 1000019002,
	GraphicsBindingVulkanKhr = 1000025000,
	SwapchainImageVulkanKhr = 1000025001,
	GraphicsRequirementsVulkanKhr = 1000025002,
	HandTrackerCreateInfoExt = 1000051001,
	HandJointsLocateInfoExt = 1000051002,
	HandJointLocationsExt = 1000051003,
	HandJointsMotionRangeInfoExt = 1000080000,
	HandTrackingDataSourceInfoExt = 1000428000,
	HandTrackingDataSourceStateExt = 1000428001,
}

internal enum XrSessionState
{
	Unknown = 0,
	Idle = 1,
	Ready = 2,
	Synchronized = 3,
	Visible = 4,
	Focused = 5,
	Stopping = 6,
	LossPending = 7,
	Exiting = 8,
}

internal enum XrActionType
{
	BooleanInput = 1,
	FloatInput = 2,
	Vector2fInput = 3,
	PoseInput = 4,
	VibrationOutput = 100,
}

internal enum XrHandJointsMotionRange
{
	Unobstructed = 1,
	ConformingToController = 2,
}

internal enum XrHandTrackingDataSource
{
	Unobstructed = 1,
	Controller = 2,
}

// The enums the structs below take, with only the values the engine uses
internal static class XrConstants
{
	public const int FormFactorHeadMountedDisplay = 1;
	public const int ViewConfigurationTypePrimaryStereo = 2;
	public const int ReferenceSpaceTypeLocal = 2;
	public const int ReferenceSpaceTypeStage = 3;
	public const int EnvironmentBlendModeOpaque = 1;
	public const int HandLeft = 1;
	public const int HandJointSetDefault = 0;
	public const int HandJointCount = 26;

	public const ulong SwapchainUsageColorAttachment = 0x1;
	public const ulong SwapchainUsageTransferDst = 0x10;
	public const ulong SpaceLocationOrientationValid = 0x1;
	public const ulong SpaceLocationPositionValid = 0x2;
	public const ulong ViewStateOrientationValid = 0x1;
	public const ulong ViewStatePositionValid = 0x2;

	public const ulong DebugSeverityAll = 0x1 | 0x10 | 0x100 | 0x1000;
	public const ulong DebugSeverityVerbose = 0x1;
	public const ulong DebugSeverityWarning = 0x100;
	public const ulong DebugSeverityError = 0x1000;
	public const ulong DebugTypeAll = 0x1 | 0x2 | 0x4;

	public const long InfiniteDuration = long.MaxValue;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrVector2f { public float x, y; }

[StructLayout( LayoutKind.Sequential )]
internal struct XrVector3f { public float x, y, z; }

[StructLayout( LayoutKind.Sequential )]
internal struct XrQuaternionf { public float x, y, z, w; }

[StructLayout( LayoutKind.Sequential )]
internal struct XrRect2Di { public int x, y, width, height; }

/// <summary>
/// A position and orientation in OpenXR's space: metres, right-handed, Y up, -Z forward.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal struct XrPosef
{
	public XrQuaternionf orientation;
	public XrVector3f position;

	public static XrPosef Identity => new() { orientation = new XrQuaternionf { w = 1 } };

	/// <summary>
	/// This pose in engine space: inches, right-handed, Z up, X forward, Y left.
	/// </summary>
	public readonly Transform GetTransform()
	{
		var translation = new Vector3( -position.z, -position.x, position.y ) * 1f.MeterToInch();
		var rotation = new Rotation( -orientation.z, -orientation.x, orientation.y, orientation.w );

		return new Transform( translation, rotation, 1.0f );
	}
}

// Radians
[StructLayout( LayoutKind.Sequential )]
internal struct XrFovf { public float angleLeft, angleRight, angleUp, angleDown; }

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrApplicationInfo
{
	public fixed byte applicationName[128];
	public uint applicationVersion;
	public fixed byte engineName[128];
	public uint engineVersion;
	public ulong apiVersion;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrInstanceCreateInfo
{
	public XrStructureType type = XrStructureType.InstanceCreateInfo;
	public void* next;
	public ulong createFlags;
	public XrApplicationInfo applicationInfo;
	public uint enabledApiLayerCount;
	public byte** enabledApiLayerNames;
	public uint enabledExtensionCount;
	public byte** enabledExtensionNames;

	public XrInstanceCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrExtensionProperties
{
	public XrStructureType type = XrStructureType.ExtensionProperties;
	public void* next;
	public fixed byte extensionName[128];
	public uint extensionVersion;

	public XrExtensionProperties() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSystemGetInfo
{
	public XrStructureType type = XrStructureType.SystemGetInfo;
	public void* next;
	public int formFactor;

	public XrSystemGetInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrGraphicsRequirementsVulkanKHR
{
	public XrStructureType type = XrStructureType.GraphicsRequirementsVulkanKhr;
	public void* next;
	public ulong minApiVersionSupported;
	public ulong maxApiVersionSupported;

	public XrGraphicsRequirementsVulkanKHR() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrGraphicsBindingVulkanKHR
{
	public XrStructureType type = XrStructureType.GraphicsBindingVulkanKhr;
	public void* next;
	public nint instance;
	public nint physicalDevice;
	public nint device;
	public uint queueFamilyIndex;
	public uint queueIndex;

	public XrGraphicsBindingVulkanKHR() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSessionCreateInfo
{
	public XrStructureType type = XrStructureType.SessionCreateInfo;
	public void* next;
	public ulong createFlags;
	public ulong systemId;

	public XrSessionCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSessionBeginInfo
{
	public XrStructureType type = XrStructureType.SessionBeginInfo;
	public void* next;
	public int primaryViewConfigurationType;

	public XrSessionBeginInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrViewConfigurationView
{
	public XrStructureType type = XrStructureType.ViewConfigurationView;
	public void* next;
	public uint recommendedImageRectWidth;
	public uint maxImageRectWidth;
	public uint recommendedImageRectHeight;
	public uint maxImageRectHeight;
	public uint recommendedSwapchainSampleCount;
	public uint maxSwapchainSampleCount;

	public XrViewConfigurationView() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrEventDataBuffer
{
	public XrStructureType type = XrStructureType.EventDataBuffer;
	public void* next;
	public fixed byte varying[4000];

	public XrEventDataBuffer() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrEventDataSessionStateChanged
{
	public XrStructureType type;
	public void* next;
	public nint session;
	public XrSessionState state;
	public long time;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrReferenceSpaceCreateInfo
{
	public XrStructureType type = XrStructureType.ReferenceSpaceCreateInfo;
	public void* next;
	public int referenceSpaceType;
	public XrPosef poseInReferenceSpace = XrPosef.Identity;

	public XrReferenceSpaceCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainCreateInfo
{
	public XrStructureType type = XrStructureType.SwapchainCreateInfo;
	public void* next;
	public ulong createFlags;
	public ulong usageFlags;
	public long format;
	public uint sampleCount;
	public uint width;
	public uint height;
	public uint faceCount;
	public uint arraySize;
	public uint mipCount;

	public XrSwapchainCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageVulkanKHR
{
	public XrStructureType type = XrStructureType.SwapchainImageVulkanKhr;
	public void* next;
	public ulong image;

	public XrSwapchainImageVulkanKHR() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageAcquireInfo
{
	public XrStructureType type = XrStructureType.SwapchainImageAcquireInfo;
	public void* next;

	public XrSwapchainImageAcquireInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageWaitInfo
{
	public XrStructureType type = XrStructureType.SwapchainImageWaitInfo;
	public void* next;
	public long timeout;

	public XrSwapchainImageWaitInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageReleaseInfo
{
	public XrStructureType type = XrStructureType.SwapchainImageReleaseInfo;
	public void* next;

	public XrSwapchainImageReleaseInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameWaitInfo
{
	public XrStructureType type = XrStructureType.FrameWaitInfo;
	public void* next;

	public XrFrameWaitInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameState
{
	public XrStructureType type = XrStructureType.FrameState;
	public void* next;
	public long predictedDisplayTime;
	public long predictedDisplayPeriod;
	public uint shouldRender;

	public XrFrameState() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameBeginInfo
{
	public XrStructureType type = XrStructureType.FrameBeginInfo;
	public void* next;

	public XrFrameBeginInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameEndInfo
{
	public XrStructureType type = XrStructureType.FrameEndInfo;
	public void* next;
	public long displayTime;
	public int environmentBlendMode = XrConstants.EnvironmentBlendModeOpaque;
	public uint layerCount;
	public void** layers;

	public XrFrameEndInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainSubImage
{
	public nint swapchain;
	public XrRect2Di imageRect;
	public uint imageArrayIndex;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrCompositionLayerProjectionView
{
	public XrStructureType type = XrStructureType.CompositionLayerProjectionView;
	public void* next;
	public XrPosef pose;
	public XrFovf fov;
	public XrSwapchainSubImage subImage;

	public XrCompositionLayerProjectionView() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrCompositionLayerProjection
{
	public XrStructureType type = XrStructureType.CompositionLayerProjection;
	public void* next;
	public ulong layerFlags;
	public nint space;
	public uint viewCount;
	public XrCompositionLayerProjectionView* views;

	public XrCompositionLayerProjection() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrViewLocateInfo
{
	public XrStructureType type = XrStructureType.ViewLocateInfo;
	public void* next;
	public int viewConfigurationType = XrConstants.ViewConfigurationTypePrimaryStereo;
	public long displayTime;
	public nint space;

	public XrViewLocateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrViewState
{
	public XrStructureType type = XrStructureType.ViewState;
	public void* next;
	public ulong viewStateFlags;

	public XrViewState() { }
}

/// <summary>
/// An eye: where it is, and the angles its frustum reaches to each side.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrView
{
	public XrStructureType type = XrStructureType.View;
	public void* next;
	public XrPosef pose;
	public XrFovf fov;

	public XrView() { }

	/// <summary>
	/// Looking straight ahead from the origin, 45 degrees to each side.
	/// </summary>
	public static XrView Untracked => new()
	{
		pose = XrPosef.Identity,
		fov = new XrFovf { angleLeft = -MathF.PI / 4, angleRight = MathF.PI / 4, angleUp = MathF.PI / 4, angleDown = -MathF.PI / 4 },
	};
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionSetCreateInfo
{
	public XrStructureType type = XrStructureType.ActionSetCreateInfo;
	public void* next;
	public fixed byte actionSetName[64];
	public fixed byte localizedActionSetName[128];
	public uint priority;

	public XrActionSetCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionCreateInfo
{
	public XrStructureType type = XrStructureType.ActionCreateInfo;
	public void* next;
	public fixed byte actionName[64];
	public XrActionType actionType;
	public uint countSubactionPaths;
	public ulong* subactionPaths;
	public fixed byte localizedActionName[128];

	public XrActionCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrActionSuggestedBinding
{
	public nint action;
	public ulong binding;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrInteractionProfileSuggestedBinding
{
	public XrStructureType type = XrStructureType.InteractionProfileSuggestedBinding;
	public void* next;
	public ulong interactionProfile;
	public uint countSuggestedBindings;
	public XrActionSuggestedBinding* suggestedBindings;

	public XrInteractionProfileSuggestedBinding() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSessionActionSetsAttachInfo
{
	public XrStructureType type = XrStructureType.SessionActionSetsAttachInfo;
	public void* next;
	public uint countActionSets;
	public nint* actionSets;

	public XrSessionActionSetsAttachInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrActiveActionSet
{
	public nint actionSet;
	public ulong subactionPath;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionsSyncInfo
{
	public XrStructureType type = XrStructureType.ActionsSyncInfo;
	public void* next;
	public uint countActiveActionSets;
	public XrActiveActionSet* activeActionSets;

	public XrActionsSyncInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateGetInfo
{
	public XrStructureType type = XrStructureType.ActionStateGetInfo;
	public void* next;
	public nint action;
	public ulong subactionPath;

	public XrActionStateGetInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateBoolean
{
	public XrStructureType type = XrStructureType.ActionStateBoolean;
	public void* next;
	public uint currentState;
	public uint changedSinceLastSync;
	public long lastChangeTime;
	public uint isActive;

	public XrActionStateBoolean() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateFloat
{
	public XrStructureType type = XrStructureType.ActionStateFloat;
	public void* next;
	public float currentState;
	public uint changedSinceLastSync;
	public long lastChangeTime;
	public uint isActive;

	public XrActionStateFloat() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateVector2f
{
	public XrStructureType type = XrStructureType.ActionStateVector2f;
	public void* next;
	public XrVector2f currentState;
	public uint changedSinceLastSync;
	public long lastChangeTime;
	public uint isActive;

	public XrActionStateVector2f() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStatePose
{
	public XrStructureType type = XrStructureType.ActionStatePose;
	public void* next;
	public uint isActive;

	public XrActionStatePose() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionSpaceCreateInfo
{
	public XrStructureType type = XrStructureType.ActionSpaceCreateInfo;
	public void* next;
	public nint action;
	public ulong subactionPath;
	public XrPosef poseInActionSpace = XrPosef.Identity;

	public XrActionSpaceCreateInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSpaceLocation
{
	public XrStructureType type = XrStructureType.SpaceLocation;
	public void* next;
	public ulong locationFlags;
	public XrPosef pose;

	public XrSpaceLocation() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHapticActionInfo
{
	public XrStructureType type = XrStructureType.HapticActionInfo;
	public void* next;
	public nint action;
	public ulong subactionPath;

	public XrHapticActionInfo() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHapticVibration
{
	public XrStructureType type = XrStructureType.HapticVibration;
	public void* next;
	public long duration;
	public float frequency;
	public float amplitude;

	public XrHapticVibration() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandTrackerCreateInfoEXT
{
	public XrStructureType type = XrStructureType.HandTrackerCreateInfoExt;
	public void* next;
	public int hand;
	public int handJointSet = XrConstants.HandJointSetDefault;

	public XrHandTrackerCreateInfoEXT() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandTrackingDataSourceInfoEXT
{
	public XrStructureType type = XrStructureType.HandTrackingDataSourceInfoExt;
	public void* next;
	public uint requestedDataSourceCount;
	public XrHandTrackingDataSource* requestedDataSources;

	public XrHandTrackingDataSourceInfoEXT() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandJointsLocateInfoEXT
{
	public XrStructureType type = XrStructureType.HandJointsLocateInfoExt;
	public void* next;
	public nint baseSpace;
	public long time;

	public XrHandJointsLocateInfoEXT() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandJointsMotionRangeInfoEXT
{
	public XrStructureType type = XrStructureType.HandJointsMotionRangeInfoExt;
	public void* next;
	public XrHandJointsMotionRange handJointsMotionRange;

	public XrHandJointsMotionRangeInfoEXT() { }
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrHandJointLocationEXT
{
	public ulong locationFlags;
	public XrPosef pose;
	public float radius;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandJointLocationsEXT
{
	public XrStructureType type = XrStructureType.HandJointLocationsExt;
	public void* next;
	public uint isActive;
	public uint jointCount;
	public XrHandJointLocationEXT* jointLocations;

	public XrHandJointLocationsEXT() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandTrackingDataSourceStateEXT
{
	public XrStructureType type = XrStructureType.HandTrackingDataSourceStateExt;
	public void* next;
	public uint isActive;
	public XrHandTrackingDataSource dataSource;

	public XrHandTrackingDataSourceStateEXT() { }
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrDebugUtilsMessengerCreateInfoEXT
{
	public XrStructureType type = XrStructureType.DebugUtilsMessengerCreateInfoExt;
	public void* next;
	public ulong messageSeverities;
	public ulong messageTypes;
	public delegate* unmanaged<ulong, ulong, XrDebugUtilsMessengerCallbackDataEXT*, void*, uint> userCallback;
	public void* userData;

	public XrDebugUtilsMessengerCreateInfoEXT() { }
}

// Up to the message: the rest is never read
[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrDebugUtilsMessengerCallbackDataEXT
{
	public XrStructureType type;
	public void* next;
	public byte* messageId;
	public byte* functionName;
	public byte* message;
}

/// <summary>
/// The OpenXR loader's functions. Those of extensions aren't exported: they're found with <see cref="xrGetInstanceProcAddr"/>.
/// </summary>
internal static unsafe class OpenXR
{
	public static readonly Logger XrLog = new( "OpenXR" );

	const string Loader = "openxr_loader";

	/// <summary>
	/// Log a call that failed. Returns whether it succeeded.
	/// </summary>
	public static bool Check( XrResult result, string failure )
	{
		if ( result >= 0 )
			return true;

		XrLog.Warning( $"{failure} [{result}]" );
		return false;
	}

	/// <summary>
	/// Write <paramref name="text"/> into a struct's fixed char array, which the struct made zeroed.
	/// </summary>
	public static void Write( byte* destination, int capacity, string text )
	{
		Encoding.UTF8.GetBytes( text, new Span<byte>( destination, capacity - 1 ) );
	}

	public static ulong MakeVersion( ulong major, ulong minor, ulong patch ) => (major << 48) | (minor << 32) | patch;

	[DllImport( Loader )] public static extern XrResult xrCreateInstance( XrInstanceCreateInfo* createInfo, nint* instance );
	[DllImport( Loader )] public static extern XrResult xrDestroyInstance( nint instance );
	[DllImport( Loader )] public static extern XrResult xrGetInstanceProcAddr( nint instance, [MarshalAs( UnmanagedType.LPStr )] string name, nint* function );
	[DllImport( Loader )] public static extern XrResult xrEnumerateInstanceExtensionProperties( byte* layerName, uint capacity, uint* count, XrExtensionProperties* properties );
	[DllImport( Loader )] public static extern XrResult xrGetSystem( nint instance, XrSystemGetInfo* getInfo, ulong* systemId );
	[DllImport( Loader )] public static extern XrResult xrStringToPath( nint instance, [MarshalAs( UnmanagedType.LPStr )] string pathString, ulong* path );
	[DllImport( Loader )] public static extern XrResult xrPollEvent( nint instance, XrEventDataBuffer* eventData );
	[DllImport( Loader )] public static extern XrResult xrEnumerateViewConfigurationViews( nint instance, ulong systemId, int viewConfigurationType, uint capacity, uint* count, XrViewConfigurationView* views );

	[DllImport( Loader )] public static extern XrResult xrCreateSession( nint instance, XrSessionCreateInfo* createInfo, nint* session );
	[DllImport( Loader )] public static extern XrResult xrDestroySession( nint session );
	[DllImport( Loader )] public static extern XrResult xrBeginSession( nint session, XrSessionBeginInfo* beginInfo );
	[DllImport( Loader )] public static extern XrResult xrEndSession( nint session );
	[DllImport( Loader )] public static extern XrResult xrCreateReferenceSpace( nint session, XrReferenceSpaceCreateInfo* createInfo, nint* space );
	[DllImport( Loader )] public static extern XrResult xrLocateSpace( nint space, nint baseSpace, long time, XrSpaceLocation* location );

	[DllImport( Loader )] public static extern XrResult xrEnumerateSwapchainFormats( nint session, uint capacity, uint* count, long* formats );
	[DllImport( Loader )] public static extern XrResult xrCreateSwapchain( nint session, XrSwapchainCreateInfo* createInfo, nint* swapchain );
	[DllImport( Loader )] public static extern XrResult xrEnumerateSwapchainImages( nint swapchain, uint capacity, uint* count, XrSwapchainImageVulkanKHR* images );
	[DllImport( Loader )] public static extern XrResult xrAcquireSwapchainImage( nint swapchain, XrSwapchainImageAcquireInfo* acquireInfo, uint* index );
	[DllImport( Loader )] public static extern XrResult xrWaitSwapchainImage( nint swapchain, XrSwapchainImageWaitInfo* waitInfo );
	[DllImport( Loader )] public static extern XrResult xrReleaseSwapchainImage( nint swapchain, XrSwapchainImageReleaseInfo* releaseInfo );

	[DllImport( Loader )] public static extern XrResult xrWaitFrame( nint session, XrFrameWaitInfo* waitInfo, XrFrameState* frameState );
	[DllImport( Loader )] public static extern XrResult xrBeginFrame( nint session, XrFrameBeginInfo* beginInfo );
	[DllImport( Loader )] public static extern XrResult xrEndFrame( nint session, XrFrameEndInfo* endInfo );
	[DllImport( Loader )] public static extern XrResult xrLocateViews( nint session, XrViewLocateInfo* locateInfo, XrViewState* viewState, uint capacity, uint* count, XrView* views );

	[DllImport( Loader )] public static extern XrResult xrCreateActionSet( nint instance, XrActionSetCreateInfo* createInfo, nint* actionSet );
	[DllImport( Loader )] public static extern XrResult xrCreateAction( nint actionSet, XrActionCreateInfo* createInfo, nint* action );
	[DllImport( Loader )] public static extern XrResult xrSuggestInteractionProfileBindings( nint instance, XrInteractionProfileSuggestedBinding* suggestedBindings );
	[DllImport( Loader )] public static extern XrResult xrAttachSessionActionSets( nint session, XrSessionActionSetsAttachInfo* attachInfo );
	[DllImport( Loader )] public static extern XrResult xrCreateActionSpace( nint session, XrActionSpaceCreateInfo* createInfo, nint* space );
	[DllImport( Loader )] public static extern XrResult xrSyncActions( nint session, XrActionsSyncInfo* syncInfo );
	[DllImport( Loader )] public static extern XrResult xrGetActionStateBoolean( nint session, XrActionStateGetInfo* getInfo, XrActionStateBoolean* state );
	[DllImport( Loader )] public static extern XrResult xrGetActionStateFloat( nint session, XrActionStateGetInfo* getInfo, XrActionStateFloat* state );
	[DllImport( Loader )] public static extern XrResult xrGetActionStateVector2f( nint session, XrActionStateGetInfo* getInfo, XrActionStateVector2f* state );
	[DllImport( Loader )] public static extern XrResult xrGetActionStatePose( nint session, XrActionStateGetInfo* getInfo, XrActionStatePose* state );
	[DllImport( Loader )] public static extern XrResult xrApplyHapticFeedback( nint session, XrHapticActionInfo* hapticActionInfo, XrHapticVibration* hapticFeedback );
}
