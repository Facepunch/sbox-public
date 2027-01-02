using System;
using System.Collections.Generic;
using System.Globalization;
using Sandbox.Physics;

namespace PhysicsTests;

/// <summary>
/// Joints in <see cref="Box3dWorld"/> move and read back like native ones did.
/// </summary>
[TestClass]
public class Box3dJointTests
{
	/// <summary>
	/// A chain of boxes hanging off the world, joined by whatever creates the joints.
	/// </summary>
	static (PhysicsBody[], PhysicsJoint[]) CreateChain( PhysicsWorld world, Func<PhysicsPoint, PhysicsPoint, int, PhysicsJoint> create )
	{
		var bodies = new PhysicsBody[6];
		var joints = new PhysicsJoint[6];
		var previous = world.Body;
		for ( int i = 0; i < bodies.Length; i++ )
		{
			var body = new PhysicsBody( world )
			{
				BodyType = PhysicsBodyType.Dynamic,
				Position = new Vector3( i * 24 + 12, 0, 200 ),
				AngularVelocity = new Vector3( 0.5f, 0.25f, 1 )
			};
			var shape = body.AddBoxShape( Vector3.Zero, Rotation.Identity, new Vector3( 10, 4, 4 ) );
			shape.Friction = 0.6f;
			shape._shape.Elasticity = 0.2f;

			// A rotation with exact components, engine2's fast math normalizes others differently in the last bit
			var axis = i % 2 == 0 ? Rotation.Identity : new Rotation( 0.5f, 0.5f, 0.5f, 0.5f );
			var a = new PhysicsPoint( previous, previous == world.Body ? new Vector3( 0, 0, 200 ) : new Vector3( 12, 0, 0 ), axis );
			var b = new PhysicsPoint( body, new Vector3( -12, 0, 0 ), axis );
			joints[i] = create( a, b, i );
			bodies[i] = body;
			previous = body;
		}

		return (bodies, joints);
	}

	static readonly Dictionary<string, Func<PhysicsPoint, PhysicsPoint, int, PhysicsJoint>> Kinds = new()
	{
		["fixed"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateFixed( a, b );
			if ( i % 2 == 1 ) (joint.SpringLinear, joint.SpringAngular) = (new PhysicsSpring( 8, 0.5f ), new PhysicsSpring( 5, 0.7f ));
			return joint;
		},
		["length"] = ( a, b, i ) => PhysicsJoint.CreateLength( a, b, 6 ),
		["spring"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateSpring( a, b, 1, 30 );
			joint.SpringLinear = new PhysicsSpring( 3, 0.3f, 10 );
			(joint.MinForce, joint.MaxForce) = (-5000, 20000);
			return joint;
		},
		["hinge"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateHinge( a, b );
			if ( i == 1 ) (joint.MinAngle, joint.MaxAngle) = (-30, 45);
			if ( i == 2 ) joint.SetAngularMotor( 3, 50000 );
			if ( i == 3 ) joint.SetAngularSpring( new Vector3( 0.5f, 4, 0.5f ) );
			if ( i == 4 ) joint.Friction = 0.5f;
			return joint;
		},
		["slider"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateSlider( a, b, -10, 20 );
			if ( i == 2 ) joint.SetLinearMotor( 20, 50000 );
			if ( i == 3 ) joint.SetTargetPosition( 5, 4, 0.5f );
			if ( i == 4 ) joint.Friction = 0.5f;
			return joint;
		},
		["ball"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateBallSocket( a, b );
			if ( i == 1 ) (joint.SwingLimit, joint.SwingLimitEnabled) = (new Vector2( 0, 30 ), true);
			if ( i == 2 ) (joint.TwistLimit, joint.TwistLimitEnabled) = (new Vector2( -20, 40 ), true);
			if ( i == 3 ) joint.SetTargetRotation( new Rotation( 0.5f, 0.5f, 0.5f, 0.5f ), 3, 0.5f );
			if ( i == 4 ) joint.SetMotorVelocity( new Vector3( 1, 2, 3 ), 50000 );
			if ( i == 5 ) joint.Friction = 0.5f;
			return joint;
		},
		["control"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateControl( a, b );
			(joint.LinearVelocity, joint.MaxVelocityForce) = (new Vector3( 5, 0, 1 ), 20000);
			(joint.AngularVelocity, joint.MaxVelocityTorque) = (new Vector3( 0, 1, 0 ), 20000);
			joint.LinearSpring = new PhysicsSpring( 3, 0.5f, 500000 );
			joint.AngularSpring = new PhysicsSpring( 2, 0.6f, 400000 );
			return joint;
		},
		["wheel"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateWheel( a, b );
			(joint.SuspensionHertz, joint.SuspensionDampingRatio) = (4, 0.5f);
			(joint.SuspensionLimits, joint.EnableSuspensionLimit) = (new Vector2( -5, 5 ), true);
			(joint.EnableSpinMotor, joint.SpinMotorSpeed, joint.MaxSpinTorque) = (true, 10, 50000);
			(joint.EnableSteering, joint.SteeringHertz, joint.SteeringDampingRatio, joint.MaxSteeringTorque) = (true, 2, 0.5f, 50000);
			(joint.SteeringLimits, joint.EnableSteeringLimit, joint.TargetSteeringAngle) = (new Vector2( -20, 20 ), true, 10);
			return joint;
		},
		["upright"] = ( a, b, i ) =>
		{
			var joint = PhysicsJoint.CreateUpright( a, b );
			(joint.Hertz, joint.DampingRatio, joint.MaxTorque) = (2, 0.5f, 100000);
			return joint;
		},
		["filter"] = ( a, b, i ) => PhysicsJoint.CreateFilter( a.Body, b.Body ),
	};

