namespace Sandbox;

public sealed partial class PlayerController : Component
{
	/// <summary>
	/// The direction we're looking in input space.
	/// </summary>
	[Sync( SyncFlags.Interpolate )]
	public Angles EyeAngles { get; set; }

	/// <summary>
	/// The player's eye position, in first person mode
	/// </summary>
	public Vector3 EyePosition => EyeTransform.Position;

	/// <summary>
	/// The player's eye transform, in first person mode
	/// </summary>
	public Transform EyeTransform { get; private set; }

	/// <summary>
	/// True if this player is ducking
	/// </summary>
	[Sync]
	public bool IsDucking { get; set; }

	/// <summary>
	/// The distance from the top of the head to the closest ceiling.
	/// </summary>
	public float Headroom { get; set; }


	static readonly ProfileScope CpuPreInput = new( "PlayerController.PreInput" );
	static readonly ProfileScope CpuLook = new( "PlayerController.Look" );
	static readonly ProfileScope CpuCameraInput = new( "PlayerController.CameraInput" );
	static readonly ProfileScope CpuAnimation = new( "PlayerController.Animation" );
	static readonly ProfileScope CpuHeadroom = new( "PlayerController.Headroom" );
	static readonly ProfileScope CpuInputMove = new( "PlayerController.InputMove" );
	bool _wasUsingLookControls;

	protected override void OnUpdate()
	{
		UpdateGroundEyeRotation();

		if ( Scene.IsEditor )
			return;

		UpdateEyeTransform();

		if ( !IsProxy )
		{
			using ( CpuPreInput.Start() ) GameObject.RunEvent<IEvents>( x => x.PreInput() );

			var useLookControls = UseInputControls && UseLookControls;
			var stoppedLookControls = _wasUsingLookControls && !useLookControls;
			_wasUsingLookControls = useLookControls;

			if ( useLookControls )
			{
				using var look = CpuLook.Start();
				UpdateEyeAngles();
				UpdateEyeTransform();
				UpdateLookAt();
			}
			else if ( stoppedLookControls )
			{
				// Release the old interaction once; custom controls may manage new ones while we're off.
				Tooltips.Clear();
				StopPressing();
				SwitchHovered( null );
			}

			using ( CpuCameraInput.Start() ) UpdateCameraInput();

			UpdateEyeTransform();
		}

		if ( UseAnimatorControls && Renderer.IsValid() )
		{
			using var animation = CpuAnimation.Start();
			UpdateAnimation( Renderer );
		}
	}

	protected override void OnFixedUpdate()
	{
		if ( Scene.IsEditor ) return;
		// Seats disable the body, so mode changes cannot rely on physics callbacks alone.
		if ( !Body.Enabled ) ChooseBestMoveMode();

		using ( CpuHeadroom.Start() )
		{
			if ( !TracedThisFrame( _headroomTraceTime ) ) UpdateHeadroom();
			UpdateFalling();
		}

		prevPosition = WorldPosition;

		if ( IsProxy ) return;
		if ( !UseInputControls ) return;

		using var inputMove = CpuInputMove.Start();
		InputMove();
		if ( !string.IsNullOrWhiteSpace( DuckButton ) )
			UpdateDuckInput( Input.Down( DuckButton ) );
		InputJump();

		UpdateEyeTransform();
	}

	double _headroomTraceTime = -1;

	void UpdateHeadroom()
	{
		_headroomTraceTime = Scene.TimeNow;
		var up = UpDirection;
		var tr = TraceBody( WorldPosition + up * CurrentHeight * 0.5f, WorldPosition + up * (100 + CurrentHeight * 0.5f), 0.75f, 0.5f );
		Headroom = tr.Distance;
	}

	bool _wasFalling = false;
	float fallDistance = 0;
	Vector3 prevPosition;
	Vector3 _fallVelocity;

	void UpdateFalling()
	{
		if ( Mode is null || !Mode.AllowFalling )
		{
			_wasFalling = false;
			fallDistance = 0;
			return;
		}

		if ( !IsOnGround || _wasFalling )
		{
			var fallDelta = WorldPosition - prevPosition;
			var fallDistanceDelta = fallDelta.Dot( UpDirection );
			if ( fallDistanceDelta < 0.0f )
			{
				_wasFalling = true;
				fallDistance -= fallDistanceDelta;
			}
		}

		// The ground stops the body in the step we land, so keep the velocity from the last airborne step.
		if ( !IsOnGround )
			_fallVelocity = Velocity;

		if ( IsOnGround )
		{
			if ( _wasFalling && fallDistance > 1.0f )
			{
				var impactVelocity = _fallVelocity;
				IEvents.PostToGameObject( GameObject, x => x.OnLanded( fallDistance, impactVelocity ) );

				// play land sounds
				if ( EnableFootstepSounds )
				{
					var volume = Velocity.Length.Remap( 50, 800, 0.5f, 5 );
					var vel = Velocity.Length;

					PlayFootstepSound( WorldPosition, volume, 0 );
					PlayFootstepSound( WorldPosition, volume, 1 );
				}
			}

			_wasFalling = false;
			fallDistance = 0;
		}
	}

	Transform localGroundTransform;
	int groundHash;

	void UpdateGroundEyeRotation()
	{
		if ( GroundObject is null )
		{
			groundHash = default;
			return;
		}

		if ( !RotateWithGround )
		{
			groundHash = default;
			return;
		}

		var hash = HashCode.Combine( GroundObject );

		// Get out transform locally to the ground object
		var localTransform = GroundObject.WorldTransform.ToLocal( WorldTransform );

		// Work out the rotation delta chance since last frame
		var delta = localTransform.Rotation.Inverse * localGroundTransform.Rotation;

		// we only care about the yaw
		var deltaYaw = delta.Angles().yaw;

		//DebugDrawSystem.Current.Text( WorldPosition, $"{delta.Angles().yaw}" );

		// If we're on the same ground and we've rotated
		if ( hash == groundHash && deltaYaw != 0 )
		{
			// rotate the eye angles
			EyeAngles = EyeAngles.WithYaw( EyeAngles.yaw + deltaYaw );

			// rotate the body to avoid it animating to the new position
			if ( UseAnimatorControls && Renderer.IsValid() )
			{
				Renderer.WorldRotation *= new Angles( 0, deltaYaw, 0 );
			}
		}

		// Keep for next frame
		groundHash = hash;
		localGroundTransform = localTransform;
	}



}
