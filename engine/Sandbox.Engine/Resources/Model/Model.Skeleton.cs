using System.Threading;

namespace Sandbox;

internal class ModelBones : BoneCollection
{
	public Model Model { get; }

	Bone _root;

	public override Bone Root => _root;

	List<Bone> _allBones;

	public override IReadOnlyList<Bone> AllBones => _allBones;

	public override Bone GetBone( StringToken name )
	{
		// A retained collection owns the old bones. Never index them with the new skeleton's lookup.
		if ( !Model.IsValid || !Model.IsCurrentBoneCollection( this ) ) return base.GetBone( name );
		var index = Model.FindBoneIndex( name );
		return (uint)index < (uint)_allBones.Count ? _allBones[index] : null;
	}

	public ModelBones( Model model )
	{
		Model = model;

		_allBones = new();

		for ( int i = 0; i < Model.BoneCount; i++ )
		{
			var b = new ModelBone( Model, i );
			_allBones.Add( b );
		}

		for ( int i = 0; i < Model.BoneCount; i++ )
		{
			var parent = Model.GetBoneParent( i );
			if ( parent < 0 ) continue;
			if ( parent >= _allBones.Count() ) continue;
			_allBones[i].SetParent( _allBones[parent] );
		}

		_root = _allBones.Where( x => x.Parent == null ).FirstOrDefault();
	}

	class ModelBone : Bone
	{
		public ModelBone( Model model, int i )
		{
			Index = i;
			Name = model.GetBoneName( i );
			NameToken = new( Name );
			LocalTransform = model.GetBoneTransform( i );
		}

		public override int Index { get; }
		public override string Name { get; }
		public override StringToken NameToken { get; }
		public override Transform LocalTransform { get; }
	}

	internal void Dispose()
	{
		_allBones.Clear();
	}
}

public partial class Model
{
	BoneCollection _bones;

	/// <summary>
	/// Access to bones of this model.
	/// </summary>
	public BoneCollection Bones
	{
		get
		{
			var bones = Volatile.Read( ref _bones );
			if ( bones is not null ) return bones;
			var created = new ModelBones( this );
			return Interlocked.CompareExchange( ref _bones, created, null ) ?? created;
		}
	}

	internal bool IsCurrentBoneCollection( BoneCollection bones ) => ReferenceEquals( Volatile.Read( ref _bones ), bones );

	/// <summary>
	/// Number of bones this model has.
	/// </summary>
	public int BoneCount => native.NumBones();

	/// <summary>
	/// Returns name of a bone at given bone index.
	/// </summary>
	/// <param name="boneIndex">Bone index to get name of, starting at 0.</param>
	/// <returns>Name of the bone.</returns>
	/// <exception cref="ArgumentOutOfRangeException">Thrown when given index exceeds range of [0,BoneCount-1]</exception>
	public string GetBoneName( int boneIndex )
	{
		OOBChecks.ThrowIfBoneOutOfBounds( boneIndex, BoneCount, nameof( boneIndex ) );

		return native.boneName( boneIndex );
	}

	/// <summary>
	/// Returns the id of given bone's parent bone.
	/// </summary>
	/// <param name="boneIndex">The bone to look up parent of.</param>
	/// <returns>The id of the parent bone, or -1 if given bone has no parent.</returns>
	/// <exception cref="ArgumentOutOfRangeException">Thrown when given index exceeds range of [0,BoneCount-1]</exception>
	public int GetBoneParent( int boneIndex )
	{
		OOBChecks.ThrowIfBoneOutOfBounds( boneIndex, BoneCount, nameof( boneIndex ) );

		return native.boneParent( boneIndex );
	}

	/// <summary>
	/// Returns transform of given bone at bind position.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">Thrown when given index exceeds range of [0,BoneCount-1]</exception>
	public Transform GetBoneTransform( int boneIndex )
	{
		OOBChecks.ThrowIfBoneOutOfBounds( boneIndex, BoneCount, nameof( boneIndex ) );

		return native.GetBoneTransform( boneIndex );
	}

	/// <summary>
	/// Returns transform of given bone at bind position.
	/// </summary>
	public Transform GetBoneTransform( [StringToken.Convert] string bone ) => GetBoneTransform( (StringToken)bone );

	/// <summary>Returns the named bone's bind transform, or identity when the bone is missing.</summary>
	public Transform GetBoneTransform( StringToken bone )
	{
		TryGetBoneTransform( bone, out var tx );
		return tx;
	}

	/// <summary>Reads the named bone's bind transform. Missing bones return false and identity.</summary>
	public bool TryGetBoneTransform( StringToken bone, out Transform tx )
	{
		tx = Transform.Zero;
		var index = FindBoneIndex( bone );
		if ( index < 0 ) return false;
		tx = GetBoneTransform( index );
		return true;
	}

	// Resolve against the current native skeleton without constructing the managed bone collection.
	internal int FindBoneIndex( StringToken name ) => name.Value == 0 || native.IsNull ? -1 : native.FindBoneIndexByHash( name.Value );

	internal bool ContainsBone( BoneCollection.Bone bone )
	{
		if ( bone is null || !IsValid ) return false;
		var bones = Bones.AllBones;
		return (uint)bone.Index < (uint)bones.Count && ReferenceEquals( bones[bone.Index], bone );
	}

	/// <summary>
	/// Creates a dictionary of bone names to game objects, where each game object is a bone object in the scene.
	/// </summary>
	public Dictionary<BoneCollection.Bone, GameObject> CreateBoneObjects( GameObject root )
	{
		return CreateBoneObjects( root, null );
	}

	/// <summary>
	/// Creates bone game objects under <paramref name="root"/>. When <paramref name="bones"/> is provided,
	/// only those bones and their ancestors are created so the hierarchy matches the full skeleton.
	/// </summary>
	internal Dictionary<BoneCollection.Bone, GameObject> CreateBoneObjects( GameObject root, IEnumerable<BoneCollection.Bone> bones )
	{
		Dictionary<BoneCollection.Bone, GameObject> boneObjects = new( bones is null ? Bones.AllBones.Count : 0 );
		if ( !root.IsValid() ) return boneObjects;

		HashSet<BoneCollection.Bone> include = null;
		if ( bones is not null )
		{
			include = new();
			foreach ( var bone in bones )
			{
				for ( var cur = bone; cur is not null && include.Add( cur ); cur = cur.Parent )
				{
				}
			}

			if ( include.Count == 0 ) return boneObjects;
		}

		foreach ( var b in Bones.AllBones.Where( x => x is { Parent: null } ) )
		{
			CreateBoneObjects( root, b, boneObjects, include );
		}

		return boneObjects;
	}

	/// <summary>
	/// Recursively creates game objects for each bone in the hierarchy, starting from the given root bone.
	/// </summary>
	private void CreateBoneObjects( GameObject root, BoneCollection.Bone thisBone, Dictionary<BoneCollection.Bone, GameObject> boneObjects, HashSet<BoneCollection.Bone> include )
	{
		if ( include is not null && !include.Contains( thisBone ) )
			return;

		var scene = root.Scene;
		if ( !scene.IsValid() ) return;

		GameObject go = null;
		foreach ( var child in root.Children )
		{
			if ( child.Name != thisBone.Name || child.Flags.Contains( GameObjectFlags.Attachment ) ) continue;
			go = child;
			break;
		}

		go ??= new GameObject( root, true, thisBone.Name );

		go.Flags |= GameObjectFlags.Bone;

		boneObjects[thisBone] = go;

		foreach ( var childBone in thisBone.Children )
		{
			CreateBoneObjects( go, childBone, boneObjects, include );
		}
	}
}
