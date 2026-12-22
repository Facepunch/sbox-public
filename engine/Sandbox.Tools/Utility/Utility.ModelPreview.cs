namespace Editor;

public static partial class EditorUtility
{
	/// <summary>Render a scene ticked by the editor with its own gizmos.</summary>
	public static void ConfigureScenePreview( Sandbox.UI.ScenePanel panel, Gizmo.Instance gizmos )
	{
		panel.TickScene = false;
		panel.CaptureOwner ??= new object();
		panel.GizmoInstance = gizmos;
	}

	public static void QueueGizmoPointerEvent( Gizmo.Instance gizmos, Gizmo.Inputs input ) => gizmos.QueuePointerEvent( input );

	public static void CancelGizmoPointerInput( Gizmo.Instance gizmos ) => gizmos.CancelPointerInput();

	// -1 restores automatic LOD selection.
	public static void SetLodOverride( SceneObject sceneObject, int lod )
	{
		if ( !sceneObject.IsValid() )
			return;

		sceneObject.LodOverride = lod;
	}

	public static int GetLodCount( Model model ) => model is null || model.IsError ? 0 : model.MaxLodLevel + 1;

	public static IReadOnlyList<float> GetLodSwitchDistances( Model model ) =>
		model is null || model.IsError ? [] : model.GetLodSwitchDistances();

	// Bounds are in the bone's space.
	public static bool TryGetBoneRenderBounds( Model model, string boneName, out BBox bounds )
	{
		bounds = default;
		return model is not null && !model.IsError && model.TryGetBoneRenderBounds( boneName, out bounds );
	}

	public static bool IsBoneUsed( Model model, int boneIndex ) =>
		model is not null && !model.IsError && model.IsBoneUsed( boneIndex );
}
