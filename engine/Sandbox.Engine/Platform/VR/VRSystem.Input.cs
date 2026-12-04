using Facepunch.XR;
using Sandbox.VR.OpenXR;

namespace Sandbox.VR;

internal static partial class VRSystem
{
	// The manifest's action names (core/cfg/fpxr), which fpxr read as /actions/default/in/<name>
	private static readonly string[] BooleanActionStrings =
	{
		"joystick_button",
		"button_a",
		"button_b"
	};

	public enum BooleanAction
	{
		JoystickPress,
		ButtonA,
		ButtonB
	};

	private static readonly string[] FloatActionStrings =
	{
		"grip",
		"trigger",
	};

	public enum FloatAction
	{
		Grip,
		Trigger
	};

	private static readonly string[] Vector2ActionStrings =
	{
		"joystick",
	};

	public enum Vector2Action
	{
		Joystick
	};

	private static readonly string[] PoseActionStrings =
	{
		"hand_pose",
		"aim_pose",
	};

	public enum PoseAction
	{
		/// <summary>
		/// The grip pose - centered on the palm/grip of the controller
		/// </summary>
		GripPose,

		/// <summary>
		/// The aim pose - pointing forward, suitable for aiming/pointing
		/// </summary>
		AimPose
	};

	private const string HapticActionString = "vibration";

	public enum HapticAction
	{
		LeftHandHaptics,
		RightHandHaptics
	};

	internal enum TrackedControllerType
	{
		Unknown,
		HTCVive,
		HTCViveFocus3,
		HTCViveCosmos,
		MetaTouch,
		ValveKnuckles,
		WindowsMixedReality,
		HPReverbG2,
		Generic
	}

	private static readonly Dictionary<string, TrackedControllerType> ControllerStringToTypeMap = new()
	{
		{ "unknown", TrackedControllerType.Unknown },
		{ "vive_controller", TrackedControllerType.HTCVive },
		{ "vive_focus3_controller", TrackedControllerType.HTCViveFocus3 },
		{ "vive_cosmos_controller", TrackedControllerType.HTCViveCosmos },
		{ "oculus_touch", TrackedControllerType.MetaTouch },
		{ "touch_controller", TrackedControllerType.MetaTouch },
		{ "knuckles", TrackedControllerType.ValveKnuckles },
		{ "index_controller", TrackedControllerType.ValveKnuckles },
		{ "holographic_controller", TrackedControllerType.WindowsMixedReality },
		{ "motion_controller", TrackedControllerType.WindowsMixedReality },
		{ "hpmotioncontroller", TrackedControllerType.HPReverbG2 },
		{ "reverb_g2_controller", TrackedControllerType.HPReverbG2 },
		{ "generic_tracked", TrackedControllerType.Generic },
	};

	internal static TrackedControllerType ControllerTypeFromString( string str )
	{
		if ( str == null )
			return TrackedControllerType.Unknown;

		// An interaction profile path: /interaction_profiles/<vendor>/<controller>
		var name = str[(str.LastIndexOf( '/' ) + 1)..];

		if ( ControllerStringToTypeMap.TryGetValue( name, out var type ) )
			return type;

		return TrackedControllerType.Unknown;
	}

	/// <summary>The controller each hand holds, left then right, from the runtime's current interaction profiles.</summary>
	internal static TrackedControllerType[] ControllerTypes { get; } = new TrackedControllerType[2];

	internal enum HMDType
	{
		Unknown,
		HTC,
		Valve,
		Oculus,
		Pico,
		HP,
		WindowsMixedReality,
		Bigscreen,
		Pimax,
	}

	private static readonly Dictionary<string, HMDType> HMDStringToTypeMap = new()
	{
		{ "unknown", HMDType.Unknown },
		{ "HTC", HMDType.HTC },
		{ "Valve", HMDType.Valve },
		{ "Oculus", HMDType.Oculus },
		{ "Meta", HMDType.Oculus },
		{ "Pico", HMDType.Pico },
		{ "HP", HMDType.HP },
		{ "WindowsMR", HMDType.WindowsMixedReality },
		{ "Bigscreen", HMDType.Bigscreen },
		{ "Pimax", HMDType.Pimax }
	};

