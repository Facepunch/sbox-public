using System.Threading;

namespace Sandbox;

public sealed partial class SkinnedModelRenderer
{
	internal readonly Dictionary<BoneCollection.Bone, GameObject> boneToGameObject = new();

	/// <summary>
	/// Get the GameObject of a specific bone.
	/// </summary>
	/// <param name="index"></param>
	/// <returns></returns>
	public GameObject GetBoneObject( int index )
	{
		if ( Model is null )
			return null;

		if ( index < 0 || index >= Model.Bones.AllBones.Count )
			return null;

		var bone = Model.Bones.AllBones[index];

		if ( boneToGameObject.TryGetValue( bone, out var gameObject ) )
		{
			return gameObject;
		}

		return null;
	}

	/// <summary>
	/// Find a bone's GameObject by bone name. 
	/// </summary>
	public GameObject GetBoneObject( [StringToken.Convert] string boneName ) => GetBoneObject( (StringToken)boneName );

	/// <summary>Find the named bone's GameObject in the current model.</summary>
	public GameObject GetBoneObject( StringToken boneName ) => GetBoneObject( Model?.Bones.GetBone( boneName ) );

	/// <inheritdoc cref="GetBoneObject(int)"/>
	public override GameObject GetBoneObject( BoneCollection.Bone bone )
	{
		if ( Model?.ContainsBone( bone ) != true )
			return null;

		if ( boneToGameObject.TryGetValue( bone, out var gameObject ) )
		{
			return gameObject;
		}

		return null;
	}

	void BuildBoneHierarchy()
	{
		ClearBoneProxies();

		if ( !CreateBoneObjects )
			return;

		if ( Model is null )
			return;

		var boneObjects = Model.CreateBoneObjects( GameObject );

		boneToGameObject.Clear();

		foreach ( var entry in boneObjects )
		{
			boneToGameObject[entry.Key] = entry.Value;

			if ( entry.Value.Flags.Contains( GameObjectFlags.ProceduralBone ) )
				continue;

			if ( entry.Value.Flags.Contains( GameObjectFlags.Absolute ) )
				continue;

			var bone = entry.Key;

			entry.Value.LocalTransform = bone.Parent is { } parent
				? parent.LocalTransform.ToLocal( bone.LocalTransform )
				: bone.LocalTransform;
		}
	}

	void ClearBoneProxies()
	{
		if ( boneToGameObject.Count == 0 )
			return;

		foreach ( var o in boneToGameObject )
		{
			if ( !o.Value.IsValid() )
				continue;

			o.Value.Flags &= ~GameObjectFlags.Bone;
		}

		boneToGameObject.Clear();
	}

	// During model changes an index can still be in range but refer to another bone.
	bool HasCurrentSceneModel => Model is not null && SceneModel.IsValid() && SceneModel.Model == Model;

	bool HasPoseBone( int index ) => index >= 0 && HasCurrentSceneModel && SceneModel.animNative.HasPoseBone( index );

	bool HasPoseBone( BoneCollection.Bone bone ) => Model?.ContainsBone( bone ) == true && HasPoseBone( bone.Index );

	/// <summary>
	/// Try to get the final worldspace bone transform.
	/// </summary>
	public bool TryGetBoneTransform( [StringToken.Convert] string boneName, out Transform tx ) => TryGetBoneTransform( (StringToken)boneName, out tx );

	/// <summary>
	/// Reads the named bone's final world transform from the current model. Missing bones return false
	/// and identity; a bone whose transform is identity returns true. Tokens survive model changes.
	/// </summary>
	public bool TryGetBoneTransform( StringToken boneName, out Transform tx )
	{
		tx = global::Transform.Zero;
		return HasCurrentSceneModel && SceneModel.TryGetBoneWorldTransform( boneName, out tx );
	}

	/// <summary>
	/// Try to get the final worldspace bone transform.
	/// </summary>
	public bool TryGetBoneTransform( in BoneCollection.Bone bone, out Transform tx )
	{
		tx = global::Transform.Zero;

		if ( !HasPoseBone( bone ) ) return false;

		tx = SceneModel.GetBoneWorldTransform( bone.Index );

		return true;
	}

	public bool TryGetBoneTransformLocal( [StringToken.Convert] string boneName, out Transform tx ) => TryGetBoneTransformLocal( (StringToken)boneName, out tx );

	/// <summary>Reads the named bone relative to its parent, or to the model for a root bone.</summary>
	public bool TryGetBoneTransformLocal( StringToken boneName, out Transform tx )
	{
		tx = global::Transform.Zero;
		return HasCurrentSceneModel && SceneModel.TryGetBoneLocalTransform( boneName, out tx );
	}

