using System;
using System.Collections.Generic;
using System.Linq;

namespace PhysicsTests;

/// <summary>
/// Groups made from a model in <see cref="Box3dWorld"/> do what native ones did.
/// </summary>
[TestClass]
public class Box3dGroupTests
{
	// Landings magnify rounding, and engine2 rounds most other rotations differently
	static readonly Rotation Quarter = new( 0.5f, 0.5f, 0.5f, 0.5f );

	static readonly Transform[] Transforms =
	[
		Transform.Zero,
		new( new Vector3( 30, -20, 60 ), Quarter ),
		new( new Vector3( 30, -20, 60 ), Quarter, 1.75f )
	];

	static void Add( PhysicsRecording r, string name, PhysicsGroup group )
	{
		r.Add( name + " valid", group is not null );
		if ( group is null ) return;

		r.Add( name + " bodies", group.BodyCount );
		r.Add( name + " joints", group._group.JointCount );
		r.Add( name + " position", group.Pos );
		r.Add( name + " center", group.MassCenter );
		r.Add( name + " mass", group.Mass );
		r.Add( name + " sleeping", group.Sleeping );
		foreach ( var body in group.Bodies )
		{
			var bodyName = $"{name} {body.GroupName} {body.GroupIndex}";
			Assert.AreEqual( group, body.PhysicsGroup );
			r.Add( bodyName, body );
			r.Add( $"{bodyName} type {body.BodyType} {body.GravityScale} {body.LinearDamping} {body.AngularDamping}", body.ShapeCount );
			r.Add( bodyName + " turn", body.Rotation.Forward );
			foreach ( var shape in body.Shapes )
				r.Add( $"{bodyName} {shape.ShapeType} {string.Join( " ", shape.Tags.TryGetAll().Order() )}", shape.IsTrigger );
		}
	}

	static PhysicsGroup Setup( PhysicsWorld world, Model model, Transform transform, PhysicsMotionType type )
	{
		var group = world._world.SetupPhysicsFromModel( model, transform, type );
		foreach ( var shape in group?.Bodies.SelectMany( x => x.Shapes ) ?? [] )
			Box3dBodyTests.SetMaterial( shape );

		for ( int i = 0; i < group?.BodyCount; i++ )
		{
			var position = transform.PointToWorld( model.Physics.Parts[i].Transform.Position );
			Assert.IsTrue( group.GetBody( i ).Position.AlmostEqual( position, 0.01f ) );
		}

		return group;
	}

	static Model Shapes( bool mesh )
	{
		var random = new Random( 5 );
		var points = new Vector3[20];
		for ( int i = 0; i < points.Length; i++ )
			points[i] = new Vector3( random.Float( -1, 1 ), random.Float( -1, 1 ), random.Float( -1, 1 ) ).Normal * 9;

		var builder = Model.Builder;
		builder.AddBody( 12, boneName: "Root" ).SetDamping( 0.1f, 0.4f )
			.AddSphere( new Sphere( new Vector3( 2, 3, 4 ), 6 ) )
			.AddCapsule( new Capsule( Vector3.Zero, new Vector3( 15, 0, 5 ), 3 ) );
		builder.AddBody( 0, boneName: "box" ).SetBindPose( new Transform( new Vector3( 40, 5, 10 ), Rotation.From( 20, 30, 40 ) ) )
			.AddBox( new Vector3( 4, 6, 8 ), new Transform( Vector3.Up * 3, Rotation.FromYaw( 20 ) ) );
		var hull = builder.AddBody( 3, boneName: "hull" ).SetInertiaScale( 2 ).SetBindPose( new Transform( new Vector3( -40, 5, 20 ), Rotation.From( -20, 130, 0 ) ) )
			.AddHull( points );
		if ( mesh )
			hull.AddMesh( [new( -20, -20, 0 ), new( 20, -20, 0 ), new( 20, 20, 5 ), new( -20, 20, 0 )], [0u, 1, 2, 0, 2, 3], [] );
		return builder.Create();
	}

