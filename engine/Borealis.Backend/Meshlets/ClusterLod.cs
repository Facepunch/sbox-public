using System.Runtime.InteropServices;

namespace Borealis.Backend.Meshlets;

/// <summary>
/// A mesh's cluster LOD hierarchy, the way Nanite draws: the mesh cut into clusters (meshlets, of the store's
/// <see cref="MeshletConfig"/>), neighbouring clusters merged in groups and simplified to half, again and again, so each group's simplified
/// clusters stand in for the group's own when the error they add projects under a pixel. A view takes the cut where
/// a cluster's own group's error is over the threshold and the group it was simplified from (<see cref="Cluster.Refined"/>)
/// is at or under it, which is crack-free because a group's simplified edges are locked to its neighbours'.
/// Built by a port of meshoptimizer's <c>clusterlod.h</c> (Arseny Kapoulkine, MIT), as Falcon's cooker builds its meshes.
/// </summary>
internal sealed class ClusterLodMesh
{
	/// <summary>A sphere and the simplification error it carries, in the mesh's space.</summary>
	[StructLayout( LayoutKind.Sequential )]
	public struct Bounds
	{
		public float X, Y, Z, Radius, Error;
	}

	/// <summary>One cluster: its triangles (a range of <see cref="Indices"/>, into the mesh's own vertices) and what culls it.</summary>
	[StructLayout( LayoutKind.Sequential )]
	public struct Cluster
	{
		/// <summary>The group it's drawn as part of.</summary>
		public int Group;

		/// <summary>The group whose simplification made it, or -1 for the mesh's own triangles.</summary>
		public int Refined;

		/// <summary>Where its indices start in <see cref="Indices"/>, and how many.</summary>
		public int IndexOffset, IndexCount;

		/// <summary>Distinct vertices its indices reach.</summary>
		public int VertexCount;

		/// <summary>Its own sphere (for culling; its error isn't monotonic, so the cut reads the groups').</summary>
		public Bounds Sphere;

		/// <summary>Normal cone for backface culling: apex, axis and cos of the half angle (1 or more: never culled).</summary>
		public float ApexX, ApexY, ApexZ, AxisX, AxisY, AxisZ, Cutoff;
	}

	/// <summary>A group: the DAG level it was made at, and its simplified sphere with the error drawing its parent's clusters adds (MaxValue: none simplify it).</summary>
	[StructLayout( LayoutKind.Sequential )]
	public struct Group
	{
		public int Depth;
		public Bounds Simplified;

		/// <summary>Its clusters: a range of <see cref="Clusters"/>.</summary>
		public int FirstCluster, ClusterCount;
	}

	/// <summary>
	/// A node of the groups' spatial hierarchy, one tree per DAG level (nodes 0 to <see cref="Levels"/> - 1 are the roots):
	/// a view walks into a node while its error (the worst below it) projects over the threshold.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	public struct Node
	{
		public Bounds Sphere;

		/// <summary>A leaf's group, or -1 for an inner node.</summary>
		public int Group;

		/// <summary>An inner node's children: nodes[ChildOffset .. ChildOffset + ChildCount).</summary>
		public int ChildOffset, ChildCount;
	}

	public Cluster[] Clusters { get; init; }
	public Group[] Groups { get; init; }
	public Node[] Nodes { get; init; }

	/// <summary>Every cluster's triangles, indices into the source mesh's vertices.</summary>
	public uint[] Indices { get; init; }

	/// <summary>DAG levels: the deepest group's depth plus one.</summary>
	public int Levels { get; init; }

	/// <summary>Triangles of the full-detail clusters (<see cref="Cluster.Refined"/> -1).</summary>
	public long SourceTriangles { get; init; }

	/// <summary>Triangles over every cluster of every level.</summary>
	public long TotalTriangles => Indices.LongLength / 3;
}

/// <summary>Builds <see cref="ClusterLodMesh"/>es: <c>clodBuild</c> and <c>clodBuildHierarchy</c> on the engine's meshoptimizer.</summary>
internal static unsafe partial class ClusterLod
{
	/// <summary>Triangles a cluster holds at most by default: the meshlet store's (<see cref="MeshletConfig.Default"/>), so its culls take them as meshlets.</summary>
	public const int MaxTriangles = 124;

	/// <summary>Vertices a cluster holds at most by default.</summary>
	public const int MaxVertices = 64;

	/// <summary>Children an inner hierarchy node has at most.</summary>
	public const int NodeWidth = 8;

	/// <summary>clodConfig, as clodDefaultConfig sets it, with the meshlet store's cluster size.</summary>
	public sealed class Config
	{
		public int MaxVertices = ClusterLod.MaxVertices, MinTriangles = MaxTriangles / 3, MaxTrianglesPer = MaxTriangles;

		/// <summary>The config with clusters cut to <paramref name="meshlets"/>.</summary>
		public static Config For( MeshletConfig meshlets ) => new() { MaxVertices = meshlets.MaxVertices, MinTriangles = meshlets.MaxTriangles / 3, MaxTrianglesPer = meshlets.MaxTriangles };