	public bool TryGetBoneTransformLocal( in BoneCollection.Bone bone, out Transform tx )
	{
		tx = global::Transform.Zero;

		if ( !HasPoseBone( bone ) ) return false;

		tx = SceneModel.GetBoneLocalTransform( bone.Index );

		return true;
	}

	/// <summary>
	/// Try to get the worldspace bone transform after animation but before physics and procedural bones.
	/// </summary>
	public bool TryGetBoneTransformAnimation( in BoneCollection.Bone bone, out Transform tx )
	{
		tx = global::Transform.Zero;

		if ( !HasPoseBone( bone ) ) return false;

		tx = SceneModel.GetWorldSpaceAnimationTransform( bone.Index );

		return true;
	}

	/// <summary>Reads the named bone in world space after animation and before physics and procedural bones.</summary>
	public bool TryGetBoneTransformAnimation( StringToken boneName, out Transform tx )
	{
		tx = global::Transform.Zero;
		return HasCurrentSceneModel && SceneModel.TryGetWorldSpaceAnimationTransform( boneName, out tx );
	}

	/// <summary>Sets a world-space override for a bone belonging to the current model skeleton.</summary>
	/// <remarks>Ignores bones from another skeleton or from before a model reload.</remarks>
	public void SetBoneTransform( in BoneCollection.Bone bone, Transform transform )
	{
		if ( !SceneModel.IsValid() ) return;
		ArgumentNullException.ThrowIfNull( bone, nameof( bone ) );
		if ( HasPoseBone( bone ) )
			SceneModel.SetBoneOverride( bone.Index, transform );
	}

	/// <summary>Sets the named bone's world-space override. Returns false when the bone is unavailable.</summary>
	public bool TrySetBoneTransform( StringToken boneName, Transform transform )
	{
		var index = Model?.FindBoneIndex( boneName ) ?? -1;
		if ( !HasPoseBone( index ) ) return false;
		SceneModel.SetBoneOverride( index, transform );
		return true;
	}

	/// <summary>Sets the named bone's world-space override.</summary>
	/// <exception cref="ArgumentException">The bone is unavailable in the current model.</exception>
	public void SetBoneTransform( StringToken boneName, Transform transform )
	{
		if ( !TrySetBoneTransform( boneName, transform ) )
			throw new ArgumentException( "The bone is unavailable in the current model.", nameof( boneName ) );
	}

	public void ClearPhysicsBones()
	{
		if ( !SceneModel.IsValid() ) return;
		SceneModel.ClearBoneOverrides();
	}

	/// <summary>
	/// The bone closest to a world position, or null when there's no model. Resolved natively in one
	/// call - nothing is allocated or copied. Use for sticking things to the nearest bone (impact
	/// decals, gibs).
	/// </summary>
	public BoneCollection.Bone GetClosestBone( Vector3 worldPoint )
	{
		if ( Model is null || !SceneModel.IsValid() )
			return null;

		var index = SceneModel.GetClosestBoneIndex( worldPoint );
		if ( index < 0 || index >= Model.Bones.AllBones.Count )
			return null;

		return Model.Bones.AllBones[index];
	}

	/// <summary>
	/// Allocate an array of bone transforms in either world space or parent space.
	/// </summary>
	public Transform[] GetBoneTransforms( bool world )
	{
		Assert.NotNull( Model, "Model should not be null when calling GetBoneTransforms" );

		Transform[] transforms = new Transform[Model.BoneCount];

		// World space has a batch fill - one interop call instead of one per bone.
		if ( world && SceneModel.IsValid() )
		{
			SceneModel.GetBoneWorldTransforms( transforms );
			return transforms;
		}

		// Without a scene model, as on a headless peer, the bind pose where we stand
		var model = WorldTransform;

		for ( int i = 0; i < Model.BoneCount; i++ )
		{
			if ( world )
			{
				transforms[i] = SceneModel?.GetBoneWorldTransform( i ) ?? model.ToWorld( Model.GetBoneTransform( i ) );
			}
			else
			{
				transforms[i] = SceneModel?.GetBoneLocalTransform( i ) ?? Model.GetBoneTransform( i );
			}
		}

		return transforms;
	}

	public record struct BoneVelocity( Vector3 Linear, Vector3 Angular );

	/// <summary>
	/// Allocate an array of bone velocities in world space
	/// </summary>
	public BoneVelocity[] GetBoneVelocities()
	{
		Assert.NotNull( Model, "Model should not be null when calling GetBoneVelocities" );

		BoneVelocity[] transforms = new BoneVelocity[Model.BoneCount];

		if ( !HasPoseBone( transforms.Length - 1 ) )
			return transforms;

		for ( int i = 0; i < Model.BoneCount; i++ )
		{
			SceneModel.GetBoneVelocity( i, out var linear, out var angular );
			transforms[i] = new BoneVelocity( linear, angular );
		}

		return transforms;
	}

