using System.Runtime.InteropServices;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Makes vertices that are the same one, and drops triangles that leaves without an area.</summary>
static class VertexWelder
{
	/// <summary>Copies of a vertex can differ in their last digits, from being moved to where they are in different ways.</summary>
	const float Tolerance = 1e-5f;

	/// <summary>How wide the cells are that vertices are looked up by.</summary>
	const float CellSize = 1 / 1024f;

	/// <summary>Half a texel of a 1024 pixel texture.</summary>
	const float TexCoordTolerance = 1 / 2048f;

	/// <param name="motions">A number for how each vertex moves, which has to be the same too. Null when they don't.</param>
	public static void Weld( VertexMesh mesh, ulong[] motions = null )
	{
		var streams = mesh.Streams.Select( x => (x.Values, x.Components, Tolerances: TolerancesOf( x )) ).ToArray();
		var remap = new uint[mesh.VertexCount];
		var kept = new List<int>( mesh.VertexCount / 3 );

		// The last kept vertex in each cell, and the one before it in the same
		var latest = new Dictionary<Vector3Int, int>( mesh.VertexCount / 3 );
		var earlier = new List<int>( mesh.VertexCount / 3 );
		for ( var i = 0; i < mesh.VertexCount; i++ )
		{
			var position = mesh.Positions[i];
			var match = int.MaxValue;
			var (from, to) = (CellOf( position - Tolerance ), CellOf( position + Tolerance ));
			for ( var x = from.x; x <= to.x; x++ )
				for ( var y = from.y; y <= to.y; y++ )
					for ( var z = from.z; z <= to.z; z++ )
					{
						for ( var other = latest.GetValueOrDefault( new( x, y, z ), -1 ); other >= 0; other = earlier[other] )
						{
							if ( other < match && IsNear( position, mesh.Positions[kept[other]] ) && (motions is null || motions[i] == motions[kept[other]]) && Matches( mesh, streams, i, kept[other] ) ) match = other;
						}
					}
			if ( match == int.MaxValue )
			{
				match = kept.Count;
				kept.Add( i );
				ref var last = ref CollectionsMarshal.GetValueRefOrAddDefault( latest, CellOf( position ), out var known );
				earlier.Add( known ? last : -1 );
				last = match;
			}
			remap[i] = (uint)match;
		}

		Clean( mesh, remap, kept );
	}

	static Vector3Int CellOf( Vector3 position ) =>
		new( (int)MathF.Floor( position.x / CellSize ), (int)MathF.Floor( position.y / CellSize ), (int)MathF.Floor( position.z / CellSize ) );

	static bool IsNear( Vector3 a, Vector3 b ) => Math.Abs( a.x - b.x ) <= Tolerance && Math.Abs( a.y - b.y ) <= Tolerance && Math.Abs( a.z - b.z ) <= Tolerance;

	/// <summary>Keeps triangles with three different vertices, and vertices in the order those use them.</summary>
	static void Clean( VertexMesh mesh, uint[] remap, List<int> kept )
	{
		var numbers = new int[kept.Count];
		Array.Fill( numbers, -1 );
		var vertices = new List<int>( kept.Count );
		var indices = new List<uint>( mesh.Indices.Length );
		for ( var i = 0; i < mesh.Indices.Length; i += 3 )
		{
			var (a, b, c) = (remap[mesh.Indices[i]], remap[mesh.Indices[i + 1]], remap[mesh.Indices[i + 2]]);
			if ( a == b || b == c || a == c ) continue;
			indices.Add( Number( a ) );
			indices.Add( Number( b ) );
			indices.Add( Number( c ) );
		}
		mesh.Indices = [.. indices];
		mesh.Keep( CollectionsMarshal.AsSpan( vertices ) );

		uint Number( uint vertex )
		{
			ref var number = ref numbers[vertex];
			if ( number < 0 )
			{
				number = vertices.Count;
				vertices.Add( kept[(int)vertex] );
			}
			return (uint)number;
		}
	}

	/// <summary>
	/// How far apart each component can be. Tangents are worked out again once vertices are welded, so only which way the
	/// bitangent goes matters, and coordinates of baked light have to be the same to the bit.
	/// </summary>
	static float[] TolerancesOf( VertexStream stream )
	{
		var tolerances = new float[stream.Components];
		var name = stream.Semantic;
		var tangent = name.StartsWith( "tangent", StringComparison.OrdinalIgnoreCase );
		var exact = stream.Type == SourceStreamType.Integer || name.StartsWith( "lightmap", StringComparison.OrdinalIgnoreCase );
		var coordinate = name.StartsWith( "texcoord", StringComparison.OrdinalIgnoreCase );
		for ( var i = 0; i < tolerances.Length; i++ ) tolerances[i] = tangent ? i == 3 ? 1 : float.MaxValue : exact ? 0 : coordinate ? TexCoordTolerance : Tolerance;
		return tolerances;
	}

	static bool Matches( VertexMesh mesh, (float[] Values, int Components, float[] Tolerances)[] streams, int a, int b )
	{
		foreach ( var (values, components, tolerances) in streams )
		{
			for ( var i = 0; i < components; i++ )
			{
				if ( Math.Abs( values[a * components + i] - values[b * components + i] ) > tolerances[i] ) return false;
			}
		}

		var size = mesh.Influences;
		if ( size == 0 || mesh.Corners[a] == mesh.Corners[b] ) return true;
		if ( !mesh.Joints.AsSpan( a * size, size ).SequenceEqual( mesh.Joints.AsSpan( b * size, size ) ) ) return false;
		for ( var i = 0; i < size; i++ )
		{
			if ( Math.Abs( mesh.Weights[a * size + i] - mesh.Weights[b * size + i] ) > Tolerance ) return false;
		}
		return true;
	}
}
