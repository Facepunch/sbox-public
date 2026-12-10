using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis;

/// <summary>
/// A model drawn at a transform - the managed counterpart of a native <c>CSceneObject</c> with a model.
/// </summary>
public sealed class MeshObject : RenderObject
{
	RenderMesh mesh;

	/// <summary>
	/// A mesh drawn at a transform.
	/// </summary>
	public MeshObject( RenderMesh mesh, Transform transform )
	{
		Mesh = mesh;
		Transform = transform;
	}

	/// <summary>
	/// What to draw. Setting it sets <see cref="RenderObject.LocalBounds"/> to the mesh's. Null draws nothing.
	/// </summary>
	public RenderMesh Mesh
	{
		get => mesh;
		set
		{
			if ( !ReferenceEquals( mesh, value ) ) ShadowChanged();
			mesh = value;
			LocalBounds = value?.Bounds ?? default;
			WantsFrameBufferCopy = MaterialOverride is { } material ? RenderMesh.ReadsFrameBuffer( material ) : value?.ReadsFrameBufferCopy ?? false;
			WantsStencil = MaterialOverride is { } stencilMaterial ? stencilMaterial.NeedsStencil : value?.NeedsStencil ?? false;
			UpdateAnimation();
			DrawChanged();
		}
	}

	/// <summary>
	/// Colour multiplier. Alpha fades opaque geometry with dithering and no prepass;
	/// translucent geometry becomes more transparent and stops casting shadows (<c>SetAlphaFade</c>).
	/// </summary>
	public Color Tint
	{
		get;
		set
		{
			// Only alpha reaches a shadow: a faded caster dithers. Fading or not decides its lists
			var faded = field.a != value.a;
			var lists = field.a < 1 != value.a < 1;
			var changed = !field.Equals( value );
			field = value;
			if ( faded ) ShadowChanged();
			if ( lists ) DrawChanged();
			if ( changed ) Changed( WorldNote.Entry );
		}
	} = Color.White;

	/// <summary>
	/// Replace all draw materials (<c>SceneObject.SetMaterialOverride</c>). Blend flags select passes; disables the depth fast path.
	/// </summary>
	public GpuMaterial MaterialOverride
	{
		get;
		set
		{
			var changed = field != value;
			field = value;
			OverrideTranslucent = RenderMesh.IsTranslucent( value );
			OverrideAlphaTest = RenderMesh.IsAlphaTest( value );
			WantsFrameBufferCopy = value is not null ? RenderMesh.ReadsFrameBuffer( value ) : mesh?.ReadsFrameBufferCopy ?? false;
			WantsStencil = value is not null ? value.NeedsStencil : mesh?.NeedsStencil ?? false;
			UpdateAnimation();
			if ( !changed ) return;
			ShadowChanged();
			DrawChanged();
		}
	}

	/// <inheritdoc/>
	internal override RenderMesh.LodAnimation MaterialAnimation => MaterialOverride is { } material ? Override( material.AnimatesVertices ) : mesh is null ? default : mesh.Animation;

	/// <summary>An override material draws every LOD: all of them animate or none does.</summary>
	static RenderMesh.LodAnimation Override( bool? animates ) => new( animates == true ? ulong.MaxValue : 0, ulong.MaxValue, animates is null );

	/// <summary>
	/// Whether a material it draws with needs a stencil in the view's depth (<see cref="GpuMaterial.NeedsStencil"/>).
	/// Recomputed when the mesh or material override changes.
	/// </summary>
	internal bool WantsStencil { get; private set; }

	/// <summary>
	/// Translucent draws need a frame copy and refraction depth (<c>SCENEOBJECTFLAG_WANTS_FRAMEBUFFER_COPY_TEXTURE</c>).
	/// Recomputed when the mesh or material override changes.
	/// </summary>
	public bool WantsFrameBufferCopy
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Work run around this object's draws in colour layers, or null. Prevents instancing.
	/// </summary>
	public DrawCallbacks Callbacks
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Per-object attributes override view attributes and prevent instancing (<c>CBaseSceneObjectDesc</c>).
	/// </summary>
	public ShaderParameters Attributes
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Where <see cref="Attributes"/> come from when they're read as the object draws rather than set, or null. The views of a
	/// render ask it once, for the objects they prepare (<see cref="RefreshAttributes"/>), so attributes that can change without
	/// notice aren't read for every object in the world each frame, off screen too.
	/// </summary>
	internal IAttributeSource AttributesFrom
	{
		get;
		set
		{
			if ( (field is null) != (value is null) ) AttributeSourceChanged( value is null ? -1 : 1 );
			field = value;
		}
	}

