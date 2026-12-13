using Sandbox.ModelDoc.Document;
using Sandbox.UI;

namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview : Panel
{
	private readonly ModelDocPresenter _presenter;
	public ModelDocNameSources NameSources { get; } = new();
	private readonly ModelDocSceneView _view;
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
	private bool _zooming;
	private bool _panning;
	private bool _rotatingModel;
	private float _dragDistance;
	private bool _needsFrame;
	private int _fitFrames;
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
			_renderer.UseAnimGraph = false;
		}

		_skyMaterialPath = View.Sky;
		BackgroundColor = View.Background;
		SkyVisible = View.ShowSky;
	}

	public void SetModel( Model model )
	{
		if ( _model == model && _renderer.IsValid() )
			return;

		SimulatePhysics = false;
		ForgetSourceCaches();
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
		_needsFrame = true;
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
		if ( _model is null || _model.IsError )
			return;

		var bounds = _model.RenderBounds;
		_origin = bounds.Center;

		var radius = MathF.Max( bounds.Size.Length * 0.5f, 1.0f );
		var fov = MathX.DegreeToRadian( _camera.IsValid() ? _camera.FieldOfView : 35.0f );
		_distance = Math.Max( 8, radius / MathF.Tan( fov * 0.5f ) * 1.1f );
		_fitFrames = 8;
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

	public override void Tick()
	{
		base.Tick();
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
		if ( _needsFrame && _model is not null && _model.RenderBounds.Size.Length > 1 )
		{
			FrameModel();
			_needsFrame = false;
		}

		if ( _fitFrames > 0 )
			FitToView();

		UpdateCameraLock();
		EnsureSimulatedBodies();
		UpdatePhysicsGrab();
		UpdateCameraInput();
		DrawViewHelpers();
		DrawSelectedNodeHelper();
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
		_gizmo.Input.IsHovered = hovered && !_orbiting && !_panning && !_zooming && !_rotatingModel && _grabBody is null;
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

	private void FitToView()
	{
		_fitFrames--;
		if ( _model is null || _model.IsError || !_camera.IsValid() )
			return;

		var bounds = _model.RenderBounds;
		var mins = new Vector2( float.MaxValue );
		var maxs = new Vector2( float.MinValue );

		foreach ( var corner in bounds.Corners )
		{
			var point = _camera.PointToScreenNormal( corner );
			mins = Vector2.Min( mins, point );
			maxs = Vector2.Max( maxs, point );
		}

		var extent = MathF.Max( maxs.x - mins.x, maxs.y - mins.y );
		if ( extent <= 0.001f )
			return;

		const float target = 0.85f;
		if ( MathF.Abs( extent - target ) < 0.02f )
		{
			_fitFrames = 0;
			return;
		}

		_distance = (_distance * extent / target).Clamp( 8, 10000 );
	}

	internal void CancelViewInput()
	{
		EditorUtility.CancelGizmoPointerInput( _gizmo );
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

		_orbiting |= (right && !alt && !ctrl) || (left && alt);
		_zooming |= right && alt;
		_rotatingModel |= right && ctrl;
		_panning |= e.MouseButton == MouseButtons.Middle;
		_dragDistance = 0;
		_mouseDelta = 0;

		if ( _orbiting || _zooming || _panning || _rotatingModel )
			_view.SetMouseCapture( true );
	}

	internal void OnViewMouseUp( MousePanelEvent e )
	{
		_modifiers = e.KeyboardModifiers;

		if ( e.MouseButton == MouseButtons.Left )
		{
			if ( _leftDown && !_orbiting && _grabBody is null )
				QueueGizmoPointerEvent( e, false );

			_leftDown = false;
			_orbiting &= _rightDown;
		}

		if ( e.MouseButton == MouseButtons.Right )
		{
			_rightDown = false;

			// A right click that never turned into a drag opens the viewport menu
			var click = _dragDistance < 3 && !_rotatingModel;

			_orbiting = false;
			_zooming = false;
			_rotatingModel = false;

			if ( click )
				ShowViewportContextMenu();
		}

		if ( e.MouseButton == MouseButtons.Middle )
			_panning = false;

		if ( !_orbiting && !_zooming && !_panning && !_rotatingModel )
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

	internal void OnViewMouseWheel( Vector2 value ) => Zoom( value.y * 12 );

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
		var flying = _orbiting && _rightDown;

		if ( flying && e.Button is "w" or "a" or "s" or "d" or "q" or "e" or "lshift" or "rshift" )
		{
			_heldKeys.Add( e.Button );
			return true;
		}

		if ( e.HasCtrl )
		{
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
			_angles.x = (_angles.x + delta.x * 0.2f).NormalizeDegrees();
			_angles.y = (_angles.y + delta.y * 0.2f).Clamp( -89, 89 );
		}
		else if ( _zooming )
		{
			Zoom( delta.y );
		}
		else if ( _panning )
		{
			var scale = Math.Max( 0.02f, MathF.Pow( _distance / 150.0f, 0.75f ) * 0.3f );
			_origin += _camera.WorldRotation.Left * delta.x * scale;
			_origin += _camera.WorldRotation.Up * delta.y * scale;
		}

		if ( _orbiting )
			MoveWithKeyboard();
	}

	private void MoveWithKeyboard()
	{
		var direction = Vector3.Zero;

		if ( _heldKeys.Contains( "w" ) ) direction += _camera.WorldRotation.Forward;
		if ( _heldKeys.Contains( "s" ) ) direction += _camera.WorldRotation.Backward;
		if ( _heldKeys.Contains( "a" ) ) direction += _camera.WorldRotation.Left;
		if ( _heldKeys.Contains( "d" ) ) direction += _camera.WorldRotation.Right;
		if ( _heldKeys.Contains( "e" ) ) direction += Vector3.Up;
		if ( _heldKeys.Contains( "q" ) ) direction += Vector3.Down;

		if ( direction.IsNearZeroLength )
			return;

		var speed = Math.Max( 20.0f, _distance ) * RealTime.Delta;
		if ( _heldKeys.Contains( "lshift" ) || _heldKeys.Contains( "rshift" ) )
			speed *= 3.0f;

		_origin += direction.Normal * speed;
	}

	private void Zoom( float delta )
	{
		_distance = (_distance + delta * Math.Max( 0.1f, _distance / 100.0f )).Clamp( 1, 10000 );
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
