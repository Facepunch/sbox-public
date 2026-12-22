namespace Editor;

public static class SceneEditorExtensions
{
	private static readonly Pixmap EyeCursor = Pixmap.FromFile( "toolimages:scene_view/cursor_eye.png" );

	public static float GetGizmoSize( Vector3 position, float size )
	{
		var dpiScale = Gizmo.Camera.Attributes.GetFloat( "EditorGizmoDpiScale" );
		return size * (Gizmo.Camera.Ortho
			? Gizmo.Camera.OrthoHeight * MathF.Max( dpiScale, 1.0f ) / MathF.Max( Gizmo.Camera.Size.y, 1.0f )
			: Gizmo.Camera.Position.Distance( position ) / 1000.0f);
	}

	/// <summary>
	/// Helper to easily set up all of the inputs for this camera and widget. This is assuming
	/// that the passed in widget is the render panel.
	/// </summary>
	public static void UpdateInputs( this Gizmo.Instance self, SceneCamera camera, Widget canvas = null, bool hasMouseFocus = true )
	{
		ArgumentNullException.ThrowIfNull( camera );

		self.Input.Camera = camera;
		self.Input.Modifiers = Application.KeyboardModifiers;

		if ( !hasMouseFocus )
		{
			self.Input.CursorRay = new Ray();
			return;
		}

		self.Input.CursorPosition = Application.CursorPosition;
		self.Input.LeftMouse = Application.MouseButtons.HasFlag( MouseButtons.Left );
		self.Input.RightMouse = Application.MouseButtons.HasFlag( MouseButtons.Right );

		if ( canvas.IsValid() )
		{
			self.Input.CursorPosition -= canvas.ScreenPosition;
			self.Input.CursorRay = camera.GetRay( self.Input.CursorPosition, canvas.Size );

			if ( !self.Input.IsHovered )
			{
				self.Input.LeftMouse = false;
				self.Input.RightMouse = false;
			}
		}
	}

	/// <summary>
	/// Locks the cursor to a specific widget. If we go outside it, this function will
	/// wrap the cursor around nicely.
	/// </summary>
	public static bool LockCursorToCanvas( Widget canvas, int margin = 16 )
	{
		var rect = canvas.LocalRect.Shrink( margin );
		var pos = canvas.FromScreen( Application.CursorPosition );

		if ( rect.IsInside( pos ) )
			return false;

		var newPos = new Vector2(
			pos.x < rect.Left ? rect.Right : pos.x > rect.Right ? rect.Left : pos.x,
			pos.y < rect.Top ? rect.Bottom : pos.y > rect.Bottom ? rect.Top : pos.y );

		Application.UnscaledCursorPosition += (newPos - pos) * canvas.DpiScale;

		return true;
	}

	internal static void AdjustCameraSpeed( float wheel )
	{
		var currentSpeed = EditorPreferences.CameraSpeed;

		// Determine increment/decrement based on current speed
		var adjustment = (currentSpeed < 5.0f) ? 0.25f :
						   (currentSpeed < 20.0f) ? 1.0f :
						   (currentSpeed * 0.1f).SnapToGrid( 2.5f );

		currentSpeed += adjustment * Math.Sign( wheel );
		currentSpeed = Math.Clamp( currentSpeed, 0.25f, 100.0f );

		EditorPreferences.CameraSpeed = currentSpeed;
	}

	internal static void SmoothCameraMovement( CameraComponent camera, ref Vector3? cameraTarget, ref Vector3 cameraVelocity )
	{
		if ( cameraTarget.HasValue )
		{
			Vector3 vel = cameraVelocity;
			camera.WorldPosition = Vector3.SmoothDamp( camera.WorldPosition, cameraTarget.Value, ref vel, EditorPreferences.CameraMovementSmoothing.Clamp( 0.0f, 1.0f ), RealTime.Delta );
			cameraVelocity = vel;

			if ( camera.WorldPosition.AlmostEqual( cameraTarget.Value, 0.01f ) )
			{
				camera.WorldPosition = cameraTarget.Value;
				cameraTarget = default;
				cameraVelocity = default;
			}
		}
	}

	public static bool IsDraggingCamera => Application.MouseButtons.HasFlag( MouseButtons.Middle );

	public static bool IsPilotingCamera => Application.MouseButtons.HasFlag( MouseButtons.Right )
		|| EditorToolManager.CurrentModeName == CameraEditorTool.PilotModeName;

	public static bool IsControllingCamera => IsDraggingCamera || IsPilotingCamera;

