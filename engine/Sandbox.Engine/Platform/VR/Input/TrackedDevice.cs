using Facepunch.XR;

namespace Sandbox.VR;

/// <summary>
/// A tracked controller, held in one hand
/// </summary>
internal record TrackedDevice
{
	/// <summary>
	/// This device's grip pose transform in absolute space (centered on palm/grip)
	/// </summary>
	public Transform Transform = Transform.Zero;

	/// <summary>
	/// This device's aim pose transform in absolute space (pointing forward)
	/// </summary>
	public Transform AimTransform = Transform.Zero;

	/// <summary>
	/// Where is this device (left hand, right hand, left ankle, chest, etc.)?
	/// </summary>
	public TrackedDeviceRole DeviceRole;

	/// <summary>
	/// What type of device is this (HMD, controller, tracker, etc.)?
	/// </summary>
	public TrackedDeviceType DeviceType = TrackedDeviceType.Controller;

	/// <summary>
	/// The hand holding this device
	/// </summary>
	internal InputSource Hand;

	/// <summary>
	/// Is this tracked device currently tracked? Its transforms hold still while it isn't
	/// </summary>
	internal bool IsActive;

	public TrackedDevice( InputSource hand )
	{
		Hand = hand;
		DeviceRole = hand == InputSource.LeftHand ? TrackedDeviceRole.LeftHand : TrackedDeviceRole.RightHand;
	}

	/// <summary>
	/// Update this tracked device's transforms
	/// </summary>
	public void Update()
	{
		var grip = VRSystem.LocatePose( Hand, VRActions.GripPose );
		IsActive = grip.HasValue;
		Transform = grip ?? Transform;
		AimTransform = VRSystem.LocatePose( Hand, VRActions.AimPose ) ?? AimTransform;
	}
}