	[TestMethod]
	[DataRow( PhysicsMotionType.Dynamic )]
	[DataRow( PhysicsMotionType.Static )]
	[DataRow( PhysicsMotionType.Keyframed )]
	public void GroupsMatchNative( PhysicsMotionType type )
	{
		var model = Shapes( type != PhysicsMotionType.Dynamic );
		var recording = new PhysicsRecording();
		foreach ( var transform in Transforms )
		{
			recording.Run( ( world, r ) =>
			{
				Box3dBodyTests.AddGround( world );
				var group = Setup( world, model, transform.WithPosition( transform.Position + Vector3.Up * 80 ), type );
				Add( r, "created", group );
				Assert.AreEqual( group.GetBody( 1 ), group.GetBody( "BOX" ) );
				Assert.AreEqual( group.GetBody( 0 ), group.GetBody( "" ) );
				Assert.AreEqual( group.GetBody( 0 ), group.GetBody( (string)null ) );
				Assert.IsNull( group.GetBody( "missing" ) );

				Box3dBodyTests.Steps( world, 40 );
				Add( r, "fell", group );

				group.Velocity = new Vector3( 20, 10, 50 );
				group.AddVelocity( Vector3.Up * 30 );
				group.AngularVelocity = new Vector3( 0, 1, 2 );
				group.AddAngularVelocity( Vector3.Forward );
				group.LinearDamping = 0.2f;
				group.AngularDamping = 0.3f;
				Add( r, "pushed", group );
				Box3dBodyTests.Steps( world, 10 );
				Add( r, "flew", group );

				group.Mass = 50;
				Add( r, "heavier", group );
				group.RebuildMass();
				Add( r, "rebuilt", group );

				group.Sleeping = true;
				Add( r, "asleep", group );
				group.Sleeping = false;
				Add( r, "awake", group );

				group.GetBody( 0 ).Remove();
				Add( r, "without root", group );
				Assert.IsNull( group.GetBody( "root" ) );

				var body = group.GetBody( 1 );
				group.Remove();
				Assert.IsFalse( group.IsValid() );
				Assert.IsFalse( body.IsValid() );
				world.Step( 1 / 60f );
			} );
		}
		recording.Check( 0.005f, $"{nameof( GroupsMatchNative )}.{type}" );
	}

	static readonly (string Name, Action<ModelBuilder, Transform, Transform> Add)[] Joints =
	[
		("ball", ( b, f1, f2 ) => b.AddBallJoint( 0, 1, f1, f2 )),
		("ball with limits", ( b, f1, f2 ) => b.AddBallJoint( 0, 1, f1, f2 ).WithSwingLimit( 25 ).WithTwistLimit( -10, 20 ).WithFriction( 50 )),
		("ball with a motor", ( b, f1, f2 ) => b.AddBallJoint( 0, 1, f1, f2 ).WithTargetVelocity( new Vector3( 1, 2, 3 ) ).WithMaxTorque( 20000 )),
		("ball with a spring", ( b, f1, f2 ) => b.AddBallJoint( 0, 1, f1, f2 ).WithTargetRotation( Rotation.From( 10, 20, 30 ) ).WithFrequency( 4 ).WithDampingRatio( 0.5f )),
		("hinge", ( b, f1, f2 ) => b.AddHingeJoint( 0, 1, f1, f2, true )),
		("hinge with limits", ( b, f1, f2 ) => b.AddHingeJoint( 0, 1, f1, f2 ).WithTwistLimit( -15, 30 ).WithFriction( 100 )),
		("hinge with a motor", ( b, f1, f2 ) => b.AddHingeJoint( 0, 1, f1, f2 ).WithTargetVelocity( new Vector3( 1, 0, 2 ) ).WithMaxTorque( 20000 )),
		("hinge with a spring", ( b, f1, f2 ) => b.AddHingeJoint( 0, 1, f1, f2 ).WithTargetAngle( 30 ).WithFrequency( 5 ).WithDampingRatio( 0.7f )),
		("slider", ( b, f1, f2 ) => b.AddSliderJoint( 0, 1, f1, f2 ).WithLimit( -12, 8 ).WithFriction( 10 )),
		("slider with a motor", ( b, f1, f2 ) => b.AddSliderJoint( 0, 1, f1, f2 ).WithTargetVelocity( new Vector3( 10, 0, 20 ) ).WithMaxForce( 5000 )),
		("slider with a spring", ( b, f1, f2 ) => b.AddSliderJoint( 0, 1, f1, f2 ).WithTargetPosition( -6 ).WithFrequency( 5 ).WithDampingRatio( 1 )),
		("fixed", ( b, f1, f2 ) => b.AddFixedJoint( 0, 1, f1, f2 )),
		("soft", ( b, f1, f2 ) => b.AddFixedJoint( 0, 1, f1, f2 ).WithLinearFrequency( 6 ).WithLinearDamping( 0.7f ).WithAngularFrequency( 8 ).WithAngularDamping( 0.8f )),
		("breakable", ( b, f1, f2 ) => b.AddFixedJoint( 0, 1, f1, f2 ).WithLinearStrength( 5000 ).WithAngularStrength( 100000 ))
	];

