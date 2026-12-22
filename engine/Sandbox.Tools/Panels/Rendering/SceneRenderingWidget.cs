using Sandbox.Engine;
using System;

namespace Editor;

/// <summary>
/// Shows a scene in a widget. It's rendered into a texture, which the window the widget is in draws in the same frame.
/// </summary>
public partial class SceneRenderingWidget : Frame
{
	static readonly List<SceneRenderingWidget> All = new();

	bool renderingStopped;
	bool renderFailed;

	/// <summary>
	/// The active scene that we're rendering
	/// </summary>
	public Scene Scene { get; set; }

	/// <summary>
	/// The camera to render from. We will fallback to Scene.Camera if this is null
	/// </summary>
	public CameraComponent Camera { get; set; }

	/// <summary>
	/// This widget manages it's own gizmo instance.
	/// </summary>
	public Gizmo.Instance GizmoInstance { get; private set; } = new();

	public bool EnableEngineOverlays { get; set; } = false;

	public SceneRenderingWidget( Widget parent = null ) : base( parent )
	{
		FocusMode = FocusMode.Click; // If we're focused we're probably accepting input, don't let tab blur us

		All.Add( this );
	}

	internal override void OnDestroyingLater()
	{
		StopRendering();
		base.OnDestroyingLater();
	}

	internal override void OnDestroying()
	{
		StopRendering();
		All.Remove( this );

		base.OnDestroying();

		GizmoInstance?.Dispose();
		GizmoInstance = default;
	}

	internal static void ShutdownRendering()
	{
		foreach ( var widget in All.ToArray() )
			widget.StopRendering();

		opaque = null;
	}

	void StopRendering()
	{
		if ( renderingStopped ) return;
		renderingStopped = true;

		if ( GameMode.IsPlayWidget( this ) )
			GameMode.ClearPlayMode();

		if ( borealis is null ) return;

		// The render thread may be drawing it
		BorealisVulkanRenderBackend.JoinRenderThread();
		borealis.Dispose();
		borealis = null;
	}

	/// <summary>
	/// Create a hidden scene editor camera, post processing will be copied from a main camera in the scene.
	/// </summary>
	public CameraComponent CreateSceneEditorCamera()
	{
		if ( Scene is null ) return null;

		using ( Scene.Push() )
		{
			var go = new GameObject( true, "editor_camera" );
			go.Flags = GameObjectFlags.Hidden | GameObjectFlags.NotSaved | GameObjectFlags.EditorOnly | GameObjectFlags.Absolute;
			var camera = go.AddComponent<CameraComponent>();
			camera.RenderExcludeTags.Add( "hidden" );
			camera.IsMainCamera = false;
			camera.IsSceneEditorCamera = true;
			return camera;
		}
	}

	/// <summary>
	/// Put a widget in front of the rendering, one it shares its parent with. The mouse goes through it to the rendering,
	/// but not through the widgets in it.
	/// </summary>
	public void AddOverlay( Widget overlay )
	{
		overlay.TransparentToMouseItself = true;
		overlay.Raise();
	}

	/// <inheritdoc cref="PreFrame"/>
	public event Action OnPreFrame;

	/// <summary>
	/// Called just before rendering.
	/// </summary>
	protected virtual void PreFrame()
	{
		OnPreFrame?.Invoke();
	}

	//
	// Input
	//

	protected override void OnMousePress( MouseEvent e )
	{
		QueueGizmoPointerEvent( e, true );
		PlayWidgetInput.For( this )?.OnMouseButton( e.Button, e.LocalPosition, true );
		base.OnMousePress( e );
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		QueueGizmoPointerEvent( e, false );
		PlayWidgetInput.For( this )?.OnMouseButton( e.Button, e.LocalPosition, false );
		base.OnMouseReleased( e );
	}

	protected override void OnMouseWheel( WheelEvent e )
	{
		PlayWidgetInput.For( this )?.OnMouseWheel( e.AngleDelta );
		base.OnMouseWheel( e );
	}

	protected override void OnBlur( FocusChangeReason reason )
	{
		GizmoInstance.CancelPointerInput();
		base.OnBlur( reason );
	}

	void QueueGizmoPointerEvent( MouseEvent e, bool pressed )
	{
		if ( !e.LeftMouseButton || GetSceneCamera() is not { } camera ) return;
		var input = GizmoInstance.Input;
		input.Camera = camera;
		input.CursorPosition = e.LocalPosition;
		input.CursorRay = camera.GetRay( e.LocalPosition, Size );
		input.Modifiers = e.KeyboardModifiers;
		input.IsHovered = LocalRect.IsInside( e.LocalPosition );
		input.LeftMouse = pressed;
		input.DoubleClick = e.IsDoubleClick;
		GizmoInstance.QueuePointerEvent( input );
	}

	/// <summary>
	/// Update common inputs for gizmo.
	/// </summary>
	public void UpdateGizmoInputs( bool hasMouseFocus = true )
	{
		var camera = GetSceneCamera();
		if ( camera is null ) return;

		var component = Camera.IsValid() ? Camera : Scene.Camera;
		component.UpdateSceneCameraTransform( camera );

		UpdateGizmoInputs( ref GizmoInstance.Input, camera, hasMouseFocus );
		if ( Gizmo.Active == GizmoInstance )
			GizmoInstance.RefreshInput();
	}

	private void UpdateGizmoInputs( ref Gizmo.Inputs input, SceneCamera camera, bool hasMouseFocus )
	{
		ArgumentNullException.ThrowIfNull( camera );

		input.Camera = camera;
		input.Modifiers = Application.KeyboardModifiers;

		if ( !hasMouseFocus )
		{
			GizmoInstance.CancelPointerInput();
			input.LeftMouse = false;
			input.RightMouse = false;
			input.CursorRay = new Ray();
			return;
		}

		input.CursorPosition = Application.CursorPosition;
		input.LeftMouse = Application.MouseButtons.HasFlag( MouseButtons.Left );
		input.RightMouse = Application.MouseButtons.HasFlag( MouseButtons.Right );

		input.CursorPosition -= ScreenPosition;
		input.CursorRay = camera.GetRay( input.CursorPosition, Size );
	}

	private SceneCamera GetSceneCamera()
	{
		if ( Camera.IsValid() )
			return Camera.SceneCamera;

		if ( !Scene.IsValid() )
			return null;

		if ( !Scene.Camera.IsValid() )
			return null;

		return Scene.Camera.SceneCamera;
	}

	/// <summary>
	/// Return a ray for the current cursor position
	/// </summary>
	public Ray CursorRay
	{
		get => GetRay( Application.CursorPosition - ScreenPosition );
	}

	/// <summary>
	/// Given a local widget position, return a Ray
	/// </summary>
	public Ray GetRay( Vector2 localPosition )
	{
		var camera = GetSceneCamera();
		if ( camera is null )
			return default;

		return camera.GetRay( localPosition, Size );
	}
}