	/// <summary>
	/// The render <see cref="AttributesFrom"/> last brought <see cref="Attributes"/> up to date in.
	/// </summary>
	long attributesRender;

	/// <summary>
	/// Bring <see cref="Attributes"/> up to date from <see cref="AttributesFrom"/>, once a render (<paramref name="render"/>,
	/// its <see cref="RenderSystem.RenderNumber"/>). On the render's main thread.
	/// </summary>
	internal void RefreshAttributes( long render )
	{
		if ( AttributesFrom is not { } source || attributesRender == render ) return;

		attributesRender = render;
		source.Refresh( this );
	}

	/// <summary>
	/// Forward-only lightmap attributes below object attributes (<c>SetBakedLightingAttributes</c>).
	/// Supplied by the bridge; prevents instancing.
	/// </summary>
	internal ShaderParameters LightmapAttributes
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// The override's material flags, read once when it's set so preparing a frame doesn't call native.
	/// </summary>
	internal bool OverrideTranslucent { get; private set; }
	internal bool OverrideAlphaTest { get; private set; }

	/// <summary>
	/// How the object blends at a LOD: its override's blend, or its mesh's.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal MeshBlend BlendForLod( int lod )
	{
		if ( MaterialOverride is not null ) return OverrideTranslucent ? MeshBlend.Translucent : MeshBlend.Opaque;
		return Mesh?.BlendForLod( lod ) ?? MeshBlend.Opaque;
	}