	internal static HMDType GetHMDType()
	{
		var identifier = GetSystemName();

		if ( identifier == null )
			return HMDType.Unknown;

		if ( HMDStringToTypeMap.TryGetValue( identifier, out var type ) )
			return type;

		// OpenXR system names carry the model too ("Oculus Quest 2", "Valve Index")
		foreach ( var (name, hmd) in HMDStringToTypeMap )
		{
			if ( identifier.StartsWith( name, StringComparison.OrdinalIgnoreCase ) )
				return hmd;
		}

		return HMDType.Unknown;
	}

	internal static Transform GetOffsetForDeviceRole( TrackedDeviceRole role )
	{
		return role switch
		{
			TrackedDeviceRole.LeftHand => new Transform( new Vector3( 5f, -2f, -3f ), Rotation.From( 10, -10, 90 ) ),
			TrackedDeviceRole.RightHand => new Transform( new Vector3( 5f, 2f, -3f ), Rotation.From( 10, 10, -90 ) ),
			_ => Transform.Zero
		};
	}

	internal static TrackedDeviceRole GetTrackedDeviceRoleForInputSource( InputSource source )
	{
		return source switch
		{
			InputSource.LeftHand => TrackedDeviceRole.LeftHand,
			InputSource.RightHand => TrackedDeviceRole.RightHand,
			InputSource.Head => TrackedDeviceRole.Head,
			_ => TrackedDeviceRole.Unknown,
		};
	}

	/// <summary>A hand's index in <see cref="XrActions"/>, or -1 for what isn't a hand.</summary>
	static int HandOf( InputSource source ) => source switch
	{
		InputSource.LeftHand => 0,
		InputSource.RightHand => 1,
		_ => -1
	};

	static XrActions Actions;

	/// <summary>The manifest's actions on the instance, made once; then attached to each session.</summary>
	static void AttachActions()
	{
		if ( Session is null )
			return;

		try
		{
			Actions ??= new XrActions( Runtime, ReadActionManifest(), Log.Warning );
			Actions.Attach( Session, Log.Warning );
			OnInteractionProfileChanged();
		}
		catch ( Exception e ) when ( e is XrException or System.IO.IOException or System.Text.Json.JsonException )
		{
			Log.Warning( $"VR controllers are off: {e.Message}" );
			Actions?.Detach();
		}
	}

	static XrActionManifest ReadActionManifest()
	{
		const string folder = "core/cfg/fpxr/";
		var fs = EngineFileSystem.Root;
		return XrActionManifest.Parse( fs.ReadAllText( folder + "actions.json" ), file => fs.FileExists( folder + file ) ? fs.ReadAllText( folder + file ) : null, Log.Warning );
	}

	/// <summary>Read the controllers for the frame the main thread starts, after the session's events.</summary>
	static void SyncActions()
	{
		Actions?.Sync();
	}

	static void OnInteractionProfileChanged()
	{
		if ( Actions is null )
			return;

		Actions.UpdateProfiles();
		for ( var hand = 0; hand < 2; hand++ )
		{
			ControllerTypes[hand] = ControllerTypeFromString( Actions.Profiles[hand] );
			Log.Trace( $"{(hand == 0 ? "Left" : "Right")} hand: {Actions.Profiles[hand] ?? "nothing"}" );
		}
	}

	internal static void TriggerHapticVibration( float duration, float frequency, float amplitude, InputSource source )
	{
		Actions?.Vibrate( HapticActionString, HandOf( source ), duration, frequency, amplitude );
	}

	public static InputBooleanActionState GetBooleanActionState( BooleanAction action, InputSource inputSource )
	{
		if ( Actions is null ) return default;

		var state = Actions.GetBoolean( BooleanActionStrings[(int)action], HandOf( inputSource ) );
		return new InputBooleanActionState { isActive = state.isActive != 0, state = state.currentState, changedThisFrame = state.changedSinceLastSync != 0 };
	}

	public static InputVector2ActionState GetVector2ActionState( Vector2Action action, InputSource inputSource )
	{
		if ( Actions is null ) return default;

		var state = Actions.GetVector2( Vector2ActionStrings[(int)action], HandOf( inputSource ) );
		return new InputVector2ActionState { isActive = state.isActive != 0, x = state.currentState.x, y = state.currentState.y, changedThisFrame = state.changedSinceLastSync != 0 };
	}