	/// <summary>
	/// Everything that can be read from a joint, private settings included.
	/// </summary>
	static IEnumerable<(string Name, object Value)> Read( PhysicsJoint joint )
	{
		foreach ( var target in new object[] { joint, joint._joint } )
		{
			foreach ( var property in target.GetType().GetProperties().OrderBy( x => x.Name ) )
			{
				if ( !property.CanRead || property.IsDefined( typeof( ObsoleteAttribute ), true ) ) continue;
				if ( property.PropertyType != typeof( float ) && property.PropertyType != typeof( bool ) && property.PropertyType != typeof( Vector2 )
					&& property.PropertyType != typeof( Vector3 ) && property.PropertyType != typeof( PhysicsSpring ) ) continue;

				// Box3D doesn't allow reading these from joints that aren't wheels
				if ( property.Name.StartsWith( "Wheel_" ) && joint is not Sandbox.Physics.WheelJoint ) continue;

				yield return (property.Name, property.GetValue( target ));
			}
		}

		yield return ("Type", joint.JointType);
		yield return ("LinearImpulse", joint.LinearImpulse);
		yield return ("AngularImpulse", joint.AngularImpulse);
		yield return ("Point1", joint.Point1.LocalPosition);
		yield return ("Point1 rotation", joint.Point1.LocalRotation);
		yield return ("Point2", joint.Point2.LocalPosition);
		yield return ("Point2 rotation", joint.Point2.LocalRotation);
	}

	static string Write( object value )
	{
		float[] values = value switch
		{
			float x => [x],
			bool x => [x ? 1 : 0],
			Vector2 x => [x.x, x.y],
			Vector3 x => [x.x, x.y, x.z],
			Rotation x => [x.x, x.y, x.z, x.w],
			PhysicsSpring x => [x.Frequency, x.Damping, x.Maximum],
			_ => null
		};
		return values is null ? value.ToString() : string.Join( ' ', values.Select( x => x.ToString( "G7", CultureInfo.InvariantCulture ) ) );
	}

	[TestMethod]
	[DataRow( "fixed" )]
	[DataRow( "length" )]
	[DataRow( "spring" )]
	[DataRow( "hinge" )]
	[DataRow( "slider" )]
	[DataRow( "ball" )]
	[DataRow( "control" )]
	[DataRow( "wheel" )]
	[DataRow( "upright" )]
	[DataRow( "filter" )]
	public void JointsMatchNative( string kind )
	{
		var recording = new PhysicsRecording();
		recording.Run( ( world, r ) =>
		{
			var (bodies, joints) = CreateChain( world, Kinds[kind] );

			for ( int i = 0; i <= 120; i++ )
			{
				if ( i > 0 ) world.Step( i / 60.0, 1 / 60f, 1 );

				if ( i % 20 == 0 )
				{
					for ( int b = 0; b < bodies.Length; b++ )
						r.Add( $"body {b} at step {i}", $"{Write( bodies[b].Position )} {Write( bodies[b].Rotation )}" );
				}

				if ( i is not (0 or 30) ) continue;

				foreach ( var values in joints.SelectMany( Read ).GroupBy( x => x.Name, x => x.Value ) )
					r.Add( $"{values.Key} at step {i}", string.Join( ' ', values.Select( Write ) ) );
			}

			// They hung or moved, rather than all falling the same way
			if ( kind is not ("filter" or "upright") )
				Assert.IsTrue( bodies[0].Position.z > 100 );
		} );
		recording.Check( 0.0005f, $"{nameof( JointsMatchNative )}.{kind}" );
	}

	[TestMethod]
	public void JointsBreakLikeNative() => PhysicsRecording.Compare( ( world, r ) =>
	{
		var (_, joints) = CreateChain( world, ( a, b, _ ) => PhysicsJoint.CreateFixed( a, b ) );
		var step = 0;
		var broken = 0;
		for ( int j = 0; j < joints.Length; j++ )
		{
			var index = j;
			joints[j].Strength = 1;
			joints[j].AngularStrength = 1;
			joints[j].OnBreak += () =>
			{
				broken++;
				r.Add( $"broken at step {step}", $"{index}" );
				if ( index == 0 ) throw new Exception( "test" );
				joints[index].Remove();
			};
		}

		for ( step = 1; step < 20; step++ )
			world.Step( step / 60.0, 1 / 60f, 1 );

		Assert.IsTrue( broken >= 6 );
		Assert.IsTrue( joints[0].IsValid );
		Assert.IsFalse( joints[1].IsValid );
	} );

	[TestMethod]
	public void RemovingABodyRemovesItsJoints()
	{
		var world = Box3dWorldTests.CreateWorld();
		var (bodies, joints) = CreateChain( world, ( a, b, _ ) => PhysicsJoint.CreateBallSocket( a, b ) );

		bodies[2].Remove();
		Assert.IsFalse( joints[2].IsValid );
		Assert.IsFalse( joints[3].IsValid );
		Assert.IsNull( joints[2].Body1 );
		Assert.IsTrue( joints[1].IsValid );
		Assert.IsTrue( joints[4].IsValid );

		joints[4].Remove();
		joints[4].Remove();
		Assert.IsFalse( joints[4].IsValid );
		world.Step( 1 / 60f );

		// The freed slots are used again
		var joint = PhysicsJoint.CreateBallSocket( bodies[0], bodies[5], Vector3.Zero );
		Assert.IsTrue( joint.IsValid );
		Assert.IsFalse( joints[2].IsValid );

		world.Delete();
		Assert.IsFalse( joint.IsValid );
		Assert.IsFalse( joints[0].IsValid );
	}
}