	/// <summary>
	/// Helper to easily set up all of the inputs for this camera and widget. This is assuming
	/// that the passed in widget is the render panel.
	/// </summary>
	public static bool FirstPersonCamera( this Gizmo.Instance self, CameraComponent camera, Widget canvas, bool lockCursor = false )
	{
		ArgumentNullException.ThrowIfNull( camera );
		ArgumentNullException.ThrowIfNull( canvas );

		var cameraTarget = self.GetValue<Vector3?>( "CameraTarget" );
		var cameraVelocity = self.GetValue<Vector3>( "CameraVelocity" );

		bool moved = false;
		var rightMouse = IsPilotingCamera;
		var middleMouse = IsDraggingCamera;

		if ( (rightMouse || middleMouse) && self.Input.IsHovered )
		{
			EditorShortcuts.AllowShortcuts = false;
			canvas.Focus();

			var delta = Application.CursorDelta * 0.1f;

			if ( lockCursor && LockCursorToCanvas( canvas ) )
				delta = Vector2.Zero;

			// Wrapping the cursor round the canvas only takes while it's hidden under XWayland
			var hideForWrap = lockCursor && Application.CursorMovesOnlyWhenHidden;

			if ( self.ControlMode != "firstperson" )
			{
				EditorShortcuts.ReleaseAll();

				delta = 0;
				self.ControlMode = "firstperson";
				self.StompCursorPosition( Application.CursorPosition );
			}

			var moveSpeed = EditorPreferences.CameraSpeed;

			if ( EditorShortcuts.IsDown( "scene.movement-quick" ) ) moveSpeed *= 8.0f;
			if ( EditorShortcuts.IsDown( "scene.movement-slow" ) ) moveSpeed /= 8.0f;

			if ( rightMouse && !camera.Orthographic )
			{
				// adjust camera speed with scroll wheel
				if ( Application.MouseWheelDelta.y != 0.0f )
				{
					AdjustCameraSpeed( Application.MouseWheelDelta.y );
					SceneViewWidget.Current?.LastSelectedViewportWidget?.timeSinceCameraSpeedChange = 0;
				}

				var sens = EditorPreferences.CameraSensitivity;
				var angles = camera.WorldRotation.Angles();

				angles.roll = 0;
				angles.yaw -= delta.x * sens;
				angles.pitch += delta.y * sens;
				angles.pitch = angles.pitch.Clamp( -89, 89 );

				// Updating camera angles is lossy on the backing quat, so don't shake the camera non stop
				if ( !delta.IsNearZeroLength )
					camera.WorldRotation = angles;

				if ( EditorPreferences.HideRotateCursor || hideForWrap )
					canvas.Cursor = CursorShape.Blank;
				else
					canvas.PixmapCursor = EyeCursor;
			}
			else if ( middleMouse || (rightMouse && camera.Orthographic) )
			{
				cameraVelocity = default;
				cameraTarget = default;

				var positionChange = new Vector3();

				float zoomModifierY = camera.Orthographic ? camera.OrthographicHeight / canvas.Height : 2.0f;
				float zoomModifierX = camera.Orthographic ? (camera.OrthographicHeight * (canvas.Size.x / canvas.Size.y)) / canvas.Width : 2.0f;

				positionChange += camera.WorldRotation.Right * Application.CursorDelta.x * zoomModifierX;
				positionChange += camera.WorldRotation.Down * Application.CursorDelta.y * zoomModifierY;

				if ( !EditorPreferences.CameraInvertPan )
					positionChange = -positionChange;

				camera.WorldPosition += positionChange;

				if ( EditorPreferences.HidePanCursor || hideForWrap )
					canvas.Cursor = CursorShape.Blank;
				else
					canvas.Cursor = CursorShape.ClosedHand;
			}

			var move = Vector3.Zero;

			if ( EditorShortcuts.IsDown( "scene.move-forward" ) ) move += camera.WorldRotation.Forward;
			if ( EditorShortcuts.IsDown( "scene.move-backward" ) ) move += camera.WorldRotation.Backward;
			if ( EditorShortcuts.IsDown( "scene.move-left" ) ) move += camera.WorldRotation.Left;
			if ( EditorShortcuts.IsDown( "scene.move-right" ) ) move += camera.WorldRotation.Right;
			if ( EditorShortcuts.IsDown( "scene.move-down" ) ) move += Vector3.Down;
			if ( EditorShortcuts.IsDown( "scene.move-up" ) ) move += Vector3.Up;

			if ( !move.IsNearZeroLength )
			{
				move = move.Normal;

				cameraTarget ??= camera.WorldPosition;
				cameraTarget += move * RealTime.Delta * 100.0f * moveSpeed;
			}

			moved = true;
		}
		else
		{
			// Setting it every frame would reset the cursor in Qt every frame
			if ( canvas.Cursor != CursorShape.None )
				canvas.Cursor = CursorShape.None;

			if ( self.ControlMode != "mouse" )
			{
				self.ControlMode = "mouse";
			}

			//if ( Scene.Settings.CursorMode != "mouse" )
			//{
			//	//Scene.Settings.CursorMode = "mouse";
			//}
		}

		if ( self.Input.IsHovered && !rightMouse && Math.Abs( Application.MouseWheelDelta.y ) > 0.001f )
		{
			if ( camera.Orthographic )
			{
				var canvasCursor = canvas.FromScreen( Application.CursorPosition ) * canvas.DpiScale;
				Vector3 worldBefore = camera.ScreenToWorld( canvasCursor );

				var zoomFactor = MathF.Pow( 1.2f, -Application.MouseWheelDelta.y );
				camera.OrthographicHeight = (camera.OrthographicHeight * zoomFactor).Clamp( 1.0f, 16384.0f );

				Vector3 worldAfter = camera.ScreenToWorld( canvasCursor );
				camera.WorldPosition -= worldAfter - worldBefore;
			}
			else
			{
				camera.WorldPosition += camera.WorldRotation.Forward * Application.MouseWheelDelta.y * 24.0f;
			}

			cameraTarget = default;
			moved = true;
		}

		SmoothCameraMovement( camera, ref cameraTarget, ref cameraVelocity );

		self.SetValue( "CameraTarget", cameraTarget );
		self.SetValue( "CameraVelocity", cameraVelocity );

		return moved;
	}