	/// <summary>
	/// Retrieve the bone's velocities based on previous and current position
	/// </summary>
	public BoneVelocity GetBoneVelocity( int boneIndex )
	{
		Assert.NotNull( Model, "Model should not be null when calling GetBoneVelocity" );

		if ( boneIndex >= Model.BoneCount || !HasPoseBone( boneIndex ) )
			return default;

		SceneModel.GetBoneVelocity( boneIndex, out var linear, out var angular );
		return new BoneVelocity( linear, angular );
	}

	/// <summary>Reads the named bone's velocity, or zero when the bone is unavailable.</summary>
	public BoneVelocity GetBoneVelocity( StringToken boneName )
	{
		var index = Model?.FindBoneIndex( boneName ) ?? -1;
		return index < 0 ? default : GetBoneVelocity( index );
	}

	/// <summary>Reads a current skeleton bone's velocity, or zero for a stale or foreign bone.</summary>
	public BoneVelocity GetBoneVelocity( in BoneCollection.Bone bone )
	{
		return Model?.ContainsBone( bone ) == true ? GetBoneVelocity( bone.Index ) : default;
	}

	Transform[] _boneSnapshot;
	Transform[] _boneSnapshotPrevious;
	int _boneSnapshotFrame = -1;
	readonly Lock _boneSnapshotLock = new();

	/// <summary>
	/// This frame's final world-space bone transforms, cached so repeated callers - and parallel readers -
	/// share a single skeleton read instead of each fetching bones one at a time. Rebuilt at most once per
	/// frame. The returned data is shared and must not be mutated. Empty if there's no valid model.
	/// </summary>
	public ReadOnlySpan<Transform> BoneWorldTransforms
	{
		get
		{
			EnsureBoneSnapshot();
			return _boneSnapshot;
		}
	}

	/// <summary>
	/// Last frame's final world-space bone transforms - the counterpart to <see cref="BoneWorldTransforms"/>,
	/// so consumers can tell how each bone moved this frame without tracking it themselves.
	/// </summary>
	public ReadOnlySpan<Transform> PreviousBoneWorldTransforms
	{
		get
		{
			EnsureBoneSnapshot();
			return _boneSnapshotPrevious;
		}
	}

	/// <summary>
	/// Read a single bone's current and previous world transform from this frame's snapshot, assuming it's
	/// already been primed this frame (via <see cref="EnsureBoneSnapshot"/> or <see cref="BoneWorldTransforms"/>).
	/// Lock-free and safe to call from worker threads once primed. Returns false if the snapshot isn't built
	/// or the index is out of range, leaving both transforms identity.
	/// </summary>
	internal bool TryGetSnapshotBone( int boneIndex, out Transform previous, out Transform current )
	{
		// Grab the array refs locally - they're only swapped during the once-per-frame rebuild, never while
		// a primed frame is being read in parallel.
		var cur = _boneSnapshot;
		var prev = _boneSnapshotPrevious;

		if ( cur is null || boneIndex < 0 || boneIndex >= cur.Length )
		{
			previous = current = global::Transform.Zero;
			return false;
		}

		current = cur[boneIndex];
		previous = prev[boneIndex];
		return true;
	}

	/// <summary>
	/// Build this frame's bone-transform snapshot if it isn't already. Call once on the main thread to prime
	/// the cache; <see cref="TryGetSnapshotBone"/> and the span properties can then be read lock-free for the
	/// rest of the frame. The lock-free fast path makes this cheap to call repeatedly; the lock only guards
	/// the once-per-frame rebuild so concurrent first-time callers can't tear the arrays.
	/// </summary>
	internal void EnsureBoneSnapshot()
	{
		if ( Model is null || !SceneModel.IsValid() )
			return;

		var frame = Scene.GetSystem<SceneAnimationSystem>().BoneFrame;

		if ( _boneSnapshotFrame == frame && _boneSnapshot is not null )
			return;

		lock ( _boneSnapshotLock )
		{
			if ( _boneSnapshotFrame == frame && _boneSnapshot is not null )
				return;

			var boneCount = Model.BoneCount;

			if ( _boneSnapshot is null || _boneSnapshot.Length != boneCount )
			{
				_boneSnapshot = new Transform[boneCount];
				_boneSnapshotPrevious = new Transform[boneCount];
			}

			var model = SceneModel;

			// One interop transition each (the calls are [nogc]), instead of two per bone.
			model.GetBoneWorldTransforms( _boneSnapshot );
			model.GetBoneWorldPreviousTransforms( _boneSnapshotPrevious );

			// Publish the frame token last so the lock-free fast path never sees a half-built snapshot.
			_boneSnapshotFrame = frame;
		}
	}
}
