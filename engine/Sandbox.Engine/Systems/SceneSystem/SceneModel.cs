using NativeEngine;

namespace Sandbox;

/// <summary>
/// A model scene object that supports animations and can be rendered within a <see cref="SceneWorld"/>.
/// </summary>
[Expose]
public sealed partial class SceneModel : SceneObject
{
	internal SceneModelAnimation animNative;

	internal SceneModel() { }

	public SceneModel( SceneWorld sceneWorld, string model, Transform transform ) : this( sceneWorld, Model.Load( model ), transform ) { }

	public SceneModel( SceneWorld sceneWorld, Model model, Transform transform ) : this( sceneWorld, model, transform, Rendering.SceneObjectFlags.CastShadows | Rendering.SceneObjectFlags.IsLoaded )
	{
	}

	/// <summary>Made from <paramref name="model"/> with <paramref name="flags"/>, as SceneObject's: it animates on its own instance.</summary>
	internal SceneModel( SceneWorld sceneWorld, Model model, Transform transform, Rendering.SceneObjectFlags flags )
	{
		Assert.IsValid( sceneWorld );
		Assert.NotNull( model );

		if ( !model.HasRenderMeshes() ) model = Model.Error;

		MakeManaged( sceneWorld, model );
		_keptModel = model;
		StartResolvingDraws( model );
		FlagsAtCreation( model, flags );

		CreateAnimationInstance( model, transform );

		Tags.RemoveAll();
		Transform = transform;

		RegisterLegacyAnimationCallback();
		animNative.InitAnimation();
		PoseChanged();
	}

	internal override void Destroyed()
	{
		// An event handler can get here (loading a scene does) while native still raises events from the instance
		if ( _eventDispatches > 0 ) _destroyAfterEvents = true;
		else DestroyAnimationInstance();

		base.Destroyed();
	}

	public float PlaybackRate
	{
		get => animNative.GetPlaybackRate();
		set => animNative.SetPlaybackRate( value );
	}

	internal override void OnModelChanged()
	{
		base.OnModelChanged();
		AnimationInstanceModelChanged();
	}

	internal override void OnModelReloaded() => AnimationInstanceModelReloaded();

	internal override void OnTransformChanged( in Transform tx )
	{
		base.OnTransformChanged( tx );
		if ( animNative.HasInstance ) animNative.Instance.SetTransform( tx );
	}

	/// <summary>
	/// Sets the world space bone transform of a bone by its index.
	/// </summary>
	/// <param name="boneIndex">Bone index to set transform of.</param>
	/// <param name="transform"></param>
	/// <exception cref="ArgumentOutOfRangeException">Thrown when given index exceeds range of [0,BoneCount-1]</exception>
	public void SetBoneWorldTransform( int boneIndex, Transform transform )
	{
		OOBChecks.ThrowIfBoneOutOfBounds( boneIndex, Model?.BoneCount ?? 0, nameof( boneIndex ) );

		animNative.SetWorldSpaceRenderBoneTransform( boneIndex, transform );
		BonesChanged();
	}

	/// <summary>
	/// Returns the world space transform of a bone by its index.
	/// </summary>
	/// <param name="boneIndex">Index of the bone to calculate transform of.</param>
	/// <returns>The world space transform, or an identity transform on failure.</returns>
	public Transform GetBoneWorldTransform( int boneIndex )
	{
		// TODO: Throw on index OOB
		// TODO: Returns nullable to match GetAttachment()?
		return animNative.GetWorldSpaceRenderBoneTransform( boneIndex );
	}

	/// <summary>
	/// Fill <paramref name="dest"/> with this frame's world space bone transforms in a single interop call,
	/// indexed by bone index. Entries past the model's bone count are left as identity. Much cheaper than
	/// calling <see cref="GetBoneWorldTransform(int)"/> in a loop.
	/// </summary>
	internal unsafe void GetBoneWorldTransforms( Span<Transform> dest )
	{
		if ( animNative.IsNull || dest.IsEmpty )
			return;

		fixed ( Transform* p = dest )
			animNative.GetWorldSpaceRenderBoneTransforms( dest.Length, (IntPtr)p );
	}