	/// <summary>
	/// Orbit the camera around a point into the distance.
	/// </summary>
	public static bool OrbitCamera( this Gizmo.Instance self, CameraComponent camera, Widget canvas, ref float distance )
	{
		var leftMouse = Application.MouseButtons.HasFlag( MouseButtons.Left );
		var rightMouse = Application.MouseButtons.HasFlag( MouseButtons.Right );

		if ( !self.Input.IsHovered )
			return false;

		if ( !Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Alt ) )
			return false;

		if ( !leftMouse && !rightMouse )
			return false;

		canvas.Focus();

		var delta = Application.CursorDelta * 0.1f;

		if ( LockCursorToCanvas( canvas ) )
			delta = Vector2.Zero;

		if ( rightMouse )
		{
			var orbitPosition = camera.WorldPosition + camera.WorldRotation.Forward * distance;

			float zoomDelta = (delta.x + delta.y) * EditorPreferences.OrbitZoomSpeed;

			if ( EditorPreferences.InvertOrbitZoom )
				zoomDelta = -zoomDelta;

			if ( camera.Orthographic )
			{
				camera.OrthographicHeight += zoomDelta * (camera.OrthographicHeight / canvas.Height);
			}
			else
			{
				distance += zoomDelta;
			}

			if ( EditorPreferences.HideOrbitCursor || Application.CursorMovesOnlyWhenHidden )
				canvas.Cursor = CursorShape.Blank;
			else
				canvas.Cursor = CursorShape.SizeV;

			distance = distance.Clamp( 0, 10000 );
			camera.WorldPosition = orbitPosition + camera.WorldRotation.Backward * distance;
			self.ClearCameraSmoothing();

			return true;
		}

		if ( camera.Orthographic )
			return false;

		// Shared with the scene orientation gizmo drag so both orbit identically.
		self.OrbitCameraAroundPivot( camera, delta, ref distance );

		if ( EditorPreferences.HideOrbitCursor || Application.CursorMovesOnlyWhenHidden )
			canvas.Cursor = CursorShape.Blank;
		else
			canvas.Cursor = CursorShape.ClosedHand;