		public bool PartitionSpatial = true, PartitionSort;
		public int PartitionSize = 16;
		public float ClusterSplitFactor = 2.0f;
		public bool OptimizeClusters = true;
		public int OptimizeClustersLevel = 1;
		public float SimplifyRatio = 0.5f, SimplifyThreshold = 0.85f;
		public float ErrorMergePrevious = 1.0f, ErrorMergeAdditive = 0.0f, ErrorFactorSloppy = 2.0f, ErrorEdgeLimit = 0.0f;
		// ErrorClamped off: it clamps attribute error to the position error's scale, so a flat textured surface (a facade with
		// windows) reported almost no error however far its texture and lightmap coordinates slid, and was cut coarse up close
		public bool ErrorClamped, Permissive = true, FallbackSloppy = true, Regularize, PreserveFolds, OptimizeBounds;
	}

	/// <summary>
	/// The hierarchy of a mesh. <paramref name="positions"/> are 3 floats a vertex; <paramref name="attributes"/> (optional,
	/// <paramref name="attributeCount"/> floats a vertex) are weighed by <paramref name="attributeWeights"/>, and the ones in
	/// <paramref name="protectMask"/> mark seams permissive simplification won't collapse across.
	/// </summary>
	public static ClusterLodMesh Build( ReadOnlySpan<float> positions, ReadOnlySpan<uint> indices, ReadOnlySpan<float> attributes = default, int attributeCount = 0,
		ReadOnlySpan<float> attributeWeights = default, uint protectMask = 0, Config config = null )
	{
		config ??= new Config();
		var vertexCount = positions.Length / 3;
		if ( vertexCount == 0 || indices.Length < 3 ) throw new ArgumentException( "an empty mesh" );
		foreach ( var i in indices )
		{
			if ( i >= vertexCount ) throw new ArgumentException( $"index {i} past {vertexCount} vertices" );
		}

		var builder = new Builder( config, positions.ToArray(), vertexCount, attributes.ToArray(), attributeCount, attributeWeights.ToArray(), protectMask );
		builder.Run( indices );
		return builder.Finish();
	}

	sealed class Builder
	{
		struct Pending
		{
			public int Vertices, IndexOffset, IndexCount, Refined;
			public ClusterLodMesh.Bounds Bounds;
		}

		readonly Config config;
		readonly float[] positions;
		readonly int vertexCount;
		readonly float[] attributes;
		readonly int attributeCount;
		readonly float[] weights;
		readonly byte[] locks;
		readonly uint[] remap;

		// Output, as clodOutput callbacks would collect it
		readonly List<ClusterLodMesh.Cluster> clusters = new();
		readonly List<ClusterLodMesh.Group> groups = new();
		readonly List<uint> outIndices = new();

		public Builder( Config config, float[] positions, int vertexCount, float[] attributes, int attributeCount, float[] weights, uint protectMask )
		{
			this.config = config;
			this.positions = positions;
			this.vertexCount = vertexCount;
			this.attributes = attributes;
			this.attributeCount = attributes.Length > 0 ? attributeCount : 0;
			this.weights = weights;
			locks = new byte[vertexCount];
			remap = new uint[vertexCount];

			fixed ( uint* r = remap )
			fixed ( float* p = positions )
				GeneratePositionRemap( r, p, (nuint)vertexCount, 12 );

			// Protect bits on attribute seams for permissive mode, on both sides of each
			if ( protectMask != 0 && this.attributeCount > 0 )
			{
				for ( int i = 0; i < vertexCount; i++ )
				{
					var r = (int)remap[i];
					if ( r == i ) continue;
					for ( int j = 0; j < this.attributeCount; j++ )
					{
						if ( (protectMask & (1u << j)) == 0 || attributes[i * this.attributeCount + j] == attributes[r * this.attributeCount + j] ) continue;
						locks[i] |= VertexProtect;
						locks[r] |= VertexProtect;
						break;
					}
				}
			}
		}

