namespace Sandbox.AssetCompiler.Physics;

/// <summary>A joint once its bodies are known.</summary>
sealed class PhysicsJointFrames
{
	/// <summary>Inches per second squared.</summary>
	const float Gravity = 360;

	public PhysicsJoint Joint { get; }

	/// <summary>Zero as well when it's the world.</summary>
	public int Parent { get; }

	public int Child { get; }

	public bool IsFixedToWorld { get; }

	/// <summary>Where it is on its parent.</summary>
	public Transform ParentFrame { get; }

	/// <summary>Where it is on its child.</summary>
	public Transform ChildFrame { get; }

	/// <summary>In radians.</summary>
	public (float Min, float Max) Twist { get; }

	/// <summary>In radians.</summary>
	public float Swing { get; }

	public (float Min, float Max) Slide { get; }

	/// <summary>What it resists being moved with.</summary>
	public float MaxForce { get; }

	/// <summary>What it resists being turned with.</summary>
	public float MaxTorque { get; }

	public PhysicsJointFrames( PhysicsJoint joint, PhysicsBody parent, PhysicsBody child, List<PhysicsBody> bodies, float[] densities )
	{
		Joint = joint;
		IsFixedToWorld = parent is null;
		Parent = Math.Max( 0, bodies.IndexOf( parent ) );
		Child = bodies.IndexOf( child );

		var anchor = joint.Anchor.WithScale( 1 );
		ParentFrame = anchor;
		ChildFrame = child.Bind.ToLocal( parent?.Bind.ToWorld( anchor ) ?? anchor );
		if ( joint is FrictionJoint { Friction: var friction } ) (MaxForce, MaxTorque) = Resistance( child, densities, ChildFrame.Position, friction );

		switch ( joint )
		{
			case WeldJoint weld:
				(MaxForce, MaxTorque) = (weld.MaxForce, weld.MaxTorque);
				break;
			case PrismaticJoint { Limit: { } limit }:
				Slide = limit;
				break;
			case RevoluteJoint { Limit: { } limit }:
				Twist = Radians( limit );

				// The engine measures turns from half way around either way, so the middle has to be where it starts
				if ( parent is null || Twist.Min >= Twist.Max ) break;
				ParentFrame = anchor.WithRotation( anchor.Rotation * Rotation.FromYaw( limit.Min + 0.5f * (limit.Max - limit.Min) ) );
				var half = 0.5f * (Twist.Max - Twist.Min);
				Twist = (-half, half);
				break;
			case ConicalJoint cone:
				ChildFrame = ChildFrame.WithRotation( ChildFrame.Rotation * Rotation.From( -cone.SwingOffset.pitch, -cone.SwingOffset.yaw, -cone.SwingOffset.roll ) );
				Swing = (cone.SwingLimit ?? 0).DegreeToRadian();
				Twist = Radians( cone.TwistLimit ?? default );
				break;
		}

		static (float, float) Radians( (float Min, float Max) degrees ) => (degrees.Min.DegreeToRadian(), degrees.Max.DegreeToRadian());
	}

	/// <summary>The force and torque that hold up part of a body's weight.</summary>
	static (float Force, float Torque) Resistance( PhysicsBody body, float[] densities, Vector3 anchor, float friction )
	{
		var (mass, center, trace) = body.Weigh( densities );
		if ( mass <= 0 ) return default;
		var lever = MathF.Max( MathF.Sqrt( trace / (3 * mass) ), anchor.Distance( center ) );
		return (friction * mass * Gravity, friction * mass * Gravity * lever);
	}
}
