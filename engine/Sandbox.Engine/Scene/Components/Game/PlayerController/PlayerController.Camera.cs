namespace Sandbox;

public sealed partial class PlayerController : ICameraModifier
{
	[Property, FeatureEnabled( "Camera", Icon = "videocam", Description = "Built-in camera controls. Remove this to control the Camera yourself." )]
	public bool UseCameraControls { get; set; } = true;

	[Property, Feature( "Camera" )] public float EyeDistanceFromTop { get; set; } = 8;

	/// <summary>
	/// Distance from the top of the crouched hull to the eyes. When unset, a visible first-person body lifts the crouched view by 8 units.
	/// </summary>
	[Property, Feature( "Camera" )] public float? DuckedEyeDistanceFromTop { get; set; }

	[Property, Feature( "Camera" )] public bool ThirdPerson { get; set; } = true;
	/// <summary>
	/// Hide the local player's body and its children in first person.
	/// </summary>
	[Property, Feature( "Camera" )] public bool HideBodyInFirstPerson { get; set; } = true;

	/// <summary>
	/// When the body is visible in first person, also show the chest, arms, hands and anything held in them.
	/// </summary>
	[Property, Feature( "Camera" ), ShowIf( nameof( HideBodyInFirstPerson ), false )]
	public bool ShowArmsInFirstPerson { get; set; } = false;

	/// <summary>
	/// Disable this when the first person pose doesn't suit the situation, like sitting in a seat where it leans the back into it.
	/// </summary>
	[Property, Feature( "Camera" ), ShowIf( nameof( HideBodyInFirstPerson ), false )]
	public bool UseFirstPersonAnimation { get; set; } = true;

	/// <summary>
	/// Allow the body and its child models to cast shadows in first person, even when hidden.
	/// </summary>
	[Property, Feature( "Camera" )] public bool CastShadowsInFirstPerson { get; set; } = true;

	[Property, Feature( "Camera" )] public bool UseFovFromPreferences { get; set; } = true;
	[Property, Feature( "Camera" )] public Vector3 CameraOffset { get; set; } = new Vector3( 256, 0, 12 );
	[Property, Feature( "Camera" ), InputAction] public string ToggleCameraModeButton { get; set; } = "view";
	/// <summary>
	/// The set of tags to ignore during camera collision detection.
	/// </summary>
	[Property, Feature( "Camera" ), Title( "Collision Ignore" )] public TagSet CameraCollisionIgnore { get; set; } = [];

	float _cameraDistance = 100;
	float _viewerCameraDistance = 100;
	float _eyez;
	float _lastCameraDuckFraction;
	readonly List<SceneTraceResult> _cameraHits = new();

	// After teleporting, start step smoothing at the destination height.
	void OnInterpolationReset( GameObject source )
	{
		for ( var go = GameObject; go != source; go = go.Parent )
		{
			if ( !go.Transform.IsFollowingParent() ) return;
		}

		_eyez = 0;
	}

	// Input is read in the update loop - the view itself is composed in the camera's modifier chain.
	void UpdateCameraInput()
	{
		if ( !UseCameraControls ) return;

		if ( !string.IsNullOrWhiteSpace( ToggleCameraModeButton ) && Input.Pressed( ToggleCameraModeButton ) )
		{
			ThirdPerson = !ThirdPerson;
			_cameraDistance = 20;
		}
	}

	int ICameraModifier.CameraOrder => 0;

	void ICameraModifier.PostCameraSetup( CameraComponent camera, in CameraView view )
	{
		if ( !UseCameraControls || IsProxy || Scene.Camera != camera ) return;

		// Vehicles and other modifiers can replace the controller's boom position. Body
		// visibility must follow that final view, not the collision result for the old boom.
		_viewerCameraDistance = Vector3.DistanceBetween( view.Position, EyeTransform.Position );
	}

