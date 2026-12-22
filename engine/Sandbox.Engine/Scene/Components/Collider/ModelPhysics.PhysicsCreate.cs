
namespace Sandbox;

public sealed partial class ModelPhysics
{
	/// <summary>
	/// Create all the bodies, colliders and joints.
	/// </summary>
	private void CreatePhysics()
	{
		if ( !Active ) return;
		if ( IsProxy && !LocalParts ) return;
		if ( PhysicsWereCreated ) return;

		// Make sure any components we create are available immediately after.
		using var batch = Scene.BatchGroup();

		DestroyPhysics();

		if ( !Model.IsValid() ) return;

		var physics = Model.Physics;
		if ( physics is null || physics.Parts.Count == 0 )
			return;

		PhysicsRebuildCount++;

		var componentFlags = ComponentFlags.None;

		if ( Scene.IsEditor )
		{
			componentFlags |= ComponentFlags.NotEditable;
		}

		// Every peer makes its own, so none of it is sent, saved or copied
		if ( LocalParts )
		{
			componentFlags |= ComponentFlags.NotNetworked | ComponentFlags.NotSaved | ComponentFlags.NotCloned;
		}

		var world = WorldTransform;

		CreateParts( physics, world, componentFlags );
		CreateJoints( physics, componentFlags );

		var network = LocalParts ? null : Network;

		foreach ( var body in Bodies )
		{
			body.Component.Enabled = true;
			network?.Refresh( body.Component );
		}

		foreach ( var joint in Joints )
		{
			joint.Component.Enabled = true;
			network?.Refresh( joint.Component );
		}

		PhysicsWereCreated = true;
		_madeParts = true;
		_placeAtOwners = FollowsOwner;
	}

	// Whether the parts were made by this component here, rather than listed by one that was loaded or copied
	bool _madeParts;

	// A part every peer makes has the same id on each, so a reference to one finds the peer's own
	void MarkPart( Component part, ComponentFlags flags, string kind, int index, int subIndex = 0 )
	{
		part.Flags |= flags;

		if ( LocalParts )
			part.SetDeterministicId( $"{Id}.Local{kind}.{index}.{subIndex}".ToGuid() );
	}

	int[] _partBodyIndex;

	bool TryGetPartBody( int partIndex, out Body body )
	{
		body = default;
		if ( _partBodyIndex is null || partIndex < 0 || partIndex >= _partBodyIndex.Length ) return false;

		var index = _partBodyIndex[partIndex];
		if ( index < 0 || index >= Bodies.Count ) return false;

		body = Bodies[index];
		return true;
	}