		public void Run( ReadOnlySpan<uint> source )
		{
			var current = new List<Pending>();
			var currentIndices = new List<uint>();
			Clusterize( current, currentIndices, source, -1 );

			// Initial precise bounds; later ones are group-merged
			for ( int i = 0; i < current.Count; i++ )
			{
				var c = current[i];
				c.Bounds = ComputeBounds( CollectionsMarshal.AsSpan( currentIndices ).Slice( c.IndexOffset, c.IndexCount ), 0 );
				current[i] = c;
			}

			var next = new List<Pending>( current.Count );
			var nextIndices = new List<uint>( (int)(currentIndices.Count * config.SimplifyThreshold) );
			var merged = new List<uint>();
			var simplified = new List<uint>();
			int depth = 0;

			while ( current.Count > 1 )
			{
				var offsets = Partition( current, currentIndices );
				next.Clear();
				nextIndices.Clear();
				LockBoundary( current, offsets, currentIndices );

				for ( int g = 0; g + 1 < offsets.Length; g++ )
				{
					int first = (int)offsets[g], size = (int)(offsets[g + 1] - offsets[g]);
					merged.Clear();
					for ( int j = 0; j < size; j++ )
					{
						var c = current[first + j];
						merged.AddRange( CollectionsMarshal.AsSpan( currentIndices ).Slice( c.IndexOffset, c.IndexCount ) );
					}

					var target = (int)(merged.Count / 3 * config.SimplifyRatio) * 3;
					var bounds = MergeBounds( CollectionsMarshal.AsSpan( current ).Slice( first, size ) );
					var error = Simplify( simplified, merged, target );
					if ( simplified.Count > merged.Count * config.SimplifyThreshold )
					{
						// Stuck: a terminal group
						bounds.Error = float.MaxValue;
						OutputGroup( CollectionsMarshal.AsSpan( current ).Slice( first, size ), currentIndices, bounds, depth );
						continue;
					}

					bounds.Error = MathF.Max( bounds.Error * config.ErrorMergePrevious, error ) + error * config.ErrorMergeAdditive;
					var refined = OutputGroup( CollectionsMarshal.AsSpan( current ).Slice( first, size ), currentIndices, bounds, depth );

					var from = next.Count;
					Clusterize( next, nextIndices, CollectionsMarshal.AsSpan( simplified ), refined );
					for ( int j = from; j < next.Count; j++ )
					{
						var c = next[j];
						c.Bounds = bounds;
						next[j] = c;
					}
				}

				(current, next) = (next, current);
				(currentIndices, nextIndices) = (nextIndices, currentIndices);
				depth++;
			}

			if ( current.Count == 1 )
			{
				var bounds = current[0].Bounds;
				bounds.Error = float.MaxValue;
				OutputGroup( CollectionsMarshal.AsSpan( current ), currentIndices, bounds, depth );
			}
		}

		public ClusterLodMesh Finish()
		{
			var groupArray = groups.ToArray();
			var levels = 0;
			foreach ( var g in groupArray ) levels = Math.Max( levels, g.Depth + 1 );
			long source = 0;
			foreach ( var c in clusters )
			{
				if ( c.Refined == -1 ) source += c.IndexCount / 3;
			}

			return new ClusterLodMesh
			{
				Clusters = clusters.ToArray(),
				Groups = groupArray,
				Indices = outIndices.ToArray(),
				Nodes = BuildHierarchy( groupArray, levels ),
				Levels = levels,
				SourceTriangles = source,
			};
		}

		/// <summary>meshopt_buildMeshletsFlex over these triangles, each meshlet a pending cluster (indices back into the mesh's vertices).</summary>
		void Clusterize( List<Pending> into, List<uint> intoIndices, ReadOnlySpan<uint> indices, int refined )
		{
			var maxMeshlets = (int)BuildMeshletsBound( (nuint)indices.Length, (nuint)config.MaxVertices, (nuint)config.MinTriangles );
			var meshlets = new MeshOptimizer.Meshlet[maxMeshlets];
			var meshletVertices = new uint[indices.Length];
			var meshletTriangles = new byte[indices.Length];
			nuint count;
			fixed ( MeshOptimizer.Meshlet* m = meshlets )
			fixed ( uint* mv = meshletVertices )
			fixed ( byte* mt = meshletTriangles )
			fixed ( uint* ix = indices )
			fixed ( float* p = positions )
			{
				count = BuildMeshletsFlex( m, mv, mt, ix, (nuint)indices.Length, p, (nuint)vertexCount, 12, (nuint)config.MaxVertices, (nuint)config.MinTriangles,
					(nuint)config.MaxTrianglesPer, 0, config.ClusterSplitFactor );
				for ( int i = 0; i < (int)count; i++ )
				{
					var meshlet = meshlets[i];
					if ( config.OptimizeClusters ) OptimizeMeshletLevel( mv + meshlet.VertexOffset, meshlet.VertexCount, mt + meshlet.TriangleOffset, meshlet.TriangleCount, config.OptimizeClustersLevel );
				}
			}

			for ( int i = 0; i < (int)count; i++ )
			{
				var meshlet = meshlets[i];
				var offset = intoIndices.Count;
				for ( int j = 0; j < meshlet.TriangleCount * 3; j++ ) intoIndices.Add( meshletVertices[meshlet.VertexOffset + meshletTriangles[meshlet.TriangleOffset + j]] );
				into.Add( new Pending { Vertices = (int)meshlet.VertexCount, IndexOffset = offset, IndexCount = (int)meshlet.TriangleCount * 3, Refined = refined } );
			}
		}

