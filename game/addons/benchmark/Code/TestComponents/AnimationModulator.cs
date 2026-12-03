using Sandbox;
using System;

public sealed class AnimationModulator : Component, Component.ExecuteInEditor
{
	[RequireComponent]
	private SkinnedModelRenderer _body { get; set; }

	[RequireComponent]
	private Dresser _dresser { get; set; }

	[Property]
	public Vector3 WhishVelocity { get; set; }

	[Property]
	public bool Clothing { get; set; } = false;

	private float _phaseOffsetX;
	private float _phaseOffsetY;
	private float _phaseOffsetZ;
	private float _phaseOffsetDuck;
	private TimeUntil _keepMovingUntil;

	protected override void OnStart()
	{
		_phaseOffsetX = Random.Shared.Float( 0f, MathF.PI * 2f );
		_phaseOffsetY = Random.Shared.Float( 0f, MathF.PI * 2f );
		_phaseOffsetZ = Random.Shared.Float( 0f, MathF.PI * 2f );
		_phaseOffsetDuck = Random.Shared.Float( 0f, MathF.PI * 2f );

		if ( Clothing )
		{
			_dresser.Randomize();
		}
	}

	protected override void OnUpdate()
	{
		var sinX = MathF.Sin( Time.Now * 2.0f + _phaseOffsetX ) * 50.0f;
		var sinY = MathF.Sin( Time.Now * 1.5f + _phaseOffsetY ) * 50.0f;
		var sinZ = MathF.Sin( Time.Now * 1.0f + _phaseOffsetZ ) * 50.0f;

		WhishVelocity = new Vector3( sinX, sinY, sinZ );

		// The Human graph blends to Idle at 10 units/s. The sinusoidal inputs can dip
		// below that briefly as they reverse direction, without the character stopping.
		const float idleSpeed = 10f;
		var groundSpeed = WhishVelocity.WithZ( 0 ).Length;
		if ( groundSpeed > idleSpeed )
			_keepMovingUntil = 0.25f;
		else if ( _keepMovingUntil > 0f )
			groundSpeed = idleSpeed + 1f;

		var parameters = _body.Animation.Parameters;
		parameters.Set( "wish_groundspeed", groundSpeed );
		parameters.Set( "move_x", _body.WorldRotation.Forward.Dot( WhishVelocity ) );
		parameters.Set( "move_y", _body.WorldRotation.Right.Dot( WhishVelocity ) );
		parameters.Set( "move_z", WhishVelocity.z );
		parameters.Set( "duck", (MathF.Sin( Time.Now + _phaseOffsetDuck ) + 1.0f) * 0.5f );
	}
}
