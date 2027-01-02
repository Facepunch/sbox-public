
namespace Sandbox;

partial class SkinnedModelRenderer
{
	/// <summary>
	/// Simulates bones using physics defined on the model.
	/// </summary>
	internal BonePhysics Physics { get; private set; }
	internal class BonePhysics
	{
		/// <summary>
		/// Isolated physics world to simulate physics bones.
		/// </summary>
		PhysicsWorld _physicsWorld;

		class Body( PhysicsBody physicsBody, int bone )
		{
			public readonly PhysicsBody PhysicsBody = physicsBody;
			public readonly int Bone = bone;
			public Anchor ParentAnchor;
			public Body RenderParent;
			public Vector3 BindOffset;
			public Transform Rendered;
			public Rotation RestRotation;
		}

		sealed class Anchor( PhysicsBody physicsBody, int bone ) : Body( physicsBody, bone )
		{
			public Rotation SimulationToModel;

			// Keyframed bodies are driven by the rendered pose.
			public Transform Target;
			public Transform PreviousSample;
			public Transform Sample;
			public Transform Simulated;
			public bool NeedsCorrection;
		}

		readonly List<Body> _bodies = [];
		readonly List<Body> _renderBodies = [];
		readonly List<Anchor> _anchors = [];
		readonly List<PhysicsJoint> _joints = [];
		internal bool IsSleeping { get; private set; }

		readonly SkinnedModelRenderer _renderer;
		internal Transform LastMergeTransform { private get; set; }
		double _sampleTime;
		Transform _lastCarrier;
		bool _carrierTeleported;
		readonly InterpolationSystem _interpolation;

		internal BonePhysics( SkinnedModelRenderer renderer, SkinnedModelRenderer parent )
		{
			_renderer = renderer;
			LastMergeTransform = renderer.SceneModel.Transform;
			_sampleTime = Time.NowDouble;
			_lastCarrier = renderer.RootBoneMergeTarget.WorldTransform.WithScale( 1 );

			var physics = renderer.Model.Physics;

			// Box3D integrates bodies in blocks of 32. Run small rigs on the animation
			// worker that owns them, and keep the native pool available for larger rigs.
			const int smallRigLimit = 32;
			var useThreadPool = physics.Parts.Count > smallRigLimit || physics.Joints.Count > smallRigLimit;
			var world = PhysicsWorldInternal.Create3d( useThreadPool, anyThread: true );
			_physicsWorld = new PhysicsWorld( world )
			{
				SleepingEnabled = true,
				SimulationMode = PhysicsSimulationMode.Discrete,
				DebugSceneWorld = _renderer.Scene.DebugSceneWorld,
				Scene = _renderer.Scene,
			};

			CreateBodies( physics, parent );
			CreateJoints( physics );

			_interpolation = renderer.Scene.GetSystem<InterpolationSystem>();
			if ( _interpolation is not null ) _interpolation.Reset += OnInterpolationReset;
		}

		public void Destroy()
		{
			if ( _physicsWorld is null ) return;

			if ( _interpolation is not null ) _interpolation.Reset -= OnInterpolationReset;
			_renderer.ClearPhysicsBones();

			_physicsWorld.Delete();
			_physicsWorld = null;

			_bodies.Clear();
			_renderBodies.Clear();
			_anchors.Clear();
			_joints.Clear();
		}

