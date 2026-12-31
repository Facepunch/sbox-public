using HalfEdgeMesh;

namespace Sandbox;

partial class PolygonMesh
{
	static int FindControlSide( FaceHandle face, SubdivisionGrid grid, HalfEdgeHandle end )
	{
		var edge = face.Edge;
		for ( int i = 0; i < grid.Sides; i++ )
		{
			edge = grid.Next( edge, i );
			if ( edge == end ) return i;
		}
		throw new InvalidOperationException( "Missing subdivision control corner." );
	}

	// The neighbor stays editable with exactly the same layout and sample arrays.
	void SplitControlSide( HalfEdgeHandle edge, int count )
	{
		var face = edge.Face;
		int level = GetSubdivisionLevel( face );
		if ( level == 0 ) return;
		var grid = GridFor( face, level );
		var data = EditDetail( face, grid.VertexCount );
		if ( data.Segments is null )
		{
			data.Segments = new byte[grid.Sides];
			Array.Fill( data.Segments, (byte)1 );
		}
		data.Segments[FindControlSide( face, grid, edge )] = (byte)count;
	}

	/// <summary>Turn the selected grids into editable quads. Unsubdivided faces are unchanged.</summary>
	public void BakeSubdivision( IEnumerable<FaceHandle> faces )
	{
		var pending = new List<(FaceHandle Face, SubdivisionGrid Grid, VertexHandle[] Boundary, PatchPoint[] Corners, Seam[] Seams)>();

		// Splitting an edge also changes the adjacent face's loop. Capture just the
		// control points up front, then reuse the temporary grid buffers one face at a time.
		foreach ( var face in faces.Distinct() )
		{
			if ( face.Mesh != Topology || !face.IsValid ) continue;
			int level = GetSubdivisionLevel( face );
			if ( level == 0 ) continue;

			var grid = GridFor( face, level );
			int count = grid.Sides;
			var boundary = new VertexHandle[count];
			var corners = new PatchPoint[count];
			var edge = face.Edge;
			for ( int i = 0; i < count; edge = grid.Next( edge, i++ ) )
			{
				boundary[i] = edge.Vertex;
				corners[i] = new( GetCorner( edge ) );
			}
			Seam[] seams = null;
			if ( _detail is { Count: > 0 } )
			{
				seams = new Seam[count];
				bool displaced = _detail.GetValueOrDefault( face.Index )?.Offsets?.Length == grid.VertexCount;
				for ( int i = 0; i < count; i++ )
				{
					seams[i] = GetSeam( edge, i, grid, displaced );
					edge = grid.Next( edge, i );
				}
			}
			pending.Add( (face, grid, boundary, corners, seams) );
		}

		int vertices = 0, edges = 0, quads = 0;
		foreach ( var item in pending )
		{
			var grid = item.Grid;
			vertices += grid.VertexCount - grid.Sides;
			edges += 4 * grid.QuadCount + 2 * grid.Sides * (grid.Steps - 1);
			quads += grid.QuadCount;
		}

		Topology.Reserve( vertices, edges, quads - pending.Count );

		// A finer neighbor can split the baked boundary into smaller segments afterwards.
		pending.Sort( ( a, b ) => a.Grid.Steps.CompareTo( b.Grid.Steps ) );
		foreach ( var (face, grid, boundary, corners, seams) in pending )
		{
			using var points = new PooledSpan<MeshVertex>( grid.VertexCount );
			EvaluateSubdivision( grid, corners, points.Span );
			if ( seams is not null ) ApplyDetail( face, grid, points.Span, seams );
			SetSubdivisionLevel( face, 0 );
			BakeGrid( face, grid, boundary, points.Span );
		}
	}

