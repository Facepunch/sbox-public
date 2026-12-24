using HalfEdgeMesh;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Sandbox;

partial class PolygonMesh
{
	/// <summary>
	/// Triangulated geometry pulled out of a <see cref="PolygonMesh"/>, one entry per material.
	/// </summary>
	internal readonly record struct BakedSubmesh( Material Material, MeshVertex[] Vertices, int[] Indices );

	/// <summary>
	/// Triangulate this mesh into standalone geometry in local space. Unlike <see cref="Rebuild(MeshComponent.CollisionType)"/>
	/// this owns everything it produces and leaves the mesh's own render data, submeshes and dirty
	/// state alone, so it's safe to bake from a live mesh. Hidden faces are included - hiding is an
	/// editor convenience that isn't saved, so leaving them out would compile a scene that doesn't
	/// match the one you'd get by loading the source.
	/// </summary>
	internal List<BakedSubmesh> Triangulate()
	{
		var groups = new Dictionary<Material, (List<MeshVertex> Vertices, List<int> Indices)>();

		UpdateLightmapUvs();

		try
		{
			CacheFaceNormals();

			foreach ( var hFace in Topology.FaceHandles )
			{
				var material = GetFaceMaterial( hFace ) ?? DefaultMaterial;

				if ( !groups.TryGetValue( material, out var group ) )
				{
					group = (new List<MeshVertex>(), new List<int>());
					groups.Add( material, group );
				}

				TriangulateFaceInto( hFace, group.Vertices, group.Indices );
			}
		}
		finally
		{
			_faceNormalCache.Clear();
		}

		var baked = new List<BakedSubmesh>( groups.Count );

		foreach ( var (material, group) in groups )
		{
			if ( group.Indices.Count < 3 )
				continue;

			var indices = group.Indices.ToArray();
			baked.Add( new BakedSubmesh( material, Weld( group.Vertices, indices ), indices ) );
		}

		return baked;
	}

	/// <summary>
	/// Faces are triangulated independently, so wherever two of them meet smoothly they produce
	/// identical vertices. Fold those together - hard edges differ in their normals or texcoords
	/// and are left alone. Rewrites <paramref name="indices"/> in place to point at the result.
	/// </summary>
	static MeshVertex[] Weld( List<MeshVertex> vertices, Span<int> indices )
	{
		var unique = new Dictionary<MeshVertex, int>( vertices.Count, BitwiseVertexComparer.Instance );
		var remap = new int[vertices.Count];

		for ( int i = 0; i < vertices.Count; i++ )
		{
			if ( !unique.TryGetValue( vertices[i], out var index ) )
			{
				index = unique.Count;
				unique.Add( vertices[i], index );
			}

			remap[i] = index;
		}

		for ( int i = 0; i < indices.Length; i++ )
		{
			indices[i] = remap[indices[i]];
		}

		var welded = new MeshVertex[unique.Count];

		foreach ( var (vertex, index) in unique )
		{
			welded[index] = vertex;
		}

		return welded;
	}

	/// <summary>
	/// Compares vertices by their bytes. Only vertices built from the exact same inputs weld, which
	/// is what we want - anything looser would smooth over creases.
	/// </summary>
	sealed class BitwiseVertexComparer : IEqualityComparer<MeshVertex>
	{
		public static readonly BitwiseVertexComparer Instance = new();

		static ReadOnlySpan<byte> Bytes( in MeshVertex vertex ) => MemoryMarshal.AsBytes( new ReadOnlySpan<MeshVertex>( in vertex ) );

		public bool Equals( MeshVertex a, MeshVertex b ) => Bytes( a ).SequenceEqual( Bytes( b ) );

		public int GetHashCode( MeshVertex vertex )
		{
			var hash = new HashCode();
			hash.AddBytes( Bytes( vertex ) );
			return hash.ToHashCode();
		}
	}
}
