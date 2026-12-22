using Sandbox.ModelDoc.Document;
using Sandbox.UI;
using Sandbox.UI.Construct;

namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview : Panel
{
	private readonly ModelDocPresenter _presenter;
	public ModelDocNameSources NameSources { get; } = new();
	private readonly ModelDocSceneView _view;
	private readonly Panel _previewActivity;
	private RealTimeUntil _activityDelay;
	private bool _updatingPreview;
	private readonly Gizmo.Instance _gizmo = new();
	private readonly SceneCamera _gizmoCamera = new( "ModelDoc Preview" );

	private Scene _scene;
	private CameraComponent _camera;
	private DirectionalLight _sun;
	private SkyBox2D _sky;
	private EnvmapProbe _envmap;
	private string _skyMaterialPath = DefaultSkyMaterial;
	private Color _backgroundColor;
	private bool _skyVisible = true;
	private GameObject _modelObject;
	private SkinnedModelRenderer _renderer;
	private Model _model;

	private float _sceneTime;
	private float _distance = 150;
	private Vector3 _origin;
	private Vector2 _angles = new( 135, 8 );
	private Vector2 _mouseDelta;
	private bool _leftDown;
	private bool _rightDown;
	private bool _orbiting;
	private bool Flying => _rightDown && !_zooming && !_rotatingModel;
	private Vector3? _flyTarget;
	private Vector3 _flyVelocity;
	private bool _zooming;
	private bool _panning;
	private bool _rotatingModel;
	internal Action BackgroundClicked { get; set; }
	private float _dragDistance;
	private bool _needsFrame;
	private string _selectedBone;
	private readonly HashSet<string> _heldKeys = [];

	public Model PreviewModel => _model;
	public SceneModel PreviewSceneModel => _renderer.IsValid() ? _renderer.SceneModel : null;
	public bool HasModel => _model is not null && !_model.IsError && _renderer.IsValid();

	public ModelDocPreview( ModelDocPresenter presenter )
	{
		_presenter = presenter;
		AddClass( "modeldoc-preview" );

		CreateScene();
		CreateViewToolBar();

		_view = AddChild( new ModelDocSceneView( this ) );
		_view.RenderScene = _scene;
		EditorUtility.ConfigureScenePreview( _view, _gizmo );

		_previewActivity = Add.Panel( "preview-activity" );
		_previewActivity.Add.Icon( "sync" );
		_previewActivity.Add.Label( "Updating preview…" );

		EnsureTonemapping();
		ApplyDebugMode();
		ApplyLightRig( View.LightRig );
		RebuildMaterialGroups();
		RebuildLods();
	}

	private void CreateScene()
	{
		_scene = Scene.CreateEditorScene();

		using ( _scene.Push() )
		{
			var cameraObject = new GameObject( true, "camera" );
			_camera = cameraObject.AddComponent<CameraComponent>();
			_camera.ZNear = 0.1f;
			_camera.ZFar = 4000;
			_camera.FieldOfView = 35;
			_camera.BackgroundColor = Color.Black;
			_camera.WorldRotation = new Angles( 8, 180, 0 );

			_ambient = new GameObject( true, "ambient" ).AddComponent<AmbientLight>();
			_ambient.Color = Color.White * 0.4f;

			var skyObject = new GameObject( true, "sky" );
			_sky = skyObject.AddComponent<SkyBox2D>();
			_sky.SkyMaterial = Material.Load( View.Sky );
			_sky.SkyIndirectLighting = false;
			_sky.Enabled = false;

			// Our own probe rather than the one SkyBox2D makes: it lives off the "skybox" tag, so hiding the
			// sky from the camera does not take the lighting with it.
			var envmapObject = new GameObject( true, "envmap" );
			_envmap = envmapObject.AddComponent<EnvmapProbe>();
			_envmap.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
			_envmap.Projection = SceneCubemap.ProjectionMode.Sphere;
			_envmap.Bounds = BBox.FromPositionAndSize( Vector3.Zero, 8192 );
			_envmap.Enabled = false;

			var sun = new GameObject( true, "sun" );
			sun.WorldRotation = new Angles( 60, 130, 0 );
			_sun = sun.AddComponent<DirectionalLight>();
			_sun.LightColor = Color.White * 1.5f;
			_sun.SkyColor = Color.White * 0.25f;

			_fill = new GameObject( true, "fill" ).AddComponent<DirectionalLight>();

			_modelObject = new GameObject( true, "model" );
			_renderer = _modelObject.AddComponent<SkinnedModelRenderer>();
			_renderer.Model = null;
			_renderer.UseAnimGraph = false;
		}

		_skyMaterialPath = View.Sky;
		BackgroundColor = View.Background;
		SkyVisible = View.ShowSky;
	}

	public void SetModel( Model model ) => SetModel( model, false );

	internal void SetModel( Model model, bool preserveView )
	{
		if ( _model == model && _renderer.IsValid() )
			return;

		// A model with nothing in it left the view nowhere worth keeping
		var frame = !preserveView || !HasModel || _model.RenderBounds.Size.IsNearZeroLength;
		var lod = _lods?.Value;
		SimulatePhysics = false;
		_previewedMaterialGroup = null;
		ForgetSourceCaches();
		_selectedBone = null;
		_model = model;
		NameSources.SetModel( model );

		if ( _renderer.IsValid() )
			_renderer.Model = model is null || model.IsError ? null : model;

		if ( model is null || model.IsError )
			return;

		_renderer.UseAnimGraph = false;
		TickScene( 0 );

		if ( PreviewSceneModel is { } sceneModel )
			sceneModel.UseAnimGraph = false;

		RebuildMaterialGroups();
		RebuildLods();
		RebuildMergedModels();
		if ( preserveView && int.TryParse( lod?.ToString(), out var level ) && level >= 0 && level < EditorUtility.GetLodCount( model ) )
		{
			_lods.Value = lod;
			EditorUtility.SetLodOverride( PreviewSceneModel, level );
		}
		_needsFrame = frame;
	}

	public const string DefaultSkyMaterial = "materials/skybox/skybox_day_01.vmat";

	public void SetSkyVisible( bool value )
	{
		SkyVisible = value;
		View.ShowSky = value;
		SaveViewOptions();
	}

	// Still enabled when hidden so it lights the model; the camera just stops drawing it
	public bool SkyVisible
	{
		get => _skyVisible;
		set
		{
			_skyVisible = value;

			if ( _sky.IsValid() )
				_sky.Enabled = true;

			if ( _camera.IsValid() )
			{
				if ( value )
					_camera.RenderExcludeTags.Remove( "skybox" );
				else
					_camera.RenderExcludeTags.Add( "skybox" );

				_camera.BackgroundColor = value ? Color.Transparent : _backgroundColor;
			}

			ApplySkyLighting();
		}
	}

	public string SkyMaterialPath
	{
		get => _skyMaterialPath;
		set
		{
			_skyMaterialPath = string.IsNullOrWhiteSpace( value ) ? DefaultSkyMaterial : value;

			if ( !_sky.IsValid() )
				return;

			var material = Material.Load( _skyMaterialPath );
			if ( material is null )
				return;

			_sky.SkyMaterial = material;

			ApplySkyLighting();
		}
	}

	public Color BackgroundColor
	{
		get => _backgroundColor;
		set
		{
			_backgroundColor = value;

			if ( _camera.IsValid() && !SkyVisible )
				_camera.BackgroundColor = value;
		}
	}

	public void FrameModel()
	{
		if ( !HasModel )
			return;

		var size = _view.Box.RectInner.Size;
		if ( size.x <= 0 || size.y <= 0 )
		{
			_needsFrame = true;
			return;
		}

		// Fit in camera space in one pass. Projecting through the previous frame's camera
		// made the result depend on the zoom before Frame Model was pressed.
		var rotation = new Angles( _angles.y, -_angles.x, 0 ).ToRotation();
		var points = new List<Vector3>();
		foreach ( var corner in _model.RenderBounds.Corners )
			points.Add( _modelObject.WorldTransform.PointToWorld( corner ) );

		if ( ShowSkeleton && PreviewSceneModel is { } sceneModel )
		{
			foreach ( var bone in _model.Bones.AllBones )
				points.Add( sceneModel.GetBoneWorldTransform( bone.Index ).Position );
		}

		var bounds = new BBox( points[0], points[0] );
		foreach ( var point in points )
			bounds = bounds.AddPoint( point );

		ClearFlight();
		_origin = bounds.Center;
		var halfWidth = MathF.Tan( MathX.DegreeToRadian( _camera.FieldOfView ) * 0.5f ) * 0.85f;
		var halfHeight = halfWidth * size.y / size.x;
		_distance = 8;
		foreach ( var point in points )
		{
			var local = rotation.Inverse * (point - _origin);
			var depth = MathF.Max( MathF.Abs( local.y ) / halfWidth, MathF.Abs( local.z ) / halfHeight );
			_distance = MathF.Max( _distance, MathF.Max( depth, _camera.ZNear ) - local.x );
		}
	}

	public void PreviewMaterialGroup( ModelDocNode node )
	{
		if ( PreviewSceneModel is not { } sceneModel || _model is null || _model.IsError )
			return;

		var name = node is not null && node.ClassName.Contains( "MaterialGroup", StringComparison.Ordinal ) &&
			node.TryGetMember( "name", out var value ) && value is Kv3StringValue text
			? text.Value
			: "";

		if ( name == _previewedMaterialGroup )
			return;

		_previewedMaterialGroup = name;

		if ( string.IsNullOrWhiteSpace( name ) )
		{
			sceneModel.SetMaterialGroup( _model.MaterialGroupCount > 0 ? _model.GetMaterialGroupName( 0 ) : "default" );
			return;
		}

		sceneModel.SetMaterialGroup( name );
	}

	private string _previewedMaterialGroup = "";

	private void TickScene( float delta )
	{
		if ( !_scene.IsValid() )
			return;

		using ( _scene.Push() )
		{
			_scene.EditorTick( _sceneTime += delta, delta );
		}
	}

	internal void SetPreviewUpdating( bool updating )
	{
		if ( updating && !_updatingPreview )
			_activityDelay = 0.3f;
		_updatingPreview = updating;
	}

	public override void Tick()
	{
		base.Tick();
		_previewActivity.SetClass( "visible", _updatingPreview && _activityDelay );
		SyncToolbar();

		if ( !_scene.IsValid() || !_camera.IsValid() || !_view.IsValid() )
			return;

		var size = _view.Box.RectInner.Size;
		if ( size.x <= 0 || size.y <= 0 )
			return;

		_camera.CustomSize = size;

		using ( _scene.Push() )
		{
			UpdateGizmoInputs( size );

			using ( _gizmo.Push() )
			{
				OnViewFrame();
			}
		}

		_camera.WorldRotation = new Angles( _angles.y, -_angles.x, 0 );
		_camera.WorldPosition = _origin + _camera.WorldRotation.Backward * _distance;
	}

	private void OnViewFrame()
	{
		if ( _needsFrame && HasModel )
		{
			FrameModel();
			_needsFrame = false;
		}

		UpdateCameraLock();
		EnsureSimulatedBodies();
		UpdatePhysicsGrab();
		UpdateCameraInput();
		DrawViewHelpers();
		DrawSelectedNodeHelper();

		if ( Gizmo.WasLeftMouseReleased && Gizmo.HasMouseFocus && !Gizmo.Pressed.Any && !Gizmo.HasHovered && _dragDistance < 3 && !IsPicking )
		{
			_selectedBone = null;
			BackgroundClicked?.Invoke();
		}

		DrawHud();

		TickScene( RealTime.Delta );
		UpdatePhysicsPose();
	}

	private void UpdateGizmoInputs( Vector2 size )
	{
		_gizmoCamera.Position = _camera.WorldPosition;
		_gizmoCamera.Rotation = _camera.WorldRotation;
		_gizmoCamera.FieldOfView = _camera.FieldOfView;
		_gizmoCamera.ZNear = _camera.ZNear;
		_gizmoCamera.ZFar = _camera.ZFar;
		_gizmoCamera.Ortho = _camera.Orthographic;
		_gizmoCamera.OrthoHeight = _camera.OrthographicHeight;
		_gizmoCamera.Size = size;

		var cursor = _view.MousePosition;
		var hovered = _view.HasHovered || _view.HasActive;

		_gizmo.Input.Camera = _gizmoCamera;
		_gizmo.Input.CursorPosition = cursor;
		_gizmo.Input.CursorRay = _gizmoCamera.GetRay( cursor, size );
		_gizmo.Input.IsHovered = hovered && !Flying && !_orbiting && !_panning && !_zooming && !_rotatingModel && _grabBody is null;
		_gizmo.Input.LeftMouse = _leftDown && !_orbiting && _grabBody is null;
		_gizmo.Input.RightMouse = _rightDown;
		_gizmo.Input.Modifiers = _modifiers;
	}

	private void QueueGizmoPointerEvent( MousePanelEvent e, bool pressed )
	{
		var size = _view.Box.RectInner.Size;
		var input = _gizmo.Input;
		input.Camera = _gizmoCamera;
		input.CursorPosition = e.LocalPosition;
		input.CursorRay = _gizmoCamera.GetRay( e.LocalPosition, size );
		input.Modifiers = e.KeyboardModifiers;
		input.IsHovered = true;
		input.LeftMouse = pressed;
		EditorUtility.QueueGizmoPointerEvent( _gizmo, input );
	}

	private KeyboardModifiers _modifiers;

	private Ray GetCursorRay() => _gizmoCamera.GetRay( _view.MousePosition, _view.Box.RectInner.Size );

	internal void CancelViewInput()
	{
		EditorUtility.CancelGizmoPointerInput( _gizmo );
		ClearFlight();
		_leftDown = _rightDown = false;
		_orbiting = _zooming = _panning = _rotatingModel = false;
		_mouseDelta = 0;
		_modifiers = default;
		_heldKeys.Clear();
		ReleasePhysicsGrab();
		_view.SetMouseCapture( false );
	}

	internal void OnViewMouseDown( MousePanelEvent e )
	{
		_modifiers = e.KeyboardModifiers;
		var alt = _modifiers.HasFlag( KeyboardModifiers.Alt );
		var ctrl = _modifiers.HasFlag( KeyboardModifiers.Ctrl );
		var left = e.MouseButton == MouseButtons.Left;
		var right = e.MouseButton == MouseButtons.Right;

		if ( right )
			_rightDown = true;

		if ( left && !alt && TryGrabPhysicsBody() )
		{
			_leftDown = true;
			return;
		}

		if ( left )
		{
			_leftDown = true;
			if ( !alt )
				QueueGizmoPointerEvent( e, true );
		}

		_orbiting |= left && alt;
		_zooming |= right && alt;
		_rotatingModel |= right && ctrl;
		_panning |= e.MouseButton == MouseButtons.Middle;
		_dragDistance = 0;
		_mouseDelta = 0;

		if ( Flying || _orbiting || _zooming || _panning || _rotatingModel )
		{
			if ( !Flying )
				ClearFlight();
			_view.SetMouseCapture( true );
		}
	}

	internal void OnViewMouseUp( MousePanelEvent e )
	{
		_modifiers = e.KeyboardModifiers;

		if ( e.MouseButton == MouseButtons.Left )
		{
			if ( _leftDown && !_orbiting && _grabBody is null )
				QueueGizmoPointerEvent( e, false );

			_leftDown = false;
			_orbiting = false;
		}

		if ( e.MouseButton == MouseButtons.Right )
		{
			_rightDown = false;

			// A right click that never turned into a drag opens the viewport menu
			var click = _dragDistance < 3 && !_rotatingModel && !_zooming;

			_orbiting = false;
			_zooming = false;
			_rotatingModel = false;

			if ( click )
				ShowViewportContextMenu();
		}

		if ( e.MouseButton == MouseButtons.Middle )
			_panning = false;

		if ( !Flying && !_orbiting && !_zooming && !_panning && !_rotatingModel )
		{
			_view.SetMouseCapture( false );
			_heldKeys.Clear();
		}
	}

	internal void OnViewMouseMove( MousePanelEvent e )
	{
		_mouseDelta += e.MouseDelta;
		_dragDistance += e.MouseDelta.Length;
	}

	internal void OnViewMouseWheel( Vector2 value )
	{
		if ( Flying )
		{
			_dragDistance = 3;
			SceneEditorExtensions.AdjustCameraSpeed( -value.y );
			_presenter.ReportStatus( $"Camera speed: {EditorPreferences.CameraSpeed:0.##}" );
			return;
		}

		ClearFlight();
		_distance = (_distance + value.y * 24).Clamp( 1, 10000 );
	}

	public override void OnButtonEvent( ButtonEvent e )
	{
		if ( e.Button.StartsWith( "mouse", StringComparison.Ordinal ) )
		{
			base.OnButtonEvent( e );
			return;
		}

		_modifiers = e.KeyboardModifiers;

		if ( !e.Pressed )
		{
			_heldKeys.Remove( e.Button );
			base.OnButtonEvent( e );
			return;
		}

		if ( HandleViewKey( e ) )
		{
			e.StopPropagation = true;
			return;
		}

		base.OnButtonEvent( e );
	}

	private bool HandleViewKey( ButtonEvent e )
	{
		if ( Flying && e.Button is "w" or "a" or "s" or "d" or "q" or "e" )
		{
			_dragDistance = 3;
			_heldKeys.Add( e.Button );
			return true;
		}

		if ( e.HasCtrl )
		{
			if ( e.Button == "c" && _selectedBone is not null && ShowSkeleton )
			{
				CopyBoneName();
				return true;
			}

			if ( e.Button != "g" )
				return false;

			View.Grid = !View.Grid;
			SaveViewOptions();
			return true;
		}

		if ( e.HasAlt )
			return false;

		switch ( e.Button )
		{
			case "t" when GizmoSettings is { } settings:
				settings.GlobalSpace = !settings.GlobalSpace;
				return true;

			case "escape" when _selectedBone is not null: _selectedBone = null; return true;
			case "q": EditMode = "none"; return true;
			case "w": EditMode = "position"; return true;
			case "e": EditMode = "rotation"; return true;
			case "r": EditMode = "scale"; return true;
			case "l" when e.HasShift: CycleLightRig( 1 ); return true;
			case "f4": SimulatePhysics = !SimulatePhysics; return true;
			case "f6": View.BoneLines = !View.BoneLines; return true;
			case "f" when !e.HasShift: FrameModel(); return true;
		}

		return false;
	}

	private void UpdateCameraInput()
	{
		var delta = _mouseDelta;
		_mouseDelta = 0;

		if ( _rotatingModel )
		{
			View.ModelRotation = (View.ModelRotation + delta.x * 0.5f).NormalizeDegrees();

			if ( _modelObject.IsValid() )
				_modelObject.WorldRotation = new Angles( 0, View.ModelRotation, 0 );
		}
		else if ( _orbiting )
		{
			_gizmo.OrbitCameraAroundPivot( _camera, delta * 0.1f, ref _distance );
			var angles = _camera.WorldRotation.Angles();
			_angles = new Vector2( -angles.yaw, angles.pitch );
		}
		else if ( _zooming )
		{
			var zoom = (delta.x + delta.y) * 0.1f * EditorPreferences.OrbitZoomSpeed;
			_distance = (_distance + (EditorPreferences.InvertOrbitZoom ? -zoom : zoom)).Clamp( 1, 10000 );
		}
		else if ( _panning )
		{
			var pan = _camera.WorldRotation.Left * delta.x + _camera.WorldRotation.Up * delta.y;
			_origin += pan * (EditorPreferences.CameraInvertPan ? -2 : 2);
		}
		else if ( Flying || _flyTarget.HasValue )
		{
			UpdateFlight( Flying ? delta : Vector2.Zero );
		}
	}

	private void ClearFlight()
	{
		_flyTarget = null;
		_flyVelocity = default;
	}

	private void UpdateFlight( Vector2 delta )
	{
		delta *= 0.1f * EditorPreferences.CameraSensitivity;
		_angles.x = (_angles.x + delta.x).NormalizeDegrees();
		_angles.y = (_angles.y + delta.y).Clamp( -89, 89 );
		var rotation = new Angles( _angles.y, -_angles.x, 0 ).ToRotation();
		var direction = Vector3.Zero;

		if ( _heldKeys.Contains( "w" ) ) direction += rotation.Forward;
		if ( _heldKeys.Contains( "s" ) ) direction += rotation.Backward;
		if ( _heldKeys.Contains( "a" ) ) direction += rotation.Left;
		if ( _heldKeys.Contains( "d" ) ) direction += rotation.Right;
		if ( _heldKeys.Contains( "e" ) ) direction += Vector3.Up;
		if ( _heldKeys.Contains( "q" ) ) direction += Vector3.Down;

		if ( !direction.IsNearZeroLength )
		{
			var speed = EditorPreferences.CameraSpeed;
			if ( _modifiers.HasFlag( KeyboardModifiers.Shift ) ) speed *= 8;
			if ( _modifiers.HasFlag( KeyboardModifiers.Ctrl ) ) speed /= 8;

			_flyTarget ??= _camera.WorldPosition;
			_flyTarget += direction.Normal * RealTime.Delta * 100.0f * speed;
		}

		SceneEditorExtensions.SmoothCameraMovement( _camera, ref _flyTarget, ref _flyVelocity );
		// In free look the camera stays put and the orbit pivot follows its gaze.
		_origin = _camera.WorldPosition + rotation.Forward * _distance;
	}

	public override void OnDeleted()
	{
		base.OnDeleted();
		SimulatePhysics = false;
		_view?.SetMouseCapture( false );
		_gizmo.Dispose();
		_gizmoCamera.Dispose();
		_scene?.Destroy();
		_scene = null;
	}
}

// The preview ticks the editor scene itself, so this only renders it
internal sealed class ModelDocSceneView : ScenePanel
{
	private readonly ModelDocPreview _preview;

	public ModelDocSceneView( ModelDocPreview preview )
	{
		_preview = preview;
		AddClass( "modeldoc-view" );
		AcceptsFocus = true;
		CanDragScroll = false;
		Style.PointerEvents = PointerEvents.All;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		Focus();
		_preview.OnViewMouseDown( e );
		e.StopPropagation();
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		_preview.OnViewMouseUp( e );
		e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e ) => _preview.OnViewMouseMove( e );

	protected override void OnBlur( PanelEvent e ) => _preview.CancelViewInput();

	public override void OnMouseWheel( Vector2 value ) => _preview.OnViewMouseWheel( value );
}
