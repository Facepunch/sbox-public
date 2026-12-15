namespace Sandbox.Menu;

/// <summary>
/// Attached to each interactive prop in the Sandbox menu scene.
/// Maintains gentle zero-G drift and tumble when undisturbed, while yielding cleanly
/// to clicks, drags, punts, and gravity toggles.
/// </summary>
public sealed class MenuFloatingProp : Component
{
	public SandboxMenuScene MenuScene { get; set; }
	public Vector3 HomePosition { get; set; }
	public Vector3 DriftAxis { get; set; } = Vector3.Up;
	public float DriftAmplitude { get; set; } = 18f;
	public float DriftSpeed { get; set; } = 0.25f;
	public float DriftPhase { get; set; }
	public Vector3 BaseSpin { get; set; }
	public Rigidbody Body { get; set; }

	public bool IsGrabbed { get; set; }
	public TimeSince TimeSinceDisturbed { get; private set; } = 10f;

	public void MarkDisturbed()
	{
		TimeSinceDisturbed = 0f;
	}

	protected override void OnFixedUpdate()
	{
		if ( !Body.IsValid() )
			return;

		var zeroG = MenuScene?.ZeroGravity ?? true;
		if ( Body.Gravity == zeroG )
			Body.Gravity = !zeroG;

		if ( IsGrabbed || !zeroG )
			return;

		var dt = Time.Delta;
		if ( dt <= 0f )
			return;

		// Soft boundary so flung props bounce back into the Flatgrass arena rather than disappearing forever.
		var pos = WorldPosition;
		var center = MenuScene?.FieldCenter ?? new Vector3( 0f, 0f, 260f );
		var offsetFromCenter = pos - center;
		var horizontalDist = new Vector2( offsetFromCenter.x, offsetFromCenter.y ).Length;

		if ( horizontalDist > 3700f )
		{
			var inward = new Vector3( -offsetFromCenter.x, -offsetFromCenter.y, 0f ).Normal;
			Body.Velocity += inward * (horizontalDist - 3700f) * 0.35f * dt;
		}

		if ( pos.z < 28f )
		{
			Body.Velocity += Vector3.Up * (28f - pos.z) * 3.5f * dt;
		}
		else if ( pos.z > 1050f )
		{
			Body.Velocity += Vector3.Down * (pos.z - 1050f) * 1.5f * dt;
		}

		// Gently guide undisturbed props along their slow ambient float & tumble path.
		if ( TimeSinceDisturbed > 3.5f )
		{
			var settle = ((TimeSinceDisturbed - 3.5f) / 3.0f).Clamp( 0f, 1f );
			var driftTarget = HomePosition + DriftAxis * MathF.Sin( Time.Now * DriftSpeed + DriftPhase ) * DriftAmplitude;
			var toTarget = driftTarget - pos;

			if ( toTarget.LengthSquared > 1f )
			{
				var desiredVel = toTarget.ClampLength( 60f ) * 0.2f;
				Body.Velocity = Vector3.Lerp( Body.Velocity, desiredVel, dt * 0.35f * settle );
			}

			Body.AngularVelocity = Vector3.Lerp( Body.AngularVelocity, BaseSpin, dt * 0.35f * settle );
		}
	}
}