	void BakeGrid( FaceHandle face, SubdivisionGrid grid, VertexHandle[] boundary, ReadOnlySpan<MeshVertex> points )
	{
		using var vertexBuffer = new PooledSpan<VertexHandle>( grid.VertexCount, true );
		var vertices = vertexBuffer.Span;
		vertices.Clear();

		// Each cell owns its right and top edges, except where two patches meet.
		using var cells = new PooledSpan<int>( grid.QuadCount * 4 );
		var edges = cells.Span;
		int steps = grid.Steps;
		int patchSize = steps * steps;
		for ( int p = 0; p < grid.Sides; p++ )
		{
			int next = (p + 1) % grid.Sides;
			var start = FindFaceVertexConnectedToVertex( boundary[p], face );
			int segments = 1;
			for ( var e = start.NextEdge; e.Vertex != boundary[next]; e = e.NextEdge )
			{
				if ( ++segments > 1 << MaxSubdivisionLevel || e == start )
					throw new InvalidOperationException( "Invalid subdivision boundary." );
			}

			if ( segments == 1 ) SplitControlSide( start.NextEdge.OppositeEdge, 2 * steps );
			int stride = Math.Max( 1, steps * 2 / segments );
			int chain = Math.Max( 1, segments / (steps * 2) );
			var edge = start.NextEdge;
			for ( int i = 0; i < steps * 2; i++ )
			{
				int remaining = stride - i % stride;
				if ( remaining > 1 )
					SplitEdge( edge, 1f / remaining, out _ );

				if ( i < steps )
				{
					vertices[grid.Index( p, i, 0 )] = edge.OppositeEdge.Vertex;
					edges[(p * patchSize + i) * 4] = edge.Index;
				}
				else
				{
					int y = steps * 2 - 1 - i;
					vertices[grid.Index( next, 0, y + 1 )] = edge.OppositeEdge.Vertex;
					edges[(next * patchSize + y * steps) * 4 + 3] = edge.Index;
				}
				for ( int j = 0; j < chain; j++ ) edge = edge.NextEdge;
			}
		}

		for ( int i = 0; i < vertices.Length; i++ )
		{
			if ( !vertices[i].IsValid ) vertices[i] = Topology.AddVertex();
			Positions[vertices[i]] = points[i].Position;
		}

		for ( int i = 0; i < grid.QuadCount; i++ )
		{
			var (_, b, c, d) = grid.Quad( i );
			int x = i % steps;
			int y = i / steps % steps;
			int patch = i / patchSize;
			var right = Topology.AddInteriorEdge( vertices[b], vertices[c] );
			edges[4 * i + 1] = right.Index;
			if ( x + 1 < steps )
				edges[4 * (i + 1) + 3] = right.OppositeEdge.Index;
			else
			{
				int across = (patch + 1) % grid.Sides * patchSize + (steps - 1) * steps + y;
				edges[4 * across + 2] = right.OppositeEdge.Index;
			}
			if ( y + 1 == steps ) continue;

			var top = Topology.AddInteriorEdge( vertices[c], vertices[d] );
			edges[4 * i + 2] = top.Index;
			edges[4 * (i + steps)] = top.OppositeEdge.Index;
		}

		for ( int i = 0; i < grid.QuadCount; i++ )
		{
			var (a, b, c, d) = grid.Quad( i );
			var ab = HalfEdgeHandleFromIndex( edges[4 * i] );
			var bc = HalfEdgeHandleFromIndex( edges[4 * i + 1] );
			var cd = HalfEdgeHandleFromIndex( edges[4 * i + 2] );
			var da = HalfEdgeHandleFromIndex( edges[4 * i + 3] );
			var lastAB = LastEdge( ab, vertices[b] );
			var lastDA = LastEdge( da, vertices[a] );
			Topology.AttachQuad( face, i == 0, ab, lastAB, bc, cd, da, lastDA );
			SetCorner( lastAB, points[b], i / steps % steps > 0 );
			SetCorner( bc, points[c], true );
			SetCorner( cd, points[d], true );
			SetCorner( lastDA, points[a], i % steps > 0 );
		}

		// A previously baked, finer neighbor can contribute a chain along this cell.
		static HalfEdgeHandle LastEdge( HalfEdgeHandle edge, VertexHandle end )
		{
			for ( int i = 0; i < 1 << MaxSubdivisionLevel; i++, edge = edge.NextEdge )
				if ( edge.Vertex == end ) return edge;

			throw new InvalidOperationException( "Invalid subdivision boundary." );
		}

		void SetCorner( HalfEdgeHandle edge, in MeshVertex point, bool soft )
		{
			TextureCoord[edge] = point.Texcoord;
			Colors[edge] = point.Color;
			Blends[edge] = point.Blend;
			if ( SecondaryBlends is not null ) SecondaryBlends[edge] = point.SecondaryBlend;
			if ( soft ) EdgeFlags[edge] = (int)EdgeSmoothMode.Soft;
		}
	}
}
