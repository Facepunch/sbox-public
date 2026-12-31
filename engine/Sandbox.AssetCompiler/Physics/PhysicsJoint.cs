namespace Sandbox.AssetCompiler.Physics;

/// <summary>What one body does relative to another, or to the world.</summary>
abstract record PhysicsJoint
{
	/// <summary>The <see cref="Parent"/> of a joint that holds its child to the world.</summary>
	public const string World = "!fixed";

	/// <summary>The body it's on, by its bone, or <see cref="World"/>.</summary>
	public string Parent { get; init; } = "";

	/// <summary>The body it holds, by its bone.</summary>
	public string Child { get; init; } = "";

	/// <summary>Where it is, relative to its parent. In the bind pose it's at rest.</summary>
	public Transform Anchor { get; init; } = Transform.Zero;

	/// <summary>The two bodies collide with each other.</summary>
	public bool Collides { get; init; }

	/// <summary>The force that breaks it, or zero for one that doesn't.</summary>
	public float LinearStrength { get; init; }

	/// <summary>The torque that breaks it, or zero for one that doesn't.</summary>
	public float AngularStrength { get; init; }

	/// <inheritdoc cref="PhysicsShape.Node"/>
	public string Node { get; init; }

	/// <inheritdoc cref="PhysicsShape.Resized"/>
	internal virtual PhysicsJoint Resized( in ScaleAndMirror by, Transform? bone ) => this with { Anchor = by.Child( Anchor, bone ) };

	/// <summary>What a rotation relative to its anchor is once it's resized.</summary>
	private protected Rotation Resized( in ScaleAndMirror by, Transform? bone, Rotation rotation )
	{
		var anchor = bone?.ToWorld( Anchor ) ?? Anchor;
		return by.Transform( anchor ).ToLocal( by.Transform( anchor.ToWorld( new( Vector3.Zero, rotation ) ) ) ).Rotation;
	}
}

/// <summary>Only says that two bodies belong together.</summary>
sealed record NullJoint : PhysicsJoint;

/// <summary>Turns any way about its anchor.</summary>
sealed record SphericalJoint : PhysicsJoint;

/// <summary>Holds bodies still, or springs back when it has a frequency.</summary>
sealed record WeldJoint : PhysicsJoint
{
	/// <summary>How fast it springs back into place, in cycles a second. Zero doesn't give.</summary>
	public float LinearFrequency { get; init; }

	public float LinearDampingRatio { get; init; }

	public float MaxForce { get; init; }

	/// <summary>How fast it springs back to its angle, in cycles a second. Zero doesn't give.</summary>
	public float AngularFrequency { get; init; }

	public float AngularDampingRatio { get; init; }

	public float MaxTorque { get; init; }
}

/// <summary>A joint that things turn or slide on, which slows them down.</summary>
abstract record FrictionJoint : PhysicsJoint
{
	/// <summary>What fraction of the child's weight it can hold up.</summary>
	public float Friction { get; init; }
}

/// <summary>Slides along its anchor's X axis.</summary>
sealed record PrismaticJoint : FrictionJoint
{
	/// <summary>How far, in inches.</summary>
	public (float Min, float Max)? Limit { get; init; }
}

/// <summary>Turns about its anchor's Z axis.</summary>
sealed record RevoluteJoint : FrictionJoint
{
	/// <summary>How far, in degrees. This can be anywhere as long as it's less than a full turn from one end to the other.</summary>
	public (float Min, float Max)? Limit { get; init; }

	internal override PhysicsJoint Resized( in ScaleAndMirror by, Transform? bone )
	{
		var resized = (RevoluteJoint)base.Resized( by, bone );
		if ( Limit is not { } limit ) return resized;
		var (from, to) = (Resized( by, bone, Rotation.FromYaw( limit.Min ) ).Yaw(), Resized( by, bone, Rotation.FromYaw( limit.Max ) ).Yaw());
		return resized with { Limit = (MathF.Min( from, to ), MathF.Max( from, to )) };
	}
}

/// <summary>Swings any way about its anchor within a cone, and twists.</summary>
sealed record ConicalJoint : FrictionJoint
{
	/// <summary>How far it swings from the middle of the cone, in degrees.</summary>
	public float? SwingLimit { get; init; }

	/// <summary>Turns the middle of the cone away from the anchor.</summary>
	public Angles SwingOffset { get; init; }

	/// <summary>How far it twists, in degrees.</summary>
	public (float Min, float Max)? TwistLimit { get; init; }

	internal override PhysicsJoint Resized( in ScaleAndMirror by, Transform? bone ) =>
		(ConicalJoint)base.Resized( by, bone ) with { SwingOffset = Resized( by, bone, SwingOffset ).Angles() };
}