		public void Update( ReadOnlySpan<(double Time, float Delta)> steps )
		{
			if ( _physicsWorld is null ) return;

			var so = _renderer.SceneModel;
			if ( !so.IsValid() ) return;

			_renderer.ClearPhysicsBones();

			var carrier = _renderer.RootBoneMergeTarget.WorldTransform.WithScale( 1 );
			if ( _carrierTeleported )
			{
				Rebase( carrier.ToWorld( _lastCarrier.ToLocal( global::Transform.Zero ) ) );
				_carrierTeleported = false;
			}

			_lastCarrier = carrier;
			var now = Time.NowDouble;
			foreach ( var anchor in _anchors )
			{
				// The bone is still in the last merged pose, while the wearer has
				// already moved for this frame. Transfer the bone in model space.
				var local = LastMergeTransform.ToLocal( so.GetWorldSpaceAnimationTransform( anchor.Bone ) );
				anchor.PreviousSample = anchor.Sample;
				anchor.Sample = carrier.ToWorld( local );
				anchor.Rendered = local;
				so.SetBoneOverride( anchor.Bone, local );
			}

			foreach ( var step in steps )
			{
				var fraction = now > _sampleTime ? (float)((step.Time - _sampleTime) / (now - _sampleTime)) : 1f;
				foreach ( var anchor in _anchors )
					anchor.Target = global::Transform.Lerp( anchor.PreviousSample, anchor.Sample, fraction, true );

				Step( step.Time, step.Delta );
			}

			_sampleTime = now;
			LastMergeTransform = so.Transform;

			if ( !IsSleeping )
			{
				foreach ( var anchor in _anchors )
					anchor.SimulationToModel = anchor.Rendered.Rotation * anchor.PhysicsBody.GetLerpedTransform( now ).Rotation.Inverse;
			}

			// Skin the hierarchy with its authored offsets. Box3D supplies the swing at
			// each bone, while the parent pose determines where its child attaches.
			foreach ( var body in _renderBodies )
			{
				var anchor = body.ParentAnchor;
				var rotation = IsSleeping ? anchor.Rendered.Rotation * body.RestRotation
					: anchor.SimulationToModel * body.PhysicsBody.GetLerpedTransform( now ).Rotation;
				var parent = body.RenderParent.Rendered;
				body.Rendered = new Transform( parent.PointToWorld( body.BindOffset ), rotation, parent.Scale );
				so.SetBoneOverride( body.Bone, body.Rendered );
			}
		}

		void OnInterpolationReset( GameObject source )
		{
			for ( var go = _renderer.RootBoneMergeTarget.GameObject; go is not null; go = go.Parent )
			{
				if ( go == source )
				{
					_carrierTeleported = true;
					return;
				}

				if ( !go.Transform.IsFollowingParent() ) return;
			}
		}

		void Rebase( Transform delta )
		{
			foreach ( var body in _bodies )
				body.PhysicsBody._body.Rebase( delta );

			foreach ( var anchor in _anchors )
			{
				anchor.Sample = delta.ToWorld( anchor.Sample );
				anchor.Simulated = delta.ToWorld( anchor.Simulated );
			}

			IsSleeping = false;
		}

		void Step( double time, float delta )
		{
			if ( !_physicsWorld.IsValid() ) return;

			foreach ( var anchor in _anchors )
			{
				// Move lets Box3D wake the joint island when its target velocity exceeds
				// the sleep threshold. Sub-threshold motion accumulates against the sleeping pose.
				if ( IsSleeping && anchor.Target.AlmostEqual( anchor.Simulated ) ) continue;
				anchor.PhysicsBody.Move( anchor.Target, delta );
				IsSleeping = IsSleeping && anchor.PhysicsBody.Sleeping;
			}

			if ( IsSleeping ) return;

			var lowDetail = _renderer.LowDetailAnimation || _renderer.RootBoneMergeTarget.LowDetailAnimation;
			var substeps = lowDetail ? 4 : Math.Clamp( (int)MathF.Ceiling( delta * 250 ), 4, 8 );
			_physicsWorld.Step( time, delta, substeps );

			foreach ( var anchor in _anchors )
			{
				anchor.Simulated = anchor.PhysicsBody.Transform;
				anchor.NeedsCorrection = !anchor.Simulated.AlmostEqual( anchor.Target ) && !anchor.PhysicsBody.Sleeping;
				if ( anchor.NeedsCorrection )
					anchor.PhysicsBody.Transform = anchor.Target;
			}

			IsSleeping = true;
			foreach ( var body in _bodies )
			{
				// Keep the simulated offset when a speed-limited anchor falls short of its target.
				if ( body.ParentAnchor is { NeedsCorrection: true } anchor )
				{
					var local = anchor.Simulated.ToLocal( body.PhysicsBody.Transform );
					body.PhysicsBody.Transform = anchor.Target.ToWorld( local );
				}

				IsSleeping = IsSleeping && body.PhysicsBody.Sleeping;
			}

			if ( IsSleeping )
			{
				// Keep rendering the settled pose relative to the live animated anchor.
				foreach ( var body in _bodies )
				{
					if ( body.ParentAnchor is { } anchor )
						body.RestRotation = anchor.Simulated.RotationToLocal( body.PhysicsBody.Rotation );
				}
			}
		}