	/// <summary>
	/// <see cref="GetBoneWorldTransforms"/> as the matrices native keeps and skins with, without a round trip through
	/// <see cref="Transform"/>.
	/// </summary>
	internal unsafe void GetBoneWorldMatrices( Span<Matrix3x4> dest )
	{
		if ( animNative.IsNull || dest.IsEmpty )
			return;

		fixed ( Matrix3x4* p = dest )
			animNative.GetWorldSpaceRenderBoneMatrices( dest.Length, (IntPtr)p );
	}

	/// <summary>
	/// The flex controllers' weights as native morphs the model with them - from its animation, then the overrides set
	/// through <see cref="Morphs"/> - by the model's flex controller index (<see cref="Model.GetMorphName"/>), into
	/// <paramref name="dest"/>. Returns how many the model has.
	/// </summary>
	internal unsafe int GetFlexControllerWeights( Span<float> dest )
	{
		if ( animNative.IsNull ) return 0;

		fixed ( float* p = dest )
			return animNative.GetFlexControllerWeights( (IntPtr)p, dest.Length );
	}

	/// <summary>
	/// The index of the bone closest to a world position, or -1 without bones. Resolved natively in a
	/// single interop call - no bone transforms are copied out.
	/// </summary>
	internal int GetClosestBoneIndex( Vector3 worldPoint )
	{
		if ( animNative.IsNull )
			return -1;

		return animNative.GetClosestBoneIndex( worldPoint );
	}

	/// <summary>
	/// Fill <paramref name="dest"/> with the previous frame's world space bone transforms in a single interop
	/// call - the counterpart to <see cref="GetBoneWorldTransforms"/>, for computing per-bone motion.
	/// </summary>
	internal unsafe void GetBoneWorldPreviousTransforms( Span<Transform> dest )
	{
		if ( animNative.IsNull || dest.IsEmpty )
			return;

		fixed ( Transform* p = dest )
			animNative.GetWorldSpaceRenderBonePreviousTransforms( dest.Length, (IntPtr)p );
	}

	/// <summary>
	/// Fill <paramref name="dest"/> with the parent-space bone transforms in a single interop call, indexed by
	/// bone index. Entries past the model's bone count are left as identity. Much cheaper than calling
	/// <see cref="GetParentSpaceBone(int)"/> in a loop.
	/// </summary>
	internal unsafe void GetParentSpaceBones( Span<Transform> dest )
	{
		if ( animNative.IsNull || dest.IsEmpty )
			return;

		fixed ( Transform* p = dest )
			animNative.GetParentSpaceBones( dest.Length, (IntPtr)p );
	}

	/// <summary>
	/// Returns the world space transform of a bone by its name.
	/// </summary>
	/// <param name="boneName">Name of the bone to calculate transform of.</param>
	/// <returns>The world space transform, or an identity transform on failure.</returns>
	public Transform GetBoneWorldTransform( [StringToken.Convert] string boneName ) => GetBoneWorldTransform( (StringToken)boneName );

	/// <summary>Returns the named bone's world transform, or identity when unavailable.</summary>
	public Transform GetBoneWorldTransform( StringToken boneName )
	{
		TryGetBoneWorldTransform( boneName, out var tx );
		return tx;
	}

	/// <summary>Reads a named bone in world space. An identity transform is a successful result.</summary>
	public bool TryGetBoneWorldTransform( StringToken boneName, out Transform tx )
	{
		tx = Transform.Zero;
		return animNative.HasInstance && animNative.Instance.TryGetWorldSpaceRenderBoneTransform( boneName, out tx );
	}

	/// <summary>
	/// Returns the local space transform of a bone by its index.
	/// </summary>
	/// <param name="boneIndex">Index of the bone to calculate transform of.</param>
	/// <returns>The local space transform, or an identity transform on failure.</returns>
	public Transform GetBoneLocalTransform( int boneIndex )
	{
		// TODO: Throw on index OOB
		// TODO: Returns nullable to match GetAttachment()?
		return animNative.GetLocalSpaceRenderBoneTransform( boneIndex );
	}

	/// <summary>
	/// Returns the local space transform of a bone by its name.
	/// </summary>
	/// <param name="boneName">Name of the bone to calculate transform of.</param>
	/// <returns>The local space transform, or an identity transform on failure.</returns>
	public Transform GetBoneLocalTransform( [StringToken.Convert] string boneName ) => GetBoneLocalTransform( (StringToken)boneName );