	public static InputFloatActionState GetFloatActionState( FloatAction action, InputSource inputSource )
	{
		if ( Actions is null ) return default;

		var state = Actions.GetFloat( FloatActionStrings[(int)action], HandOf( inputSource ) );
		return new InputFloatActionState { isActive = state.isActive != 0, value = state.currentState, changedThisFrame = state.changedSinceLastSync != 0 };
	}

	public static unsafe InputPoseActionState GetPoseActionState( PoseAction action, InputSource inputSource )
	{
		if ( Actions is null || !Actions.GetPose( PoseActionStrings[(int)action], HandOf( inputSource ), PoseTime, out var pose ) )
			return default;

		return new InputPoseActionState { isActive = true, pose = ToTrackedPose( pose ) };
	}

	/// <summary>
	/// A pose action's pose and how fast it moves, in the play space: inches a second, and the rotation's axis scaled by
	/// its rate in degrees a second. The velocities are zero where the runtime doesn't give them;
	/// <paramref name="hasVelocity"/> is true when it gives both.
	/// </summary>
	internal static unsafe InputPoseActionState GetPoseActionState( PoseAction action, InputSource inputSource, out Vector3 velocity, out Vector3 angularVelocity, out bool hasVelocity )
	{
		velocity = angularVelocity = Vector3.Zero;
		hasVelocity = false;

		var motion = new XrSpaceVelocity();
		if ( Actions is null || !Actions.GetPose( PoseActionStrings[(int)action], HandOf( inputSource ), PoseTime, out var pose, &motion ) )
			return default;

		if ( (motion.velocityFlags & XrConst.SpaceVelocityLinearValid) != 0 ) velocity = ToEngineVector( motion.linearVelocity ) * 1f.MeterToInch();
		if ( (motion.velocityFlags & XrConst.SpaceVelocityAngularValid) != 0 ) angularVelocity = ToEngineVector( motion.angularVelocity ) * 1f.RadianToDegree();

		const ulong bothValid = XrConst.SpaceVelocityLinearValid | XrConst.SpaceVelocityAngularValid;
		hasVelocity = (motion.velocityFlags & bothValid) == bothValid;

		return new InputPoseActionState { isActive = true, pose = ToTrackedPose( pose ) };
	}

	/// <summary>
	/// A vector from OpenXR's axes (y up, -z forward, x right) to the engine's (z up, x forward, y left), as
	/// <see cref="TrackedDevicePose.GetTransform"/> turns positions. It's a rotation, so angular velocities turn the same way.
	/// </summary>
	internal static Vector3 ToEngineVector( in XrVector3f v ) => new( -v.z, -v.x, v.y );

	/// <summary>An angular velocity, as an axis scaled by degrees a second, in the <see cref="Angles"/> per second games read.</summary>
	internal static Angles ToAnglesPerSecond( Vector3 angularVelocity )
	{
		var rate = angularVelocity.Length;
		if ( rate < 1e-4f ) return Angles.Zero;

		// The rotation over a short step, as the finite difference fpxr's games got measured it
		const float step = 0.001f;
		return Rotation.FromAxis( angularVelocity / rate, rate * step ).Angles() / step;
	}

	/// <summary>
	/// A hand's 26 joints in the play space: tracked freely (<see cref="MotionRange.Hand"/>), or wrapped around the controller
	/// it holds (<see cref="MotionRange.Controller"/>). Fully tracked when no controller is held, as with hand tracking.
	/// </summary>
	// Each hand's joints for each motion range, located once a frame: finger curls read them five times over
	static readonly (long Time, InputPoseHandState State)[] handCache = new (long, InputPoseHandState)[4];

	internal static InputPoseHandState GetHandPoseState( InputSource source, MotionRange motionRange )
	{
		var hand = HandOf( source );
		if ( Actions is null || hand < 0 )
			return default;

		ref var cached = ref handCache[hand * 2 + (motionRange == MotionRange.Controller ? 1 : 0)];
		if ( cached.Time == PoseTime && PoseTime != 0 )
			return cached.State;

		cached = (PoseTime, LocateHandPose( hand, motionRange ));
		return cached.State;
	}