		public void DebugDraw()
		{
			if ( !_physicsWorld.IsValid() ) return;

			_physicsWorld.DebugDraw();
		}

		void CreateBodies( PhysicsGroupDescription physics, SkinnedModelRenderer parent )
		{
			var bones = _renderer.Model.Bones;
			var targetBones = parent.Model.Bones;
			var world = _renderer.WorldTransform;
			var worldUnscaled = world.WithScale( 1.0f );
			var boneToBody = new Dictionary<int, Body>();

			foreach ( var part in physics.Parts )
			{
				var bone = bones.GetBone( (StringToken)part.BoneName );

				if ( _renderer.TryGetBoneTransform( bone, out var boneWorld ) )
					boneWorld = worldUnscaled.ToWorld( world.ToLocal( boneWorld ) );
				else
					boneWorld = worldUnscaled.ToWorld( part.Transform );

				var settings = new PhysicsBodySettings
				{
					Position = boneWorld.Position,
					Rotation = boneWorld.Rotation,
					SleepThreshold = 4.0f,
					LinearDamping = part.LinearDamping,
					AngularDamping = part.AngularDamping,
					Mass = part.Mass,
					MassCenter = part.MassCenterOverride,
					BodyType = bone is not null && targetBones.HasBone( bone.NameToken ) ? PhysicsBodyType.Keyframed : PhysicsBodyType.Dynamic
				};
				if ( part.OverrideMassCenter )
					settings.Flags |= PhysicsBodyCreationFlags.OverrideMassCenter;
				var body = _physicsWorld.CreateBody( settings );
				body.UseController = true;
				body.EnableCollisionSounds = false;
				using var mass = body._body.BatchMassUpdates();

				Body entry;
				if ( settings.BodyType == PhysicsBodyType.Keyframed )
				{
					var anchor = new Anchor( body, bone.Index ) { Sample = boneWorld };
					_anchors.Add( anchor );
					entry = anchor;
				}
				else
				{
					entry = new Body( body, bone?.Index ?? -1 );
				}

				// Joints index every physics part, including parts with no render bone.
				if ( bone is not null )
					boneToBody[bone.Index] = entry;

				_bodies.Add( entry );

				foreach ( var sphere in part.Spheres )
				{
					using var surface = body._body.UseShapeSurface( sphere.Surface );
					body.AddSphereShape( sphere.Sphere );
				}

				foreach ( var capsule in part.Capsules )
				{
					using var surface = body._body.UseShapeSurface( capsule.Surface );
					body.AddCapsuleShape( capsule.Capsule.CenterA, capsule.Capsule.CenterB, capsule.Capsule.Radius );
				}

				foreach ( var hull in part.Hulls )
				{
					using var surface = body._body.UseShapeSurface( hull.Surface );
					body.AddShape( hull, global::Transform.Zero );
				}
			}

			// Skeleton order is parent-first, regardless of the order of the physics parts.
			foreach ( var bone in bones.AllBones )
			{
				if ( !boneToBody.TryGetValue( bone.Index, out var body ) || body is Anchor ) continue;

				for ( var ancestor = bone.Parent; ancestor is not null; ancestor = ancestor.Parent )
				{
					if ( !boneToBody.TryGetValue( ancestor.Index, out var renderParent ) ) continue;
					body.ParentAnchor = renderParent as Anchor ?? renderParent.ParentAnchor;
					if ( body.ParentAnchor is null ) break;

					body.RenderParent = renderParent;
					body.BindOffset = ancestor.LocalTransform.PointToLocal( bone.LocalTransform.Position );
					_renderBodies.Add( body );
					break;
				}
			}
		}