		/// <summary>Clusters into groups of about <see cref="Config.PartitionSize"/> that share edges; the groups' cluster offsets (reorders <paramref name="list"/>).</summary>
		uint[] Partition( List<Pending> list, List<uint> indices )
		{
			if ( list.Count <= config.PartitionSize ) return [0, (uint)list.Count];

			var counts = new uint[list.Count];
			var flat = new List<uint>( indices.Count );
			for ( int i = 0; i < list.Count; i++ )
			{
				var c = list[i];
				counts[i] = (uint)c.IndexCount;
				for ( int j = 0; j < c.IndexCount; j++ ) flat.Add( remap[indices[c.IndexOffset + j]] );
			}

			var part = new uint[list.Count];
			nuint partitions;
			fixed ( uint* d = part )
			fixed ( uint* f = CollectionsMarshal.AsSpan( flat ) )
			fixed ( uint* n = counts )
			fixed ( float* p = positions )
				partitions = PartitionClusters( d, f, (nuint)flat.Count, n, (nuint)counts.Length, config.PartitionSpatial ? p : null, (nuint)remap.Length, 12, (nuint)config.PartitionSize );

			if ( config.PartitionSort )
			{
				var points = new float[(int)partitions * 3];
				for ( int i = 0; i < list.Count; i++ )
				{
					var b = list[i].Bounds;
					(points[part[i] * 3], points[part[i] * 3 + 1], points[part[i] * 3 + 2]) = (b.X, b.Y, b.Z);
				}

				var order = new uint[(int)partitions];
				fixed ( uint* o = order )
				fixed ( float* pt = points )
					SpatialSortRemap( o, pt, partitions, 12 );
				for ( int i = 0; i < list.Count; i++ ) part[i] = order[part[i]];
			}

			var offsets = new uint[(int)partitions + 1];
			foreach ( var p in part ) offsets[p + 1]++;
			for ( int i = 1; i < offsets.Length; i++ ) offsets[i] += offsets[i - 1];

			var write = (uint[])offsets.Clone();
			var result = new Pending[list.Count];
			for ( int i = 0; i < list.Count; i++ ) result[write[part[i]]++] = list[i];
			list.Clear();
			list.AddRange( result );
			return offsets;
		}

		/// <summary>Locks every vertex two groups share (by position), so groups simplify without opening gaps between them.</summary>
		void LockBoundary( List<Pending> list, uint[] offsets, List<uint> indices )
		{
			for ( int i = 0; i < locks.Length; i++ ) locks[i] &= unchecked((byte)~(1 | (1 << 7)));

			for ( int g = 0; g + 1 < offsets.Length; g++ )
			{
				for ( var j = offsets[g]; j < offsets[g + 1]; j++ )
				{
					var c = list[(int)j];
					for ( int k = 0; k < c.IndexCount; k++ )
					{
						var r = remap[indices[c.IndexOffset + k]];
						locks[r] |= (byte)(locks[r] >> 7);
					}
				}

				for ( var j = offsets[g]; j < offsets[g + 1]; j++ )
				{
					var c = list[(int)j];
					for ( int k = 0; k < c.IndexCount; k++ ) locks[remap[indices[c.IndexOffset + k]]] |= 1 << 7;
				}
			}

			for ( int i = 0; i < locks.Length; i++ )
			{
				var r = remap[i];
				locks[i] = (byte)((locks[r] & 1) | (locks[i] & VertexProtect));
			}
		}

		/// <summary>meshopt_simplifyWithAttributes to <paramref name="target"/> indices (sloppy if stuck); the absolute error it added.</summary>
		float Simplify( List<uint> lod, List<uint> indices, int target )
		{
			var options = SimplifySparse | SimplifyErrorAbsolute;
			if ( config.ErrorClamped ) options |= SimplifyErrorClamped;
			if ( config.Permissive ) options |= SimplifyPermissive;
			if ( config.Regularize ) options |= SimplifyRegularize;
			if ( config.PreserveFolds ) options |= SimplifyPreserveFolds;

			var result = new uint[indices.Count];
			float error = 0;
			nuint count;
			fixed ( uint* d = result )
			fixed ( uint* ix = CollectionsMarshal.AsSpan( indices ) )
			fixed ( float* p = positions )
			fixed ( float* a = attributes )
			fixed ( float* w = weights )
			fixed ( byte* l = locks )
				count = SimplifyWithAttributes( d, ix, (nuint)indices.Count, p, (nuint)vertexCount, 12, attributeCount > 0 ? a : null, (nuint)(attributeCount * 4),
					attributeCount > 0 ? w : null, (nuint)attributeCount, l, (nuint)target, float.MaxValue, options, &error );

			lod.Clear();
			lod.AddRange( result.AsSpan( 0, (int)count ) );

			if ( lod.Count > target && config.FallbackSloppy )
			{
				error = SimplifySloppyFallback( lod, indices, target );
				error *= config.ErrorFactorSloppy;
			}

			// Never empty: an empty cluster would break the DAG
			if ( lod.Count == 0 && indices.Count >= 3 ) lod.AddRange( CollectionsMarshal.AsSpan( indices ).Slice( 0, 3 ) );

			if ( config.ErrorEdgeLimit > 0 )
			{
				float maxEdge = 0;
				for ( int i = 0; i + 2 < indices.Count; i += 3 )
				{
					var (a, b, c) = (P( indices[i] ), P( indices[i + 1] ), P( indices[i + 2] ));
					float eab = (a - b).LengthSquared(), eac = (a - c).LengthSquared(), ebc = (b - c).LengthSquared();
					maxEdge = MathF.Max( maxEdge, MathF.Max( MathF.Min( MathF.Min( eab, eac ), ebc ), MathF.Max( MathF.Max( eab, eac ), ebc ) / 4 ) );
				}

				error = MathF.Min( error, MathF.Sqrt( maxEdge ) * config.ErrorEdgeLimit );
			}

			return error;
		}

