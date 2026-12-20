using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Backend.Meshlets;

/// <summary>How meshes are cut into meshlets: at most this many vertices and triangles each.</summary>
internal readonly record struct MeshletConfig( int MaxVertices = 64, int MaxTriangles = 124 )
{
	/// <summary>meshoptimizer's defaults, which <c>-meshlets 64x124</c> names.</summary>
	public static MeshletConfig Default => new( 64, 124 );

	/// <summary>
	/// A config from <c>VxT</c> (<c>64x124</c>, <c>32x32</c>); the default for anything else. meshoptimizer takes triangle
	/// counts that are multiples of 4; a meshlet record holds at most 255.
	/// </summary>
	public static MeshletConfig Parse( string text )
	{
		var parts = text?.Split( 'x' );
		return parts is [var v, var t] && int.TryParse( v, out var vertices ) && int.TryParse( t, out var triangles ) && vertices is >= 3 and <= 256 && triangles is >= 4 and <= 252 && triangles % 4 == 0
			? new MeshletConfig( vertices, triangles )
			: Default;
	}

	public override string ToString() => $"{MaxVertices}x{MaxTriangles}";
}

/// <summary>Indices for one range, grouped by meshlet. Triangle corner order is preserved because visibility IDs identify triangles by their first vertex.</summary>
internal sealed class MeshletSet
{
	/// <summary>Bytes of a <see cref="MeshletRecord"/>.</summary>
	public const int RecordBytes = MeshletRecord.Size;

	/// <summary>Index storage, or null after <see cref="DropIndices"/>. A pooled array may extend beyond <see cref="IndexCount"/>.</summary>
	public uint[] Indices => indices;

	uint[] indices;

	/// <summary>How many indices: <see cref="Indices"/>' length unless it's pooled.</summary>
	public int IndexCount { get; private init; }

	/// <summary>The indices, until <see cref="DropIndices"/>.</summary>
	public ReadOnlySpan<uint> IndexSpan => Indices.AsSpan( 0, IndexCount );

	bool pooled;

	ScratchPools scratch = ScratchPools.Shared;

	public MeshletSet( uint[] indices, MeshletRecord[] meshlets )
	{
		this.indices = indices;
		IndexCount = indices.Length;
		Meshlets = meshlets;
	}

	/// <summary>Takes ownership of a pooled index array. Only the first <paramref name="count"/> elements belong to the range.</summary>
	public static MeshletSet Pooled( uint[] indices, int count, MeshletRecord[] meshlets, ScratchPools scratch = null ) => new( indices, meshlets ) { IndexCount = count, pooled = true, scratch = scratch ?? ScratchPools.Shared };

	/// <summary>Releases the indices after staging and returns a pooled array exactly once, even with concurrent calls.</summary>
	public void DropIndices()
	{
		if ( Interlocked.Exchange( ref indices, null ) is { } dropped && pooled ) scratch.Return( dropped );
	}
	public MeshletRecord[] Meshlets { get; }

	/// <summary>
	/// A cluster LOD level's records (<see cref="ClusterLevel.Lod"/>: one per meshlet, then its depth table), placed after them:
	/// its run names the meshlets only. Null for others.
	/// </summary>
	public MeshletLodRecord[] Lod { get; init; }

	/// <summary>Records it takes in a page: its meshlets', and its LOD records.</summary>
	public int Records => Meshlets.Length + (Lod?.Length ?? 0);

	/// <summary>Whether the range's indices are already in this order where they're drawn from (cooked): nothing to rewrite.</summary>
	public bool InPlace { get; init; }

	/// <summary>
	/// A cooked range's set: its indices as stored (already in meshlet order) and its records, or null when they aren't
	/// one run covering every triangle once, cut no larger than <paramref name="config"/>.
	/// </summary>
	public static MeshletSet FromCooked( uint[] indices, ReadOnlySpan<byte> records, MeshletConfig config )
	{
		if ( records.Length == 0 || records.Length % RecordBytes != 0 ) return null;
		var meshlets = MemoryMarshal.Cast<byte, MeshletRecord>( records ).ToArray();
		uint next = 0;
		foreach ( ref readonly var meshlet in meshlets.AsSpan() )
		{
			if ( meshlet.FirstTriangle != next || meshlet.TriangleCount == 0 || meshlet.TriangleCount > config.MaxTriangles ) return null;
			next += meshlet.TriangleCount;
		}

		return next * 3 == indices.Length ? new MeshletSet( indices, meshlets ) { InPlace = true } : null;
	}

