// Preserve the photographer's framing between sessions, independent of the player camera.
internal sealed partial class PhotoModeSystem
{
	internal PhotoCameraSettings Camera { get; private set; } = new();

	CameraComponent _camera;
	Transform _previousTransform;
	float _previousFov;
	bool _hadUi, _hadViewer, _hadFirstPerson;

	Vector3 _position;
	Rotation _rotation;
	Vector3 _targetPosition;
	Angles _angles;
	float _startLength;
	bool _hasView;

	// The sensor is 24 mm high regardless of the viewport aspect ratio.
	float HalfSensor => _camera.FovAxis == CameraComponent.Axis.Vertical ? 12f : 12f * Screen.Aspect;
	float FieldOfView => 2f * MathF.Atan( HalfSensor / Camera.FocalLength ).RadianToDegree();

	void TakeCamera( CameraComponent camera )
	{
		_camera = camera;
		_previousTransform = camera.WorldTransform;
		_previousFov = camera.FieldOfView;
		_hadUi = camera.RenderExcludeTags.Has( "ui" );
		_hadViewer = camera.RenderExcludeTags.Has( "viewer" );
		_hadFirstPerson = camera.RenderExcludeTags.Has( "firstperson" );
		camera.RenderExcludeTags.Add( "ui" );

		if ( !_hasView )
		{
			var view = camera.View;
			Camera.FocalLength = HalfSensor / MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f );
			Camera.Roll = view.Rotation.Angles().roll;
			_startLength = Camera.FocalLength;
			_position = view.Position;
			_rotation = view.Rotation;
			_targetPosition = _position - _rotation.Forward * 50;
			_hasView = true;
		}
		else
		{
			_targetPosition = _position;
		}

		_angles = _rotation.Angles();
	}

	void ReleaseCamera()
	{
		if ( _camera.IsValid() )
		{
			_camera.RenderExcludeTags.Set( "ui", _hadUi );
			_camera.RenderExcludeTags.Set( "viewer", _hadViewer );
			_camera.RenderExcludeTags.Set( "firstperson", _hadFirstPerson );
			_camera.WorldTransform = _previousTransform;
			_camera.FieldOfView = _previousFov;
		}

		_camera = null;
	}

	void UpdateCamera()
	{
		if ( _overlay.Editing )
		{
			// Stop any pending smoothed movement while the controls are open.
			_targetPosition = _position;
			_angles = _rotation.Angles();
			_angles.roll = Camera.Roll;
			_rotation = _angles.ToRotation();
		}
		else
		{
			Fly();

			if ( Input.Pressed( "attack1" ) )
				Game.TakeScreenshot();
		}

		_camera.WorldPosition = _position;
		_camera.WorldRotation = _rotation;
		_camera.FieldOfView = FieldOfView;
		_camera.RenderExcludeTags.Remove( "viewer" );
		_camera.RenderExcludeTags.Add( "firstperson" );
	}

	void Fly()
	{
		var adjustingLens = Input.Down( "attack2" );
		if ( adjustingLens )
		{
			Camera.FocalLength *= MathF.Exp( -Input.MouseDelta.y * 0.004f );
			Camera.Roll = (Camera.Roll + Input.MouseDelta.x * 0.15f).Clamp( -180, 180 );
		}
		else if ( !Input.Released( "attack2" ) )
		{
			_angles += Input.AnalogLook * (FieldOfView / 80);
		}

		if ( Input.Pressed( "reload" ) )
		{
			if ( !adjustingLens )
				Camera.FocalLength = _startLength;

			Camera.Roll = 0;
		}

		_angles.roll = Camera.Roll;
		var dt = RealTime.Delta.Clamp( 0, 0.1f );
		var rotation = _angles.ToRotation();
		var speed = Camera.Speed.MeterToInch();
		if ( Input.Down( "run" ) )
			speed *= 6;
		else if ( Input.Down( "duck" ) )
			speed *= 0.1f;

		_targetPosition += rotation * Input.AnalogMove * speed * dt;

		float Fraction( float seconds ) => seconds <= 0 ? 1 : 1 - MathF.Exp( -dt / seconds );
		_position = _position.LerpTo( _targetPosition, Fraction( Camera.MoveSmoothing ) );
		_rotation = _rotation.SlerpTo( rotation, Fraction( Camera.LookSmoothing ) );
	}
}
