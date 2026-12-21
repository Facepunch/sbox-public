using Borealis.Backend;
using Borealis.Backend.Meshlets;
using Borealis.Content;
using System.IO;
using V3 = System.Numerics.Vector3;

namespace BorealisVulkanTests;

/// <summary>
/// The cluster LOD hierarchy (<see cref="ClusterLod"/>, a port of meshoptimizer's clusterlod): the full-detail clusters are
/// the mesh, errors only grow toward coarser groups, and every cut of a closed mesh is closed (no cracks between groups).
/// </summary>
[TestClass]
public class ClusterLodTests
{
	static void UseEngineLibrary()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !MeshOptimizer.Available ) Missing.Content( "meshopt isn't built" );
	}

	/// <summary>A closed, lumpy sphere: an icosphere subdivided <paramref name="level"/> times, pushed out by sines.</summary>
	static (float[] Positions, uint[] Indices) Rock( int level )
	{
		var p = new List<V3>();
		float t = (1 + MathF.Sqrt( 5 )) / 2;
		foreach ( var (x, y, z) in new (float, float, float)[] { (-1, t, 0), (1, t, 0), (-1, -t, 0), (1, -t, 0), (0, -1, t), (0, 1, t), (0, -1, -t), (0, 1, -t), (t, 0, -1), (t, 0, 1), (-t, 0, -1), (-t, 0, 1) } )
			p.Add( V3.Normalize( new V3( x, y, z ) ) );
		var tri = new List<int> { 0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8, 3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1 };
		for ( int s = 0; s < level; s++ )
		{
			var mids = new Dictionary<long, int>();
			int Mid( int a, int b )
			{
				var key = ((long)Math.Min( a, b ) << 32) | (uint)Math.Max( a, b );
				if ( mids.TryGetValue( key, out var at ) ) return at;
				p.Add( V3.Normalize( p[a] + p[b] ) );
				return mids[key] = p.Count - 1;
			}

			var next = new List<int>();
			for ( int i = 0; i < tri.Count; i += 3 )
			{
				int a = tri[i], b = tri[i + 1], c = tri[i + 2], ab = Mid( a, b ), bc = Mid( b, c ), ca = Mid( c, a );
				next.AddRange( [a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca] );
			}

			tri = next;
		}

		var positions = new float[p.Count * 3];
		for ( int i = 0; i < p.Count; i++ )
		{
			var d = p[i];
			var r = 30 * (1 + 0.15f * MathF.Sin( 3.1f * d.X ) * MathF.Sin( 2.7f * d.Y ) * MathF.Sin( 3.3f * d.Z ));
			(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]) = (d.X * r, d.Y * r, d.Z * r);
		}

		return (positions, tri.Select( x => (uint)x ).ToArray());
	}

	/// <summary>The clusters a view-independent cut at <paramref name="threshold"/> draws: own group over it, refined group at or under.</summary>
	static List<ClusterLodMesh.Cluster> Cut( ClusterLodMesh mesh, float threshold ) => mesh.Clusters
		.Where( c => mesh.Groups[c.Group].Simplified.Error > threshold && (c.Refined == -1 || mesh.Groups[c.Refined].Simplified.Error <= threshold) ).ToList();

	/// <summary>Edges (by position) used by an odd number of the cut's triangles: zero for a closed surface.</summary>
	static int OpenEdges( ClusterLodMesh mesh, IEnumerable<ClusterLodMesh.Cluster> cut, float[] positions )
	{
		var ids = new Dictionary<(float, float, float), int>();
		int Id( uint v ) => ids.TryGetValue( (positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2]), out var id ) ? id : ids[(positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2])] = ids.Count;
		var edges = new Dictionary<(int, int), int>();
		foreach ( var c in cut )
		{
			for ( int i = 0; i < c.IndexCount; i += 3 )
			{
				for ( int e = 0; e < 3; e++ )
				{
					int a = Id( mesh.Indices[c.IndexOffset + i + e] ), b = Id( mesh.Indices[c.IndexOffset + i + (e + 1) % 3] );
					if ( a == b ) continue;
					var key = a < b ? (a, b) : (b, a);
					edges[key] = edges.GetValueOrDefault( key ) + 1;
				}
			}
		}

		return edges.Values.Count( n => n % 2 != 0 );
	}

	[TestMethod]
	public void FullDetailClustersAreTheMesh()
	{
		UseEngineLibrary();
		var (positions, indices) = Rock( 5 );
		var mesh = ClusterLod.Build( positions, indices );

		Assert.AreEqual( indices.Length / 3, mesh.SourceTriangles );
		Assert.IsTrue( mesh.Levels > 3, $"{mesh.Levels} levels" );
		Assert.IsTrue( mesh.Clusters.All( c => c.IndexCount / 3 <= ClusterLod.MaxTriangles && c.VertexCount <= ClusterLod.MaxVertices ) );
		var source = mesh.Clusters.Where( c => c.Refined == -1 ).SelectMany( c => Enumerable.Range( c.IndexOffset, c.IndexCount ).Select( i => mesh.Indices[i] ) ).ToList();
		CollectionAssert.AreEquivalent( indices.Distinct().ToArray(), source.Distinct().ToArray() );

		// A cut at zero error is exactly the full-detail clusters
		var zero = Cut( mesh, 0 );
		Assert.AreEqual( mesh.SourceTriangles, zero.Sum( c => (long)c.IndexCount / 3 ) );
	}

	[TestMethod]
	public void ErrorsGrowTowardCoarserGroups()
	{
		UseEngineLibrary();
		var (positions, indices) = Rock( 5 );
		var mesh = ClusterLod.Build( positions, indices );

		foreach ( var c in mesh.Clusters.Where( c => c.Refined != -1 ) )
		{
			var finer = mesh.Groups[c.Refined].Simplified;
			var own = mesh.Groups[c.Group].Simplified;
			Assert.IsTrue( own.Error >= finer.Error, $"group {c.Group} error {own.Error} under its finer group {c.Refined}'s {finer.Error}" );
		}

		// Each group's clusters sit in the range it says
		for ( int g = 0; g < mesh.Groups.Length; g++ )
		{
			for ( int i = 0; i < mesh.Groups[g].ClusterCount; i++ ) Assert.AreEqual( g, mesh.Clusters[mesh.Groups[g].FirstCluster + i].Group );
		}
	}

	[TestMethod]
	public void CutsAreClosedAndShrink()
	{
		UseEngineLibrary();
		var (positions, indices) = Rock( 5 );
		var mesh = ClusterLod.Build( positions, indices );

		long previous = long.MaxValue;
		foreach ( var threshold in new[] { 0f, 0.01f, 0.05f, 0.2f, 0.5f, 1f, 3f, 10f, 1e6f } )
		{
			var cut = Cut( mesh, threshold );
			var triangles = cut.Sum( c => (long)c.IndexCount / 3 );
			Assert.IsTrue( triangles > 0, $"an empty cut at {threshold}" );
			Assert.IsTrue( triangles <= previous, $"the cut at {threshold} has {triangles} triangles, more than a finer one's {previous}" );
			Assert.AreEqual( 0, OpenEdges( mesh, cut, positions ), $"the cut at {threshold} has open edges" );
			previous = triangles;
		}

		Assert.IsTrue( previous < mesh.SourceTriangles / 20, $"the coarsest cut keeps {previous} of {mesh.SourceTriangles} triangles" );
	}

	[TestMethod]
	public void HierarchyCoversEveryGroup()
	{
		UseEngineLibrary();
		var (positions, indices) = Rock( 5 );
		var mesh = ClusterLod.Build( positions, indices );

		var seen = new HashSet<int>();
		for ( int level = 0; level < mesh.Levels; level++ )
		{
			var stack = new Stack<int>( [level] );
			while ( stack.Count > 0 )
			{
				var node = mesh.Nodes[stack.Pop()];
				if ( node.Group >= 0 )
				{
					Assert.AreEqual( level, mesh.Groups[node.Group].Depth );
					Assert.IsTrue( seen.Add( node.Group ) );
					continue;
				}

				for ( int i = 0; i < node.ChildCount; i++ )
				{
					var child = mesh.Nodes[node.ChildOffset + i];
					Assert.IsTrue( child.Sphere.Error <= node.Sphere.Error, "a child's error over its parent's" );
					stack.Push( node.ChildOffset + i );
				}
			}
		}

		Assert.AreEqual( mesh.Groups.Length, seen.Count );
	}

	/// <summary>
	/// The depth table (<see cref="ClusterLevel.Lod"/> after the LOD records) never leaves out a cluster of an instance's cut,
	/// computed as <c>borealis_meshlet_cull_cs</c> does, from far and near cameras, scaled instances and texel views.
	/// </summary>
	[TestMethod]
	public void DepthRangeHoldsTheCut()
	{
		UseEngineLibrary();
		var (positions, indices) = Rock( 5 );
		var mesh = ClusterLod.Build( positions, indices );
		var level = ClusterLevel.Of( mesh, positions, 0 );
		var clusters = level.Records.Length;
		var table = System.Runtime.InteropServices.MemoryMarshal.Cast<MeshletLodRecord, uint>( level.Lod.AsSpan( clusters ) ).ToArray();
		var depths = (int)table[4];
		Assert.IsTrue( depths > 3, $"{depths} depths" );

		static float Half( uint bits ) => (float)BitConverter.UInt16BitsToHalf( (ushort)bits );
		static float Error( V3 center, uint packed, V3 offset, float scale, V3 eye, float lod )
		{
			var (radius, error) = (Half( packed & 0xffff ), Half( packed >> 16 ));
			if ( !(error > 0) ) return 0;
			if ( lod < 0 ) return error * scale * -lod;
			var distance = MathF.Max( (center * scale + offset - eye).Length() - radius * scale, 1e-4f );
			return error * scale * lod / distance;
		}

		var random = new Random( 7 );
		var tested = 0;
		for ( int trial = 0; trial < 400; trial++ )
		{
			var scale = 0.25f + random.NextSingle() * 8;
			var offset = new V3( random.NextSingle() * 20 - 10, random.NextSingle() * 20 - 10, random.NextSingle() * 20 - 10 );
			var eye = offset + V3.Normalize( new V3( random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f ) ) * scale * MathF.Pow( 10, random.NextSingle() * 4 - 1 );
			var lod = trial % 5 == 0 ? -MathF.Pow( 10, random.NextSingle() * 4 - 2 ) : MathF.Pow( 10, random.NextSingle() * 5 - 1 );

			// The range, as ClusterRange
			var middle = new V3( BitConverter.UInt32BitsToSingle( table[0] ), BitConverter.UInt32BitsToSingle( table[1] ), BitConverter.UInt32BitsToSingle( table[2] ) );
			var (radius, widest) = (BitConverter.UInt32BitsToSingle( table[3] ), BitConverter.UInt32BitsToSingle( table[5] ));
			var distance = lod > 0 ? (middle * scale + offset - eye).Length() : 0;
			var near = MathF.Max( distance - (radius + widest) * scale, 1e-4f );
			var far = MathF.Max( distance + radius * scale, 1e-4f );
			var unit = scale * MathF.Abs( lod );
			uint first = uint.MaxValue, end = 0;
			for ( int d = 0; d < depths; d++ )
			{
				var (at, count) = (table[8 + d * 4], table[8 + d * 4 + 1]);
				var (own, parent) = (BitConverter.UInt32BitsToSingle( table[8 + d * 4 + 2] ), BitConverter.UInt32BitsToSingle( table[8 + d * 4 + 3] ));
				var may = count > 0 && (lod < 0 ? own * unit <= 1.001f && parent * unit > 0.999f : own * unit / far <= 1.001f && parent * unit / near > 0.999f);
				if ( may ) (first, end) = (Math.Min( first, at ), Math.Max( end, at + count ));
			}

			// Every cluster of the cut inside it
			for ( int c = 0; c < clusters; c++ )
			{
				var r = level.Lod[c];
				if ( !(Error( r.Group, r.GroupRadiusError, offset, scale, eye, lod ) > 1 && Error( r.Refined, r.RefinedRadiusError, offset, scale, eye, lod ) <= 1) ) continue;
				tested++;
				Assert.IsTrue( c >= first && c < end, $"trial {trial}: cluster {c} of the cut outside [{first}, {end})" );
			}
		}

		Assert.IsTrue( tested > 1000, $"{tested} clusters in cuts" );
	}
}
