using System.Numerics;
using Sandbox.AssetCompiler.Animation;
using Sandbox.AssetCompiler.Meshes;

namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// The bones a compiled model has, which are those that something in it uses, in the order the engine wants them: those
/// every level of detail needs first, so the rest can be left alone when the model is far away.
/// </summary>
sealed class ModelSkeleton
{
	/// <summary>What uses a bone.</summary>
	[Flags]
	enum Users
	{
		Physics = 1 << 4,
		Attachment = 1 << 5,
		Animation = 1 << 6,
		Mesh = 1 << 7,
		Hitbox = 1 << 8,

		/// <summary>Meshes of the first level of detail. The bits after it are for the others.</summary>
		FirstLevel = 1 << LevelShift
	}

	const int LevelShift = 10;
	const int Levels = 8;
	const int AnyLevel = ((1 << Levels) - 1) << LevelShift;

	sealed class Bone( string name, string parentName, Transform local )
	{
		public string Name => name;
		public string ParentName => parentName;
		public Transform Local { get; set; } = local;
		public Bone Parent;
		public float Reach;
		public Users Users;

		/// <summary>Games ask where it is, or put it somewhere, however far away the model is.</summary>
		public bool IsAlwaysNeeded;
	}

	readonly Dictionary<string, Bone> byName = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, int> numbers = new( StringComparer.OrdinalIgnoreCase );
	List<Bone> bones = [];

	public int Count => bones.Count;

	/// <summary>A bone's index in the compiled model, or -1. Only once it's <see cref="Finish"/>ed.</summary>
	public int Find( string name ) => numbers.GetValueOrDefault( name, -1 );

	Bone Add( string name, string parent, Transform local, Users user )
	{
		if ( !byName.TryGetValue( name, out var bone ) )
		{
			byName.Add( name, bone = new( name, parent, local ) );
			bones.Add( bone );
		}
		bone.Users |= user;
		return bone;
	}

	/// <summary>Adds the bones animation is made for, which are all of them if there's any.</summary>
	public void Add( AnimationSkeleton skeleton )
	{
		for ( var i = 0; i < skeleton.Count; i++ )
		{
			var parent = skeleton.Parents[i];
			Add( skeleton.Names[i], parent < 0 ? "" : skeleton.Names[parent], new( skeleton.Pose[i].Position, skeleton.Pose[i].Rotation ), Users.Animation );
		}
	}

	/// <summary>
	/// Adds the bones of a mesh. Animation can be made for those of another model, and then it says what they're on, but the
	/// closest meshes say where they are.
	/// </summary>
	/// <param name="levels">The levels of detail it's in, a bit for each.</param>
	/// <param name="placeOf">Where a bone of the mesh is in the model.</param>
	public void Add( CompiledMesh mesh, int levels, Func<string, Transform> placeOf )
	{
		var own = mesh.Skeleton.Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, parent, reach) in mesh.Skeleton )
		{
			var place = placeOf( name );
			var isNew = !byName.ContainsKey( name );
			var bone = Add( name, parent, parent.Length == 0 ? place : placeOf( parent ).ToLocal( place ), Users.Mesh | (Users)(levels << LevelShift) );
			bone.Reach = Math.Max( bone.Reach, reach );
			if ( isNew || (levels & 1) == 0 ) continue;

			var local = bone.ParentName.Length == 0 ? place : (own.Contains( bone.ParentName ) ? placeOf( bone.ParentName ) : WorldOf( bone.ParentName )).ToLocal( place );
			if ( !local.AlmostEqual( bone.Local ) ) bone.Local = local;
		}
	}

	Transform WorldOf( string name ) => !byName.TryGetValue( name, out var bone ) ? Transform.Zero : WorldOf( bone.ParentName ).ToWorld( bone.Local );

	public void AddAttachments( IEnumerable<MeshAttachment> attachments ) => Mark( attachments.SelectMany( x => x.Influences ).Where( x => !x.IsRoot ).Select( x => x.Bone ), Users.Attachment );

	/// <param name="bones">The bones they're on.</param>
	public void AddHitboxes( IEnumerable<string> bones ) => Mark( bones, Users.Hitbox );

	void Mark( IEnumerable<string> names, Users user )
	{
		foreach ( var name in names )
		{
			if ( !byName.TryGetValue( name, out var bone ) ) continue;
			bone.Users |= user;
			bone.IsAlwaysNeeded = true;
		}
	}

	/// <summary>Adds the bone of a physics body. It isn't on another if nothing else uses it.</summary>
	/// <param name="place">Where it is in the model.</param>
	public void AddBody( string name, Transform place ) => Add( name, "", place, Users.Physics ).IsAlwaysNeeded = true;

	/// <summary>Puts them in order.</summary>
	public void Finish()
	{
		foreach ( var bone in bones ) bone.Parent = byName.GetValueOrDefault( bone.ParentName );

		var ordered = new List<Bone>( bones.Count );
		var added = new HashSet<Bone>();
		foreach ( var bone in bones ) AddAfterParents( bone );

		var allLevels = ordered.Select( LevelsOf ).DefaultIfEmpty().Max();

		// Whatever needs a bone needs those it's on
		foreach ( var bone in Enumerable.Reverse( ordered ).Where( x => x.Parent is not null ) )
		{
			bone.Parent.IsAlwaysNeeded |= bone.IsAlwaysNeeded;
			bone.Parent.Users |= (Users)LevelsOf( bone );
		}
		foreach ( var bone in ordered.Where( x => x.IsAlwaysNeeded ) ) bone.Users |= (Users)allLevels;

		// The furthest level a bone is needed in decides, or that it isn't in any
		bones = [.. ordered.OrderByDescending( x => x.IsAlwaysNeeded ? int.MaxValue : LevelsOf( x ) == 0 ? -1 : BitOperations.Log2( (uint)LevelsOf( x ) ) )];
		for ( var i = 0; i < bones.Count; i++ ) numbers.Add( bones[i].Name, i );

		static int LevelsOf( Bone bone ) => (int)bone.Users & AnyLevel;

		void AddAfterParents( Bone bone )
		{
			if ( bone is null || !added.Add( bone ) ) return;
			AddAfterParents( bone.Parent );
			ordered.Add( bone );
		}
	}

	/// <summary>The model data's m_modelSkeleton.</summary>
	public Kv3Value ToKv3() => new Kv3ObjectValue( [] )
	{
		{ "m_boneName", Kv3Format.List( bones, x => x.Name ) },
		{ "m_nParent", Kv3Format.List( bones, x => x.Parent is null ? -1 : Find( x.Parent.Name ) ) },
		{ "m_boneSphere", Kv3Format.List( bones, x => x.Reach ) },
		{ "m_nFlag", Kv3Format.List( bones, x => (int)x.Users ) },
		{ "m_bonePosParent", Kv3Format.List( bones, x => Kv3Format.Vector( x.Local.Position ) ) },
		{ "m_boneRotParent", Kv3Format.List( bones, x => Kv3Format.Quaternion( x.Local.Rotation ) ) },
	};
}
