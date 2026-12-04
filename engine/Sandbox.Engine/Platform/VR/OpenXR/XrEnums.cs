namespace Sandbox.VR.OpenXR;

// Enums and constants from openxr.h (OpenXR 1.1), only what the engine uses.

internal enum XrResult
{
	Success = 0,
	TimeoutExpired = 1,
	SessionLossPending = 3,
	EventUnavailable = 4,
	SpaceBoundsUnavailable = 7,
	SessionNotFocused = 8,
	FrameDiscarded = 9,
	ErrorValidationFailure = -1,
	ErrorRuntimeFailure = -2,
	ErrorOutOfMemory = -3,
	ErrorApiVersionUnsupported = -4,
	ErrorInitializationFailed = -6,
	ErrorFunctionUnsupported = -7,
	ErrorFeatureUnsupported = -8,
	ErrorExtensionNotPresent = -9,
	ErrorLimitReached = -10,
	ErrorSizeInsufficient = -11,
	ErrorHandleInvalid = -12,
	ErrorInstanceLost = -13,
	ErrorSessionRunning = -14,
	ErrorSessionNotRunning = -16,
	ErrorSessionLost = -17,
	ErrorSystemInvalid = -18,
	ErrorPathInvalid = -19,
	ErrorPathCountExceeded = -20,
	ErrorPathFormatInvalid = -21,
	ErrorPathUnsupported = -22,
	ErrorLayerInvalid = -23,
	ErrorLayerLimitExceeded = -24,
	ErrorSwapchainRectInvalid = -25,
	ErrorSwapchainFormatUnsupported = -26,
	ErrorActionTypeMismatch = -27,
	ErrorSessionNotReady = -28,
	ErrorSessionNotStopping = -29,
	ErrorTimeInvalid = -30,
	ErrorReferenceSpaceUnsupported = -31,
	ErrorFileAccessError = -32,
	ErrorFileContentsInvalid = -33,
	ErrorFormFactorUnsupported = -34,
	ErrorFormFactorUnavailable = -35,
	ErrorApiLayerNotPresent = -36,
	ErrorCallOrderInvalid = -37,
	ErrorGraphicsDeviceInvalid = -38,
	ErrorPoseInvalid = -39,
	ErrorIndexOutOfRange = -40,
	ErrorViewConfigurationTypeUnsupported = -41,
	ErrorEnvironmentBlendModeUnsupported = -42,
	ErrorNameDuplicated = -44,
	ErrorNameInvalid = -45,
	ErrorActionsetNotAttached = -46,
	ErrorActionsetsAlreadyAttached = -47,
	ErrorLocalizedNameDuplicated = -48,
	ErrorLocalizedNameInvalid = -49,
	ErrorGraphicsRequirementsCallMissing = -50,
	ErrorRuntimeUnavailable = -51,
}

internal enum XrStructureType
{
	ExtensionProperties = 2,
	InstanceCreateInfo = 3,
	SystemGetInfo = 4,
	SystemProperties = 5,
	ViewLocateInfo = 6,
	View = 7,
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
	InstanceProperties = 32,
	FrameWaitInfo = 33,
	CompositionLayerProjection = 35,
	ReferenceSpaceCreateInfo = 37,
	ActionSpaceCreateInfo = 38,
	EventDataReferenceSpaceChangePending = 40,
	ViewConfigurationView = 41,
	SpaceLocation = 42,
	SpaceVelocity = 43,
	FrameState = 44,
	FrameBeginInfo = 46,
	CompositionLayerProjectionView = 48,
	EventDataEventsLost = 49,
	InteractionProfileSuggestedBinding = 51,
	EventDataInteractionProfileChanged = 52,
	InteractionProfileState = 53,
	SwapchainImageAcquireInfo = 55,
	SwapchainImageWaitInfo = 56,
	SwapchainImageReleaseInfo = 57,
	ActionStateGetInfo = 58,
	HapticActionInfo = 59,
	SessionActionSetsAttachInfo = 60,
	ActionsSyncInfo = 61,
	DebugUtilsMessengerCallbackDataEXT = 1000019001,
	DebugUtilsMessengerCreateInfoEXT = 1000019002,
	GraphicsBindingVulkanKHR = 1000025000,
	SwapchainImageVulkanKHR = 1000025001,
	GraphicsRequirementsVulkanKHR = 1000025002,
	SystemHandTrackingPropertiesEXT = 1000051000,
	HandTrackerCreateInfoEXT = 1000051001,
	HandJointsLocateInfoEXT = 1000051002,
	HandJointLocationsEXT = 1000051003,
	HandJointsMotionRangeInfoEXT = 1000080000,
	CompositionLayerDepthInfoKHR = 1000010000,
	EventDataDisplayRefreshRateChangedFB = 1000101000,
}

internal enum XrFormFactor
{
	HeadMountedDisplay = 1,
}

internal enum XrViewConfigurationType
{
	PrimaryStereo = 2,
}

internal enum XrEnvironmentBlendMode
{
	Opaque = 1,
}

internal enum XrReferenceSpaceType
{
	View = 1,
	Local = 2,
	Stage = 3,
	LocalFloor = 1000426000,
}

internal enum XrActionType
{
	BooleanInput = 1,
	FloatInput = 2,
	Vector2fInput = 3,
	PoseInput = 4,
	VibrationOutput = 100,
}

/// <summary>
/// <c>XrSessionState</c>. Kept under the name fpxr gave it, since <c>vr_info</c> prints it.
/// </summary>
internal enum SessionState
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

internal enum XrHandEXT
{
	Left = 1,
	Right = 2,
}

internal enum XrHandJointsMotionRangeEXT
{
	Unobstructed = 1,
	ConformingToController = 2,
}

internal static class XrConst
{
	public const int MaxExtensionNameSize = 128;
	public const int MaxSystemNameSize = 256;
	public const int MaxApplicationNameSize = 128;
	public const int MaxEngineNameSize = 128;
	public const int MaxRuntimeNameSize = 128;
	public const int MaxActionSetNameSize = 64;
	public const int MaxLocalizedActionSetNameSize = 128;
	public const int MaxActionNameSize = 64;
	public const int MaxLocalizedActionNameSize = 128;
	public const int HandJointCount = 26;

	public const ulong NullPath = 0;
	public const long InfiniteDuration = 0x7fffffffffffffff;
	public const long MinHapticDuration = -1;
	public const float FrequencyUnspecified = 0;

	public const ulong SpaceLocationOrientationValid = 0x1;
	public const ulong SpaceLocationPositionValid = 0x2;
	public const ulong SpaceVelocityLinearValid = 0x1;
	public const ulong SpaceVelocityAngularValid = 0x2;
	public const ulong ViewStateOrientationValid = 0x1;
	public const ulong ViewStatePositionValid = 0x2;

	public const ulong SwapchainUsageColorAttachment = 0x1;
	public const ulong SwapchainUsageDepthStencilAttachment = 0x2;
	public const ulong SwapchainUsageTransferDst = 0x10;
	public const ulong SwapchainUsageSampled = 0x20;

	public const ulong DebugSeverityVerbose = 0x1;
	public const ulong DebugSeverityInfo = 0x10;
	public const ulong DebugSeverityWarning = 0x100;
	public const ulong DebugSeverityError = 0x1000;
	public const ulong DebugTypeAll = 0xF;

	/// <summary><c>XR_MAKE_VERSION</c>.</summary>
	public static ulong MakeVersion( ulong major, ulong minor, ulong patch ) => (major << 48) | (minor << 32) | patch;
}
