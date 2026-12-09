namespace Sandbox.UI;

/// <summary>
/// An orbitable model preview with its own scene, lighting and camera.
/// </summary>
[AssetPreviewFor( typeof( Model ) )]
public sealed class ModelPreview : ScenePanel
{
	readonly CameraComponent camera;
	readonly Model model;
	float pitch = 20;
	float yaw = 145;
	float distanceScale = 1;

	/// <summary>
	/// Frames the supplied model and enables drag to orbit and wheel to zoom.
	/// </summary>
	public ModelPreview( Model model )
	{
		this.model = model;
		Style.PointerEvents = PointerEvents.All;
		Style.Cursor = "grab";
		CanDragScroll = false;

		camera = RenderScene.CreateObject().AddComponent<CameraComponent>();
		camera.BackgroundColor = Color.FromBytes( 32, 35, 40 );
		camera.FovAxis = CameraComponent.Axis.Vertical;
		camera.FieldOfView = 35;
		RenderScene.CreateObject().AddComponent<SkinnedModelRenderer>().Model = model;

		var sun = RenderScene.CreateObject();
		sun.WorldRotation = Rotation.From( 55, 135, 0 );
		sun.AddComponent<DirectionalLight>().LightColor = Color.White * 1.5f;
		RenderScene.CreateObject().AddComponent<AmbientLight>().Color = Color.White * 0.35f;
	}

	/// <summary>
	/// Dragging the model orbits the camera around its bounds.
	/// </summary>
	public override bool WantsDrag => true;

	protected override void OnDrag( DragEvent e )
	{
		var delta = e.MouseDelta * ScaleFromScreen;
		yaw -= delta.x * 0.4f;
		pitch = Math.Clamp( pitch + delta.y * 0.4f, -89, 89 );
		e.StopPropagation();
	}

	/// <summary>
	/// Changes camera distance relative to the fitted view.
	/// </summary>
	public override void OnMouseWheel( Vector2 value )
	{
		distanceScale = Math.Clamp( distanceScale * MathF.Pow( 1.15f, value.y ), 0.12f, 8 );
	}

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		pitch = 20;
		yaw = 145;
		distanceScale = 1;
		e.StopPropagation();
	}

	/// <summary>
	/// Keeps the model framed as the viewport or model bounds change.
	/// </summary>
	public override void Tick()
	{
		var size = Box.RectInner.Size;
		if ( model.IsValid() && size.x > 0 && size.y > 0 )
		{
			var bounds = model.RenderBounds;
			var radius = Math.Max( bounds.Size.Length * 0.5f, 0.01f );
			var aspect = size.x / size.y;
			var distance = MathX.SphereCameraDistance( radius, camera.FieldOfView ) / Math.Min( 1, aspect ) * distanceScale;

			camera.CustomSize = size;
			camera.ZNear = Math.Max( 0.001f, distance - radius * 1.1f );
			camera.ZFar = distance + radius * 2;
			camera.WorldRotation = Rotation.From( pitch, yaw, 0 );
			camera.WorldPosition = bounds.Center - camera.WorldRotation.Forward * distance;
		}
		base.Tick();
	}
}