		return true;
	}

	/// <summary>
	/// Orbits a camera around a pivot point in a set amount of units in front of it.
	/// Shared by ALT+drag orbit and the scene orientation gizmo
	/// </summary>
	public static void OrbitCameraAroundPivot( this Gizmo.Instance self, CameraComponent camera, Vector2 delta, ref float distance )
	{
		var orbitPosition = camera.WorldPosition + camera.WorldRotation.Forward * distance;

		var angles = camera.WorldRotation.Angles();
		angles.roll = 0;
		angles.yaw -= delta.x;
		angles.pitch += delta.y;
		angles = angles.Normal;
		angles.pitch = angles.pitch.Clamp( -89, 89 );

		camera.WorldRotation = angles;

		distance = distance.Clamp( 0, 10000 );
		camera.WorldPosition = orbitPosition + camera.WorldRotation.Backward * distance;

		self.ClearCameraSmoothing();
	}

	/// <summary>
	/// Clears the first-person camera smoothing target/velocity so it won't lerp against a camera transform that was set directly (like by orbiting)
	/// </summary>
	public static void ClearCameraSmoothing( this Gizmo.Instance self )
	{
		// I hate this but we need to stomp the camera lerp in first person camera when we switch back
		self.SetValue<Vector3?>( "CameraTarget", default );
		self.SetValue<Vector3>( "CameraVelocity", default );
	}

	/// <summary>
	/// Stop this bone being procedural
	/// </summary>
	public static void BreakProceduralBone( this GameObject go )
	{
		GameObjectFlags flags = go.Flags;

		if ( !flags.Contains( GameObjectFlags.Bone ) )
			return;

		if ( flags.Contains( GameObjectFlags.ProceduralBone ) )
			return;

		flags |= GameObjectFlags.ProceduralBone;
		go.Flags = flags;
	}

	#region Dispatch Edited

	/// <summary>
	/// Run the <see cref="EditorEvent.ISceneEdited.GameObjectPreEdited"/> or <see cref="EditorEvent.ISceneEdited.ComponentPreEdited"/>
	/// event for the given property.
	/// </summary>
	public static void DispatchPreEdited( this SerializedProperty property )
	{
		if ( property.FindPathInScene() is not { } path ) return;

		foreach ( var target in path.Targets )
		{
			switch ( target )
			{
				case GameObject go:
					DispatchPreEdited( go, path.FullName );
					break;
				case Component cmp:
					DispatchPreEdited( cmp, path.FullName );
					break;
			}
		}
	}

	/// <summary>
	/// Run the <see cref="EditorEvent.ISceneEdited.GameObjectEdited"/> or <see cref="EditorEvent.ISceneEdited.ComponentEdited"/>
	/// event for the given property.
	/// </summary>
	public static void DispatchEdited( this SerializedProperty property )
	{
		if ( property.FindPathInScene() is not { } path ) return;

		foreach ( var target in path.Targets )
		{
			switch ( target )
			{
				case GameObject go:
					DispatchEdited( go, path.FullName );
					break;
				case Component cmp:
					DispatchEdited( cmp, path.FullName );
					break;
			}
		}
	}

	/// <summary>
	/// Run the <see cref="EditorEvent.ISceneEdited.GameObjectPreEdited"/> event for the given property.
	/// </summary>
	public static void DispatchPreEdited( this GameObject go, string propertyName ) =>
		EditorEvent.RunInterface<EditorEvent.ISceneEdited>( i => i.GameObjectPreEdited( go, propertyName ) );

	/// <summary>
	/// Run the <see cref="EditorEvent.ISceneEdited.ComponentPreEdited"/> event for the given property.
	/// </summary>
	public static void DispatchPreEdited( this Component cmp, string propertyName ) =>
		EditorEvent.RunInterface<EditorEvent.ISceneEdited>( i => i.ComponentPreEdited( cmp, propertyName ) );

	/// <summary>
	/// Run the <see cref="EditorEvent.ISceneEdited.GameObjectEdited"/> event for the given property.
	/// </summary>
	public static void DispatchEdited( this GameObject go, string propertyName ) =>
		EditorEvent.RunInterface<EditorEvent.ISceneEdited>( i => i.GameObjectEdited( go, propertyName ) );

	/// <summary>
	/// Run the <see cref="EditorEvent.ISceneEdited.ComponentEdited"/> event for the given property.
	/// </summary>
	public static void DispatchEdited( this Component cmp, string propertyName ) =>
		EditorEvent.RunInterface<EditorEvent.ISceneEdited>( i => i.ComponentEdited( cmp, propertyName ) );

	/// <inheritdoc cref="DispatchPreEdited(GameObject, string)"/>
	public static void DispatchPreEdited( this IEnumerable<GameObject> gos, string propertyName )
	{
		foreach ( var go in gos ) go.DispatchPreEdited( propertyName );
	}

	/// <inheritdoc cref="DispatchPreEdited(Component, string)"/>
	public static void DispatchPreEdited( this IEnumerable<Component> cmps, string propertyName )
	{
		foreach ( var cmp in cmps ) cmp.DispatchPreEdited( propertyName );
	}

	/// <inheritdoc cref="DispatchEdited(GameObject, string)"/>
	public static void DispatchEdited( this IEnumerable<GameObject> gos, string propertyName )
	{
		foreach ( var go in gos ) go.DispatchEdited( propertyName );
	}

	/// <inheritdoc cref="DispatchEdited(Component, string)"/>
	public static void DispatchEdited( this IEnumerable<Component> cmps, string propertyName )
	{
		foreach ( var cmp in cmps ) cmp.DispatchEdited( propertyName );
	}

	#endregion
}
