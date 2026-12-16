using NativeEngine;

namespace Sandbox;

public partial class Model
{
	Lazy<BBox> _physicsBounds;
	SceneModel.PoseBox[] _poseBoxes;

	// Only share boxes for loaded, file-backed geometry.
	internal SceneModel.PoseBox[] GetPoseBoxes()
	{
		if ( IsProcedural || native.IsError() ) return LoadPoseBoxes();
		if ( System.Threading.Volatile.Read( ref _poseBoxes ) is { } cached ) return cached;

		var boxes = LoadPoseBoxes();
		if ( boxes.Length == 0 ) return boxes;
		return System.Threading.Interlocked.CompareExchange( ref _poseBoxes, boxes, null ) ?? boxes;
	}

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
