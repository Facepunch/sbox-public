namespace Sandbox;

/// <summary>
/// Script-friendly <see cref="ICameraModifier"/> bridge that exposes <see cref="CameraView"/> without
/// by-reference interface signatures. Derive from this component in scripts or attach it and assign
/// <see cref="OnModifyCamera"/> and <see cref="OnPostCameraSetup"/>.
/// </summary>
[Expose]
public class CameraModifier : Component, ICameraModifier
{
	/// <summary>
	/// Lower runs first - a player's camera ~0, vehicles ~100, held weapons ~200.
	/// </summary>
	[Property]
	public virtual int CameraOrder { get; set; }

	/// <summary>
	/// Optional callback invoked while composing the camera view. Returns the modified view.
	/// </summary>
	public Func<CameraComponent, CameraView, CameraView> OnModifyCamera { get; set; }

	/// <summary>
	/// Optional callback invoked after the camera's final view is composed.
	/// </summary>
	public Action<CameraComponent, CameraView> OnPostCameraSetup { get; set; }

	int ICameraModifier.CameraOrder => CameraOrder;

	void ICameraModifier.ModifyCamera( CameraComponent camera, ref CameraView view )
	{
		view = ModifyCamera( camera, view );
		if ( OnModifyCamera is not null )
			view = OnModifyCamera( camera, view );
	}

	void ICameraModifier.PostCameraSetup( CameraComponent camera, in CameraView view )
	{
		PostCameraSetup( camera, view );
		OnPostCameraSetup?.Invoke( camera, view );
	}

	/// <summary>
	/// Override to reshape the camera view each frame and return the updated view.
	/// </summary>
	protected virtual CameraView ModifyCamera( CameraComponent camera, CameraView view ) => view;

	/// <summary>
	/// Override to react after all modifiers have finished composing the camera view.
	/// </summary>
	protected virtual void PostCameraSetup( CameraComponent camera, CameraView view ) { }
}
