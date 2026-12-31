using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// The bones a mesh is drawn with: those that move its vertices or hold its attachments, parents before their children,
/// each with how far what it moves reaches so that it can be culled.
/// </summary>
sealed class MeshSkeleton
{
	/// <summary>Less than this is none once weights are bytes.</summary>
	const float LeastWeight = 1 / 256f;

	/// <summary>What the engine takes a mesh without bones to have.</summary>
	const int DefaultInfluences = 4;

	public sealed class Bone( string name, string parent, Transform bind )
	{
		public string Name => name;
		public string Parent => parent;

		/// <summary>The three rows of the matrix that takes the model's space to the bone's.</summary>
		public Vector4[] InverseBind { get; } = Inverse( bind );

		public bool MovesAnything => Reach >= 0;

		/// <summary>The box around the vertices it moves, in its space.</summary>
		public Vector3 Min { get; private set; } = new( float.MaxValue );

		public Vector3 Max { get; private set; } = new( float.MinValue );

		/// <summary>How far from the bone the furthest of them is, or -1 when it moves none.</summary>
		public float Reach { get; private set; } = -1;

		public void Add( Vector3 position )
		{
			var local = new Vector3( Row( 0 ), Row( 1 ), Row( 2 ) );
			Min = Vector3.Min( Min, local );
			Max = Vector3.Max( Max, local );
			Reach = Math.Max( Reach, local.Length );

			float Row( int row ) => InverseBind[row].x * position.x + InverseBind[row].y * position.y + InverseBind[row].z * position.z + InverseBind[row].w;
		}

		static Vector4[] Inverse( Transform bind )
		{
			var (x, y, z) = (bind.Rotation * new Vector3( 1, 0, 0 ) / bind.Scale.x, bind.Rotation * new Vector3( 0, 1, 0 ) / bind.Scale.y, bind.Rotation * new Vector3( 0, 0, 1 ) / bind.Scale.z);
			return [Row( x ), Row( y ), Row( z )];

			Vector4 Row( Vector3 axis ) => new( axis.x, axis.y, axis.z, -Vector3.Dot( axis, bind.Position ) );
		}
	}

	public List<Bone> Bones { get; } = [];

	/// <summary>How many bones move a vertex at most.</summary>
	public int Influences { get; private set; } = DefaultInfluences;

	/// <summary>Where the bone a mesh is on is, or null when it isn't on one.</summary>
	public static Transform? PlaceOf( MeshDescription description )
	{
		if ( description.ParentBone is not { } parent || description.Bones.Count == 0 ) return null;
		return description.Bones.FirstOrDefault( x => x.Name.Equals( parent, StringComparison.OrdinalIgnoreCase ) )?.Bind;
	}

	/// <summary>
	/// A mesh's skin with the model's bones as its joints, or null when the model has none. Vertices nothing moves are on the
	/// first joint of the file, usually the root, so that they go where the model does.
	/// </summary>
	public static SourceSkin SkinOf( MeshDescription description, Action<string> warning )
	{
		var (skin, bones, count) = (description.Mesh.Skin, description.Bones, description.Mesh.Positions.Length);
		if ( bones.Count == 0 ) return null;

		var numbers = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < bones.Count; i++ ) numbers.TryAdd( bones[i].Name, i );
		if ( description.ParentBone is { } parent )
		{
			if ( !numbers.TryGetValue( parent, out var bone ) ) throw new CompileException( $"It's on the bone \"{parent}\", which the model doesn't have" );
			return new() { Joints = [bone], Starts = [.. Enumerable.Range( 0, count + 1 )], Influences = [.. Enumerable.Repeat( (0, 1f), count )] };
		}
		if ( skin is null ) return null;

		var joints = Array.ConvertAll( skin.Joints, x => numbers.GetValueOrDefault( description.Joints[x], -1 ) );
		foreach ( var (joint, _) in skin.Influences )
		{
			if ( joints[joint] < 0 ) throw new CompileException( $"It's skinned to the bone \"{description.Joints[skin.Joints[joint]]}\", which the model doesn't have" );
		}

