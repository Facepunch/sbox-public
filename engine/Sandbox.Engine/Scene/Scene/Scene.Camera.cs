namespace Sandbox;

public partial class Scene : GameObject
{
	/// <summary>
	/// The main camera: the lowest <see cref="CameraComponent.Priority"/> camera with <see cref="CameraComponent.IsMainCamera"/>
	/// set, or the lowest priority camera if none is set. Null with no cameras.
	/// </summary>
	[ActionGraphInclude]
	public CameraComponent Camera { get; private set; }

	internal void UpdateMainCamera()
	{
		CameraComponent best = null;
		foreach ( var camera in Query<CameraComponent>() )
		{
			if ( !camera.IsSceneEditorCamera && camera.IsBetterMainCameraThan( best ) ) best = camera;
		}

		Camera = best;
	}
}
