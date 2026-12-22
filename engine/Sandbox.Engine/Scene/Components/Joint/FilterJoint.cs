namespace Sandbox;

/// <summary>Suppresses collisions between two bodies while <see cref="Joint.EnableCollision"/> is off (the default).</summary>
[Expose]
[Title( "Physics Filter" )]
[Category( "Physics" )]
[Icon( "do_not_touch" )]
public sealed class PhysicsFilter : Joint
{
	protected override PhysicsJoint CreateJoint( PhysicsPoint point1, PhysicsPoint point2 )
	{
		var joint = PhysicsJoint.CreateFilter( point1.Body, point2.Body );
		if ( joint.IsValid() )
			point1.Body.ResetProxy();

		return joint;
	}

	protected override void DestroyJoint()
	{
		var body = Body1;
		base.DestroyJoint();

		if ( body.IsValid() )
			body.ResetProxy();
	}
}