	/// <summary>
	/// Two bodies and a compiled joint between them, swinging from the first body held still.
	/// </summary>
	[TestMethod]
	public void GroupJointsMatchNative()
	{
		var recording = new PhysicsRecording();
		foreach ( var (name, add) in Joints )
		{
			var builder = Model.Builder;
			builder.AddBody( 5, boneName: "a" ).AddBox( new Vector3( 5, 5, 5 ) );
			builder.AddBody( 2, boneName: "b" ).SetBindPose( new Transform( new Vector3( 30, 0, 0 ), Rotation.FromYaw( 15 ) ) ).AddBox( new Vector3( 8, 4, 2 ) );
			var middle = new Transform( new Vector3( 15, 0, 0 ), Rotation.From( 20, 40, 10 ) );
			add( builder, middle, new Transform( new Vector3( 30, 0, 0 ), Rotation.FromYaw( 15 ) ).ToLocal( middle ) );
			var model = builder.Create();

			foreach ( var transform in Transforms )
			{
				recording.Run( ( world, r ) =>
				{
					var group = Setup( world, model, transform, PhysicsMotionType.Dynamic );
					Assert.AreEqual( 1, group._group.JointCount );
					var joint = group._group.GetJoint( 0 );
					Assert.AreEqual( group.GetBody( 0 ), joint.Body1 );
					Assert.AreEqual( group.GetBody( 1 ), joint.Body2 );
					r.Add( $"{name} {joint.JointType} collides", joint.Collisions );
					r.Add( $"{name} strength", joint.Strength, joint.AngularStrength );
					joint.GetLocalFrameA( out var positionA, out var rotationA );
					joint.GetLocalFrameB( out var positionB, out var rotationB );
					r.Add( $"{name} frame a", positionA );
					r.Add( $"{name} frame b", positionB );
					r.Add( $"{name} turn a", rotationA.Forward );
					r.Add( $"{name} turn b", rotationB.Forward );

					group.GetBody( 0 ).BodyType = PhysicsBodyType.Static;
					for ( int i = 0; i < 2; i++ )
					{
						Box3dBodyTests.Steps( world, 30 );
						Add( r, $"{name} scale {transform.UniformScale} {i}", group );
					}
				} );
			}
		}
		recording.Check( 0.01f );
	}

	/// <summary>
	/// A joint is left out when it can't do anything.
	/// </summary>
	[TestMethod]
	public void StillGroupsHaveNoJoints()
	{
		var builder = Model.Builder;
		for ( int i = 0; i < 2; i++ )
			builder.AddBody( 1, boneName: $"{i}" ).AddSphere( new Sphere( Vector3.Zero, 4 ) );
		builder.AddBallJoint( 0, 1 );
		var model = builder.Create();

		PhysicsRecording.Compare( ( world, r ) =>
		{
			foreach ( var type in Enum.GetValues<PhysicsMotionType>().Where( x => x != PhysicsMotionType.Invalid ) )
				Add( r, $"{type}", Setup( world, model, Transform.Zero, type ) );
		} );
	}

	[TestMethod]
	public void EmptyModelHasNoGroup() => PhysicsRecording.Compare( ( world, r ) =>
		r.Add( "group", world.SetupPhysicsFromModel( Model.Builder.Create(), PhysicsMotionType.Dynamic ) is not null ) );

	[TestMethod]
	public void MissingResourceHasNoGroup() => PhysicsRecording.Compare( ( world, r ) =>
		r.Add( "group", world._world.SetupPhysicsFromResource( "box3d_tests/missing.vphys", Transform.Zero, PhysicsMotionType.Static ) is not null ) );
}
