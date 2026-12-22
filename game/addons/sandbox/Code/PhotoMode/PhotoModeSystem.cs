using Sandbox.UI;
using static Sandbox.Component;

/// <summary>
/// Runs after the player camera so Photo Mode owns the final view while active.
/// </summary>
internal sealed partial class PhotoModeSystem : GameObjectSystem<PhotoModeSystem>, ISceneStage
{
	/// <summary>
	/// Whether Photo Mode currently controls the scene camera.
	/// </summary>
	public bool IsActive => _camera.IsValid();

	internal PhotoLensSettings Lens { get; private set; } = new();
	internal PhotoImageSettings Image { get; private set; } = new();
	internal PhotoLighting Lighting { get; private set; } = new();

	PhotoModeOverlay _overlay;
	PhotoEffects _effects;
	float? _previousTimeScale;

	/// <summary>
	/// Creates the Photo Mode controller for this scene.
	/// </summary>
	public PhotoModeSystem( Scene scene ) : base( scene )
	{
	}

	void ISceneStage.Start()
	{
		if ( _camera is null ) return;

		if ( !IsActive || _camera != Scene.Camera || !_overlay.IsValid() )
		{
			EndPhotoMode();
			return;
		}

		Input.Suppressed = true;

		if ( _previousTimeScale.HasValue && !Camera.CanChangeTime )
			RestoreTimeScale();
	}

	void ISceneStage.End()
	{
		if ( _camera is not null )
			Input.Suppressed = false;

		if ( Input.Pressed( "PhotoMode" ) )
		{
			if ( IsActive )
				EndPhotoMode();
			else if ( Scene.Camera.IsValid() )
				StartPhotoMode();
		}

		if ( !IsActive ) return;

		UpdateTimeScale();

		if ( Input.Pressed( "score" ) )
			_overlay.Editing = !_overlay.Editing;

		UpdateCamera();

		// A mouse click may arrive before the player camera has finished moving.
		_overlay.ResolvePick();

		if ( Lens.Enabled && Lens.CenterFocus )
			Focus( new Ray( _position, _rotation.Forward ) );

		_effects.Apply( _camera, Lens, Image );
	}

	void StartPhotoMode()
	{
		Hints.Current.Cancel( "togglephotomode" );
		TakeCamera( Scene.Camera );

		if ( !_overlay.IsValid() )
		{
			var root = new GameObject( false, "Photo Mode" );
			root.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
			root.AddComponent<ScreenPanel>().HideInScreenshots = true;
			_overlay = root.AddComponent<PhotoModeOverlay>();
			_effects = new PhotoEffects( root );
		}

		_overlay.GameObject.Enabled = true;
		_overlay.ShowFlightHint();
	}

	void EndPhotoMode()
	{
		RestoreTimeScale();
		_effects.RestoreExposure( _camera );
		ReleaseCamera();

		if ( _overlay.IsValid() )
		{
			_overlay.Editing = false;
			_overlay.GameObject.Enabled = false;
		}
	}

	/// <summary>
	/// Restore the simulation speed if Photo Mode is active during scene shutdown.
	/// </summary>
	public override void Dispose()
	{
		RestoreTimeScale();
		base.Dispose();
	}

	void UpdateTimeScale()
	{
		if ( !Camera.CanChangeTime )
		{
			RestoreTimeScale();
			return;
		}

		_previousTimeScale ??= Scene.TimeScale;
		Scene.TimeScale = Camera.TimeScale.Clamp( 0, 2 );
	}

	void RestoreTimeScale()
	{
		if ( _previousTimeScale.HasValue && Scene.IsValid() )
			Scene.TimeScale = _previousTimeScale.Value;

		_previousTimeScale = null;
	}

	internal void ResetSettings()
	{
		Camera = new() { FocalLength = _startLength };
		Lens = new();
		Image = new();
		Lighting.Clear();
		Lighting = new();
	}

	internal enum PickTarget { Focus, Rig }

	internal bool Pick( PickTarget target, Vector2 pixel )
	{
		var ray = _camera.ScreenPixelToRay( pixel );
		if ( target == PickTarget.Focus )
		{
			if ( !Focus( ray ) ) return false;

			Lens.Enabled = true;
			Lens.CenterFocus = false;
			return true;
		}

		var hit = Trace( ray );
		if ( !hit.Hit ) return false;

		Lighting.Place( _overlay.GameObject, hit.EndPosition, _rotation );
		return true;
	}

	SceneTraceResult Trace( Ray ray ) => Scene.Trace.Ray( ray, 16000 ).WithoutTags( "trigger", "viewmodel" ).Run();

	bool Focus( Ray ray )
	{
		var hit = Trace( ray );
		if ( !hit.Hit ) return false;

		// Focus is axial depth, not the slanted distance to an off-centre selection.
		var depth = Vector3.Dot( hit.EndPosition - _position, _rotation.Forward );
		Lens.Distance = depth.InchToMeter().Clamp( 0.1f, 400 );
		return true;
	}
}
