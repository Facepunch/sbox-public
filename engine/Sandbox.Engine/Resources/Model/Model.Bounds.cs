using NativeEngine;
using System.Threading;

namespace Sandbox;

public partial class Model
{
	Lazy<BBox> _physicsBounds;
	object _renderBoneBoxesLock;
	SceneModel.PoseBox[] _renderBoneBoxes;
	int _renderBoneBoxesRevision;
	int _renderBoneBoxesVersion;

	// Native lists these boxes from the model alone. Animation instances sharing its geometry can read the same array.
	internal ReadOnlyMemory<SceneModel.PoseBox> GetRenderBoneBoxes( int poseVersion )
	{
		// A procedural mesh's bounds can be edited in place without a resource reload.
		if ( IsProcedural ) return ReadRenderBoneBoxes();

		lock ( LazyInitializer.EnsureInitialized( ref _renderBoneBoxesLock ) )
		{
			var revision = Revision;
			if ( _renderBoneBoxes is null || _renderBoneBoxesRevision != revision || _renderBoneBoxesVersion != poseVersion )
			{
				_renderBoneBoxes = ReadRenderBoneBoxes();
				_renderBoneBoxesRevision = revision;
				_renderBoneBoxesVersion = poseVersion;
			}

			return _renderBoneBoxes;
		}
	}

	unsafe SceneModel.PoseBox[] ReadRenderBoneBoxes()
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
