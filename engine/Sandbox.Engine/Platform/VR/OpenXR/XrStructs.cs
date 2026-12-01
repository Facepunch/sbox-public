using System.Runtime.InteropServices;

namespace Sandbox.VR.OpenXR;

// Structs from openxr.h and openxr_platform.h, in declaration order. Sequential layout gives the C layout on the 64-bit
// targets this runs on. Handles and atoms are ulong, Vulkan dispatchable handles nint, XrBool32 uint, flags ulong.

#pragma warning disable CS0649 // Fields are written by the runtime

[StructLayout( LayoutKind.Sequential )]
internal struct XrVector2f
{
	public float x, y;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrVector3f
{
	public float x, y, z;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrQuaternionf
{
	public float x, y, z, w;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrPosef
{
	public XrQuaternionf orientation;
	public XrVector3f position;

	public static XrPosef Identity => new() { orientation = new XrQuaternionf { w = 1 } };
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrFovf
{
	public float angleLeft, angleRight, angleUp, angleDown;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrOffset2Di
{
	public int x, y;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrExtent2Di
{
	public int width, height;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrRect2Di
{
	public XrOffset2Di offset;
	public XrExtent2Di extent;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrApplicationInfo
{
	public fixed byte applicationName[XrConst.MaxApplicationNameSize];
	public uint applicationVersion;
	public fixed byte engineName[XrConst.MaxEngineNameSize];
	public uint engineVersion;
	public ulong apiVersion;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrInstanceCreateInfo
{
	public XrStructureType type;
	public void* next;
	public ulong createFlags;
	public XrApplicationInfo applicationInfo;
	public uint enabledApiLayerCount;
	public byte** enabledApiLayerNames;
	public uint enabledExtensionCount;
	public byte** enabledExtensionNames;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrExtensionProperties
{
	public XrStructureType type;
	public void* next;
	public fixed byte extensionName[XrConst.MaxExtensionNameSize];
	public uint extensionVersion;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrInstanceProperties
{
	public XrStructureType type;
	public void* next;
	public ulong runtimeVersion;
	public fixed byte runtimeName[XrConst.MaxRuntimeNameSize];
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSystemGetInfo
{
	public XrStructureType type;
	public void* next;
	public XrFormFactor formFactor;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrSystemGraphicsProperties
{
	public uint maxSwapchainImageHeight;
	public uint maxSwapchainImageWidth;
	public uint maxLayerCount;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrSystemTrackingProperties
{
	public uint orientationTracking;
	public uint positionTracking;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSystemProperties
{
	public XrStructureType type;
	public void* next;
	public ulong systemId;
	public uint vendorId;
	public fixed byte systemName[XrConst.MaxSystemNameSize];
	public XrSystemGraphicsProperties graphicsProperties;
	public XrSystemTrackingProperties trackingProperties;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSystemHandTrackingPropertiesEXT
{
	public XrStructureType type;
	public void* next;
	public uint supportsHandTracking;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrEventDataBuffer
{
	public XrStructureType type;
	public void* next;
	public fixed byte varying[4000];
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrEventDataSessionStateChanged
{
	public XrStructureType type;
	public void* next;
	public ulong session;
	public SessionState state;
	public long time;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrEventDataReferenceSpaceChangePending
{
	public XrStructureType type;
	public void* next;
	public ulong session;
	public XrReferenceSpaceType referenceSpaceType;
	public long changeTime;
	public uint poseValid;
	public XrPosef poseInPreviousSpace;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrEventDataDisplayRefreshRateChangedFB
{
	public XrStructureType type;
	public void* next;
	public float fromDisplayRefreshRate;
	public float toDisplayRefreshRate;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrViewConfigurationView
{
	public XrStructureType type;
	public void* next;
	public uint recommendedImageRectWidth;
	public uint maxImageRectWidth;
	public uint recommendedImageRectHeight;
	public uint maxImageRectHeight;
	public uint recommendedSwapchainSampleCount;
	public uint maxSwapchainSampleCount;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrGraphicsRequirementsVulkanKHR
{
	public XrStructureType type;
	public void* next;
	public ulong minApiVersionSupported;
	public ulong maxApiVersionSupported;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrGraphicsBindingVulkanKHR
{
	public XrStructureType type;
	public void* next;
	public nint instance;
	public nint physicalDevice;
	public nint device;
	public uint queueFamilyIndex;
	public uint queueIndex;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSessionCreateInfo
{
	public XrStructureType type;
	public void* next;
	public ulong createFlags;
	public ulong systemId;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSessionBeginInfo
{
	public XrStructureType type;
	public void* next;
	public XrViewConfigurationType primaryViewConfigurationType;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrReferenceSpaceCreateInfo
{
	public XrStructureType type;
	public void* next;
	public XrReferenceSpaceType referenceSpaceType;
	public XrPosef poseInReferenceSpace;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSpaceLocation
{
	public XrStructureType type;
	public void* next;
	public ulong locationFlags;
	public XrPosef pose;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSpaceVelocity
{
	public XrStructureType type;
	public void* next;
	public ulong velocityFlags;
	public XrVector3f linearVelocity;
	public XrVector3f angularVelocity;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainCreateInfo
{
	public XrStructureType type;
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
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageVulkanKHR
{
	public XrStructureType type;
	public void* next;
	public ulong image;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageAcquireInfo
{
	public XrStructureType type;
	public void* next;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageWaitInfo
{
	public XrStructureType type;
	public void* next;
	public long timeout;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSwapchainImageReleaseInfo
{
	public XrStructureType type;
	public void* next;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameWaitInfo
{
	public XrStructureType type;
	public void* next;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameState
{
	public XrStructureType type;
	public void* next;
	public long predictedDisplayTime;
	public long predictedDisplayPeriod;
	public uint shouldRender;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameBeginInfo
{
	public XrStructureType type;
	public void* next;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrFrameEndInfo
{
	public XrStructureType type;
	public void* next;
	public long displayTime;
	public XrEnvironmentBlendMode environmentBlendMode;
	public uint layerCount;
	public void** layers;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrViewLocateInfo
{
	public XrStructureType type;
	public void* next;
	public XrViewConfigurationType viewConfigurationType;
	public long displayTime;
	public ulong space;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrViewState
{
	public XrStructureType type;
	public void* next;
	public ulong viewStateFlags;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrView
{
	public XrStructureType type;
	public void* next;
	public XrPosef pose;
	public XrFovf fov;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrSwapchainSubImage
{
	public ulong swapchain;
	public XrRect2Di imageRect;
	public uint imageArrayIndex;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrCompositionLayerProjectionView
{
	public XrStructureType type;
	public void* next;
	public XrPosef pose;
	public XrFovf fov;
	public XrSwapchainSubImage subImage;
}

/// <summary>An eye's depth, chained to its projection view (<c>XR_KHR_composition_layer_depth</c>).</summary>
[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrCompositionLayerDepthInfoKHR
{
	public XrStructureType type;
	public void* next;
	public XrSwapchainSubImage subImage;
	public float minDepth;
	public float maxDepth;
	public float nearZ;
	public float farZ;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrCompositionLayerProjection
{
	public XrStructureType type;
	public void* next;
	public ulong layerFlags;
	public ulong space;
	public uint viewCount;
	public XrCompositionLayerProjectionView* views;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionSetCreateInfo
{
	public XrStructureType type;
	public void* next;
	public fixed byte actionSetName[XrConst.MaxActionSetNameSize];
	public fixed byte localizedActionSetName[XrConst.MaxLocalizedActionSetNameSize];
	public uint priority;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionCreateInfo
{
	public XrStructureType type;
	public void* next;
	public fixed byte actionName[XrConst.MaxActionNameSize];
	public XrActionType actionType;
	public uint countSubactionPaths;
	public ulong* subactionPaths;
	public fixed byte localizedActionName[XrConst.MaxLocalizedActionNameSize];
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrActionSuggestedBinding
{
	public ulong action;
	public ulong binding;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrInteractionProfileSuggestedBinding
{
	public XrStructureType type;
	public void* next;
	public ulong interactionProfile;
	public uint countSuggestedBindings;
	public XrActionSuggestedBinding* suggestedBindings;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrSessionActionSetsAttachInfo
{
	public XrStructureType type;
	public void* next;
	public uint countActionSets;
	public ulong* actionSets;
}

[StructLayout( LayoutKind.Sequential )]
internal struct XrActiveActionSet
{
	public ulong actionSet;
	public ulong subactionPath;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionsSyncInfo
{
	public XrStructureType type;
	public void* next;
	public uint countActiveActionSets;
	public XrActiveActionSet* activeActionSets;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateGetInfo
{
	public XrStructureType type;
	public void* next;
	public ulong action;
	public ulong subactionPath;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateBoolean
{
	public XrStructureType type;
	public void* next;
	public uint currentState;
	public uint changedSinceLastSync;
	public long lastChangeTime;
	public uint isActive;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateFloat
{
	public XrStructureType type;
	public void* next;
	public float currentState;
	public uint changedSinceLastSync;
	public long lastChangeTime;
	public uint isActive;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStateVector2f
{
	public XrStructureType type;
	public void* next;
	public XrVector2f currentState;
	public uint changedSinceLastSync;
	public long lastChangeTime;
	public uint isActive;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionStatePose
{
	public XrStructureType type;
	public void* next;
	public uint isActive;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrActionSpaceCreateInfo
{
	public XrStructureType type;
	public void* next;
	public ulong action;
	public ulong subactionPath;
	public XrPosef poseInActionSpace;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHapticActionInfo
{
	public XrStructureType type;
	public void* next;
	public ulong action;
	public ulong subactionPath;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHapticVibration
{
	public XrStructureType type;
	public void* next;
	public long duration;
	public float frequency;
	public float amplitude;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrInteractionProfileState
{
	public XrStructureType type;
	public void* next;
	public ulong interactionProfile;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrDebugUtilsMessengerCallbackDataEXT
{
	public XrStructureType type;
	public void* next;
	public byte* messageId;
	public byte* functionName;
	public byte* message;
	public uint objectCount;
	public void* objects;
	public uint sessionLabelCount;
	public void* sessionLabels;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrDebugUtilsMessengerCreateInfoEXT
{
	public XrStructureType type;
	public void* next;
	public ulong messageSeverities;
	public ulong messageTypes;
	public delegate* unmanaged< ulong, ulong, XrDebugUtilsMessengerCallbackDataEXT*, void*, uint > userCallback;
	public void* userData;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandTrackerCreateInfoEXT
{
	public XrStructureType type;
	public void* next;
	public XrHandEXT hand;
	public int handJointSet;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandJointsMotionRangeInfoEXT
{
	public XrStructureType type;
	public void* next;
	public XrHandJointsMotionRangeEXT handJointsMotionRange;
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct XrHandJointsLocateInfoEXT
{
	public XrStructureType type;
	public void* next;
	public ulong baseSpace;
	public long time;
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
	public XrStructureType type;
	public void* next;
	public uint isActive;
	public uint jointCount;
	public XrHandJointLocationEXT* jointLocations;
}
