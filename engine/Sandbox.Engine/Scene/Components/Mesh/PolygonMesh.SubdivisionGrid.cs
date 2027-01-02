using HalfEdgeMesh;
using System.Runtime.InteropServices;

namespace Sandbox;

partial class PolygonMesh
{
	public const int MaxSubdivisionLevel = 5;

	FaceData<byte> _subdivisionLevels;
	FaceData<byte> SubdivisionLevels => _subdivisionLevels ??= Topology.CreateFaceData<byte>( nameof( SubdivisionLevels ) );

	/// <summary>Zero is a regular polygon. Each subsequent level doubles the number of segments per side.</summary>
	public int GetSubdivisionLevel( FaceHandle face ) => _subdivisionLevels is not null && face.Mesh == Topology && face.IsValid ? _subdivisionLevels[face] : 0;

	/// <summary>Change resolution. Concave faces and bridged holes are partitioned into editable patches.
	/// Additional control faces, if any, are appended to <paramref name="splitFaces"/>.</summary>
	public void SetSubdivisionLevel( FaceHandle face, int level, List<FaceHandle> splitFaces = null )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( level );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( level, MaxSubdivisionLevel );
		if ( face.Mesh != Topology || !face.IsValid || GetSubdivisionLevel( face ) == level ) return;

		if ( level > 0 && GetSubdivisionLevel( face ) == 0 && !PrepareSubdivision( face, level, splitFaces ) ) return;

		if ( _detail is not null && _detail.Remove( face.Index, out var data ) && level > 0 && GetSubdivisionLevel( face ) > 0 )
		{
			int count = data.Segments?.Length ?? Topology.ComputeNumEdgesInFace( face );
			var from = new SubdivisionGrid( count, GetSubdivisionLevel( face ) );
			if ( data.Count == from.VertexCount ) _detail[face.Index] = data.Resample( from, new( count, level ) );
		}