	/// <summary>Returns the named bone's parent-relative transform, or identity when unavailable.</summary>
	public Transform GetBoneLocalTransform( StringToken boneName )
	{
		TryGetBoneLocalTransform( boneName, out var tx );
		return tx;
	}

	/// <summary>Reads a named bone relative to its parent, or to the model for a root bone.</summary>
	public bool TryGetBoneLocalTransform( StringToken boneName, out Transform tx )
	{
		tx = Transform.Zero;
		return animNative.HasInstance && animNative.Instance.TryGetLocalSpaceRenderBoneTransform( boneName, out tx );
	}

	internal bool TryGetWorldSpaceAnimationTransform( StringToken boneName, out Transform tx )
	{
		tx = Transform.Zero;
		return animNative.HasInstance && animNative.Instance.TryGetWorldSpaceAnimationTransform( boneName, out tx );
	}

	internal Transform GetWorldSpaceAnimationTransform( int boneIndex )
	{
		return animNative.GetWorldSpaceAnimationTransform( boneIndex );
	}

	/// <summary>
	/// Set material group to replace materials of the model as set up in ModelDoc.
	/// </summary>
	public new void SetMaterialGroup( string name ) // TODO - REMOVE ME
	{
		base.SetMaterialGroup( name );
	}

	/// <summary>
	/// Set which body group to use.
	/// </summary>
	public void SetBodyGroup( string name, int value )
	{
		// CSceneObject::SetBodyGroup: the part's meshes out of the mask, the chosen one's in (the first for a choice past the
		// last). A part the model doesn't have changes nothing
		if ( Model is not { } model || model.native.IsNull ) return;
		var part = model.Parts.IndexForName( name );
		if ( part < 0 || part >= model.Parts.Count ) return;

		var parts = model.Parts.All[part];
		if ( value >= parts.Choices.Count ) value = 0;
		var chosen = value >= 0 && value < parts.Choices.Count ? parts.Choices[value].Mask : 0;
		MeshGroupMask = (MeshGroupMask & ~parts.Mask) | chosen;
	}

	/// <summary>
	/// Get attachment transform by name.
	/// </summary>
	/// <param name="name">Name of the attachment to calculate transform of.</param>
	/// <param name="worldspace">Whether the transform should be in world space (relative to the scene world), or local space (relative to the scene object)</param>
	/// <returns></returns>
	public Transform? GetAttachment( string name, bool worldspace = true )
	{
		if ( animNative.SBox_GetAttachment( name, worldspace, out var tx ) )
			return tx;

		return null;
	}

	internal unsafe bool GetLocalAttachments( ReadOnlySpan<StringToken> names, Span<Transform> transforms )
	{
		if ( names.Length > transforms.Length || animNative.IsNull )
			return false;

		fixed ( StringToken* keys = names )
		fixed ( Transform* dest = transforms )
			return animNative.GetLocalAttachments( names.Length, (IntPtr)keys, (IntPtr)dest );
	}

	/// <summary>
	/// Allows the scene model to not use the anim graph so it can play sequences directly
	/// </summary>
	public bool UseAnimGraph
	{
		get => animNative.GetShouldUseAnimGraph();
		set
		{
			if ( UseAnimGraph == value ) return;

			animNative.SetShouldUseAnimGraph( value );
		}
	}

	/// <summary>
	/// Get the calculated motion from animgraph since last frame
	/// </summary>
	public Transform RootMotion
	{
		get => animNative.GetRootMotion();
	}

	SceneObjectAnimationSequence _currentSequence;

	/// <summary>
	/// Allows playback of sequences directly, rather than using an animation graph.
	/// Requires <see cref="UseAnimGraph"/> disabled if the scene model has one.
	/// </summary>
	public AnimationSequence CurrentSequence
	{
		get
		{
			// Create on first access
			_currentSequence ??= new SceneObjectAnimationSequence( this );

			return _currentSequence;
		}
	}

	SceneObjectMorphCollection _morphs;

	/// <summary>
	/// Access this sceneobject's morph collection. Morphs are generally used in the model to control
	/// the face, for things like emotions and lip sync.
	/// </summary>
	public MorphCollection Morphs
	{
		get
		{
			// Create on first access
			_morphs ??= new SceneObjectMorphCollection( this );

			return _morphs;
		}
	}
}