	/// <summary>Triangles in the range.</summary>
	public int Triangles => IndexCount / 3;

	/// <summary>Builds each meshlet's vertex list in first-use order and encodes triangle corners as local vertex indices.</summary>
	public MeshletLocal Local()
	{
		uint min = uint.MaxValue, max = 0;
		var indices = IndexSpan;
		foreach ( var index in indices )
		{
			min = Math.Min( min, index );
			max = Math.Max( max, index );
		}

		// Per index value, the last meshlet that numbered it (plus one) and its number there; scratch from the shared pools
		var range = indices.Length == 0 ? 0 : (int)(max - min + 1);
		var seen = scratch.Rent<int>( range );
		var number = scratch.Rent<byte>( range );
		var vertices = scratch.Rent<uint>( indices.Length );
		try
		{
			seen.AsSpan( 0, range ).Clear();
			var vertexCount = 0;
			var triangles = new uint[Triangles];
			var first = new int[Meshlets.Length];
			var counts = new int[Meshlets.Length];
			for ( int m = 0; m < Meshlets.Length; m++ )
			{
				ref readonly var meshlet = ref Meshlets[m];
				first[m] = vertexCount;
				for ( var t = meshlet.FirstTriangle; t < meshlet.FirstTriangle + meshlet.TriangleCount; t++ )
				{
					uint packed = 0;
					for ( int c = 0; c < 3; c++ )
					{
						var index = indices[(int)(t * 3 + c)];
						var at = (int)(index - min);
						if ( seen[at] != m + 1 )
						{
							if ( vertexCount - first[m] > byte.MaxValue ) throw new InvalidOperationException( "A meshlet with more than 256 vertices" );
							seen[at] = m + 1;
							number[at] = (byte)(vertexCount - first[m]);
							vertices[vertexCount++] = index;
						}

						packed |= (uint)number[at] << (c * 8);
					}

					triangles[t] = packed;
				}

				counts[m] = vertexCount - first[m];
			}

			return new MeshletLocal { Vertices = vertices.AsSpan( 0, vertexCount ).ToArray(), Triangles = triangles, FirstVertex = first, VertexCount = counts };
		}
		finally
		{
			scratch.Return( seen );
			scratch.Return( number );
			scratch.Return( vertices );
		}
	}

	/// <summary>
	/// The lowest first corner (a triangle's first index, which a visibility id names it by) and how many values from it to
	/// the highest; (0, 0) without triangles.
	/// </summary>
	public (uint Low, uint Span) FirstCorners()
	{
		var triangles = Triangles;
		uint low = uint.MaxValue, high = 0;
		for ( int t = 0; t < triangles; t++ )
		{
			low = Math.Min( low, IndexSpan[t * 3] );
			high = Math.Max( high, IndexSpan[t * 3] );
		}

		return triangles == 0 ? (0, 0) : (low, high - low + 1);
	}

	/// <summary>Groups triangle numbers by provoking vertex. The first <c>Span + 1</c> words are offsets into the following list of triangle numbers.</summary>
	public MeshletCorners Corners()
	{
		var triangles = Triangles;
		if ( triangles == 0 ) return null;
		var (low, spanValues) = FirstCorners();
		var span = (int)spanValues;
		var words = new uint[span + 1 + triangles];

		var indices = IndexSpan;
		for ( int t = 0; t < triangles; t++ ) words[indices[t * 3] - low]++;
		uint at = 0;
		for ( int v = 0; v <= span; v++ )
		{
			var count = v < span ? words[v] : 0;
			words[v] = at;
			at += count;
		}

		var next = words.AsSpan( 0, span ).ToArray();
		for ( int t = 0; t < triangles; t++ ) words[span + 1 + next[indices[t * 3] - low]++] = (uint)t;
		return new MeshletCorners { Words = words, Low = low, Span = (uint)span };
	}
}

/// <summary>First-corner lookup table from <see cref="MeshletSet.Corners"/>.</summary>
internal sealed class MeshletCorners
{
	public uint[] Words { get; init; }
	public uint Low { get; init; }
	public uint Span { get; init; }
}

/// <summary>Per-meshlet vertex lists and packed triangle corners. Each corner is a byte-sized local vertex index, with the first corner in the low byte.</summary>
internal sealed class MeshletLocal
{
	public uint[] Vertices { get; init; }
	public uint[] Triangles { get; init; }
	public int[] FirstVertex { get; init; }
	public int[] VertexCount { get; init; }
}