	private void CreateJoints( PhysicsGroupDescription physics, ComponentFlags componentFlags )
	{
		var jointFlags = componentFlags;

		foreach ( var jointDesc in physics.Joints )
		{
			// Skip joints to parts that weren't created (e.g. their bone is missing)
			if ( !TryGetPartBody( jointDesc.Body1, out var body1 ) || !TryGetPartBody( jointDesc.Body2, out var body2 ) )
				continue;

			var localFrame1 = jointDesc.Frame1;
			var localFrame2 = jointDesc.Frame2;

			Sandbox.Joint joint = null;

			if ( jointDesc.Type == PhysicsGroupDescription.JointType.Hinge )
			{
				var hingeJoint = body1.Component.AddComponent<HingeJoint>( false );
				hingeJoint.LimitEnabled = jointDesc.EnableTwistLimit;
				if ( jointDesc.Friction is float hingeFriction ) hingeJoint.Friction = hingeFriction;

				if ( jointDesc.EnableTwistLimit )
				{
					hingeJoint.MinAngle = jointDesc.TwistMin;
					hingeJoint.MaxAngle = jointDesc.TwistMax;
				}

				if ( jointDesc.EnableAngularMotor )
				{
					if ( jointDesc.AngularMotorIsSpring )
					{
						hingeJoint.Motor = HingeJoint.MotorMode.TargetAngle;
						hingeJoint.TargetAngle = jointDesc.AngularTargetAngle;
						hingeJoint.Frequency = jointDesc.AngularFrequency;
						hingeJoint.DampingRatio = jointDesc.AngularDampingRatio;
					}
					else
					{
						var worldFrame1 = body1.Component.WorldTransform.ToWorld( localFrame1 );
						var hingeAxis = worldFrame1.Rotation.Up;
						var targetVelocity = hingeAxis.Dot( jointDesc.AngularTargetVelocity );

						hingeJoint.Motor = HingeJoint.MotorMode.TargetVelocity;
						hingeJoint.TargetVelocity = targetVelocity.RadianToDegree();
					}
					hingeJoint.MaxTorque = jointDesc.MaxTorque;
				}

				joint = hingeJoint;
			}
			else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Ball )
			{
				var ballJoint = body1.Component.AddComponent<BallJoint>( false );
				if ( jointDesc.Friction is float ballFriction ) ballJoint.Friction = ballFriction;

				if ( jointDesc.EnableSwingLimit )
				{
					ballJoint.SwingLimitEnabled = true;
					ballJoint.SwingLimit = new Vector2( jointDesc.SwingMin, jointDesc.SwingMax );
				}

				if ( jointDesc.EnableTwistLimit )
				{
					ballJoint.TwistLimitEnabled = true;
					ballJoint.TwistLimit = new Vector2( jointDesc.TwistMin, jointDesc.TwistMax );
				}

				if ( jointDesc.EnableAngularMotor )
				{
					if ( jointDesc.AngularMotorIsSpring )
					{
						ballJoint.Motor = BallJoint.MotorMode.TargetRotation;
						ballJoint.TargetRotation = jointDesc.AngularTargetRotation;
						ballJoint.Frequency = jointDesc.AngularFrequency;
						ballJoint.DampingRatio = jointDesc.AngularDampingRatio;
					}
					else
					{
						ballJoint.Motor = BallJoint.MotorMode.TargetVelocity;
						ballJoint.TargetVelocity = jointDesc.AngularTargetVelocity;
					}
					ballJoint.MaxTorque = jointDesc.MaxTorque;
				}

				joint = ballJoint;
			}
			else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Filter )
			{
				joint = body1.Component.AddComponent<PhysicsFilter>( false );
			}
			else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Fixed )
			{
				var fixedJoint = body1.Component.AddComponent<FixedJoint>( false );
				fixedJoint.LinearFrequency = jointDesc.LinearFrequency;
				fixedJoint.LinearDamping = jointDesc.LinearDampingRatio;
				fixedJoint.AngularFrequency = jointDesc.AngularFrequency;
				fixedJoint.AngularDamping = jointDesc.AngularDampingRatio;

				joint = fixedJoint;
			}
			else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Slider )
			{
				var sliderJoint = body1.Component.AddComponent<SliderJoint>( false );
				sliderJoint.LimitEnabled = jointDesc.EnableLinearLimit;
				if ( jointDesc.Friction is float sliderFriction ) sliderJoint.Friction = sliderFriction;

				if ( jointDesc.EnableLinearLimit )
				{
					sliderJoint.MinLength = jointDesc.LinearMin;
					sliderJoint.MaxLength = jointDesc.LinearMax;
				}

				if ( jointDesc.EnableLinearMotor )
				{
					if ( jointDesc.LinearMotorIsSpring )
					{
						sliderJoint.Motor = SliderJoint.MotorMode.TargetPosition;
						sliderJoint.TargetPosition = jointDesc.LinearTargetPosition;
						sliderJoint.Frequency = jointDesc.LinearFrequency;
						sliderJoint.DampingRatio = jointDesc.LinearDampingRatio;
					}
					else
					{
						var worldFrame1 = body1.Component.WorldTransform.ToWorld( localFrame1 );
						sliderJoint.Motor = SliderJoint.MotorMode.TargetVelocity;
						sliderJoint.TargetVelocity = worldFrame1.Rotation.Up.Dot( jointDesc.LinearTargetVelocity );
					}
					sliderJoint.MaxForce = jointDesc.MaxForce;
				}

				var rot = Rotation.FromPitch( -90 );
				localFrame1 = localFrame1.WithRotation( localFrame1.Rotation * rot );
				localFrame2 = localFrame2.WithRotation( localFrame2.Rotation * rot );

				joint = sliderJoint;
			}

			if ( joint.IsValid() )
			{
				// Adjust joint frames to match current body separation vs bind pose.
				var bindPos1 = physics.Parts[jointDesc.Body1].Transform.Position * body1.Component.WorldScale;
				var bindPos2 = physics.Parts[jointDesc.Body2].Transform.Position * body2.Component.WorldScale;
				var bindSeparation = bindPos1.Distance( bindPos2 );
				var currentSeparation = body1.Component.WorldPosition.Distance( body2.Component.WorldPosition );

				if ( bindSeparation > 0.0f )
				{
					var scale = currentSeparation / bindSeparation;
					localFrame1 = localFrame1.WithPosition( localFrame1.Position * scale );
					localFrame2 = localFrame2.WithPosition( localFrame2.Position * scale );
				}

				MarkPart( joint, jointFlags, "Joint", Joints.Count );
				joint.Body = body2.Component.GameObject;
				joint.Attachment = Sandbox.Joint.AttachmentMode.LocalFrames;
				joint.LocalFrame1 = localFrame1.WithPosition( localFrame1.Position * body1.Component.WorldScale );
				joint.LocalFrame2 = localFrame2.WithPosition( localFrame2.Position * body2.Component.WorldScale );
				joint.EnableCollision = jointDesc.EnableCollision;
				joint.BreakForce = jointDesc.LinearStrength;
				joint.BreakTorque = jointDesc.AngularStrength;

				Joints.Add( new Joint( joint, body1, body2, localFrame1, localFrame2 ) );
			}
		}
	}

	private void CreateParts( PhysicsGroupDescription physics, Transform world, ComponentFlags componentFlags )
	{
		var bones = Model.Bones;
		var partBones = new BoneCollection.Bone[physics.Parts.Count];
		for ( int i = 0; i < physics.Parts.Count; i++ )
		{
			partBones[i] = bones.GetBone( (StringToken)physics.Parts[i].BoneName );
		}

		var existing = LocalParts ? GameObject.GetAllObjects( false ).ToHashSet() : null;
		var boneObjects = Model.CreateBoneObjects( GameObject, partBones );

		// Bone objects made here for parts every peer makes are local too. Their ids are the same everywhere, so a
		// reference to one, like what a client grabbed, finds the host's.
		if ( LocalParts )
		{
			foreach ( var created in boneObjects.Values )
			{
				if ( existing.Contains( created ) ) continue;

				created.Flags |= GameObjectFlags.NotNetworked | GameObjectFlags.NotSaved;
				created.SetDeterministicId( $"{GameObject.Id}.LocalBone.{created.Name}".ToGuid() );
			}
		}

		var bodyFlags = componentFlags;
		var colliderFlags = componentFlags;

		// Joints reference parts by index, but parts can be skipped below
		_partBodyIndex = new int[physics.Parts.Count];
		Array.Fill( _partBodyIndex, -1 );

		for ( int partIndex = 0; partIndex < physics.Parts.Count; partIndex++ )
		{
			var part = physics.Parts[partIndex];
			var bone = partBones[partIndex];

			if ( bone is null )
				continue;

			if ( !boneObjects.TryGetValue( bone, out var go ) )
				continue;

			Transform boneWorld;

			if ( go.Flags.Contains( GameObjectFlags.Absolute | GameObjectFlags.PhysicsBone ) )
			{
				boneWorld = go.WorldTransform;
			}
			else
			{
				go.Flags |= GameObjectFlags.Absolute | GameObjectFlags.PhysicsBone;

				// The renderer may use another model with a different bone order.
				if ( !Renderer.IsValid() || !Renderer.TryGetBoneTransform( bone.NameToken, out boneWorld ) )
				{
					// There's no renderer bones, use physics bind pose
					boneWorld = world.ToWorld( part.Transform );
				}

				go.WorldTransform = boneWorld;
			}

			var body = go.AddComponent<Rigidbody>( false );
			MarkPart( body, bodyFlags, "Body", partIndex );
			body.RigidbodyFlags = RigidbodyFlags;
			body.Locking = Locking;
			body.MotionEnabled = MotionEnabled;
			body.LinearDamping = part.LinearDamping;
			body.AngularDamping = part.AngularDamping;
			body.InertiaScale = part.InertiaScale;
			body.StartAsleep = StartAsleep;
			body.MassOverride = part.Mass;
			body.OverrideMassCenter = part.OverrideMassCenter;
			body.MassCenterOverride = part.MassCenterOverride;
			body.GravityScale = part.GravityScale;
			body.GameObjectSource = GameObject;

			if ( !FollowsOwner )
				BodyTransforms.Set( Bodies.Count, boneWorld );

			_partBodyIndex[partIndex] = Bodies.Count;
			Bodies.Add( new Body( body, bone.Index, world.ToLocal( boneWorld ) ) );

			var colliders = 0;

			foreach ( var sphere in part.Spheres )
			{
				var collider = go.AddComponent<SphereCollider>();
				MarkPart( collider, colliderFlags, "Collider", partIndex, colliders++ );
				collider.Center = sphere.Sphere.Center;
				collider.Radius = sphere.Sphere.Radius;
				collider.Surface = sphere.Surface;
			}

			foreach ( var capsule in part.Capsules )
			{
				var collider = go.AddComponent<CapsuleCollider>();
				MarkPart( collider, colliderFlags, "Collider", partIndex, colliders++ );
				collider.Start = capsule.Capsule.CenterA;
				collider.End = capsule.Capsule.CenterB;
				collider.Radius = capsule.Capsule.Radius;
				collider.Surface = capsule.Surface;
			}

			foreach ( var hull in part.Hulls )
			{
				var collider = go.AddComponent<HullCollider>();
				MarkPart( collider, colliderFlags, "Collider", partIndex, colliders++ );
				collider.SetModelHull( hull );
				collider.Surface = hull.Surface;
			}
		}
	}

	// Give the bones back to animation. The next enable builds fresh parts from the new pose.
	internal void ResetLocalParts()
	{
		Assert.True( LocalParts );
		DestroyPhysics();
		Enabled = false;
	}

	/// <summary>
	/// Destroy all the bodies, colliders and joints.
	/// </summary>
	private void DestroyPhysics()
	{
		if ( Renderer.IsValid() )
		{
			Renderer.ClearPhysicsBones();
		}

		if ( !FollowsOwner )
			BodyTransforms.Clear();

		// Parts listed by a component that was loaded or copied aren't ours to destroy
		if ( !PhysicsWereCreated || (LocalParts && !_madeParts) )
			return;

		PhysicsDestroyCount++;

		var network = LocalParts || _unsent ? null : Network;

		foreach ( var joint in Joints )
		{
			if ( !joint.Component.IsValid() )
				continue;

			joint.Component.Destroy();

			network?.Refresh( joint.Component );
		}

		foreach ( var collider in GetComponentsInChildren<Collider>( true ) )
		{
			if ( !collider.IsValid() ) continue;
			if ( !collider.GameObject.Flags.Contains( GameObjectFlags.PhysicsBone ) ) continue;

			collider.Destroy();

			network?.Refresh( collider );
		}

		foreach ( var body in Bodies )
		{
			if ( !body.Component.IsValid() )
				continue;

			body.Component.GameObject.Flags &= ~GameObjectFlags.Absolute;
			body.Component.GameObject.Flags &= ~GameObjectFlags.PhysicsBone;
			body.Component.Destroy();

			network?.Refresh( body.Component );
		}

		// Going unsent, the lists go with the component: emptying them would be sent
		if ( !_unsent )
		{
			Bodies.Clear();
			Joints.Clear();
		}

		_appliedJointScales = null;

		PhysicsWereCreated = false;
		_madeParts = false;
	}

	void SetJointsEnabled( bool enabled )
	{
		foreach ( var joint in Joints )
		{
			if ( !joint.Component.IsValid() ) continue;

			joint.Component.Enabled = enabled;
		}
	}

	void SetBodiesEnabled( bool enabled )
	{
		foreach ( var body in Bodies )
		{
			if ( !body.Component.IsValid() ) continue;

			var world = body.Component.WorldTransform;
			var flags = body.Component.GameObject.Flags;
			var mask = GameObjectFlags.Absolute | GameObjectFlags.PhysicsBone;
			body.Component.GameObject.Flags = enabled ? flags | mask : flags & ~mask;
			body.Component.WorldTransform = world;
			body.Component.Enabled = enabled;
		}
	}

	void SetCollidersEnabled( bool enabled )
	{
		foreach ( var collider in GetComponentsInChildren<Collider>( true ) )
		{
			if ( !collider.IsValid() ) continue;
			if ( !collider.GameObject.Flags.Contains( GameObjectFlags.PhysicsBone ) ) continue;

			collider.Enabled = enabled;
		}
	}

	void SetComponentsEnabled( bool enabled )
	{
		if ( !PhysicsWereCreated ) return;

		if ( enabled )
		{
			SetBodiesEnabled( enabled );
			SetCollidersEnabled( enabled );
			SetJointsEnabled( enabled );
		}
		else
		{
			SetJointsEnabled( enabled );
			SetCollidersEnabled( enabled );
			SetBodiesEnabled( enabled );
		}
	}

	void EnableComponents() => SetComponentsEnabled( true );
	void DisableComponents() => SetComponentsEnabled( false );

	internal void OnModelReloaded()
	{
		DestroyPhysics();
		CreatePhysics();
	}
}
