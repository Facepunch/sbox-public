using System.Runtime.InteropServices;
using Sandbox.ConvexHulls;
using Float3 = System.Numerics.Vector3;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>A triangle mesh as the engine has it, with a tree of boxes to find triangles by.</summary>
sealed class CollisionMesh
{
	/// <param name="Children">The axis it's split on in the top 2 bits, and how far on its second child is. The first is the next node. For a leaf that's 3, and how many triangles it has.</param>
	/// <param name="FirstTriangle">A leaf's first triangle.</param>
	[StructLayout( LayoutKind.Sequential )]
	public readonly record struct Node( Vector3 Min, uint Children, Vector3 Max, uint FirstTriangle )
	{
		public const uint Leaf = 3;

		public uint Type => Children >> 30;

		public int Count => (int)(Children & 0x3fffffff);
	}

	/// <summary>What's known of a triangle's edges, a bit for each of the three. Nearly flat ones are both.</summary>
	[Flags]
	public enum EdgeFlags : byte
	{
		Concave = 1,
		/// <summary>Concave seen from the back.</summary>
		Convex = 16
	}

	/// <summary>Triangles with less area than this can't be hit reliably.</summary>
	const float SmallestArea = 0.0004f;

	/// <summary>As far out as the engine's world goes.</summary>
	const float FarthestOut = 4e6f;

	/// <summary>Neighbours whose normals have a greater cosine, which is 5 degrees, are flat enough to slide over either way.</summary>
	const float FlatCosine = 0.9962f;

	public Vector3[] Vertices { get; private init; }

	/// <summary>Three indices each, in the order of the tree's leaves.</summary>
	public int[] Triangles { get; private init; }

	/// <summary>Each triangle's <see cref="EdgeFlags"/>.</summary>
	public byte[] Flags { get; private init; }

	/// <summary>Each triangle's surface, or null when there's one for the whole mesh.</summary>
	public byte[] Materials { get; private init; }

	public Node[] Nodes { get; private init; }

	public Vector3 Min { get; private init; }

	public Vector3 Max { get; private init; }

	/// <summary>Null when there's nothing to collide with, or it can't be used, and then the error says why.</summary>
	/// <param name="vertices">Only the ones that are used are kept.</param>
	/// <param name="indices">Three for each triangle.</param>
	/// <param name="materials">One for each triangle, or empty.</param>
	/// <param name="error">Why there's no mesh.</param>
	public static CollisionMesh Create( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, ReadOnlySpan<byte> materials, out string error )
	{
		error = null;
		if ( indices.Length % 3 != 0 || (!materials.IsEmpty && materials.Length != indices.Length / 3) ) throw new ArgumentException( "Not three indices and a material for each triangle" );
		foreach ( var index in indices )
		{
			if ( (uint)index >= (uint)vertices.Length ) throw new ArgumentException( "Triangles use vertices that aren't there" );
		}

		var used = Used( vertices, indices, out var corners );
		foreach ( var vertex in used )
		{
			if ( MathF.Abs( vertex.x ) <= FarthestOut && MathF.Abs( vertex.y ) <= FarthestOut && MathF.Abs( vertex.z ) <= FarthestOut ) continue;
			error = "Mesh has vertices that aren't in the world";
			return null;
		}

		var boxes = Boxes( used, corners );
		if ( boxes.Length == 0 )
		{
			error = "Mesh has no triangles with an area";
			return null;
		}

		var nodes = MeshTree.Build( boxes );
		var triangles = new int[boxes.Length * 3];
		var surfaces = materials.IsEmpty ? null : new byte[boxes.Length];
		for ( var i = 0; i < boxes.Length; i++ )
		{
			var from = boxes[i].Triangle;
			corners.AsSpan( from * 3, 3 ).CopyTo( triangles.AsSpan( i * 3 ) );
			surfaces?[i] = materials[from];
		}

		return new CollisionMesh
		{
			Vertices = used,
			Triangles = triangles,
			Flags = FlagsOf( used, triangles ),
			Materials = surfaces,
			Nodes = nodes,
			Min = nodes[0].Min,
			Max = nodes[0].Max,
		};
	}

	/// <summary>The vertices triangles use. When that isn't all of them, they're in the order they're first used.</summary>
	static Vector3[] Used( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, out int[] corners )
	{
		corners = indices.ToArray();
		var places = new int[vertices.Length];
		var used = new List<Vector3>( vertices.Length );
		foreach ( ref var corner in corners.AsSpan() )
		{
			ref var place = ref places[corner];
			if ( place == 0 )
			{
				used.Add( vertices[corner] );
				place = used.Count;
			}
			corner = place - 1;
		}

		if ( used.Count < vertices.Length ) return [.. used];
		indices.CopyTo( corners );
		return vertices.ToArray();
	}

	static MeshTree.Item[] Boxes( Vector3[] vertices, int[] corners )
	{
		var boxes = new List<MeshTree.Item>( corners.Length / 3 );
		for ( var i = 0; i < corners.Length; i += 3 )
		{
			var (a, b, c) = (vertices[corners[i]], vertices[corners[i + 1]], vertices[corners[i + 2]]);
			if ( 0.5f * Geometry.Length( Geometry.Cross( b - a, c - a ) ) < SmallestArea ) continue;
			boxes.Add( new( Float3.Min( a, Float3.Min( b, c ) ), Float3.Max( a, Float3.Max( b, c ) ), i / 3 ) );
		}
		return [.. boxes];
	}

	/// <summary>
	/// Marks the edges two triangles share, for contacts to ignore the ones nothing can catch on. Edges with one triangle, or
	/// more than two, have no flags.
	/// </summary>
	static byte[] FlagsOf( Vector3[] vertices, int[] triangles )
	{
		var flags = new byte[triangles.Length / 3];
		var normals = new Vector3[flags.Length];
		var (keys, edges) = (new long[triangles.Length], new int[triangles.Length]);
		for ( var i = 0; i < triangles.Length; i++ )
		{
			var (from, to) = (triangles[i], triangles[i % 3 == 2 ? i - 2 : i + 1]);
			(keys[i], edges[i]) = ((long)Math.Min( from, to ) << 32 | (uint)Math.Max( from, to ), i);
			if ( i % 3 == 0 ) normals[i / 3] = Geometry.Normalized( NormalOf( i / 3 ) );
		}
		Array.Sort( keys, edges );

		for ( var (start, end) = (0, 0); start < keys.Length; start = end )
		{
			for ( end = start + 1; end < keys.Length && keys[end] == keys[start]; ) end++;
			if ( end - start != 2 ) continue;

			var (first, second) = (Math.Min( edges[start], edges[start + 1] ), Math.Max( edges[start], edges[start + 1] ));
			var (one, other) = (first / 3, second / 3);
			var opposite = vertices[triangles[other * 3 + (second % 3 + 2) % 3]];
			var height = Geometry.Dot( NormalOf( one ), opposite - vertices[triangles[one * 3]] );
			var flat = Geometry.Dot( normals[one], normals[other] ) > FlatCosine;

			var kind = (height > 0 || flat ? EdgeFlags.Concave : 0) | (height < 0 || flat ? EdgeFlags.Convex : 0);
			flags[one] |= (byte)((int)kind << first % 3);
			flags[other] |= (byte)((int)kind << second % 3);
		}
		return flags;

		Vector3 NormalOf( int triangle )
		{
			var a = vertices[triangles[triangle * 3]];
			return Geometry.Cross( vertices[triangles[triangle * 3 + 1]] - a, vertices[triangles[triangle * 3 + 2]] - a );
		}
	}
}
