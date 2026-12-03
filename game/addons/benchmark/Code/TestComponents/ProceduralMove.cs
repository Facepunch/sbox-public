using System;

public sealed class ProceduralMove : Component
{
	[Property]
	public Vector3 MoveVector { get; set; }

	[Property]
	public Angles RotationSpeed { get; set; }

	[Property]
	public float Speed { get; set; } = 1.0f;

	[Property]
	public bool RandomizeMovement { get; set; } = false;

	Transform StartTransform;

	protected override void OnStart()
	{
		StartTransform = Transform.World;

		if ( RandomizeMovement )
		{
			MoveVector = new Vector3(
				Random.Shared.Float( -MoveVector.x, MoveVector.x ),
				Random.Shared.Float( -MoveVector.y, MoveVector.y ),
				Random.Shared.Float( -MoveVector.z, MoveVector.z )
			);
			Speed = Random.Shared.Float( Speed * 0.5f, Speed * 1.5f );
		}
	}

	protected override void OnFixedUpdate()
	{
		var pos = MoveVector * (1 + MathF.Sin( Time.Now * Speed )) * 0.5f;
		WorldPosition = StartTransform.Position + pos;

		if ( RotationSpeed != default )
		{
			WorldRotation *= RotationSpeed * Time.Delta;
		}
	}
}