		System.Numerics.Vector3 P( uint v ) => new( positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2] );

		/// <summary>meshopt_simplifySloppy on the group alone (deindexed: sloppy has no sparse mode), error made absolute.</summary>
		float SimplifySloppyFallback( List<uint> lod, List<uint> indices, int target )
		{
			var n = indices.Count;
			var subset = new float[n * 4];
			var subsetLocks = new byte[n];
			var order = new uint[n];
			for ( int i = 0; i < n; i++ )
			{
				var v = indices[i];
				(subset[i * 4], subset[i * 4 + 1], subset[i * 4 + 2]) = (positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2]);
				subset[i * 4 + 3] = BitConverter.UInt32BitsToSingle( v );
				subsetLocks[i] = locks[v];
				order[i] = (uint)i;
			}

			float error = 0;
			nuint count;
			fixed ( uint* o = order )
			fixed ( float* s = subset )
			fixed ( byte* l = subsetLocks )
			{
				count = SimplifySloppy( o, o, (nuint)n, s, (nuint)n, 16, l, (nuint)target, float.MaxValue, &error );
				error *= SimplifyScale( s, (nuint)n, 16 );
			}

			lod.Clear();
			for ( int i = 0; i < (int)count; i++ ) lod.Add( BitConverter.SingleToUInt32Bits( subset[order[i] * 4 + 3] ) );
			return error;
		}

		ClusterLodMesh.Bounds ComputeBounds( ReadOnlySpan<uint> indices, float error )
		{
			Bounds b;
			fixed ( uint* ix = indices )
			fixed ( float* p = positions )
				b = ComputeClusterBounds( ix, (nuint)indices.Length, p, (nuint)vertexCount, 12 );
			return new ClusterLodMesh.Bounds { X = b.CenterX, Y = b.CenterY, Z = b.CenterZ, Radius = b.Radius, Error = error };
		}

		static ClusterLodMesh.Bounds MergeBounds( ReadOnlySpan<Pending> list )
		{
			var spheres = new float[list.Length * 4];
			float error = 0;
			for ( int i = 0; i < list.Length; i++ )
			{
				var b = list[i].Bounds;
				(spheres[i * 4], spheres[i * 4 + 1], spheres[i * 4 + 2], spheres[i * 4 + 3]) = (b.X, b.Y, b.Z, b.Radius);
				error = MathF.Max( error, b.Error );
			}

			return MergeSpheres( spheres, error );
		}

		internal static ClusterLodMesh.Bounds MergeSpheres( float[] spheres, float error )
		{
			Bounds merged;
			fixed ( float* s = spheres )
				merged = ComputeSphereBounds( s, (nuint)(spheres.Length / 4), 16, s + 3, 16 );
			return new ClusterLodMesh.Bounds { X = merged.CenterX, Y = merged.CenterY, Z = merged.CenterZ, Radius = merged.Radius, Error = error };
		}

		/// <summary>Records a group and its clusters (with their own spheres and normal cones); its index.</summary>
		int OutputGroup( ReadOnlySpan<Pending> group, List<uint> indices, ClusterLodMesh.Bounds simplified, int depth )
		{
			var id = groups.Count;
			groups.Add( new ClusterLodMesh.Group { Depth = depth, Simplified = simplified, FirstCluster = clusters.Count, ClusterCount = group.Length } );
			foreach ( var c in group )
			{
				var span = CollectionsMarshal.AsSpan( indices ).Slice( c.IndexOffset, c.IndexCount );
				Bounds own;
				fixed ( uint* ix = span )
				fixed ( float* p = positions )
					own = ComputeClusterBounds( ix, (nuint)span.Length, p, (nuint)vertexCount, 12 );
				var sphere = config.OptimizeBounds && c.Refined != -1 ? new ClusterLodMesh.Bounds { X = own.CenterX, Y = own.CenterY, Z = own.CenterZ, Radius = own.Radius, Error = c.Bounds.Error } : c.Bounds;
				clusters.Add( new ClusterLodMesh.Cluster
				{
					Group = id,
					Refined = c.Refined,
					IndexOffset = outIndices.Count,
					IndexCount = c.IndexCount,
					VertexCount = c.Vertices,
					Sphere = sphere,
					ApexX = own.ApexX,
					ApexY = own.ApexY,
					ApexZ = own.ApexZ,
					AxisX = own.AxisX,
					AxisY = own.AxisY,
					AxisZ = own.AxisZ,
					Cutoff = own.Cutoff,
				} );
				outIndices.AddRange( span );
			}

			return id;
		}

		/// <summary>clodBuildHierarchy: per DAG level, a tree of up to <see cref="NodeWidth"/> children a node over its groups' spheres.</summary>
		static ClusterLodMesh.Node[] BuildHierarchy( ClusterLodMesh.Group[] groups, int levels )
		{
			var nodes = new List<ClusterLodMesh.Node>( groups.Length * 2 + levels );
			for ( int i = 0; i < levels; i++ ) nodes.Add( default );

			var row = new List<ClusterLodMesh.Node>();
			for ( int level = 0; level < levels; level++ )
			{
				row.Clear();
				for ( int i = 0; i < groups.Length; i++ )
				{
					if ( groups[i].Depth == level ) row.Add( new ClusterLodMesh.Node { Sphere = groups[i].Simplified, Group = i } );
				}

				while ( row.Count > 1 )
				{
					var count = row.Count;
					var centers = new float[count * 3];
					for ( int i = 0; i < count; i++ ) (centers[i * 3], centers[i * 3 + 1], centers[i * 3 + 2]) = (row[i].Sphere.X, row[i].Sphere.Y, row[i].Sphere.Z);
					var order = new uint[count];
					fixed ( uint* o = order )
					fixed ( float* c = centers )
						SpatialClusterPoints( o, c, (nuint)count, 12, NodeWidth );

					var offset = nodes.Count;
					for ( int i = 0; i < count; i++ ) nodes.Add( row[(int)order[i]] );

					row.Clear();
					for ( int i = 0; i < count; i += NodeWidth )
					{
						var children = Math.Min( NodeWidth, count - i );
						var spheres = new float[children * 4];
						float error = 0;
						for ( int j = 0; j < children; j++ )
						{
							var s = nodes[offset + i + j].Sphere;
							(spheres[j * 4], spheres[j * 4 + 1], spheres[j * 4 + 2], spheres[j * 4 + 3]) = (s.X, s.Y, s.Z, s.Radius);
							error = MathF.Max( error, s.Error );
						}

						row.Add( new ClusterLodMesh.Node { Sphere = MergeSpheres( spheres, error ), Group = -1, ChildOffset = offset + i, ChildCount = children } );
					}
				}

				nodes[level] = row.Count == 1 ? row[0] : new ClusterLodMesh.Node { Group = -1 };
			}

			return nodes.ToArray();
		}
	}

	const uint SimplifySparse = 1 << 1, SimplifyErrorAbsolute = 1 << 2, SimplifyRegularize = 1 << 4, SimplifyPermissive = 1 << 5, SimplifyPreserveFolds = 1 << 7, SimplifyErrorClamped = 1 << 8;
	const byte VertexProtect = 1 << 1;

	/// <summary><c>meshopt_Bounds</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	struct Bounds
	{
		public float CenterX, CenterY, CenterZ, Radius;
		public float ApexX, ApexY, ApexZ;
		public float AxisX, AxisY, AxisZ;
		public float Cutoff;
		public sbyte AxisS8X, AxisS8Y, AxisS8Z, CutoffS8;
	}

	const string LibraryName = Borealis.Source2.Compression.MeshoptLibrary.Name;

	static ClusterLod()
	{
		// MeshOptimizer's static constructor installs the library's resolver for this assembly
		_ = MeshOptimizer.Available;
	}

	[LibraryImport( LibraryName, EntryPoint = "meshopt_generatePositionRemap" )]
	private static partial void GeneratePositionRemap( uint* destination, float* vertexPositions, nuint vertexCount, nuint stride );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_buildMeshletsBound" )]
	private static partial nuint BuildMeshletsBound( nuint indexCount, nuint maxVertices, nuint minTriangles );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_buildMeshletsFlex" )]
	private static partial nuint BuildMeshletsFlex( MeshOptimizer.Meshlet* meshlets, uint* meshletVertices, byte* meshletTriangles, uint* indices, nuint indexCount,
		float* vertexPositions, nuint vertexCount, nuint stride, nuint maxVertices, nuint minTriangles, nuint maxTriangles, float coneWeight, float splitFactor );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_optimizeMeshletLevel" )]
	private static partial void OptimizeMeshletLevel( uint* meshletVertices, nuint vertexCount, byte* meshletTriangles, nuint triangleCount, int level );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_partitionClusters" )]
	private static partial nuint PartitionClusters( uint* destination, uint* clusterIndices, nuint totalIndexCount, uint* clusterIndexCounts, nuint clusterCount,
		float* vertexPositions, nuint vertexCount, nuint stride, nuint targetPartitionSize );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_spatialSortRemap" )]
	private static partial void SpatialSortRemap( uint* destination, float* positions, nuint count, nuint stride );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_spatialClusterPoints" )]
	private static partial void SpatialClusterPoints( uint* destination, float* positions, nuint count, nuint stride, nuint clusterSize );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_simplifyWithAttributes" )]
	private static partial nuint SimplifyWithAttributes( uint* destination, uint* indices, nuint indexCount, float* vertexPositions, nuint vertexCount, nuint stride,
		float* vertexAttributes, nuint attributesStride, float* attributeWeights, nuint attributeCount, byte* vertexLock, nuint targetIndexCount, float targetError, uint options, float* resultError );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_simplifySloppy" )]
	private static partial nuint SimplifySloppy( uint* destination, uint* indices, nuint indexCount, float* vertexPositions, nuint vertexCount, nuint stride,
		byte* vertexLock, nuint targetIndexCount, float targetError, float* resultError );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_simplifyScale" )]
	private static partial float SimplifyScale( float* vertexPositions, nuint vertexCount, nuint stride );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_computeClusterBounds" )]
	private static partial Bounds ComputeClusterBounds( uint* indices, nuint indexCount, float* vertexPositions, nuint vertexCount, nuint stride );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_computeSphereBounds" )]
	private static partial Bounds ComputeSphereBounds( float* positions, nuint count, nuint stride, float* radii, nuint radiiStride );
}

