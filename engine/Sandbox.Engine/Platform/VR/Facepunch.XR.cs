using Sandbox;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Facepunch.XR;

// The types fpxr's API passes across, declared in fpxr.def. Their layouts must match src/fpxr/include/fpxr/fpxr.h exactly.

internal static class Constants
{
	public const int MaxAppNameSize = 128;
	public const int MaxPathSize = 512;
	public const int HandJointCount = 26;
}

internal enum XRResult
{
	InvalidViewIndex = -7,
	PathNotFound = -6,
	FrameNotStarted = -4,
	ActionSetNotFound = -2,
	ErrorOpenXR = -1,
	Error = 0,
	Success = 1,
	NoEventsPending = 2,
	NoSessionRunning = 3,
	NoFrameStarted = 4,
}

internal enum DebugCallbackType
{
	Undefined = 0,
	Verbose = 1,
	Info = 2,
	Warning = 3,
	Error = 4,
}

internal enum InputSource
{
	Unknown = 0,
	Head = 1,
	LeftHand = 2,
	RightHand = 3,
}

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

internal enum EventType
{
	Unknown = 0,
	EventsLost = 1,
	InstanceLossPending = 2,
	InteractionProfileChanged = 3,
	ReferenceSpaceChangePending = 4,
	SessionStateChanged = 5,
}

internal enum HandPoseLevel
{
	Unknown = 0,
	Controller = 1,
	FullyTracked = 2,
}

[StructLayout( LayoutKind.Sequential )]
internal unsafe struct InstanceInfo
{
	public fixed byte appName[Constants.MaxAppNameSize];
	public bool useDebugMessenger;
	public fixed byte actionManifestPath[Constants.MaxPathSize];
}

[StructLayout( LayoutKind.Sequential )]
internal struct VulkanInfo
{
	public IntPtr vkInstance;
	public IntPtr vkPhysicalDevice;
	public IntPtr vkDevice;
	public uint vkQueueIndex;
	public uint vkQueueFamilyIndex;
}

[StructLayout( LayoutKind.Sequential )]
internal struct Event
{
	public EventType type;

	/// <summary>
	/// The new state, for <see cref="EventType.SessionStateChanged"/>.
	/// </summary>
	public SessionState state;
}

/// <summary>
/// A position and orientation in OpenXR's space: metres, right-handed, Y up, -Z forward.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal struct TrackedDevicePose
{
	public float posx;
	public float posy;
	public float posz;

	public float rotx;
	public float roty;
	public float rotz;
	public float rotw;

	/// <summary>
	/// This pose in engine space: inches, right-handed, Z up, X forward, Y left.
	/// </summary>
	public readonly Transform GetTransform()
	{
		var position = new Vector3( -posz, -posx, posy ) * 1f.MeterToInch();
		var rotation = new Rotation( -rotz, -rotx, roty, rotw );

		return new Transform( position, rotation, 1.0f );
	}
}

[StructLayout( LayoutKind.Sequential )]
internal struct ViewInfo
{
	// Radians
	public float fovUp;
	public float fovDown;
	public float fovLeft;
	public float fovRight;

	public TrackedDevicePose pose;

	/// <summary>
	/// Looking straight ahead from the origin, 45 degrees to each side.
	/// </summary>
	public static ViewInfo Zero => new()
	{
		fovUp = MathF.PI / 4,
		fovDown = -MathF.PI / 4,
		fovLeft = -MathF.PI / 4,
		fovRight = MathF.PI / 4,
		pose = new TrackedDevicePose { rotw = 1 },
	};
}

[StructLayout( LayoutKind.Sequential )]
internal struct InputBooleanActionState
{
	public bool isActive;
	public uint state;
	public bool changedThisFrame;
}

[StructLayout( LayoutKind.Sequential )]
internal struct InputFloatActionState
{
	public bool isActive;
	public float value;
	public bool changedThisFrame;
}

[StructLayout( LayoutKind.Sequential )]
internal struct InputVector2ActionState
{
	public bool isActive;
	public float x;
	public float y;
	public bool changedThisFrame;
}

[StructLayout( LayoutKind.Sequential )]
internal struct InputPoseActionState
{
	public bool isActive;
	public TrackedDevicePose pose;
}

[InlineArray( Constants.HandJointCount )]
internal struct HandPoseJoints
{
	TrackedDevicePose _joint;
}

[StructLayout( LayoutKind.Sequential )]
internal struct InputPoseHandState
{
	public HandPoseLevel handPoseLevel;
	public HandPoseJoints joints;
}
