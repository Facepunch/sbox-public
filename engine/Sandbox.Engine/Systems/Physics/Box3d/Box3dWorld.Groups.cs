using Sandbox.Physics;

namespace Sandbox;

unsafe partial class Box3dWorld
{
	readonly List<Box3dGroup> _groups = [];

	public override PhysicsGroup SetupPhysicsFromModel( Model model, Transform transform, PhysicsMotionType motionType ) => CreateGroup( model.Physics, transform, motionType );

	internal override PhysicsGroup SetupPhysicsFromResource( string path, Transform transform, PhysicsMotionType motionType )
		=> CreateGroup( PhysicsGroupDescription.Load( path ), transform, motionType );

	PhysicsGroup CreateGroup( PhysicsGroupDescription description, Transform transform, PhysicsMotionType motionType )
	{
		if ( description is null || description.Parts.Count == 0 ) return null;

		var group = new Box3dGroup( this, description, transform, motionType );
		_groups.Add( group );
		return group.Owner;
	}

	internal void OnGroupRemoved( Box3dGroup group ) => _groups.Remove( group );

	/// <summary>
	/// Create a compiled joint, or null if its settings make no sense.
	/// </summary>
	internal Box3dJoint CreateJoint( PhysicsGroupDescription.Joint description, Box3dBody body1, Box3dBody body2, Transform frame1, Transform frame2, float scale )
	{
		if ( body1 == body2 || !IsValidJoint( description, frame1, frame2 ) ) return null;

		var (owner1, owner2) = (body1.Owner, body2.Owner);
		var joint = description.Type switch
		{
			PhysicsGroupDescription.JointType.Ball => CreateBall( description, owner1, owner2, frame1, frame2, scale ),
			PhysicsGroupDescription.JointType.Hinge => CreateHinge( description, owner1, owner2, frame1, frame2, scale ),
			PhysicsGroupDescription.JointType.Slider => CreateSlider( description, owner1, owner2, frame1, frame2 ),
			PhysicsGroupDescription.JointType.Fixed => CreateFixed( description, owner1, owner2, frame1, frame2 ),
			_ => (Box3dJoint)CreateFilterJoint( owner1, owner2 )._joint
		};

		var hasMotor = description.Type == PhysicsGroupDescription.JointType.Slider ? description.EnableLinearMotor : description.EnableAngularMotor;
		if ( description.Friction is { } friction && !hasMotor )
			joint.Friction = friction;

		return joint;
	}

	static bool IsValidJoint( PhysicsGroupDescription.Joint joint, Transform frame1, Transform frame2 )
	{
		static bool IsSpring( float frequency, float damping ) => float.IsFinite( frequency ) && frequency >= 0 && float.IsFinite( damping ) && damping >= 0;
		static bool IsRange( bool enabled, float min, float max ) => !enabled || (float.IsFinite( min ) && float.IsFinite( max ) && min <= max);
		static bool IsStrength( float value ) => float.IsFinite( value ) && value >= 0;

		if ( joint.Type == PhysicsGroupDescription.JointType.Filter ) return true;
		if ( !frame1.Position.IsFinite || !frame1.Rotation.IsFinite || !frame2.Position.IsFinite || !frame2.Rotation.IsFinite ) return false;

		var isWeld = joint.Type == PhysicsGroupDescription.JointType.Fixed;
		if ( (isWeld || joint.EnableLinearMotor) && !IsSpring( joint.LinearFrequency, joint.LinearDampingRatio ) ) return false;
		if ( (isWeld || joint.EnableAngularMotor) && !IsSpring( joint.AngularFrequency, joint.AngularDampingRatio ) ) return false;
		if ( joint.EnableLinearMotor && !(joint.LinearTargetVelocity.IsFinite && float.IsFinite( joint.LinearTargetPosition ) && IsStrength( joint.MaxForce )) ) return false;
		if ( joint.EnableAngularMotor && !(joint.AngularTargetVelocity.IsFinite && joint.AngularTargetRotation.IsFinite
			&& float.IsFinite( joint.AngularTargetAngle ) && IsStrength( joint.MaxTorque )) ) return false;

		return IsRange( joint.EnableLinearLimit, joint.LinearMin, joint.LinearMax )
			&& IsRange( joint.EnableTwistLimit, joint.TwistMin, joint.TwistMax )
			&& (!joint.EnableSwingLimit || float.IsFinite( joint.SwingMax ));
	}

	static void SetBase( ref b3JointDef def, PhysicsGroupDescription.Joint description, PhysicsBody body1, PhysicsBody body2, in Transform frame1, in Transform frame2 )
	{
		SetBase( ref def, body1, body2, frame1, frame2 );
		def.collideConnected = ToByte( description.EnableCollision );
		if ( description.LinearStrength > 0 ) def.forceThreshold = description.LinearStrength;
		if ( description.AngularStrength > 0 ) def.torqueThreshold = description.AngularStrength;
	}

	static byte ToByte( bool value ) => value ? (byte)1 : (byte)0;