		void CreateJoints( PhysicsGroupDescription physics )
		{
			foreach ( var jointDesc in physics.Joints )
			{
				var body1 = _bodies[jointDesc.Body1];
				var body2 = _bodies[jointDesc.Body2];

				var localFrame1 = jointDesc.Frame1;
				var localFrame2 = jointDesc.Frame2;

				if ( jointDesc.Type == PhysicsGroupDescription.JointType.Fixed && jointDesc.LinearFrequency == 0 && jointDesc.AngularFrequency == 0 )
				{
					// Shorten the lighter body's lever arm to reduce correction torque.
					var a = body1.PhysicsBody;
					var b = body2.PhysicsBody;
					var mass = a.Mass + b.Mass;
					var center = a.BodyType != PhysicsBodyType.Dynamic ? b.MassCenter
						: b.BodyType != PhysicsBodyType.Dynamic ? a.MassCenter
						: mass > 0 ? (a.MassCenter * b.Mass + b.MassCenter * a.Mass) / mass
						: (a.MassCenter + b.MassCenter) * 0.5f;
					// Shift both frames in joint space to preserve the target pose, even out of alignment.
					var offset = a.Transform.ToWorld( localFrame1 ).PointToLocal( center );
					localFrame1.Position = localFrame1.PointToWorld( offset );
					localFrame2.Position = localFrame2.PointToWorld( offset );
				}

				var point1 = new PhysicsPoint( body1.PhysicsBody, localFrame1.Position, localFrame1.Rotation );
				var point2 = new PhysicsPoint( body2.PhysicsBody, localFrame2.Position, localFrame2.Rotation );

				PhysicsJoint joint = null;

				if ( jointDesc.Type == PhysicsGroupDescription.JointType.Hinge )
				{
					var hingeJoint = PhysicsJoint.CreateHinge( point1, point2 );

					if ( jointDesc.EnableTwistLimit )
					{
						hingeJoint.MinAngle = jointDesc.TwistMin;
						hingeJoint.MaxAngle = jointDesc.TwistMax;
					}

					if ( jointDesc.EnableAngularMotor )
					{
						var worldFrame1 = body1.PhysicsBody.Transform.ToWorld( localFrame1 );
						var hingeAxis = worldFrame1.Rotation.Up;
						var targetVelocity = hingeAxis.Dot( jointDesc.AngularTargetVelocity );

						hingeJoint.SetAngularMotor( targetVelocity, jointDesc.MaxTorque );
					}

					joint = hingeJoint;
				}
				else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Ball )
				{
					var ballJoint = PhysicsJoint.CreateBallSocket( point1, point2 );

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

					joint = ballJoint;
				}
				else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Filter )
				{
					joint = PhysicsJoint.CreateFilter( point1.Body, point2.Body );
				}
				else if ( jointDesc.Type == PhysicsGroupDescription.JointType.Fixed )
				{
					var fixedJoint = PhysicsJoint.CreateFixed( point1, point2 );
					fixedJoint.SpringLinear = new PhysicsSpring( jointDesc.LinearFrequency, jointDesc.LinearDampingRatio );
					fixedJoint.SpringAngular = new PhysicsSpring( jointDesc.AngularFrequency, jointDesc.AngularDampingRatio );

					joint = fixedJoint;
				}

				if ( joint.IsValid() )
				{
					_joints.Add( joint );
				}
			}
		}
	}
}
