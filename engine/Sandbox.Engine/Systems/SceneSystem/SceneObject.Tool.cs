namespace Sandbox;

public partial class SceneObject
{
	/// <summary>
	/// A model object a native tool asked for (<c>IToolSceneHost::CreateModel</c>): a <see cref="SceneModel"/> posed by the
	/// tool when <paramref name="animated"/>, else a rigid object, made with the tool's flags (<paramref name="flags"/>, what
	/// native's <c>CMeshSystem::CreateSceneObject</c> was given) and drawing <paramref name="meshGroupMask"/>'s meshes.
	/// </summary>
	internal static SceneObject ForTool( SceneWorld world, Model model, bool animated, Transform transform, Rendering.SceneObjectFlags flags, ulong meshGroupMask )
	{
		flags = (flags & ~InternalFlags) | Rendering.SceneObjectFlags.IsLoaded;
		SceneObject made = animated ? new SceneModel( world, model, transform, flags ) : new SceneObject( world, model, transform, flags );
		if ( made.MeshGroupMask != meshGroupMask ) made.MeshGroupMask = meshGroupMask;
		return made;
	}

	/// <summary>
	/// A mesh object a native tool asked for (<c>IToolSceneHost::CreateMeshObject</c>): no model of its own, drawn from the
	/// data the tool hands over (<see cref="BufferObjectModel"/>, tool geometry), with the tool's flags and world bounds,
	/// kept as they're set from then on.
	/// </summary>
	internal static SceneObject ForToolMesh( SceneWorld world, Transform transform, Rendering.SceneObjectFlags flags, BBox bounds )
	{
		var made = new SceneObject();
		made._flags = (flags & ~InternalFlags) | Rendering.SceneObjectFlags.IsLoaded;
		made.KeepFixedBounds( false );
		made.SetKeptBounds( bounds );
		made.MakeManaged( world, null, made._flags.Value );
		made.Transform = transform;
		return made;
	}

	/// <summary>A tool's layer match id (<c>CSceneObject::SetLayerMatchID</c>), a string token's value; 0 for none.</summary>
	internal void SetToolLayerMatch( uint token )
	{
		if ( LayerMatchToken == token ) return;

		_layerMatch = token;
		NotifyChanged( Rendering.SceneObjectChange.Flags );
	}
}

public sealed partial class SceneModel
{
	/// <summary>
	/// A tool's pose (<c>IToolSceneHost::SetModelBones</c>, <c>SetModelFlex</c>): the first bones' world transforms and the
	/// flex controllers' weights, either left as they are when empty. Its bounds follow, and the pose is written once.
	/// </summary>
	internal void SetToolPose( ReadOnlySpan<Transform> bones, ReadOnlySpan<float> flex )
	{
		if ( !animNative.HasInstance ) return;

		var count = Math.Min( bones.Length, Model?.BoneCount ?? 0 );
		for ( int i = 0; i < count; i++ )
			animNative.SetWorldSpaceRenderBoneTransform( i, bones[i] );

		for ( int i = 0; i < flex.Length; i++ )
			animNative.SBox_SetFlexOverride( i, flex[i], 0.0f );

		PoseChanged();
		BonesChanged();
	}
}