		SubdivisionLevels[face] = (byte)level;
		IsDirty = true;
	}

	// A single fan folds over reflex corners or fills a hole. Use the mesh triangulator's
	// ear order to split those cages along interior diagonals, keeping every original edge.
	bool PrepareSubdivision( FaceHandle face, int level, List<FaceHandle> splitFaces )
	{
		int count = Topology.ComputeNumEdgesInFace( face );
		if ( count <= 3 ) return count == 3;
		Span<Vector3> points = count <= 64 ? stackalloc Vector3[count] : new Vector3[count];
		var edge = face.Edge;
		for ( int i = 0; i < count; i++, edge = edge.NextEdge )
			points[i] = Positions[edge.Vertex];

		var normal = PolygonTriangulation.PolygonNormal( points );
		if ( normal == Vector3.Zero ) return false;
		bool convex = true;
		for ( int i = 0; i < count; i++ )
		{
			var a = points[i];
			var b = points[(i + 1) % count];
			var c = points[(i + 2) % count];
			if ( (b - a).Cross( c - b ).Dot( normal ) >= 0 ) continue;
			convex = false;
			break;
		}
		if ( convex ) return true;

		var triangles = PolygonTriangulation.Triangulate( points, normal );
		if ( triangles.Length != (count - 2) * 3 ) return false;
		GetFaceVerticesConnectedToFace( face, out var incoming );
		for ( int i = 0; i < triangles.Length - 3; i += 3 )
		{
			if ( !Topology.CanAddEdgeToFace( incoming[triangles[i]], incoming[triangles[i + 2]] ) ) return false;
		}

		for ( int i = 0; i < triangles.Length - 3; i += 3 )
		{
			var a = incoming[triangles[i]];
			int c = triangles[i + 2];
			if ( !Topology.AddEdgeToFace( a, incoming[c], out _ ) )
				throw new InvalidOperationException( "Could not split subdivision boundary." );
			var diagonal = incoming[c] = a.NextEdge;
			var child = diagonal.OppositeEdge.Face;
			SubdivisionLevels[child] = (byte)level;
			splitFaces?.Add( child );
		}
		return true;
	}

	void CopySubdivision( PolygonMesh source, FaceHandle from, FaceHandle to, Transform transform )
	{
		SubdivisionLevels[to] = source._subdivisionLevels[from];
		if ( source._detail?.GetValueOrDefault( from.Index ) is not { } data ) return;
		var copy = EditDetail( to, data.Count );
		copy.Segments = data.Segments?.ToArray();
		copy.Colors = data.Colors?.ToArray();
		copy.Blends = data.Blends?.ToArray();
		if ( data.Offsets is null ) return;
		copy.Offsets = new Vector3[data.Count];
		for ( int i = 0; i < data.Count; i++ )
			copy.Offsets[i] = transform.Rotation * (transform.Scale * data.Offsets[i]);
	}

	internal SubdivisionGrid GridFor( FaceHandle face, int level )
	{
		var segments = _detail?.GetValueOrDefault( face.Index )?.Segments;
		return new( segments?.Length ?? Topology.ComputeNumEdgesInFace( face ), level, segments );
	}

	// One bilinear patch per corner. Its top row is the right column of the previous
	// patch, and all patches meet at one center. A level 5 quad needs just 33² vertices.
	internal readonly struct SubdivisionGrid( int sides, int level, byte[] segments = null )
	{
		public readonly int Steps = 1 << (level - 1);
		public int Sides => sides;
		public int VertexCount => sides * Steps * (Steps + 1) + 1;
		public int QuadCount => sides * Steps * Steps;

		// A baked neighbor may introduce extra half-edges along a single control side.
		public int Segments( int patch ) => segments?[patch] ?? 1;

		public HalfEdgeHandle Next( HalfEdgeHandle corner, int patch )
		{
			for ( int i = Segments( patch ); i > 0; i-- ) corner = corner.NextEdge;
			return corner;
		}

		public int Edge( int patch, int segment ) => segment <= Steps
			? Index( patch, segment, 0 )
			: Index( (patch + 1) % sides, 0, 2 * Steps - segment );

		public int Index( int patch, int x, int y )
		{
			if ( y == Steps )
			{
				if ( x == Steps ) return VertexCount - 1;
				patch = patch == 0 ? sides - 1 : patch - 1;
				y = x;
				x = Steps;
			}
			return (patch * Steps + y) * (Steps + 1) + x;
		}

		public (int A, int B, int C, int D) Quad( int index )
		{
			int x = index % Steps;
			int y = index / Steps % Steps;
			int patch = index / (Steps * Steps);
			int a = Index( patch, x, y );
			return (a, a + 1, Index( patch, x + 1, y + 1 ), Index( patch, x, y + 1 ));
		}
	}

	internal void DrawSubdivisionGrid( ToolRenderContext context )
	{
		if ( _subdivisionLevels is null ) return;

		// The renderer expands every endpoint into a full tool vertex. Stream large grids
		// in batches so the shared pool doesn't retain a terrain-sized upload buffer.
		const int maxIndices = 60 * 1024;
		int count = 0;
		foreach ( var range in _meshFaces )
		{
			var face = FaceHandleFromIndex( range.FaceIndex );
			int level = GetSubdivisionLevel( face );
			if ( level > 0 ) count += GridFor( face, level ).QuadCount * 4;
			if ( count >= maxIndices ) break;
		}

		if ( count == 0 ) return;
		using var lines = new PooledSpan<int>( Math.Min( count, maxIndices ) );
		var indices = lines.Span;
		var positions = CollectionsMarshal.AsSpan( _meshVertices );
		int next = 0;
		foreach ( var range in _meshFaces )
		{
			var face = FaceHandleFromIndex( range.FaceIndex );
			int level = GetSubdivisionLevel( face );
			if ( level == 0 ) continue;
			var grid = GridFor( face, level );
			if ( grid.VertexCount != range.VertexCount ) continue;

			// Emit two edges per cell. The adjacent patch supplies the shared radial edge.
			for ( int i = 0; i < grid.QuadCount; i++ )
			{
				if ( next + 4 > indices.Length )
				{
					context.DrawIndexedLines( positions, indices[..next] );
					next = 0;
				}

				var (a, b, c, _) = grid.Quad( i );
				int y = i / grid.Steps % grid.Steps;
				if ( y != 0 )
				{
					indices[next++] = range.VertexStart + a;
					indices[next++] = range.VertexStart + b;
				}
				indices[next++] = range.VertexStart + b;
				indices[next++] = range.VertexStart + c;
			}
		}
		context.DrawIndexedLines( positions, indices[..next] );
	}

	// Keep paint in float until the final sample. Byte lerps introduce visible seams
	// even on flat patches if the two sides of an edge are evaluated in opposite order.
	struct PatchPoint
	{
		public Vector3 Position, Normal;
		public Vector4 Tangent;
		public Vector2 UV, Lightmap;
		public Vector4 Tint, Blend, Secondary;

		public static Vector4 Unpack( Color32 c ) => new( c.r, c.g, c.b, c.a );
		public static Color32 Pack( Vector4 c ) => new( (byte)(c.x + 0.5f), (byte)(c.y + 0.5f), (byte)(c.z + 0.5f), (byte)(c.w + 0.5f) );

		public PatchPoint( in MeshVertex v )
		{
			Position = v.Position;
			Normal = v.Normal;
			Tangent = v.Tangent;
			UV = v.Texcoord;
			Lightmap = v.LightmapUv;
			Tint = Unpack( v.Color );
			Blend = Unpack( v.Blend );
			Secondary = Unpack( v.SecondaryBlend );
		}

		public readonly MeshVertex Vertex() => new( Position, Normal.Normal,
			new Vector4( ((Vector3)Tangent).Normal, Tangent.w < 0 ? -1 : 1 ), UV, Pack( Blend ), Pack( Tint ) )
		{
			LightmapUv = Lightmap,
			SecondaryBlend = Pack( Secondary )
		};

		public static PatchPoint Lerp( in PatchPoint a, in PatchPoint b, float t ) => new()
		{
			Position = a.Position + (b.Position - a.Position) * t,
			Normal = a.Normal + (b.Normal - a.Normal) * t,
			Tangent = a.Tangent + (b.Tangent - a.Tangent) * t,
			UV = a.UV + (b.UV - a.UV) * t,
			Lightmap = a.Lightmap + (b.Lightmap - a.Lightmap) * t,
			Tint = a.Tint + (b.Tint - a.Tint) * t,
			Blend = a.Blend + (b.Blend - a.Blend) * t,
			Secondary = a.Secondary + (b.Secondary - a.Secondary) * t
		};
	}

	void EvaluateSubdivision( FaceHandle face, SubdivisionGrid grid, Span<MeshVertex> vertices )
	{
		EvaluateCage( face, grid, vertices );
		ApplyDetail( face, grid, vertices );
	}

	void EvaluateCage( FaceHandle face, SubdivisionGrid grid, Span<MeshVertex> vertices )
	{
		int count = grid.Sides;
		Span<PatchPoint> corners = count <= 32 ? stackalloc PatchPoint[count] : new PatchPoint[count];
		var edge = face.Edge;
		for ( int i = 0; i < count; edge = grid.Next( edge, i++ ) )
			corners[i] = new( GetCorner( edge ) );

		EvaluateSubdivision( grid, corners, vertices );
	}

	internal int GetSubdivisionSampleCount( FaceHandle face )
	{
		int level = GetSubdivisionLevel( face );
		return level == 0 ? 0 : GridFor( face, level ).VertexCount;
	}

	internal void EvaluateSubdivisionPositions( FaceHandle face, Span<Vector3> result, bool includeDetail )
	{
		var grid = GridFor( face, GetSubdivisionLevel( face ) );
		Span<PatchPoint> corners = grid.Sides <= 32 ? stackalloc PatchPoint[grid.Sides] : new PatchPoint[grid.Sides];
		var edge = face.Edge;
		for ( int i = 0; i < corners.Length; edge = grid.Next( edge, i++ ) )
			corners[i] = new() { Position = Positions[edge.Vertex] };

		using var vertices = new PooledSpan<MeshVertex>( grid.VertexCount );
		EvaluateSubdivision( grid, corners, vertices.Span );
		if ( includeDetail ) ApplyDetail( face, grid, vertices.Span );
		for ( int i = 0; i < grid.VertexCount; i++ )
			result[i] = vertices.Span[i].Position;
	}

	static void EvaluateSubdivision( SubdivisionGrid grid, ReadOnlySpan<PatchPoint> corners, Span<MeshVertex> vertices )
	{
		int count = corners.Length;
		PatchPoint center = default;
		for ( int i = 0; i < count; i++ )
			center = PatchPoint.Lerp( center, corners[i], 1f / (i + 1) );

		var left = PatchPoint.Lerp( corners[^1], corners[0], 0.5f );
		float step = 1f / grid.Steps;
		int index = 0;
		for ( int i = 0; i < count; i++ )
		{
			var right = PatchPoint.Lerp( corners[i], corners[(i + 1) % count], 0.5f );
			for ( int y = 0; y < grid.Steps; y++ )
			{
				var a = PatchPoint.Lerp( corners[i], left, y * step );
				var b = PatchPoint.Lerp( right, center, y * step );
				for ( int x = 0; x <= grid.Steps; x++ )
					vertices[index++] = PatchPoint.Lerp( a, b, x * step ).Vertex();
			}
			left = right;
		}

		vertices[index] = center.Vertex();
	}
}