	static InputPoseHandState LocateHandPose( int hand, MotionRange motionRange )
	{
		Span<XrHandJointLocationEXT> joints = stackalloc XrHandJointLocationEXT[XrConst.HandJointCount];
		var range = motionRange == MotionRange.Controller ? XrHandJointsMotionRangeEXT.ConformingToController : XrHandJointsMotionRangeEXT.Unobstructed;
		if ( !Actions.LocateHand( hand, range, PoseTime, joints ) )
			return default;

		var state = new InputPoseHandState
		{
			handPoseLevel = Actions.Profiles[hand] is null ? HandPoseLevel.FullyTracked : HandPoseLevel.Controller
		};

		for ( var i = 0; i < XrConst.HandJointCount; i++ )
			SetJoint( ref state, i, new HandPoseJoint { pose = ToTrackedPose( joints[i].pose ) } );

		return state;
	}

	static void SetJoint( ref InputPoseHandState state, int index, HandPoseJoint joint )
	{
		switch ( index )
		{
			case 0: state.joint0 = joint; break;
			case 1: state.joint1 = joint; break;
			case 2: state.joint2 = joint; break;
			case 3: state.joint3 = joint; break;
			case 4: state.joint4 = joint; break;
			case 5: state.joint5 = joint; break;
			case 6: state.joint6 = joint; break;
			case 7: state.joint7 = joint; break;
			case 8: state.joint8 = joint; break;
			case 9: state.joint9 = joint; break;
			case 10: state.joint10 = joint; break;
			case 11: state.joint11 = joint; break;
			case 12: state.joint12 = joint; break;
			case 13: state.joint13 = joint; break;
			case 14: state.joint14 = joint; break;
			case 15: state.joint15 = joint; break;
			case 16: state.joint16 = joint; break;
			case 17: state.joint17 = joint; break;
			case 18: state.joint18 = joint; break;
			case 19: state.joint19 = joint; break;
			case 20: state.joint20 = joint; break;
			case 21: state.joint21 = joint; break;
			case 22: state.joint22 = joint; break;
			case 23: state.joint23 = joint; break;
			case 24: state.joint24 = joint; break;
			case 25: state.joint25 = joint; break;
		}
	}

	/// <summary>
	/// Per-finger constants for curl calculation.
	/// minDistance/maxDistance define the range of tip-to-palm distances.
	/// </summary>
	private readonly struct FingerCurlConstants
	{
		public readonly float MinDistance;
		public readonly float MaxDistance;
		public readonly VRHandJoint TipJoint;

		public FingerCurlConstants( float minDistance, float maxDistance, VRHandJoint tipJoint )
		{
			MinDistance = minDistance;
			MaxDistance = maxDistance;
			TipJoint = tipJoint;
		}
	}

	private static readonly FingerCurlConstants[] FingerConstants = new FingerCurlConstants[]
	{
		new( 0.10922f, 0.1016f, VRHandJoint.ThumbTip ),   // Thumb
		new( 0.14478f, 0.0508f, VRHandJoint.IndexTip ),   // Index
		new( 0.14478f, 0.0508f, VRHandJoint.MiddleTip ),  // Middle
		new( 0.14478f, 0.0508f, VRHandJoint.RingTip ),    // Ring
		new( 0.11303f, 0.0889f, VRHandJoint.LittleTip ),  // Pinky
	};

	internal static float GetFingerCurl( InputSource source, FingerValue finger )
	{
		if ( source != InputSource.LeftHand && source != InputSource.RightHand )
			return 0.0f;

		int fingerIndex = (int)finger;
		if ( fingerIndex < 0 || fingerIndex >= FingerConstants.Length )
			return 0.0f;

		var constants = FingerConstants[fingerIndex];
		var handState = GetHandPoseState( source, MotionRange.Hand );

		var tipPose = handState[(int)constants.TipJoint].pose;
		var palmPose = handState[(int)VRHandJoint.Palm].pose;

		float dx = tipPose.posx - palmPose.posx;
		float dy = tipPose.posy - palmPose.posy;
		float dz = tipPose.posz - palmPose.posz;
		float distance = MathF.Sqrt( dx * dx + dy * dy + dz * dz );

		// Remap distance to 0-1 curl value
		float curl = (distance - constants.MinDistance) / (constants.MaxDistance - constants.MinDistance);
		return curl;
	}

	internal static bool HandTrackingSupported()
	{
		return Runtime?.SupportsHandTracking ?? false;
	}
}
