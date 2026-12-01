using System;

public sealed class CharacterControllerTest : Component
{
	[RequireComponent]
	CharacterController Controller { get; set; }

	float sin;
	float speed;
	float dirspeed;

	protected override void OnEnabled()
	{
		sin = Random.Shared.Float( 0, 4 );
		speed = Random.Shared.Float( 40, 200 );
		dirspeed = Random.Shared.Float( -1.5f, 1.5f );
		base.OnEnabled();
	}

	protected override void OnFixedUpdate()
	{
		sin += Time.Delta * dirspeed;

		var Gravity = Vector3.Down * 900.0f;
		var WishVelocity = new Vector3( MathF.Sin( sin ), MathF.Cos( sin ), 0 ) * speed;



		if ( Controller.IsOnGround )
		{
			Controller.Velocity = Controller.Velocity.WithZ( 0 );
			Controller.Accelerate( WishVelocity );
			Controller.ApplyFriction( 4.0f );
		}
		else
		{
			Controller.Velocity += Gravity * Time.Delta * 0.5f;
			Controller.Accelerate( WishVelocity.ClampLength( 50 ) );
			Controller.ApplyFriction( 0.1f );
		}

		Controller.Move();

		if ( !Controller.IsOnGround )
		{
			Controller.Velocity += Gravity * Time.Delta * 0.5f;
		}
		else
		{
			Controller.Velocity = Controller.Velocity.WithZ( 0 );
		}

	}
}


public sealed class CharacterControllerText : Component
{
	[RequireComponent]
	TextRenderer TextRenderer { get; set; }

	protected override void OnFixedUpdate()
	{
		TextRenderer.Text = $"{Scene.GetAllComponents<CharacterControllerTest>().Count()} Controllers";
	}
}
