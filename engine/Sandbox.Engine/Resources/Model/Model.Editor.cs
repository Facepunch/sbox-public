namespace Sandbox;

public partial class Model
{
	internal bool TryGetBoneRenderBounds( string boneName, out BBox bounds )
	{
		bounds = default;
		if ( !native.GetBoneRenderBounds( boneName, out var center, out var size ) )
			return false;

		bounds = BBox.FromPositionAndSize( center, size );
		return true;
	}

	internal bool IsBoneUsed( int boneIndex )
	{
		const NativeEngine.BoneFlags used =
			NativeEngine.BoneFlags.FLAG_MESH |
			NativeEngine.BoneFlags.FLAG_PHYSICS |
			NativeEngine.BoneFlags.FLAG_HITBOX |
			NativeEngine.BoneFlags.FLAG_ATTACHMENT |
			NativeEngine.BoneFlags.FLAG_BONEFLEXDRIVER |
			NativeEngine.BoneFlags.FLAG_BONE_USED_BY_VERTEX_LOD0;

		return (native.boneFlags( boneIndex ) & used) != 0;
	}
}