/// <summary>
/// What a cluster LOD level's meshlet culls read of a cluster besides its <see cref="MeshletRecord"/>, in the records after
/// its run's (as many): the sphere and error of the group it's drawn in and of the group it was simplified from
/// (<see cref="ClusterLodMesh.Cluster.Refined"/>), radius and error as halves in a word each (radius low). A view draws the
/// cluster when its group's error projects over the limit and its refined group's doesn't (a refined error of 0: the
/// mesh's own triangles). A group's sphere and error are encoded once, so both sides of every choice read the same bits.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MeshletLodRecord
{
	public const int Size = 32;

	public System.Numerics.Vector3 Group;
	public uint GroupRadiusError;
	public System.Numerics.Vector3 Refined;
	public uint RefinedRadiusError;

	/// <summary>A radius and error as two halves, each rounded up (an error of float.MaxValue: infinity, never good enough).</summary>
	public static uint Pack( float radius, float error ) => HalfUp( radius ) | (uint)HalfUp( error ) << 16;

	static ushort HalfUp( float value )
	{
		if ( !(value > 0) ) return 0;
		if ( value >= 65504 ) return 0x7c00;
		var half = (Half)value;
		var bits = BitConverter.HalfToUInt16Bits( half );
		return (float)half < value ? (ushort)(bits + 1) : bits;
	}
}