	/// <summary>
	/// Stage one of the camera pipeline - writes the player's eye view (and the third person boom)
	/// into the base view. The obsolete <see cref="IEvents.PostCameraSetup"/> hook still runs against
	/// the camera component afterwards, its changes folded back into the view.
	/// </summary>
	void ICameraModifier.ModifyCamera( CameraComponent cam, ref CameraView view )
	{
		if ( IsProxy ) return;
		if ( Scene.Camera != cam ) return;

		UpdateEyeTransform();

		// Without the built-in camera the game owns the base view, but the active move mode still reshapes it.
		if ( !UseCameraControls )
		{
			Mode?.ModifyCamera( ref view );
			return;
		}

		var rot = EyeTransform.Rotation;
		var eyePosition = EyeTransform.Position;

		// A walking crouch already eases the eye height. Only smooth steps while that height is steady.
		var duckFraction = !ThirdPerson && Mode is Movement.MoveModeWalk ? DuckInputFraction : 0f;
		if ( !IsAirborne && _eyez != 0 && duckFraction == _lastCameraDuckFraction )
			eyePosition.z = _eyez.LerpTo( eyePosition.z, Time.Delta * 50 );

		_eyez = eyePosition.z;
		_lastCameraDuckFraction = duckFraction;

		if ( !cam.RenderExcludeTags.Has( "viewer" ) )
		{
			cam.RenderExcludeTags.Add( "viewer" );
		}

		if ( ThirdPerson )
		{
			var scale = MathF.Abs( WorldTransform.UniformScale );
			var cameraDelta = (rot.Forward * -CameraOffset.x + rot.Up * CameraOffset.z + rot.Right * CameraOffset.y) * scale;

			// clip the camera - only our own hierarchy is ignored. A player parented under a map or any
			// other object must still collide with that object's colliders.
			var trace = Scene.Trace.FromTo( eyePosition, eyePosition + cameraDelta )
							.IgnoreGameObjectHierarchy( GameObject )
							.Radius( 8 * scale )
							.WithoutTags( CameraCollisionIgnore );

			// Seated, don't clip against the seat, or the vehicle it's part of. Anything above that still collides.
			if ( GetComponentInParent<Movement.ISitTarget>() is Component seat )
				trace = trace.IgnoreGameObjectHierarchy( seat.GetComponentInParent<Rigidbody>()?.GameObject ?? seat.GameObject );

			var tr = trace.Run();

			// Something around the eye can't clip the camera, but it mustn't hide what's further along the boom.
			// RunAll sorts by distance, so the first hit we didn't start inside is the nearest.
			if ( tr.StartedSolid )
			{
				foreach ( var hit in RunAll( trace, _cameraHits ) )
				{
					if ( hit.StartedSolid ) continue;

					tr = hit;
					break;
				}
			}

			// smooth the zoom in and out
			if ( tr.StartedSolid )
			{
				_cameraDistance = _cameraDistance.LerpTo( cameraDelta.Length, Time.Delta * 100.0f );
			}
			else if ( tr.Distance < _cameraDistance )
			{
				_cameraDistance = _cameraDistance.LerpTo( tr.Distance, Time.Delta * 200.0f );
			}
			else
			{
				_cameraDistance = _cameraDistance.LerpTo( tr.Distance, Time.Delta * 2.0f );
			}

			eyePosition = eyePosition + cameraDelta.Normal * _cameraDistance;
		}

		view.Position = eyePosition;
		view.Rotation = rot;

		// The preference is the horizontal angle at 16:9. The camera keeps its vertical angle and widens to its own aspect,
		// so an ultrawide sees more at the sides rather than less above and below
		if ( UseFovFromPreferences )
		{
			cam.FovAxis = CameraComponent.Axis.Vertical;
			view.FieldOfView = Screen.CreateVerticalFieldOfView( Preferences.FieldOfView, 9.0f / 16.0f );
		}

		// The active move mode reshapes the view - it doesn't join the modifier chain itself.
		Mode?.ModifyCamera( ref view );

		// Legacy bridge - PostCameraSetup mutates the camera component directly. Write the view out,
		// let it run, fold its changes back into the view.
		cam.WorldPosition = view.Position;
		cam.WorldRotation = view.Rotation;
		cam.FieldOfView = view.FieldOfView;

#pragma warning disable CS0618
		GameObject.Components.ExecuteEnabledInSelfAndDescendants<IEvents, CameraComponent>( cam, static ( x, cam ) => x.PostCameraSetup( cam ) );
#pragma warning restore CS0618

		view.Position = cam.WorldPosition;
		view.Rotation = cam.WorldRotation;
		view.FieldOfView = cam.FieldOfView;
	}
}