		var loose = Enumerable.Range( 0, count ).Count( x => skin.Starts[x] == skin.Starts[x + 1] );
		var root = description.Joints.FirstOrDefault( numbers.ContainsKey );
		if ( loose == 0 || root is null ) return new() { Joints = joints, Starts = skin.Starts, Influences = skin.Influences };

		warning( $"{loose} of its {count} vertices have no weights, so they move with \"{root}\"" );
		var starts = new int[count + 1];
		var influences = new List<(int, float)>( skin.Influences.Length + loose );
		for ( var i = 0; i < count; i++ )
		{
			if ( skin.Starts[i] == skin.Starts[i + 1] ) influences.Add( (joints.Length, 1) );
			else influences.AddRange( skin.Influences[skin.Starts[i]..skin.Starts[i + 1]] );
			starts[i + 1] = influences.Count;
		}
		return new() { Joints = [.. joints, numbers[root]], Starts = starts, Influences = [.. influences] };
	}

	/// <summary>Finds the bones the meshes need, and makes their vertices refer to those.</summary>
	public static MeshSkeleton Create( MeshDescription description, List<VertexMesh> meshes )
	{
		var skeleton = new MeshSkeleton();
		var bones = description.Bones;
		if ( bones.Count == 0 || (meshes.Count > 0 && meshes.All( x => x.Influences == 0 )) ) return skeleton;

		var order = Order( bones, Used( description, meshes ) );
		if ( order.Count == 0 ) return skeleton;

		var numbers = new int[bones.Count];
		Array.Fill( numbers, -1 );
		foreach ( var bone in order )
		{
			numbers[bone] = skeleton.Bones.Count;
			var parent = bones[bone].Parent;
			while ( parent >= 0 && numbers[parent] < 0 ) parent = bones[parent].Parent;
			skeleton.Bones.Add( new( bones[bone].Name, parent < 0 ? "" : bones[parent].Name, bones[bone].Bind ) );
		}

		skeleton.Influences = Math.Min( meshes.Count > 0 ? meshes.Max( x => x.Influences ) : 0, VertexPacker.MaxInfluences );
		foreach ( var mesh in meshes ) skeleton.Bind( mesh, numbers );
		return skeleton;
	}

	static bool[] Used( MeshDescription description, List<VertexMesh> meshes )
	{
		var bones = description.Bones;
		var used = new bool[bones.Count];
		foreach ( var mesh in meshes )
		{
			for ( var i = 0; i < mesh.Joints.Length; i++ ) used[mesh.Joints[i]] |= mesh.Weights[i] > 0;
		}

		var held = description.Attachments.SelectMany( x => x.Influences ).Select( x => x.Bone ).Concat( description.KeepBones ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < used.Length; i++ ) used[i] |= held.Contains( bones[i].Name );
		return used;
	}

	/// <summary>Those with the most levels of others under them first, and otherwise as the model has them.</summary>
	static List<int> Order( IReadOnlyList<MeshBone> bones, bool[] used )
	{
		var levels = new int[bones.Count];
		for ( var i = 0; i < bones.Count; i++ )
		{
			if ( !used[i] ) continue;
			var under = 0;
			for ( var parent = bones[i].Parent; parent >= 0; parent = bones[parent].Parent )
			{
				if ( used[parent] ) levels[parent] = Math.Max( levels[parent], ++under );
			}
		}
		return [.. Enumerable.Range( 0, bones.Count ).Where( x => used[x] ).OrderByDescending( x => levels[x] )];
	}

	void Bind( VertexMesh mesh, int[] numbers )
	{
		for ( var i = 0; i < mesh.Joints.Length; i++ )
		{
			var weight = mesh.Weights[i];
			mesh.Joints[i] = weight > 0 ? numbers[mesh.Joints[i]] : 0;
			if ( weight > LeastWeight ) Bones[mesh.Joints[i]].Add( mesh.Positions[i / mesh.Influences] );
		}
	}
}
