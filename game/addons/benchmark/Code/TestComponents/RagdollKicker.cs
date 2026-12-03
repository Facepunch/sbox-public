using System;

/// <summary>
/// Periodically applies a random horizontal impulse to keep ragdolls moving
/// rather than settling and going to sleep.
/// </summary>
public sealed class RagdollKicker : Component
{
	[Property] public float Force { get; set; } = 300f;
	[Property] public float AngularForce { get; set; } = 8f;
	[Property] public float Interval { get; set; } = 0.5f;

	float _nextKick;

	protected override void OnStart()
	{
		_nextKick = Time.Now + Random.Shared.Float( 0f, Interval );
	}

	protected override void OnFixedUpdate()
	{
		if ( Time.Now < _nextKick ) return;
		_nextKick = Time.Now + Interval;

		foreach ( var rb in GetComponentsInChildren<Rigidbody>( true ) )
		{
			if ( rb.PhysicsBody is not { } body ) continue;

			// Random direction per bone so forces are uneven, creating torque and tumbling
			var boneKick = new Vector3(
				Random.Shared.Float( -1f, 1f ),
				Random.Shared.Float( -1f, 1f ),
				Random.Shared.Float( 0f, 2f )
			).Normal * Force;

			var spin = new Vector3(
				Random.Shared.Float( -1f, 1f ),
				Random.Shared.Float( -1f, 1f ),
				Random.Shared.Float( -1f, 1f )
			).Normal * AngularForce;


			body.ApplyImpulse( boneKick * body.Mass );
			body.ApplyAngularImpulse( spin * body.Mass );
		}
	}
}
