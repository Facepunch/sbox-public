using Facepunch.XR;

namespace Sandbox.VR;

/// <summary>
/// Represents a VR controller, along with its transform, velocity, and inputs.
/// </summary>
public sealed partial record VRController : TrackedObject
{
	internal Vector3 Position => Transform.Position;
	internal Rotation Rotation => Transform.Rotation;

	internal VRController( TrackedDevice trackedDevice ) : base( trackedDevice ) { }

	private Transform _transform;
	private Transform _aimTransform;

	/// <summary>
	/// The grip pose transform in world space (centered on palm/grip).
	/// </summary>
	public override Transform Transform => Input.VR.Anchor.ToWorld( _transform );

	/// <summary>
	/// The aim pose transform in world space (pointing forward).
	/// </summary>
	public override Transform AimTransform => Input.VR.Anchor.ToWorld( _aimTransform );

	/// <summary>
	/// Is this controller currently being represented using full hand tracking?
	/// </summary>
	public bool IsHandTracked { get; internal set; }

	internal override void Update()
	{
		base.Update();

		UpdateHaptics();

		var hand = _trackedDevice.Hand;
		Trigger = new AnalogInput( Trigger, hand, VRActions.Trigger );
		Grip = new AnalogInput( Grip, hand, VRActions.Grip );
		Joystick = new AnalogInput2D( Joystick, hand, VRActions.Joystick );
		JoystickPress = new DigitalInput( JoystickPress, hand, VRActions.JoystickPress );
		ButtonA = new DigitalInput( ButtonA, hand, VRActions.ButtonA );
		ButtonB = new DigitalInput( ButtonB, hand, VRActions.ButtonB );

		VRSystem.LocateHandJoints( hand, MotionRange.Hand, _handJoints.Joints, out var tracked );
		VRSystem.LocateHandJoints( hand, MotionRange.Controller, _conformingJoints.Joints, out _ );
		IsHandTracked = tracked;

		_transform = _trackedDevice.Transform;
		_aimTransform = _trackedDevice.AimTransform;
	}

	/// <summary>
	/// Retrieves or creates a cached model that can be used to render this controller.
	/// </summary>
	public Model GetModel()
	{
		return Model.Cube;
	}
}
