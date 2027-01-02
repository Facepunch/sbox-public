using Sandbox.Physics;

namespace Sandbox;

unsafe partial class Box3dWorld
{
	const float ConstraintHertz = 60;
	const float ConstraintDampingRatio = 2;

	// Indexed by Box3D's own joint indices, which it reuses
	Box3dJoint[] _joints = new Box3dJoint[16];

	static void SetBase( ref b3JointDef def, PhysicsBody body1, PhysicsBody body2, in Transform localFrame1, in Transform localFrame2 )
	{
		def.constraintHertz = ConstraintHertz;
		def.constraintDampingRatio = ConstraintDampingRatio;
		def.bodyIdA = ((Box3dBody)body1._body).Id;
		def.bodyIdB = ((Box3dBody)body2._body).Id;
		def.localFrameA = Box3dJoint.GetFrame( localFrame1 );
		def.localFrameB = Box3dJoint.GetFrame( localFrame2 );
	}

	Box3dJoint AddJoint( b3JointId id, PhysicsJointType type, PhysicsBody body1, PhysicsBody body2 )
	{
		if ( id.index1 == 0 )
			throw new InvalidOperationException( "Box3D couldn't create a joint" );

		var bodyA = (Box3dBody)body1._body;
		var bodyB = (Box3dBody)body2._body;
		var joint = new Box3dJoint( this, id, type, bodyA, bodyB );
		bodyA.AttachedJoints.Add( joint );
		bodyB.AttachedJoints.Add( joint );

		var index = id.index1 - 1;
		if ( index >= _joints.Length )
			Array.Resize( ref _joints, Math.Max( index + 1, _joints.Length * 2 ) );
		_joints[index] = joint;
		return joint;
	}

	internal void OnJointRemoved( Box3dJoint joint ) => _joints[joint.Id.index1 - 1] = null;

	/// <summary>
	/// Tell the joints that went over their strength in the last step.
	/// </summary>
	void ProcessBrokenJoints()
	{
		if ( !IsValid ) return;

		var events = Box3d.b3World_GetJointEvents( Id );
		for ( int i = 0; i < events.count; i++ )
		{
			var id = events.jointEvents[i].jointId;

			// An earlier handler may have removed this joint or reused its slot
			if ( _joints[id.index1 - 1] is not { } joint || joint.Id != id )
				continue;

			try
			{
				joint.InternalJointBroken();
			}
			catch ( Exception e )
			{
				Log.Error( e );
			}

			if ( !IsValid ) return;
		}
	}

	internal override Physics.FixedJoint CreateWeldJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultWeldJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreateWeldJoint( Id, &def ), PhysicsJointType.WELD_JOINT, body1, body2 ) );
	}

	internal override Physics.SpringJoint CreateSpringJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultDistanceJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		def.enableSpring = 1;
		def.enableLimit = 1;
		def.hertz = 0;
		def.dampingRatio = 0;
		return new( AddJoint( Box3d.b3CreateDistanceJoint( Id, &def ), PhysicsJointType.SPRING, body1, body2 ) );
	}

	internal override Physics.HingeJoint CreateRevoluteJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultRevoluteJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreateRevoluteJoint( Id, &def ), PhysicsJointType.REVOLUTE_JOINT, body1, body2 ) );
	}

	internal override Physics.SliderJoint CreatePrismaticJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultPrismaticJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreatePrismaticJoint( Id, &def ), PhysicsJointType.PRISMATIC_JOINT, body1, body2 ) );
	}

	internal override Physics.BallSocketJoint CreateSphericalJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultSphericalJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreateSphericalJoint( Id, &def ), PhysicsJointType.SPHERICAL_JOINT, body1, body2 ) );
	}

	internal override Physics.ControlJoint CreateMotorJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultMotorJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreateMotorJoint( Id, &def ), PhysicsJointType.MOUSE_JOINT, body1, body2 ) );
	}

	internal override Physics.WheelJoint CreateWheelJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultWheelJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreateWheelJoint( Id, &def ), PhysicsJointType.WHEEL_JOINT, body1, body2 ) );
	}

	internal override Physics.UprightJoint CreateParallelJoint( PhysicsBody body1, PhysicsBody body2, Transform localFrame1, Transform localFrame2 )
	{
		var def = Box3d.b3DefaultParallelJointDef();
		SetBase( ref def.baseDef, body1, body2, localFrame1, localFrame2 );
		return new( AddJoint( Box3d.b3CreateParallelJoint( Id, &def ), PhysicsJointType.PARALLEL_JOINT, body1, body2 ) );
	}

	internal override PhysicsJoint CreateFilterJoint( PhysicsBody body1, PhysicsBody body2 )
	{
		var def = Box3d.b3DefaultFilterJointDef();
		def.baseDef.bodyIdA = ((Box3dBody)body1._body).Id;
		def.baseDef.bodyIdB = ((Box3dBody)body2._body).Id;
		return new( AddJoint( Box3d.b3CreateFilterJoint( Id, &def ), PhysicsJointType.FILTER_JOINT, body1, body2 ) );
	}
}