/// <summary>A cluster LOD hierarchy as one level of a range: every cluster's indices one after another, and their meshlet and LOD records.</summary>
internal sealed class ClusterLevel
{
	/// <summary>Index values as the range stores them.</summary>
	public uint[] Indices { get; init; }
	public MeshletRecord[] Records { get; init; }

	/// <summary>
	/// A LOD record per cluster, then its depth table in as many 32-byte records (<see cref="DepthTable"/>): what the meshlet
	/// cull reads after its run's records.
	/// </summary>
	public MeshletLodRecord[] Lod { get; init; }

	/// <summary>DAG levels, and the triangles of its full-detail clusters.</summary>
	public int Levels { get; init; }
	public long SourceTriangles { get; init; }

	/// <summary>
	/// Indices of its full-detail clusters, which come first: its draw record covers only them, so anything that draws the
	/// level whole (not through its meshlets) draws the mesh as it is.
	/// </summary>
	public int SourceIndices => (int)(SourceTriangles * 3);

	/// <summary>The level's meshlets for the store: its indices in place (the level is placed in this order) and its LOD records after its records.</summary>
	public MeshletSet Set() => new( Indices, Records ) { InPlace = true, Lod = Lod };

	/// <summary>
	/// The level of <paramref name="mesh"/>, built over <paramref name="positions"/> (3 floats a vertex, from index value
	/// <paramref name="indexBase"/>, which every index gets back).
	/// </summary>
	public static ClusterLevel Of( ClusterLodMesh mesh, ReadOnlySpan<float> positions, uint indexBase )
	{
		var indices = new uint[mesh.Indices.Length];
		for ( int i = 0; i < indices.Length; i++ ) indices[i] = mesh.Indices[i] + indexBase;

		var groups = new (System.Numerics.Vector3 Center, uint RadiusError)[mesh.Groups.Length];
		for ( int g = 0; g < groups.Length; g++ )
		{
			var b = mesh.Groups[g].Simplified;
			groups[g] = (new System.Numerics.Vector3( b.X, b.Y, b.Z ), MeshletLodRecord.Pack( b.Radius, b.Error ));
		}

		var records = new MeshletRecord[mesh.Clusters.Length];
		var lod = new MeshletLodRecord[mesh.Clusters.Length];
		for ( int c = 0; c < records.Length; c++ )
		{
			var cluster = mesh.Clusters[c];
			var lo = new System.Numerics.Vector3( float.MaxValue );
			var hi = new System.Numerics.Vector3( float.MinValue );
			for ( int i = cluster.IndexOffset; i < cluster.IndexOffset + cluster.IndexCount; i++ )
			{
				var v = (int)mesh.Indices[i];
				var p = new System.Numerics.Vector3( positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2] );
				lo = System.Numerics.Vector3.Min( lo, p );
				hi = System.Numerics.Vector3.Max( hi, p );
			}

			records[c] = new MeshletRecord { Center = (lo + hi) * 0.5f, Extents = (hi - lo) * 0.5f, FirstTriangle = (uint)(cluster.IndexOffset / 3), TriangleCount = (uint)(cluster.IndexCount / 3) };
			var own = groups[cluster.Group];
			var (refinedCenter, refinedPacked) = cluster.Refined >= 0 ? groups[cluster.Refined] : (own.Center, 0u);
			lod[c] = new MeshletLodRecord { Group = own.Center, GroupRadiusError = own.RadiusError, Refined = refinedCenter, RefinedRadiusError = refinedPacked };
		}

