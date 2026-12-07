using Facepunch.XR;

namespace Sandbox.VR;

/// <summary>
/// The controller actions, as named in core/cfg/fpxr/actions.json.
/// </summary>
internal static class VRActions
{
	public const string Trigger = "/actions/default/in/trigger";
	public const string Grip = "/actions/default/in/grip";
	public const string Joystick = "/actions/default/in/joystick";
	public const string JoystickPress = "/actions/default/in/joystick_button";
	public const string ButtonA = "/actions/default/in/button_a";
	public const string ButtonB = "/actions/default/in/button_b";
	public const string GripPose = "/actions/default/in/hand_pose";
	public const string AimPose = "/actions/default/in/aim_pose";
}

/// <summary>
/// Reading the controllers. Everything reads as inactive while there's no session.
/// </summary>
internal static partial class VRSystem
{
	internal static (float Value, bool Active) GetFloat( InputSource hand, string action )
	{
		if ( input.IsNull || input.GetFloatActionState( action, hand, out var state ) != XRResult.Success )
			return default;

		return (state.value, state.isActive);
	}

	internal static (bool Value, bool Active) GetBool( InputSource hand, string action )
	{
		if ( input.IsNull || input.GetBooleanActionState( action, hand, out var state ) != XRResult.Success )
			return default;

		return (state.state != 0, state.isActive);
	}

	internal static (Vector2 Value, bool Active) GetVector2( InputSource hand, string action )
	{
		if ( input.IsNull || input.GetVector2ActionState( action, hand, out var state ) != XRResult.Success )
			return default;

		return (new Vector2( state.x, state.y ), state.isActive);
	}

	/// <summary>
	/// Where a hand's grip or aim pose is, or null while it isn't tracked.
	/// </summary>
	internal static Transform? LocatePose( InputSource hand, string pose )
	{
		if ( input.IsNull || input.GetPoseActionState( pose, hand, out var state ) != XRResult.Success )
			return null;

		return state.isActive ? state.pose.GetTransform() : null;
	}

	internal static void Vibrate( InputSource hand, float duration, float frequency, float amplitude )
	{
		if ( input.IsValid )
			Check( input.TriggerHapticVibration( duration, frequency, amplitude, hand ) );
	}

	/// <summary>
	/// Fill <paramref name="joints"/> with a hand's joints, either as the hand really is or wrapped around the controller.
	/// Leaves them unchanged if the hand can't be found. <paramref name="tracked"/> is true when the joints come from the
	/// hand itself rather than being made up from a controller.
	/// </summary>
	internal static void LocateHandJoints( InputSource hand, MotionRange range, Transform[] joints, out bool tracked )
	{
		tracked = false;

		if ( input.IsNull || input.GetHandPoseState( hand, range, out var state ) != XRResult.Success )
			return;

		if ( state.handPoseLevel == HandPoseLevel.Unknown )
			return;

		tracked = state.handPoseLevel == HandPoseLevel.FullyTracked;

		for ( int i = 0; i < joints.Length; i++ )
			joints[i] = state.joints[i].GetTransform();
	}

	/// <summary>
	/// For each finger: the tip-to-palm distance in metres when open and when curled, and its tip joint.
	/// </summary>
	static readonly (float Open, float Curled, VRHandJoint Tip)[] FingerCurls =
	[
		(0.10922f, 0.1016f, VRHandJoint.ThumbTip),
		(0.14478f, 0.0508f, VRHandJoint.IndexTip),
		(0.14478f, 0.0508f, VRHandJoint.MiddleTip),
		(0.14478f, 0.0508f, VRHandJoint.RingTip),
		(0.11303f, 0.0889f, VRHandJoint.LittleTip),
	];

	/// <summary>
	/// How curled a finger is, from 0 (open) to 1 (curled).
	/// </summary>
	internal static float GetFingerCurl( Transform[] joints, FingerValue finger )
	{
		var (open, curled, tip) = FingerCurls[(int)finger];
		var palm = joints[(int)VRHandJoint.Palm].Position;
		var distance = joints[(int)tip].Position.Distance( palm ).InchToMeter();

		return (distance - open) / (curled - open);
	}
}