	Box3dJoint CreateBall( PhysicsGroupDescription.Joint description, PhysicsBody body1, PhysicsBody body2, Transform frame1, Transform frame2, float scale )
	{
		var def = Box3d.b3DefaultSphericalJointDef();
		SetBase( ref def.baseDef, description, body1, body2, frame1, frame2 );

		if ( description.EnableSwingLimit )
		{
			def.enableConeLimit = 1;
			def.coneAngle = description.SwingMax.Clamp( 0, 90 ).DegreeToRadian();
		}

		if ( description.EnableTwistLimit )
		{
			def.enableTwistLimit = 1;
			def.lowerTwistAngle = description.TwistMin.DegreeToRadian();
			def.upperTwistAngle = description.TwistMax.DegreeToRadian();
		}

		if ( description.EnableAngularMotor && description.AngularMotorIsSpring )
		{
			def.enableSpring = 1;
			def.hertz = description.AngularFrequency;
			def.dampingRatio = description.AngularDampingRatio;
			def.targetRotation = description.AngularTargetRotation;
		}
		else if ( description.EnableAngularMotor )
		{
			// Only the limited kind scales its torque
			var isConical = description.native.m_nType != (ushort)PhysicsJointType.SPHERICAL_JOINT;
			def.enableMotor = 1;
			def.motorVelocity = description.AngularTargetVelocity;
			def.maxMotorTorque = description.MaxTorque * (isConical ? scale * scale * scale : 1);
		}

		return AddJoint( Box3d.b3CreateSphericalJoint( Id, &def ), PhysicsJointType.SPHERICAL_JOINT, body1, body2 );
	}

	Box3dJoint CreateHinge( PhysicsGroupDescription.Joint description, PhysicsBody body1, PhysicsBody body2, Transform frame1, Transform frame2, float scale )
	{
		var def = Box3d.b3DefaultRevoluteJointDef();
		SetBase( ref def.baseDef, description, body1, body2, frame1, frame2 );

		if ( description.EnableTwistLimit )
		{
			def.enableLimit = 1;
			def.lowerAngle = description.TwistMin.DegreeToRadian();
			def.upperAngle = description.TwistMax.DegreeToRadian();
		}

		if ( description.EnableAngularMotor && description.AngularMotorIsSpring )
		{
			def.enableSpring = 1;
			def.hertz = description.AngularFrequency;
			def.dampingRatio = description.AngularDampingRatio;
			def.targetAngle = description.AngularTargetAngle.DegreeToRadian();
		}
		else if ( description.EnableAngularMotor )
		{
			def.enableMotor = 1;
			def.motorSpeed = GetWorldAxis( body1, frame1 ).Dot( description.AngularTargetVelocity );
			def.maxMotorTorque = description.MaxTorque * scale * scale * scale;
		}

		return AddJoint( Box3d.b3CreateRevoluteJoint( Id, &def ), PhysicsJointType.REVOLUTE_JOINT, body1, body2 );
	}

	Box3dJoint CreateSlider( PhysicsGroupDescription.Joint description, PhysicsBody body1, PhysicsBody body2, Transform frame1, Transform frame2 )
	{
		// Compiled sliders move along Z, Box3D's along X
		var toSlider = new Rotation( 0, MathF.Sin( MathF.PI * -0.25f ), 0, MathF.Cos( MathF.PI * -0.25f ) );

		var def = Box3d.b3DefaultPrismaticJointDef();
		SetBase( ref def.baseDef, description, body1, body2, frame1.WithRotation( frame1.Rotation * toSlider ), frame2.WithRotation( frame2.Rotation * toSlider ) );

		if ( description.EnableLinearLimit )
		{
			def.enableLimit = 1;
			def.lowerTranslation = description.LinearMin;
			def.upperTranslation = description.LinearMax;
		}

		if ( description.EnableLinearMotor && description.LinearMotorIsSpring )
		{
			def.enableSpring = 1;
			def.hertz = description.LinearFrequency;
			def.dampingRatio = description.LinearDampingRatio;
			def.targetTranslation = description.LinearTargetPosition;
		}
		else if ( description.EnableLinearMotor )
		{
			def.enableMotor = 1;
			def.motorSpeed = GetWorldAxis( body1, frame1 ).Dot( description.LinearTargetVelocity );
			def.maxMotorForce = description.MaxForce;
		}

		return AddJoint( Box3d.b3CreatePrismaticJoint( Id, &def ), PhysicsJointType.PRISMATIC_JOINT, body1, body2 );
	}

	Box3dJoint CreateFixed( PhysicsGroupDescription.Joint description, PhysicsBody body1, PhysicsBody body2, Transform frame1, Transform frame2 )
	{
		var def = Box3d.b3DefaultWeldJointDef();
		SetBase( ref def.baseDef, description, body1, body2, frame1, frame2 );
		def.linearHertz = description.LinearFrequency;
		def.linearDampingRatio = description.LinearDampingRatio;
		def.angularHertz = description.AngularFrequency;
		def.angularDampingRatio = description.AngularDampingRatio;
		return AddJoint( Box3d.b3CreateWeldJoint( Id, &def ), PhysicsJointType.WELD_JOINT, body1, body2 );
	}

	/// <summary>
	/// The axis a compiled joint turns around or slides along.
	/// </summary>
	static Vector3 GetWorldAxis( PhysicsBody body, in Transform frame ) => body.Rotation * frame.Rotation * new Vector3( 0, 0, 1 );
}
