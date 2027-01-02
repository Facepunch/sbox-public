namespace Editor;

public partial class SceneViewportWidget : Widget
{
	public static Vector2 MousePosition { get; private set; }

	public int Id { get; private set; }
	public SceneViewWidget SceneView { get; private set; }
	public Gizmo.Instance GizmoInstance { get; private set; }
	public SceneOverlayWidget Overlay { get; private set; }

	// todo: this is pinched from hammer, replace with proper scene bounds calcs?
	private static readonly float MASSIVEZFAR = 1.7321f * (16384 + 16384);
	private float CurrentFOV { get; set; }
	private float CurrentOrthoHeight { get; set; }
	private float TransitionBlend { get; set; } = 0.0f;
	private float TargetFOV { get; set; } = 80;
	private static float TransitionSpeed => 40;

	protected virtual SceneEditorSession Session => SceneView.Session;
	EditorToolManager Tools => SceneView.Tools;

	public SceneRenderingWidget Renderer;

	/// <summary>
	/// NOTE: You should not access position or rotation from here, get and set from  <see cref="State"/> instead.
	/// </summary>
	private CameraComponent _activeCamera;

	private CameraComponent _editorCamera;
	private CameraComponent _ejectCamera;

	private Action<EditorEvent.ISceneView> _drawGizmosInterface;

	internal bool Use2DWireframe => State.Is2D && State.Shading == Shading2D.Wireframe && SourceCamera is null;

	/// <summary>
	/// If assigned, copy FoV / ZNear / ZFar etc from this camera.
	/// </summary>
	internal CameraComponent SourceCamera { get; set; }

	internal RealTimeSince timeSinceCameraSpeedChange = 99;

	public SceneViewportWidget( SceneViewWidget sceneView, int id ) : base( sceneView )
	{
		SceneView = sceneView;
		Session.OnFrameTo += FrameOn;

		Id = id;
		if ( Id == 0 )
		{
			SceneView.LastSelectedViewportWidget = this;
		}

		if ( ProjectCookie.Get<ViewportState>( $"SceneView.Viewport{Id}.Settings", null ) is ViewportState savedSettings )
		{
			State = savedSettings;
		}
		else
		{
			State = new ViewportState();
			State.View = (ViewMode)(Id % typeof( ViewMode ).GetFields().Length);
		}

		InitializeCamera();

		AcceptDrops = true;

		Renderer = new SceneRenderingWidget( this );
		Renderer.Scene = Session.Scene;
		_editorCamera = Renderer.CreateSceneEditorCamera();
		_activeCamera = _editorCamera;
		Renderer.OnPreFrame += OnEditorPreFrame;

		Renderer.Camera = _activeCamera;

		GizmoInstance = Renderer.GizmoInstance;
		GizmoInstance.Settings = EditorScene.GizmoSettings;
		GizmoInstance.Selection = Session.Selection;

		Layout = Layout.Column();
		Layout.Add( Renderer );

		FocusMode = FocusMode.TabOrClickOrWheel;

		Overlay = new SceneOverlayWidget( this );
		Renderer.AddOverlay( Overlay );
		Overlay.UpdateDimensions();
		Overlay.Show();

		FocusMode = FocusMode.None;
	}

	Vector3? cameraTargetPosition;
	Vector3 cameraVelocity;
	float cameraOrbitDistance = 400;
	bool doubleClick;

	bool _gizmoOrthoActive;
	bool _gizmoOrthoSnap;
	bool WantOrtho => State.Is2D || _gizmoOrthoActive;

	bool blockCameraForToolInput;
	Vector2 blockCameraMousePosition;