		return new ClusterLevel { Indices = indices, Records = records, Lod = [.. lod, .. DepthTable( mesh, lod, positions )], Levels = mesh.Levels, SourceTriangles = mesh.SourceTriangles };
	}

	static float Half( uint bits ) => (float)BitConverter.UInt16BitsToHalf( (ushort)bits );

	/// <summary>
	/// The clusters by DAG depth, so a meshlet cull tests only the depths an instance's cut can reach: a header record (the
	/// mesh's sphere, as the furthest any vertex or LOD sphere centre is from its middle; the depths; the largest LOD sphere
	/// radius), then 16 bytes a depth (its first cluster and clusters; their smallest own error and largest parent error, both
	/// as their records have them). The clusters are in depth order; were they not, one depth covers them all.
	/// </summary>
	static MeshletLodRecord[] DepthTable( ClusterLodMesh mesh, MeshletLodRecord[] lod, ReadOnlySpan<float> positions )
	{
		var lo = new System.Numerics.Vector3( float.MaxValue );
		var hi = new System.Numerics.Vector3( float.MinValue );
		foreach ( var v in mesh.Indices )
		{
			var p = new System.Numerics.Vector3( positions[(int)v * 3], positions[(int)v * 3 + 1], positions[(int)v * 3 + 2] );
			lo = System.Numerics.Vector3.Min( lo, p );
			hi = System.Numerics.Vector3.Max( hi, p );
		}

		var middle = (lo + hi) * 0.5f;
		var radius = ((hi - lo) * 0.5f).Length();
		var widest = 0f;
		foreach ( var r in lod )
		{
			radius = Math.Max( radius, Math.Max( (r.Group - middle).Length(), (r.Refined - middle).Length() ) );
			widest = Math.Max( widest, Math.Max( Half( r.GroupRadiusError & 0xffff ), Half( r.RefinedRadiusError & 0xffff ) ) );
		}

		var depths = 0;
		var ordered = true;
		for ( int c = 0; c < mesh.Clusters.Length; c++ )
		{
			var depth = mesh.Groups[mesh.Clusters[c].Group].Depth;
			if ( c > 0 && depth < mesh.Groups[mesh.Clusters[c - 1].Group].Depth ) ordered = false;
			depths = Math.Max( depths, depth + 1 );
		}

		if ( !ordered ) depths = 1;
		var entries = new uint[depths * 4];
		for ( int d = 0; d < depths; d++ )
		{
			entries[d * 4] = uint.MaxValue;
			entries[d * 4 + 2] = BitConverter.SingleToUInt32Bits( float.PositiveInfinity );
		}

		for ( int c = 0; c < mesh.Clusters.Length; c++ )
		{
			var d = ordered ? mesh.Groups[mesh.Clusters[c].Group].Depth : 0;
			entries[d * 4] = Math.Min( entries[d * 4], (uint)c );
			entries[d * 4 + 1]++;
			var own = Half( lod[c].RefinedRadiusError >> 16 );
			var parent = Half( lod[c].GroupRadiusError >> 16 );
			entries[d * 4 + 2] = BitConverter.SingleToUInt32Bits( Math.Min( BitConverter.UInt32BitsToSingle( entries[d * 4 + 2] ), own ) );
			entries[d * 4 + 3] = BitConverter.SingleToUInt32Bits( Math.Max( BitConverter.UInt32BitsToSingle( entries[d * 4 + 3] ), parent ) );
		}

		// A depth with no clusters covers none
		for ( int d = 0; d < depths; d++ ) if ( entries[d * 4 + 1] == 0 ) entries[d * 4] = 0;

		var words = new uint[8 + (depths * 4 + 7) / 8 * 8];
		words[0] = BitConverter.SingleToUInt32Bits( middle.X );
		words[1] = BitConverter.SingleToUInt32Bits( middle.Y );
		words[2] = BitConverter.SingleToUInt32Bits( middle.Z );
		words[3] = BitConverter.SingleToUInt32Bits( radius );
		words[4] = (uint)depths;
		words[5] = BitConverter.SingleToUInt32Bits( widest );
		entries.CopyTo( words, 8 );
		return MemoryMarshal.Cast<uint, MeshletLodRecord>( words ).ToArray();
	}
}