	/// <summary>
	/// Drawn into shadow maps. On by default, like <c>ModelRenderer.RenderType</c>'s default.
	/// </summary>
	public bool CastShadows
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
		}
	} = true;

	/// <summary>
	/// Cast shadows from both faces (Unity's <c>ShadowCastingMode.TwoSided</c>): shadow views draw it two-sided
	/// (<see cref="Gpu.GpuContext.TwoSided"/>), whatever its materials cull, while every other pass culls as they do. For a
	/// shell modelled inside out, whose roof faces away from the sun, or a single-sided wall. Not instanced with objects
	/// that cull, nor drawn GPU-driven or resident.
	/// </summary>
	public bool ShadowTwoSided
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
			ShadowChanged();
		}
	}

	/// <summary>
	/// Whether its transform mirrors it (an odd number of negative scale axes), which reverses its triangles' winding: every
	/// pass draws it with the opposite front face (<see cref="Gpu.GpuContext.Mirrored"/>). Not instanced with objects that
	/// aren't mirrored, nor drawn GPU-driven or resident.
	/// </summary>
	public bool Mirrored
	{
		get;
		private set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
			ShadowChanged();
		}
	}

	private protected override void TransformChanged()
	{
		var scale = Transform.Scale;
		Mirrored = scale.x < 0 ^ scale.y < 0 ^ scale.z < 0;
	}

	/// <summary>
	/// Enable opaque draws in colour, prepass and shadows (<c>SCENEOBJECTFLAG_IS_OPAQUE</c>).
	/// </summary>
	public bool DrawsOpaque
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Enable translucent draws (<c>SCENEOBJECTFLAG_IS_TRANSLUCENT</c>).
	/// </summary>
	public bool DrawsTranslucent
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Include in the depth prepass (inverse of <c>SCENEOBJECTFLAG_NO_Z_PREPASS</c>).
	/// </summary>
	public bool DepthPrepass
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Can be occlusion culled (inverse of <c>SCENEOBJECTFLAG_NO_OCCLUSION_CULLING</c>).
	/// </summary>
	public bool OcclusionCulling
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Light non-lightmapped draws from a probe volume (<c>SCENEOBJECTFLAG_NEEDS_LIGHT_PROBE</c>).
	/// </summary>
	public bool NeedsLightProbe
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// World-space probe selection point; null uses bounds centre (<c>CSceneObject::GetLightingOrigin</c>).
	/// </summary>
	public Vector3? LightingOrigin { get; set; }

	/// <summary>
	/// The light probe volume the map compiler bound it to (<see cref="LightProbeVolume.Handshake"/>), chosen before any by
	/// position; zero for none.
	/// </summary>
	public int LightProbeHandshake { get; set; }

	/// <summary>
	/// Probe light-group token (<c>LightGroup</c>); zero means none.
	/// </summary>
	public uint LightGroup { get; set; }

	/// <summary>
	/// Cached probe index (-1 for none) and selection inputs. Only main-view Prepare writes this cache.
	/// </summary>
	internal int ProbeChoice = -1;
	internal Vector3 ProbeCenter, ProbeExtents, ProbeOrigin;
	internal uint ProbeLightGroup;
	internal int ProbeHandshake;
	internal long ProbeVolumesKey = long.MinValue;

	/// <summary>
	/// Fixed LOD, clamped to the mesh's range; -1 selects by screen size (<c>CSceneObject::SetLOD</c>).
	/// </summary>
	public int LodOverride
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
			DrawChanged();
		}
	} = -1;

	/// <summary>
	/// Include in the decal layer (<c>SCENEOBJECTFLAG_IS_DECAL</c>). Opaque/translucent flags can also enable other layers.
	/// </summary>
	public bool Decal
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Static-overlay sort order, lowest first (<c>RenderOrder</c>).
	/// </summary>
	public int RenderOrder
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	Transform[] bones = [];
	Matrix3x4[] boneMatrices = [];

	/// <summary>
	/// World-space bones by model index. Empty draws its mesh rigid at the object's transform (<see cref="IsSkinned"/>).
	/// Set <see cref="RenderObject.LocalBounds"/> to fit the pose; bones do not update bounds.
	/// </summary>
	public ReadOnlySpan<Transform> Bones => bones;

	/// <summary>
	/// Pose a skinned mesh: its bones' world transforms, by model bone index. They're copied.
	/// </summary>
	public void SetBones( ReadOnlySpan<Transform> worldBones )
	{
		// The transforms and the drawn matrices sized each on their own: a pose written in place (PoseBoneMatrices) empties
		// the transforms but leaves its matrices drawn, which is what this pose is compared with. None is the bind pose
		if ( bones.Length != worldBones.Length ) bones = new Transform[worldBones.Length];
		var changed = boneMatrices.Length != worldBones.Length;
		var matrices = changed ? new Matrix3x4[worldBones.Length] : boneMatrices;
		for ( int i = 0; i < worldBones.Length; i++ )
		{
			var matrix = Matrix3x4.From( worldBones[i] );
			changed |= !SameMatrix( matrices[i], matrix );
			bones[i] = worldBones[i];
			matrices[i] = matrix;
		}

		var posed = boneMatrices.Length > 0;
		boneMatrices = matrices;

		// Set whole here: a pose written in place before it isn't taken over this one
		posePending = false;
		if ( changed ) Posed();

		// Posed or not decides whether it's skinned (IsSkinned)
		if ( posed != matrices.Length > 0 ) DrawChanged();
	}

	static bool SameMatrix( in Matrix3x4 a, in Matrix3x4 b ) => MemoryMarshal.AsBytes( new ReadOnlySpan<Matrix3x4>( in a ) ).SequenceEqual( MemoryMarshal.AsBytes( new ReadOnlySpan<Matrix3x4>( in b ) ) );

	// The pose being written (PoseBoneMatrices), drawn once it's taken (TakePose); and whether one was written since
	Matrix3x4[] poseWritten = [];
	volatile bool posePending;

	/// <summary>
	/// Pose a skinned mesh in place: room for <paramref name="count"/> world-space bone matrices, by model bone index, for the
	/// caller to fill - <see cref="SetBones"/> without converting or copying. <see cref="Bones"/> is left empty. The pose is a
	/// second array, drawn from once <see cref="TakePose"/> swaps it in: animation workers write the next frame's pose while a
	/// frame is drawn from the last one.
	/// </summary>
	internal Span<Matrix3x4> PoseBoneMatrices( int count )
	{
		if ( bones.Length != 0 ) bones = [];
		if ( poseWritten.Length != count ) poseWritten = new Matrix3x4[count];
		posePending = true;
		return poseWritten;
	}

	/// <summary>
	/// Draw the pose last written with <see cref="PoseBoneMatrices"/> from now on, if one was: a reference swap, at the sync
	/// point (the world writing the object's change), when nothing writes or draws it.
	/// </summary>
	internal void TakePose()
	{
		if ( !posePending ) return;
		posePending = false;
		var changed = !MemoryMarshal.AsBytes( poseWritten.AsSpan() ).SequenceEqual( MemoryMarshal.AsBytes( boneMatrices.AsSpan() ) );
		var posed = boneMatrices.Length > 0;
		(boneMatrices, poseWritten) = (poseWritten, boneMatrices);
		if ( changed ) Posed();
		if ( posed != boneMatrices.Length > 0 ) DrawChanged();
	}

	/// <summary>
	/// A new pose changes its silhouette where it stands: one that isn't static starts settling again, as if it had moved, so
	/// no settled cache keeps the pose it had (<see cref="Shadows.SettledCasters"/>). The same pose again (the editor's preview
	/// sends the bind pose every frame) changes nothing, so a still skinned prop settles. A static one's caches are its
	/// owner's promise that it doesn't change.
	/// </summary>
	void Posed()
	{
		if ( !IsStatic ) ShadowChanged();
	}

	/// <summary>
	/// Its shape changed where it stands without its pose changing: new flex weights (<c>SceneModelMorphs.Take</c>), as a new
	/// pose does (<see cref="Posed"/>). Deformation volumes and anchors say so themselves.
	/// </summary>
	internal void ShapeChanged() => Posed();

	/// <summary>
	/// <see cref="Bones"/> as matrices.
	/// </summary>
	internal ReadOnlySpan<Matrix3x4> BoneMatrices => boneMatrices;

	/// <summary>
	/// Whether it's drawn skinned, from bones: its mesh has a skeleton or morphs, and something poses, morphs or deforms it;
	/// or its mesh is rigid and deformation volumes deform it, skinned with no weights by its transform.
	/// One nothing does draws rigid at its transform, its vertices as they're stored, as a model placed as it is always has
	/// (native's <c>BaseSceneObjectDesc</c>).
	/// </summary>
	internal bool IsSkinned
	{
		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		get => mesh is { } drawn && (drawn.IsSkinned && (boneMatrices.Length > 0 || MorphSource is not null) || drawn.Deformable && DeformationVolumes.Length > 0);
	}

	/// <summary>
	/// Shader-layout deformation volumes (<c>SceneModel.DeformationVolumes</c>).
	/// Forces vertex-cache skinning; callers must update bounds.
	/// </summary>
	internal DeformationVolume[] DeformationVolumes
	{
		get;
		set
		{
			// Deformed or not decides how it instances
			var deformed = field.Length > 0 != value.Length > 0;
			var shaped = !field.AsSpan().SequenceEqual( value );
			field = value;
			if ( deformed ) DrawChanged();

			// They move its vertices where it stands: a settled cache can't keep the old shape
			if ( shaped ) Posed();
		}
	} = [];

	/// <summary>
	/// A model-space anchor per model bone the volumes move it rigidly by (<c>SceneModel.DeformationAnchors</c>),
	/// or none to deform it as usual.
	/// </summary>
	internal Vector4[] DeformationAnchors
	{
		get;
		set
		{
			var shaped = !field.AsSpan().SequenceEqual( value );
			field = value;
			if ( shaped ) Posed();
		}
	} = [];

	/// <summary>
	/// Whether any volumes deform it (<see cref="DeformationVolumes"/>).
	/// </summary>
	internal bool IsDeformed => DeformationVolumes.Length > 0 && IsSkinned;

	/// <summary>
	/// Supplies this frame's evaluated morphs; null when it doesn't morph.
	/// </summary>
	public IMorphSource MorphSource
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	}

	/// <summary>
	/// Per-mesh skinning slots shared by all views this frame.
	/// </summary>
	internal int[] SkinSlots = [];

	/// <summary>
	/// Last main-view LOD, reused by mid-frame <c>Graphics.Render</c> calls.
	/// </summary>
	internal int DrawnLod;
	internal int SkinGeneration = -1;

	/// <summary>
	/// The LOD nearest <paramref name="preferred"/>, coarser first, whose every mesh has a slot in <see cref="SkinSlots"/>, or -1
	/// for none. Views skin only the LOD they draw (a shadow view its own), and a mesh the vertex cache had no room for has no slot.
	/// A preferred LOD with nothing to draw (its draws all hidden) is kept, so it still draws nothing. Only meaningful while
	/// <see cref="SkinGeneration"/> is the frame's.
	/// </summary>
	internal int PosedLod( int preferred )
	{
		if ( Mesh.MeshesForLod( preferred ).IsEmpty ) return preferred;

		var count = Mesh.LodCount;
		for ( int step = 0; step < count; step++ )
		{
			if ( preferred + step < count && SkinnedAt( preferred + step ) ) return preferred + step;
			if ( step > 0 && preferred - step >= 0 && SkinnedAt( preferred - step ) ) return preferred - step;
		}

		return -1;
	}

	bool SkinnedAt( int lod )
	{
		var meshes = Mesh.MeshesForLod( lod );
		if ( meshes.IsEmpty ) return false;

		foreach ( var m in meshes )
		{
			if ( (uint)m >= (uint)SkinSlots.Length || SkinSlots[m] < 0 ) return false;
		}

		return true;
	}
}