	protected override void OnDoubleClick( MouseEvent e )
	{
		if ( e.LeftMouseButton && e.KeyboardModifiers == KeyboardModifiers.None && !IsGameView && !Session.IsPlaying && _activeCamera.IsValid()
			&& Tools.CurrentSubTool is MeshEditor.ObjectSelection && !Tools.WorkPlane.IsHandlingInput )
		{
			var trace = Session.Scene.Trace.Ray( ScreenPixelToRay( e.LocalPosition ), _activeCamera.ZFar + MathF.Abs( _activeCamera.ZNear ) )
				.UseRenderMeshes( true, EditorPreferences.BackfaceSelection )
				.UsePhysicsWorld( false ).WithoutTags( "hidden" ).Run();

			if ( SceneView.ActivateObject( trace.GameObject ) )
			{
				// The renderer queued this press before it bubbled up. Don't pick or start a drag in the new context.
				Renderer.UpdateGizmoInputs( false );
				e.Accepted = true;
				return;
			}
		}

		base.OnDoubleClick( e );
		doubleClick |= e.LeftMouseButton;

		if ( Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Alt ) )
		{
			blockCameraForToolInput = true;
			blockCameraMousePosition = e.LocalPosition;
		}
	}

	protected override void OnVisibilityChanged( bool visible )
	{
		base.OnVisibilityChanged( visible );

		if ( Overlay.IsValid() )
		{
			Overlay.Visible = visible;
		}
	}

	protected override void OnResize()
	{
		base.OnResize();

		if ( SceneView.IsValid() && SceneView.GetGameTarget() == this )
			SceneView.OnGameViewResized();
	}

	protected override void OnFocus( FocusChangeReason reason )
	{
		base.OnFocus( reason );

		Session.MakeActive();
	}

	bool hasMouseInput = false;
	bool mouseWasPressed = false;
	int framesAfterRelease = 0;
	Vector2 initialMousePosition = Vector2.Zero;
	Vector3? initialCameraPosition;

	Vector3? ContextMenuCameraPosition => _activeCamera.IsValid()
		? cameraTargetPosition ?? GizmoInstance.GetValue<Vector3?>( "CameraTarget" ) ?? _activeCamera.WorldPosition
		: null;

	/// <summary>
	/// When the mouse is pressed, don't change the input enabled state
	/// until a few frames after it's released. If the mouse is pressed on the viewport it
	/// needs to have input until it's released (and then process the mouse up frame).
	/// If the mouse is pressed externally, we don't want to process the mouse down
	/// or mouse up commands on the viewport.
	/// </summary>
	void UpdateInputState()
	{
		// If mouse buttons are pressed, maintain current hasMouseInput state until released
		if ( Application.MouseButtons != MouseButtons.None )
		{
			mouseWasPressed = true;
			framesAfterRelease = 0;
			return;
		}

		// If mouse was just released, keep hasMouseInput stable for a few frames to ensure click processing
		if ( mouseWasPressed )
		{
			mouseWasPressed = false;
			framesAfterRelease = 3;
			return;
		}

		if ( framesAfterRelease > 0 )
		{
			framesAfterRelease--;
			return;
		}

		//
		// tony: Check if the mouse is hovering this viewport
		// rather than Application.HoveredWidget, which is whatever's in front of it
		//
		hasMouseInput = IsActiveWindow && Renderer.IsUnderMouse;
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		//if ( isFullscreen )
		{
			Paint.ClearPen();
			Paint.SetBrush( (Color)"#38393c" );
			Paint.DrawRect( LocalRect );
		}
	}

	/// <summary>
	/// Gets a camera size value based on a distance and field of view.
	/// </summary>
	private static float SizeFromDistanceAndFieldOfView( float distance, float fov )
		=> 2.0f * distance * MathF.Tan( 0.5f * MathX.DegreeToRadian( fov ) );

	private Gizmo.GridAxis? _lastGridAxis;

	private void EnterPerspectiveView()
	{
		var wasGizmoOrtho = _gizmoOrthoActive && !State.Is2D;

		_gizmoOrthoActive = false;

		if ( wasGizmoOrtho && _lastGridAxis is { } axis )
		{
			State.GridAxis = axis;
			_lastGridAxis = null;
		}

		if ( State.Is2D )
			State.View = ViewMode.Perspective;

		cameraTargetPosition = null;
	}

	private void EnterOrthoView( Vector3 axisDir, Vector3 up, Vector3 pivot, float distance )
	{
		if ( !State.Is2D && !_gizmoOrthoActive )
		{
			_lastGridAxis = State.GridAxis;
		}

		State.CameraRotation = Rotation.LookAt( -axisDir, up );
		State.CameraPosition = pivot + axisDir * distance;
		State.CameraOrthoHeight = SizeFromDistanceAndFieldOfView( distance, EditorPreferences.CameraFieldOfView );
		State.GridAxis = ViewportState.GridAxisForDirection( Session.WorkPlane.NormalToLocal( axisDir ) );

		_activeCamera.WorldRotation = State.CameraRotation;
		_activeCamera.WorldPosition = State.CameraPosition;

		_gizmoOrthoActive = true;
		_gizmoOrthoSnap = true;
		cameraTargetPosition = null;
	}

	/// <summary>
	/// Returns the distance the camera needs to be from the target to fit the ortho height in the view at the given FOV.
	/// </summary>
	float GetDollyDistance( float fovDegrees, float orthoHeight )
	{
		float fovRad = MathX.DegreeToRadian( fovDegrees );
		float halfAngle = MathF.Max( fovRad / 2, 0.0001f );
		var aspect = _activeCamera.ScreenRect.Width / _activeCamera.ScreenRect.Height;
		return (orthoHeight * aspect) / (2f * MathF.Tan( halfAngle ));
	}

	private bool was2d = false;
	void UpdateCamera()
	{
		if ( !_activeCamera.IsValid() )
		{
			if ( _editorCamera.IsValid() && _editorCamera.Scene == Session.Scene )
			{
				_activeCamera = _editorCamera;
			}
			else
			{
				_editorCamera = Renderer.CreateSceneEditorCamera();
				_activeCamera = _editorCamera;
			}
			Renderer.Camera = _activeCamera;
		}

		_activeCamera.BackgroundColor = SourceCamera?.BackgroundColor ?? EditorPreferences.CameraBackgroundColor;
		_activeCamera.WorldPosition = State.CameraPosition;
		_activeCamera.WorldRotation = State.CameraRotation;

		var wantOrtho = SourceCamera?.Orthographic ?? WantOrtho;

		// Snapping to an axis view enters ortho instantly
		if ( _gizmoOrthoSnap )
		{
			TransitionBlend = 1f;
			CurrentFOV = 1f;
			TargetFOV = 1f;
			CurrentOrthoHeight = State.CameraOrthoHeight;
			was2d = true;
			_gizmoOrthoSnap = false;
		}

		//
		// Smooth transition between ortho and perspective
		//
		if ( wantOrtho )
		{
			// todo: fog?
			if ( !was2d )
			{
				float distance = (_activeCamera.WorldRotation.Forward * State.CameraPosition).Length;
				CurrentOrthoHeight = SizeFromDistanceAndFieldOfView( distance, CurrentFOV );
				TargetFOV = 1f; // Going lower than that makes it more error prone depth precision wise
			}
		}
		else
		{
			TargetFOV = EditorPreferences.CameraFieldOfView;
		}

		// Small value to make the jump to ortho less jarring in low precision
		if ( TransitionBlend.AlmostEqual( 0f, 0.000001f ) ) TransitionBlend = 0;
		if ( TransitionBlend.AlmostEqual( 1f, 0.000001f ) ) TransitionBlend = 1;

		// Transition is [ 0, 1 ] or [ 1, 0 ] depending on going to or from 2D
		TransitionBlend = wantOrtho ?
			MathX.Lerp( TransitionBlend, 1f, RealTime.Delta * TransitionSpeed ) :
			MathX.Lerp( TransitionBlend, 0f, RealTime.Delta * TransitionSpeed );


		CurrentFOV = MathX.Lerp( CurrentFOV, TargetFOV, RealTime.Delta * TransitionSpeed );
		CurrentOrthoHeight = MathX.Lerp( CurrentOrthoHeight, State.CameraOrthoHeight, RealTime.Delta * TransitionSpeed );
		was2d = wantOrtho;

		if ( SourceCamera is { } source )
		{
			_activeCamera.ClearFlags = source.ClearFlags;
			_activeCamera.ZNear = source.ZNear;
			_activeCamera.SetEditorFarPlane( source.ZFar );
			_activeCamera.FieldOfView = source.FieldOfView;
			_activeCamera.FovAxis = source.FovAxis;
			_activeCamera.EnablePostProcessing = source.EnablePostProcessing;
			_activeCamera.Orthographic = source.Orthographic;
			_activeCamera.OrthographicHeight = source.OrthographicHeight;
		}
		else
		{
			_activeCamera.ClearFlags = ClearFlags.Color | ClearFlags.Depth | ClearFlags.Stencil;
			_activeCamera.ZNear = EditorPreferences.CameraZNear;
			var far = EditorPreferences.CameraInfiniteZFar ? float.PositiveInfinity : EditorPreferences.CameraZFar;
			_activeCamera.SetEditorFarPlane( wantOrtho ? MASSIVEZFAR : far );
			_activeCamera.FieldOfView = CurrentFOV;
			_activeCamera.FovAxis = CameraComponent.Axis.Horizontal;
			_activeCamera.EnablePostProcessing = State.EnablePostProcessing;
			_activeCamera.Orthographic = wantOrtho && TransitionBlend.AlmostEqual( 1 );
			_activeCamera.OrthographicHeight = CurrentOrthoHeight;

			// If we're in 2D mode, we can optionally show the skybox
			if ( State.Is2D )
			{
				if ( !State.ShowSkyIn2D )
					_activeCamera.BackgroundColor = Theme.StatusBarBackground;

				_activeCamera.RenderExcludeTags.Set( "skybox", !State.ShowSkyIn2D );
			}
		}

		_activeCamera.DebugMode = State.RenderMode;
		_activeCamera.WireframeMode = State.WireframeMode || Use2DWireframe;
		_activeCamera.CustomSize = Renderer.Size * DpiScale;
		_activeCamera.RenderExcludeTags.Set( "editor_mesh", Use2DWireframe );
		_activeCamera.RenderExcludeTags.Set( "editor_wireframe", !Use2DWireframe );

		if ( cameraTargetPosition is not null )
		{
			var currentPos = _activeCamera.WorldPosition;
			var targetPos = cameraTargetPosition.Value;

			// If camera position is fucked, just jump to target
			if ( !currentPos.IsFinite )
			{
				_activeCamera.WorldPosition = targetPos;
				cameraTargetPosition = null;
				cameraVelocity = Vector3.Zero;
				return;
			}

			// If target is fucked, just ignore it
			if ( !targetPos.IsFinite )
			{
				cameraTargetPosition = null;
				cameraVelocity = Vector3.Zero;
				return;
			}

			// If we're at a crazy distance, jump a bit closer first before smoothing
			var distance = targetPos.Distance( currentPos );
			if ( distance > 1e5f )
			{
				var direction = (targetPos - currentPos).Normal;
				_activeCamera.WorldPosition = targetPos - direction * 1e5f;
				currentPos = _activeCamera.WorldPosition;
				distance = targetPos.Distance( currentPos );
			}

			var pos = Vector3.SmoothDamp( currentPos, targetPos, ref cameraVelocity, 0.3f, RealTime.Delta );
			_activeCamera.WorldPosition = pos;

			if ( distance < 0.1f )
			{
				cameraTargetPosition = null;
			}
		}
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( SceneView.CurrentView == SceneViewWidget.ViewMode.Game )
		{
			Renderer.Focus();
			e.Accepted = false;
			return;
		}

		base.OnMousePress( e );

		if ( e.LeftMouseButton && Renderer.LocalRect.IsInside( Renderer.FromScreen( e.ScreenPosition ) ) )
		{
			hasMouseInput = true;
			mouseWasPressed = true;
			framesAfterRelease = 0;
		}

		if ( e.Button == MouseButtons.Right )
		{
			initialMousePosition = e.LocalPosition;
			initialCameraPosition = ContextMenuCameraPosition;
		}
	}

	SceneTraceResult? GetCursorTracePosition( Ray ray )
	{
		var frame = Session.WorkPlane;
		if ( frame == Transform.Zero )
		{
			var tr = Session.Scene.Trace.Ray( ray, Gizmo.RayDepth )
				.UseRenderMeshes( true )
				.UsePhysicsWorld( false )
				.Run();
			if ( tr.Hit ) return tr;
		}

		var normal = WantOrtho ? -_activeCamera.WorldRotation.Forward : frame.Rotation.Up;
		var plane = new Plane( frame.Position, normal );
		if ( !plane.TryTrace( ray, out var point, true, Gizmo.RayDepth ) ) return null;
		return new SceneTraceResult
		{
			Hit = true,
			Normal = normal,
			EndPosition = point,
			HitPosition = point
		};
	}

	public bool TryGetCursorTracePosition( out SceneTraceResult tr )
	{
		if ( GetCursorTracePosition( Gizmo.CurrentRay ) is { } result )
		{
			tr = result;
			return true;
		}

		tr = default;
		return false;
	}

	// Cursor positions arrive in UI units; the active camera renders at physical pixels
	// (CustomSize == Renderer.Size * DpiScale), so scale by this widget's DpiScale to match.
	Ray ScreenPixelToRay( Vector2 localPixelPosition )
	{
		if ( !_activeCamera.IsValid() )
			return default;

		return _activeCamera.ScreenPixelToRay( localPixelPosition * DpiScale );
	}

	[Shortcut( "editor.paste", "CTRL+V" )]
	void Paste()
	{
		using ( GizmoInstance.Push() )
		{
			if ( EditorPreferences.PasteAtCursor && TryGetCursorTracePosition( out var tr ) )
			{
				EditorScene.PasteAt( tr );
			}
			else
			{
				EditorScene.Paste();
			}
		}
	}

	void PasteAtCursor()
	{
		using ( GizmoInstance.Push() )
		{
			if ( GetCursorTracePosition( ScreenPixelToRay( initialMousePosition ) ) is { } trace )
			{
				EditorScene.PasteAt( trace );
			}
		}
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		if ( SceneView.CurrentView == SceneViewWidget.ViewMode.Game )
		{
			Renderer.Focus();
			e.Accepted = false;
			return;
		}

		base.OnMouseReleased( e );

		var tool = SceneView?.Tools.CurrentTool;
		if ( tool is not null && !tool.AllowContextMenu )
			return;

		// Unity does a 6 pixel deadzone to trigger the context menu
		if ( e.KeyboardModifiers == KeyboardModifiers.None && e.Button == MouseButtons.Right &&
			 Vector2.DistanceBetween( initialMousePosition, e.LocalPosition ) < 6 &&
			 initialCameraPosition is { } start && start == ContextMenuCameraPosition )
		{
			var menu = new ContextMenu( this ) { Searchable = true };
			bool HasSelection = Session.Selection.OfType<GameObject>().Any();
			bool CanGroup = Session.Selection.OfType<GameObject>().Any( x => x is not Scene );
			menu.AddOption( "Cut", "content_cut", EditorScene.Cut, "editor.cut" ).Enabled = HasSelection;
			menu.AddOption( "Copy", "content_copy", EditorScene.Copy, "editor.copy" ).Enabled = HasSelection;
			menu.AddOption( "Paste", "content_paste", PasteAtCursor, "editor.paste" );
			menu.AddOption( "Paste Special", "content_paste_go", EditorScene.PasteSpecial, "editor.paste-special" );
			menu.AddOption( "Create Group", "file_copy", SceneEditorMenus.Group, "editor.group" ).Enabled = CanGroup;
			if ( Session.Selection.Count == 1 && Session.Selection.FirstOrDefault() is GameObject go )
				SceneViewWidget.AddPrefabContextOption( menu, go );

			menu.AddOption( "Create Instance", "view_in_ar", SceneEditorMenus.CreateInstance ).Enabled = CanGroup && !Session.IsPrefabSession && !Session.IsPlaying;
			if ( !Session.IsPrefabSession && !Session.IsPlaying && Session.Selection.OfType<GameObject>().Skip( 1 ).Any() )
				menu.AddOption( "Replace Objects With Instances", "view_in_ar", Session.ReplaceObjectsWithInstances )
					.ToolTip = "Replace the other selected objects with linked copies of the first at their current transforms.";
			menu.AddSeparator();
			menu.AddOption( "Duplicate", "file_copy", SceneEditorMenus.Duplicate, "editor.duplicate" ).Enabled = HasSelection;
			menu.AddOption( "Delete", "delete", SceneEditorMenus.Delete, "editor.delete" ).Enabled = HasSelection;
			SceneEditorMenus.AddCenterProbeOriginsOption( Session, menu );

			menu.AddSeparator();

			Menu addMenu = menu.AddMenu( "Create" );

			using ( GizmoInstance.Push() )
			{
				var ray = ScreenPixelToRay( initialMousePosition );
				var trace = GetCursorTracePosition( ray );

				GameObjectNode.CreateObjectMenu( addMenu, null, go =>
				{
					if ( trace is { } tr )
					{
						var normal = tr.Normal;
						var bounds = go.GetBounds();
						var halfExtent = Vector3.Dot( bounds.Size, normal.Abs() ) / 2.0f;
						go.LocalPosition = tr.HitPosition + normal * halfExtent;
					}

					EditorScene.Selection.Clear();
					EditorScene.Selection.Add( go );
				} );

				menu.AddSeparator();

				var playFromHere = GetPlayFromHereTransform( trace );
				menu.AddOption( "Play From Here", "play_circle", () => EditorScene.PlayFromHere( playFromHere, Session ) )
					.Enabled = !Game.IsPlaying && !Session.IsPrefabSession;

				var ev = new EditorEvent.ShowContextMenuEvent( Session, menu, ray, trace );

				EditorEvent.RunInterface<EditorEvent.ISceneView>( x => x.ShowContextMenu( ev ) );

				var activeTool = SceneView?.Tools.CurrentTool;
				activeTool?.BuildSceneContextMenu( menu, ray, trace );
				activeTool?.CurrentTool?.BuildSceneContextMenu( menu, ray, trace );
			}

			menu.OpenAtCursor();
		}
	}

	Transform GetPlayFromHereTransform( SceneTraceResult? trace )
	{
		var rotation = Rotation.FromYaw( _activeCamera.WorldRotation.Yaw() );

		if ( trace is { } tr && tr.Normal.z > 0.7f )
			return new Transform( tr.HitPosition, rotation );

		return new Transform( _activeCamera.WorldPosition, rotation );
	}

	bool blockCamera;

	void OnEditorPreFrame()
	{
		// don't do editor update if we're the play view
		if ( IsGameView ) return;

		UpdateInputState();

		var isActive = Session == SceneEditorSession.Active;
		if ( !isActive && !hasMouseInput )
			return;

		MousePosition = Renderer.FromScreen( Application.CursorPosition ) * Renderer.DpiScale;

		UpdateWorkPlane();
		UpdateCamera();
		DressPrefabScene();

		//
		// Play sounds from the point of view of the scene camera if we're not
		// playing the game, and this window is focused
		//
		if ( hasMouseInput )
		{
			Sound.Listener = _activeCamera.WorldTransform;
		}

		//
		// Handle input
		//

		var hasMouseFocus = hasMouseInput;
		if ( hasMouseFocus || IsFocused || Renderer.IsFocused )
		{
			SceneView.LastSelectedViewportWidget = this;
		}

		GizmoInstance.Input.IsHovered = hasMouseFocus;

		// Orientation gizmo gets priority on the mouse. When it's interacting we suppress clicking anything in the scene
		bool gizmoInputUsed = UpdateOrientationGizmo( hasMouseFocus );
		if ( gizmoInputUsed )
			GizmoInstance.Input.IsHovered = false;

		if ( IsActiveWindow ) // don't update camera input if the editor window isn't active
		{
			// Block camera input when shift or ctrl was down first and right mouse pressed.
			var rightDown = SceneEditorExtensions.IsPilotingCamera;
			var modifiers = Application.KeyboardModifiers;
			var modifiersDown = modifiers.Contains( KeyboardModifiers.Shift ) || modifiers.HasFlag( KeyboardModifiers.Ctrl );

			blockCamera = !blockCamera ? modifiersDown && !rightDown : modifiersDown;

			if ( modifiers.HasFlag( KeyboardModifiers.Alt ) && rightDown && GizmoInstance.Input.IsHovered && !blockCameraForToolInput )
			{
				blockCameraForToolInput = true;
				blockCameraMousePosition = Renderer.FromScreen( Application.CursorPosition );
			}

			if ( blockCameraForToolInput )
			{
				if ( Application.MouseButtons == MouseButtons.None )
				{
					blockCameraForToolInput = false;
				}
				else if ( Renderer.IsValid() )
				{
					var currentMousePos = Renderer.FromScreen( Application.CursorPosition );
					var dragDistance = Vector2.DistanceBetween( blockCameraMousePosition, currentMousePos );

					if ( dragDistance > 3f )
					{
						blockCameraForToolInput = false;
					}
				}
			}

			bool shouldBlockOrbit = blockCamera || (blockCameraForToolInput && GizmoInstance.Input.IsHovered) || gizmoInputUsed || Gizmo.Pressed.Any;

			_activeCamera.OrthographicHeight = State.CameraOrthoHeight;

			if ( !shouldBlockOrbit )
			{
				if ( GizmoInstance.OrbitCamera( _activeCamera, Renderer, ref cameraOrbitDistance ) )
				{
					cameraTargetPosition = null;
					GizmoInstance.Input.IsHovered = false;
				}
				else if ( GizmoInstance.FirstPersonCamera( _activeCamera, Renderer, State.View == ViewMode.Perspective ) )
				{
					cameraTargetPosition = null;
					GizmoInstance.Input.IsHovered = false;
				}
			}
			else if ( blockCamera )
			{
				Renderer.Cursor = CursorShape.None;
			}

			State.CameraOrthoHeight = _activeCamera.OrthographicHeight;
		}

		// Framing smooths the camera over several frames, and it has to keep what it moved even
		// when the editor isn't the active window - otherwise every frame starts over from the
		// same stale state and the camera jitters on the spot until the viewport is focused again.
		State.CameraPosition = _activeCamera.WorldPosition;
		State.CameraRotation = _activeCamera.WorldRotation;

		if ( WantOrtho )
		{
			Vector3 viewOffset = _activeCamera.WorldRotation.Forward;
			if ( TransitionBlend > 0f && TransitionBlend < 1f )
			{
				// Dolly out when transitioning to ortho
				float dolly = GetDollyDistance( CurrentFOV, _activeCamera.OrthographicHeight );
				viewOffset *= MathF.Min( dolly, EditorPreferences.CameraZFar ) * TransitionBlend;
			}
			else
			{
				// Keep ortho clipping planes predictable
				viewOffset *= _activeCamera.ZFar / 2;
			}

			_activeCamera.WorldPosition -= viewOffset;
		}
		else if ( TransitionBlend > 0f && TransitionBlend < 1f )
		{
			// Dolly in when transitioning to perspective
			float dolly = GetDollyDistance( CurrentFOV, _activeCamera.OrthographicHeight );
			_activeCamera.WorldPosition -= _activeCamera.WorldRotation.Forward * MathF.Min( dolly, EditorPreferences.CameraZFar ) * TransitionBlend;
		}

		GizmoInstance.Input.DoubleClick = doubleClick && GizmoInstance.Input.IsHovered && hasMouseFocus;

		doubleClick = false;

		Renderer.UpdateGizmoInputs( GizmoInstance.Input.IsHovered && hasMouseFocus );
		Gizmo.Camera.Attributes.Set( "ToolsWireframe", Use2DWireframe );
		Gizmo.Camera.Attributes.Set( "EditorGizmoDpiScale", Renderer.DpiScale );

		if ( GizmoInstance.Input.IsHovered )
		{
			UpdateHovered();
		}

		SceneView.DrawPrefabContext();
		var editingWorkPlane = Tools.Frame( _activeCamera, Session, GizmoInstance.Input.IsHovered, this );

		if ( State.ShowGrid )
		{
			var frame = Session.WorkPlane;
			var axis = State.GridAxis;
			if ( !editingWorkPlane && Tools.CurrentSubTool is MeshEditor.PrimitiveTool { Editor: { } editor } )
			{
				frame = editor.BuildTransform;
				axis = Gizmo.GridAxis.XY;
			}

			using ( Gizmo.Scope( "grid", frame ) )
			{
				Gizmo.Draw.IgnoreDepth = State.Is2D;
				Gizmo.Draw.Grid( axis, Gizmo.Settings.GridSpacing, State.GridOpacity );
			}
		}

		if ( !editingWorkPlane )
		{
			_drawGizmosInterface ??= x => x.DrawGizmos( Session.Scene );
			EditorEvent.RunInterface( _drawGizmosInterface );
			Session.Scene.EditorDraw();
			UpdateDragDrops();
		}

		DrawSelection();

		DrawCameraSpeedOverlay();
		DrawOrientationGizmo();
	}

	/// <summary>
	/// We add a light in the prefab scene if there is no light. This can be toggled via the viewport settings.
	/// </summary>
	void DressPrefabScene()
	{
		if ( Session.Scene is not PrefabScene prefabScene )
			return;

		if ( !prefabScene.Active )
			return;

		var directionalLights = prefabScene.GetAllComponents<DirectionalLight>().ToArray();

		var prefabLight = directionalLights.FirstOrDefault( x => x.GameObject.Flags.HasFlag( GameObjectFlags.NotSaved ) && x.GameObject.Flags.HasFlag( GameObjectFlags.Hidden ) && x.GameObject.Tags.Has( "____prefabLight" ) );

		var otherLightsExist = directionalLights.Where( x => x != prefabLight ).Any();

		if ( prefabLight.IsValid() && (otherLightsExist || !State.EnablePrefabLighting) )
		{
			// Scene had or added a light, remove the prefab light
			prefabLight.GameObject.Destroy();
			prefabLight = null;
			return;
		}

		if ( State.EnablePrefabLighting && !prefabLight.IsValid() )
		{
			var go = Session.Scene.CreateObject();
			go.Flags = GameObjectFlags.NotSaved | GameObjectFlags.Hidden;
			go.Tags.Add( "____prefabLight" );
			prefabLight = go.Components.Create<DirectionalLight>();
			prefabLight.LightColor = Color.White;
			prefabLight.SkyColor = "#557685";
		}

	}

	void DrawSelection()
	{
		var session = Session;
		if ( session is null ) return;
		if ( !Gizmo.Settings.Selection ) return;

		foreach ( var modelRenderer in session.Selection.OfType<GameObject>().SelectMany( x => x.Components.GetAll<ModelRenderer>() ) )
		{
			if ( modelRenderer.Model == null )
				continue;

			using ( Gizmo.ObjectScope( modelRenderer.GameObject, default ) )
			{
				Gizmo.Transform = modelRenderer.GameObject.WorldTransform;
				Gizmo.Draw.Color = Gizmo.Colors.Selected;
				Gizmo.Draw.LineBBox( modelRenderer.Model.Bounds );
			}
		}
	}

	void DrawCameraSpeedOverlay()
	{
		if ( timeSinceCameraSpeedChange >= 2f )
			return;

		using ( Gizmo.Scope( "speed-overlay" ) )
		{
			var scale = Application.DpiScale;
			var baseRect = LocalRect * scale;

			var iconSize = new Vector2( 16f, 48f ) * scale;
			var iconFontSize = 18 * scale;

			Gizmo.Draw.Color = Color.White.WithAlpha( 2f - timeSinceCameraSpeedChange );
			Gizmo.Draw.ScreenText( "speed", new Vector2( baseRect.Width - iconSize.x, iconSize.y ), "Material Symbols Outlined", iconFontSize, TextFlag.Center );

			var barSize = new Rect( 24, 64, 12, 100 ) * scale;

			var rect = new Rect(
				baseRect.Width - barSize.Left,
				barSize.Top,
				barSize.Width,
				baseRect.Height - barSize.Height
			);

			Gizmo.Draw.ScreenRect( rect, Color.Transparent, default, Gizmo.Draw.Color, new Vector4( 2 ) );

			var height = rect.Height * EditorPreferences.CameraSpeed.LerpInverse( 0.25f, 100f );
			rect.Position = rect.Position.WithY( rect.Position.y + rect.Height - height );
			rect.Height = height;
			rect = rect.Shrink( 2 );

			var speedSize = new Vector2( 16f, 16f ) * scale;
			var speedFontSize = 12 * scale;
			Gizmo.Draw.ScreenRect( rect, Gizmo.Draw.Color );
			Gizmo.Draw.ScreenText( EditorPreferences.CameraSpeed.ToString(), new Vector2( baseRect.Width - speedSize.x, baseRect.Height - speedSize.y ), "Inter", speedFontSize, TextFlag.Center );
		}
	}

	void UpdateHovered()
	{
		var session = Session;
		if ( session is null ) return;
		if ( !Gizmo.Settings.Selection ) return;

		var ray = Gizmo.Pressed.Any || Gizmo.WasLeftMousePressed ? Gizmo.Pressed.Ray : Gizmo.CurrentRay;

		// Trace models in the scene, hover the hit one
		var tr = session.Scene.Trace.Ray( ray, Gizmo.RayDepth )
					.UseRenderMeshes( true )
					.UsePhysicsWorld( false )
					.WithoutTags( "hidden" )
					.Run();

		GameObject hitObject = tr.Hit && tr.Component.IsValid() ? tr.GameObject : null;
		Component hitComponent = hitObject is not null ? tr.Component : null;
		float hitDistance = hitObject is not null ? tr.Distance : Gizmo.RayDepth;
		BBox waterLocalBounds = default;

		if ( Gizmo.Settings.IsGizmoEnabled( typeof( WaterBody ) )
			&& SceneEditor.TryTraceWaterBody( session.Scene, ray, hitDistance, out var water, out var waterDistance, out waterLocalBounds ) )
		{
			hitObject = water.GameObject;
			hitComponent = water;
			hitDistance = waterDistance;
		}

		if ( hitObject.IsValid() )
		{
			using ( Gizmo.ObjectScope( hitObject, hitObject.WorldTransform ) )
			{
				Gizmo.Hitbox.DepthBias = 1;
				Gizmo.Hitbox.TrySetHovered( hitDistance );

				// Relinquish object clicks before tools run, including gestures completed between frames.
				// Transform controls have a different path and retain their capture.
				if ( Gizmo.Pressed.This && Gizmo.Pressed.CursorDelta.Length > 10 ) BoxSelection.ReleaseObjectClick();

				if ( !Gizmo.IsHovered )
					return;

				if ( !session.Selection.Contains( hitObject ) )
				{
					if ( hitComponent is ModelRenderer mr && mr.Model is not null )
					{
						Gizmo.Draw.Color = Gizmo.Colors.Active.WithAlpha( MathF.Sin( RealTime.Now * 20.0f ).Remap( -1, 1, 0.3f, 0.8f ) );
						Gizmo.Draw.LineBBox( mr.Model.Bounds );
					}
					else if ( !Gizmo.Settings.GizmosEnabled && hitComponent is WaterBody )
					{
						Gizmo.Draw.Color = Gizmo.Colors.Active.WithAlpha( MathF.Sin( RealTime.Now * 20.0f ).Remap( -1, 1, 0.3f, 0.8f ) );
						Gizmo.Draw.LineBBox( waterLocalBounds );
					}
				}
			}
		}
	}

	void FrameOn( BBox target )
	{
		// If we're in game mode, eject first so we have a camera to frame with
		if ( !_activeCamera.IsValid() )
		{
			SceneView.ToggleEject();
		}

		if ( !_activeCamera.IsValid() )
			return;

		// Only frame in the active viewport for this scene view.
		if ( SceneView.LastSelectedViewportWidget.IsValid() && SceneView.LastSelectedViewportWidget != this )
			return;

		// Make sure the camera transform is up to date
		_activeCamera.WorldPosition = State.CameraPosition;
		_activeCamera.WorldRotation = State.CameraRotation;

		if ( State.Is2D )
		{
			var viewForward = _activeCamera.WorldRotation.Forward;
			var size = target.Size;
			var viewSize = State.View switch
			{
				ViewMode.Top2d => new Vector2( size.x, size.y ),
				ViewMode.Front2d => new Vector2( size.y, size.z ),
				ViewMode.Side2d => new Vector2( size.z, size.x ),
				ViewMode.Flat2d => new Vector2( size.x, size.y ),
				_ => new Vector2( size.x, size.y )
			};

			var renderSize = Renderer.Size * Renderer.DpiScale;
			var aspect = MathF.Max( renderSize.y > 0f ? renderSize.x / renderSize.y : 1f, 0.0001f );
			var fitHeight = MathF.Max( viewSize.y, viewSize.x / aspect );
			State.CameraOrthoHeight = MathF.Max( 16f, fitHeight * 1.2f );
			CurrentOrthoHeight = State.CameraOrthoHeight;

			var depthOffset = Vector3.Dot( target.Center - State.CameraPosition, viewForward );
			cameraTargetPosition = target.Center - viewForward * depthOffset;
			cameraOrbitDistance = target.Center.Distance( cameraTargetPosition.Value );
		}
		else
		{
			var distance = MathX.SphereCameraDistance( target.Size.Length, _activeCamera.FieldOfView ) * 1.0f;

			cameraTargetPosition = target.Center + distance * _activeCamera.WorldRotation.Backward;
			cameraOrbitDistance = target.Center.Distance( cameraTargetPosition.Value );
		}

		GizmoInstance.SetValue<Vector3?>( "CameraTarget", null );
		GizmoInstance.SetValue<Vector3>( "CameraVelocity", 0 );
	}

	public override void OnDestroyed()
	{
		Session.OnFrameTo -= FrameOn;

		_gizmoSceneObject?.Delete();
		_gizmoSceneObject = null;

		_activeCamera?.GameObject?.Destroy();
		_activeCamera = null;
	}
}
