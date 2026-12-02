using V3 = System.Numerics.Vector3;

namespace Borealis.Backend.Meshlets;

/// <summary>Builds spatial meshlets and their bounding boxes. Normal cones offer little culling for world geometry.</summary>
internal static unsafe class MeshletBuilder
{
	/// <summary>
	/// Reads vertex positions at <c>baseVertex + index</c>. Returns null for an empty range or an unavailable library.
	/// With <paramref name="pooled"/>, the caller returns the index array through <see cref="MeshletSet.DropIndices"/>.
	/// </summary>
	public static MeshletSet Build( ReadOnlySpan<uint> indices, Func<int, V3> position, int baseVertex, MeshletConfig config, bool pooled = false, ScratchPools scratch = null )
	{
		// The native library is built without assertions.
		if ( config.MaxVertices is < 3 or > 256 || config.MaxTriangles is < 4 or > 252 || config.MaxTriangles % 4 != 0 )
			throw new ArgumentOutOfRangeException( nameof( config ), config, "Expected 3-256 vertices and 4-252 triangles in multiples of 4." );
		if ( indices.Length % 3 != 0 ) throw new ArgumentException( "Not whole triangles", nameof( indices ) );
		var count = indices.Length;
		if ( count == 0 || !MeshOptimizer.Available ) return null;
		scratch ??= ScratchPools.Shared;

		uint min = uint.MaxValue, max = 0;
		for ( int k = 0; k < count; k++ )
		{
			min = Math.Min( min, indices[k] );
			max = Math.Max( max, indices[k] );
		}

		var vertexCount = (int)(max - min + 1);
		var bound = (int)MeshOptimizer.BuildMeshletsBound( (nuint)count, (nuint)config.MaxVertices, (nuint)config.MaxTriangles );
		var triangleBytes = checked(count + 3 * Math.Min( bound, count / 3 ));
		var positions = scratch.Rent<V3>( vertexCount );
		var local = scratch.Rent<uint>( count );
		var meshlets = scratch.Rent<MeshOptimizer.Meshlet>( bound );
		var meshletVertices = scratch.Rent<uint>( count );
		var meshletTriangles = scratch.Rent<byte>( triangleBytes );
		try
		{
			for ( int v = 0; v < vertexCount; v++ ) positions[v] = position( baseVertex + (int)min + v );
			for ( int k = 0; k < count; k++ ) local[k] = indices[k] - min;

			int built;
			fixed ( MeshOptimizer.Meshlet* m = meshlets )
			fixed ( uint* mv = meshletVertices )
			fixed ( byte* mt = meshletTriangles )
			fixed ( uint* ix = local )
			fixed ( V3* p = positions )
				built = (int)MeshOptimizer.BuildMeshlets( m, mv, mt, ix, (nuint)count, (float*)p, (nuint)vertexCount, 12, (nuint)config.MaxVertices, (nuint)config.MaxTriangles, 0 );

			var ordered = pooled ? scratch.Rent<uint>( count ) : new uint[count];
			var records = new MeshletRecord[built];
			var next = 0;
			for ( int i = 0; i < built; i++ )
			{
				ref readonly var meshlet = ref meshlets[i];
				var lo = new V3( float.MaxValue );
				var hi = new V3( float.MinValue );
				for ( int k = 0; k < meshlet.VertexCount; k++ )
				{
					var p = positions[meshletVertices[meshlet.VertexOffset + k]];
					lo = V3.Min( lo, p );
					hi = V3.Max( hi, p );
				}

				for ( int k = 0; k < meshlet.TriangleCount * 3; k++ ) ordered[next * 3 + k] = meshletVertices[meshlet.VertexOffset + meshletTriangles[meshlet.TriangleOffset + k]] + min;
				records[i] = new MeshletRecord { Center = (lo + hi) * 0.5f, Extents = (hi - lo) * 0.5f, FirstTriangle = (uint)next, TriangleCount = meshlet.TriangleCount };
				next += (int)meshlet.TriangleCount;
			}

			// Every triangle in exactly one meshlet, or the range keeps its order and draws whole
			if ( next * 3 == count ) return pooled ? MeshletSet.Pooled( ordered, count, records, scratch ) : new MeshletSet( ordered, records );
			if ( pooled ) scratch.Return( ordered );
			return null;
		}
		finally
		{
			scratch.Return( positions );
			scratch.Return( local );
			scratch.Return( meshlets );
			scratch.Return( meshletVertices );
			scratch.Return( meshletTriangles );
		}
	}

	/// <summary>Adapts the builder's indices and packed records for <see cref="Borealis.Source2.Models.MeshletCooker"/>.</summary>
	public static Borealis.Source2.Models.MeshletCut Cut( MeshletConfig config ) => ( indices, position, baseVertex ) =>
		Build( indices, position, baseVertex, config ) is { } set ? (set.Indices, System.Runtime.InteropServices.MemoryMarshal.AsBytes( set.Meshlets.AsSpan() ).ToArray()) : null;
}
