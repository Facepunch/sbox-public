using Sandbox.Utility;
using static Sandbox.Component;

internal sealed class FreeCamGameObjectSystem : GameObjectSystem<FreeCamGameObjectSystem>, ISceneStage
{
	public bool IsActive { get; set; }

	Vector3 position;
	Vector3 smoothPosition;

	Angles angles;
	Angles smoothAngles;
	float roll;

	float fov = 80;

	GameObject _ui;
	bool _changedTimeScale;

	/// <summary>
	/// Slows or pauses the game for the free camera. Only when playing alone, never with other players around.
	/// </summary>
	public void SetTimeScale( float timeScale )
	{
		if ( !Networking.IsHost || Connection.All.Count > 1 ) return;

		Scene.TimeScale = timeScale;
		_changedTimeScale = true;
	}

	public FreeCamGameObjectSystem( Scene scene ) : base( scene )
	{
	}

	void ISceneStage.Start()
	{
		if ( !IsActive )
			return;

		Input.Suppressed = true;
	}

	void StartFreeCamMode()
	{
		if ( !_ui.IsValid() )
		{
			_ui = new GameObject( true, "freecam_overlay" );
			_ui.Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
			var fc = _ui.AddComponent<FreeCamOverlay>();
			var sp = _ui.AddComponent<ScreenPanel>();
		}

		if ( _ui.IsValid() )
		{
			_ui.Enabled = true;
		}

		smoothPosition = Scene.Camera.WorldPosition;
		position = smoothPosition + Scene.Camera.WorldRotation.Backward * 50;
		angles = smoothAngles = Scene.Camera.WorldRotation;
		roll = angles.roll;
		angles.roll = smoothAngles.roll = 0;
		fov = Scene.Camera.FieldOfView;

		Scene.Camera.RenderExcludeTags.Add( "firstperson" );
		Scene.Camera.RenderExcludeTags.Add( "ui" );
	}

	void EndFreeCamMode()
	{
		if ( _ui.IsValid() )
		{
			_ui.Enabled = false;
		}

		// only put back what we changed
		if ( _changedTimeScale && Networking.IsHost ) Scene.TimeScale = 1;
		_changedTimeScale = false;

		Scene.Camera.RenderExcludeTags.Remove( "firstperson" );
		Scene.Camera.RenderExcludeTags.Remove( "ui" );
	}

	void ISceneStage.End()
	{
		if ( Game.IsOnMenu )
			return;

		if ( IsActive )
		{
			Input.Suppressed = false;
		}

		if ( Input.Keyboard.Pressed( "J" ) )
		{
			IsActive = !IsActive;

			if ( IsActive )
			{
				StartFreeCamMode();
			}
			else
			{
				EndFreeCamMode();
			}
		}

		if ( !IsActive )
			return;

		if ( _ui.IsValid() )
		{
			var fc = _ui.GetOrAddComponent<FreeCamOverlay>();
			fc.Update( Input.Down( "score" ) );

			UpdateCameraPosition( fc );
		}
	}

	void UpdateCameraPosition( FreeCamOverlay overlay )
	{
		var speed = 50;
		if ( Input.Down( "duck" ) ) speed = 5;
		if ( Input.Down( "run" ) ) speed = 300;

		if ( Input.Down( "attack2" ) )
		{
			fov += Input.MouseDelta.y * RealTime.Delta * 6.6f;
			fov = fov.Clamp( 0.1f, 175 );
			roll += Input.MouseDelta.x * RealTime.Delta * 6.6f;
		}
		else if ( !Input.Released( "attack2" ) )
		{
			var look = Input.AnalogLook * (fov / 80);
			look.roll = 0;
			angles += look;
		}

		if ( Input.Keyboard.Pressed( "R" ) )
		{
			if ( !Input.Down( "attack2" ) ) fov = Preferences.FieldOfView;
			roll = 0;
		}

		var velocity = angles.ToRotation() * Input.AnalogMove * speed;
		position += velocity * RealTime.SmoothDelta;

		smoothPosition = smoothPosition.LerpTo( position, MathF.Pow( RealTime.SmoothDelta * 16.0f, overlay.CameraSmoothing * 2.0f ) );
		Scene.Camera.WorldPosition = smoothPosition;

		smoothAngles = smoothAngles.LerpTo( angles, MathF.Pow( RealTime.SmoothDelta * 16.0f, overlay.CameraSmoothing * 2.0f ) );
		Scene.Camera.WorldRotation = smoothAngles.WithRoll( roll ) + new Angles( Noise.Fbm( 2, Time.Now * 40, 1 ) * 2, Noise.Fbm( 2, Time.Now * 30, 60 ) * 2, 0 );

		Scene.Camera.FieldOfView = fov;

		Scene.Camera.RenderExcludeTags.Remove( "viewer" );
	}
}
