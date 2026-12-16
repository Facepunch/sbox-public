using NativeEngine;

namespace Sandbox;

public partial class Model
{
	Lazy<BBox> _physicsBounds;
	Lazy<SceneModel.PoseBox[]> _poseBoxes;

	// Mesh boxes are shared by every pose. Only the bone matrices vary by instance.
	internal ReadOnlySpan<SceneModel.PoseBox> PoseBoxes => _poseBoxes.Value;

	unsafe SceneModel.PoseBox[] LoadPoseBoxes()
	{
		var count = ModelAnimationInstance.GetRenderBoneBoxes( native, IntPtr.Zero, 0 );
		if ( count == 0 ) return [];

		var boxes = new AnimationBoneBox[count];
		fixed ( AnimationBoneBox* p = boxes )
			ModelAnimationInstance.GetRenderBoneBoxes( native, (IntPtr)p, count );

		return SceneModel.PoseBoxes( boxes );
	}

	/// <summary>
	/// Total bounds of all the meshes.
	/// </summary>
	public BBox Bounds => native.GetMeshBounds();

	/// <summary>
	/// Total bounds of all the physics shapes.
	/// </summary>
	public BBox PhysicsBounds => (_physicsBounds ??= new( () => native.GetPhysicsBounds() )).Value;

	/// <summary>
	/// Render view bounds.
	/// </summary>
	public BBox RenderBounds => native.GetModelRenderBounds();
}
