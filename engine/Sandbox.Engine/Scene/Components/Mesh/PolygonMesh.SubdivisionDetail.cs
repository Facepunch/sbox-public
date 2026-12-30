using HalfEdgeMesh;
using System.Runtime.InteropServices;

namespace Sandbox;

partial class PolygonMesh
{
	// Untouched grids cost one byte per face. Allocate individual channels on the first brush stroke.
	sealed class SubdivisionDetail( int count )
	{
		public byte[] Segments;
		public Vector3[] Offsets;
		public Color32[] Colors;
		public Color32[] Blends;
		public int Count => count;

		public SubdivisionDetail Resample( SubdivisionGrid from, SubdivisionGrid to )
		{
			var result = new SubdivisionDetail( to.VertexCount )
			{
				Segments = Segments,
				Offsets = Offsets is null ? null : new Vector3[to.VertexCount],
				Colors = Colors is null ? null : new Color32[to.VertexCount],
				Blends = Blends is null ? null : new Color32[to.VertexCount]
			};

			float scale = (float)from.Steps / to.Steps;
			for ( int i = 0; i < to.VertexCount; i++ )
			{
				int patch = i / (to.Steps * (to.Steps + 1));
				float x = i % (to.Steps + 1) * scale;
				float y = i / (to.Steps + 1) % to.Steps * scale;
				if ( i == to.VertexCount - 1 ) (patch, x, y) = (0, from.Steps, from.Steps);
				Sample( from, patch, x, y, result, i );
			}
			return result;
		}

		public void Sample( SubdivisionGrid from, int patch, float x, float y, SubdivisionDetail result, int i )
		{
			int u = Math.Min( (int)x, from.Steps - 1 );
			int v = Math.Min( (int)y, from.Steps - 1 );
			var (a, b, c, d) = from.Quad( (patch * from.Steps + v) * from.Steps + u );
			float s = x - u, t = y - v;
			if ( Offsets is not null )
				result.Offsets[i] = Vector3.Lerp( Vector3.Lerp( Offsets[a], Offsets[b], s ), Vector3.Lerp( Offsets[d], Offsets[c], s ), t );
			if ( Colors is not null ) result.Colors[i] = Interpolate( Colors );
			if ( Blends is not null ) result.Blends[i] = Interpolate( Blends );

			Color32 Interpolate( Color32[] data )
			{
				var top = Vector4.Lerp( PatchPoint.Unpack( data[a] ), PatchPoint.Unpack( data[b] ), s );
				var bottom = Vector4.Lerp( PatchPoint.Unpack( data[d] ), PatchPoint.Unpack( data[c] ), s );
				return PatchPoint.Pack( Vector4.Lerp( top, bottom, t ) );
			}
		}
	}

	Dictionary<int, SubdivisionDetail> _detail;
	Dictionary<int, BBox> _subdivisionBounds;

	/// <summary>Faces with a subdivision surface in the current build.</summary>
	public IEnumerable<FaceHandle> SubdividedFaces
	{
		get
		{
			if ( _subdivisionBounds is null ) yield break;
			foreach ( var index in _subdivisionBounds.Keys )
				yield return FaceHandleFromIndex( index );
		}
	}

	void FlipSubdivision( FaceHandle face, int level )
	{
		// After reversal this edge ends at the original first control vertex.
		face.Edge = face.Edge.NextEdge;
		if ( _detail?.GetValueOrDefault( face.Index ) is not { } data ) return;
		var grid = GridFor( face, level );
		if ( data.Count != grid.VertexCount ) return;
		data.Segments.AsSpan().Reverse();

		// Reverse the patch order about corner zero and transpose each patch.
		// The top row belongs to the next patch and the shared center stays put.
		for ( int patch = 0; patch < grid.Sides; patch++ )
		{
			int opposite = (grid.Sides - patch) % grid.Sides;
			for ( int y = 0; y < grid.Steps; y++ )
			{
				for ( int x = 0; x <= grid.Steps; x++ )
				{
					int a = grid.Index( patch, x, y );
					int b = grid.Index( opposite, y, x );
					if ( a >= b ) continue;
					Swap( data.Offsets, a, b );
					Swap( data.Colors, a, b );
					Swap( data.Blends, a, b );
				}
			}
		}

		static void Swap<T>( T[] values, int a, int b )
		{
			if ( values is not null ) (values[a], values[b]) = (values[b], values[a]);
		}
	}

	SubdivisionDetail EditDetail( FaceHandle face, int count )
	{
		_detail ??= [];
		if ( !_detail.TryGetValue( face.Index, out var data ) || data.Count != count )
			_detail[face.Index] = data = new( count );
		return data;
	}

	/// <summary>Local positions of the last built surface. The span is valid until the next rebuild.</summary>
	public SubdivisionSurface GetSubdivisionSurface( FaceHandle face )
	{
		int level = GetSubdivisionLevel( face );
		if ( level == 0 || !TryGetFaceMesh( face, out var range ) ) return default;
		var grid = GridFor( face, level );
		if ( range.VertexCount != grid.VertexCount ) return default;
		return new( grid, CollectionsMarshal.AsSpan( _meshVertices ).Slice( range.VertexStart, range.VertexCount ) );
	}

	/// <summary>Skip entire grids outside a world-space brush. Positions remain in mesh space.</summary>
	public SubdivisionSurface GetSubdivisionSurface( FaceHandle face, Sphere brush )
	{
		if ( _subdivisionBounds is null || !_subdivisionBounds.TryGetValue( face.Index, out var bounds ) ) return default;
		var center = Transform.PointToLocal( brush.Center );
		var delta = (bounds.ClosestPoint( center ) - center) * Transform.Scale;
		return delta.LengthSquared > brush.Radius * brush.Radius ? default : GetSubdivisionSurface( face );
	}

	/// <summary>Find the grid sample corresponding to a control corner.</summary>
	public int GetSubdivisionCornerIndex( HalfEdgeHandle corner )
	{
		if ( !corner.IsValid ) return -1;
		var face = corner.Face;
		int level = GetSubdivisionLevel( face );
		if ( level == 0 ) return -1;
		var grid = GridFor( face, level );
		var edge = face.Edge;
		for ( int patch = 0; patch < grid.Sides; patch++ )
		{
			int segments = grid.Segments( patch );
			for ( int i = 0; i < segments; i++, edge = edge.NextEdge )
				if ( edge == corner ) return grid.Edge( patch, 2 * grid.Steps * i / segments );
		}
		return -1;
	}

	/// <summary>A read-only view of one built grid. Valid until the next rebuild.</summary>
	public readonly ref struct SubdivisionSurface
	{
		readonly SubdivisionGrid _grid;
		public ReadOnlySpan<Vector3> Positions { get; }

		internal SubdivisionSurface( SubdivisionGrid grid, ReadOnlySpan<Vector3> points )
		{
			_grid = grid;
			Positions = points;
		}

		// Walk the interior one-ring in winding order. Only the center has arbitrary valence.
		int GetRing( int index, Span<int> ring )
		{
			int s = _grid.Steps;
			if ( index == _grid.VertexCount - 1 )
			{
				for ( int p = 0; p < _grid.Sides; p++ ) ring[p] = _grid.Index( p, s, s - 1 );
				return _grid.Sides;
			}

			int x = index % (s + 1), y = index / (s + 1) % s;
			int patch = index / ((s + 1) * s);
			if ( x == 0 || y == 0 ) return 0;
			ring[0] = x == s ? _grid.Index( (patch + 1) % _grid.Sides, y, s - 1 ) : index + 1;
			ring[1] = _grid.Index( patch, x, y + 1 );
			ring[2] = index - 1;
			ring[3] = index - s - 1;
			return 4;
		}

		/// <summary>Average of the connected grid vertices for a smoothing brush. Boundary samples stay on the edge.</summary>
		public Vector3 SmoothTarget( int index )
		{
			var points = Positions;
			if ( (uint)index >= (uint)points.Length ) throw new ArgumentOutOfRangeException( nameof( index ) );
			int size = index == points.Length - 1 ? _grid.Sides : 4;
			Span<int> ring = size <= 64 ? stackalloc int[size] : new int[size];
			int count = GetRing( index, ring );
			if ( count == 0 ) return points[index];
			Vector3 sum = default;
			foreach ( int i in ring ) sum += points[i];
			return sum / count;
		}

		/// <summary>Maximum convex bend in degrees between consecutive surface triangles at a sample.</summary>
		public float Curvature( int index )
		{
			var points = Positions;
			if ( (uint)index >= (uint)points.Length ) throw new ArgumentOutOfRangeException( nameof( index ) );
			int size = index == points.Length - 1 ? _grid.Sides : 4;
			Span<int> ring = size <= 64 ? stackalloc int[size] : new int[size];
			if ( GetRing( index, ring ) == 0 ) return 0;

			var center = points[index];
			var last = points[ring[^1]] - center;
			var normal = (points[ring[^2]] - center).Cross( last ).Normal;
			float minDot = 1;
			foreach ( int i in ring )
			{
				var next = points[i] - center;
				var adjacent = last.Cross( next ).Normal;
				if ( normal.Dot( next ) < 0 && adjacent != Vector3.Zero )
					minDot = Math.Min( minDot, normal.Dot( adjacent ) );
				normal = adjacent;
				last = next;
			}
			return MathF.Acos( Math.Max( -1, minDot ) ).RadianToDegree();
		}
	}

	/// <summary>
	/// Batch sculpt edits. The preview follows the brush while picking stays on the
	/// surface at stroke start. Rebuild traces and collision once on release.
	/// </summary>
	public sealed class DisplacementStroke( PolygonMesh mesh ) : IDisposable
	{
		bool changed;

		/// <summary>Move a control vertex without re-triangulating the mesh until the stroke ends.</summary>
		public void SetVertexPosition( VertexHandle vertex, Vector3 position )
		{
			ObjectDisposedException.ThrowIf( mesh is null, this );
			if ( vertex.Mesh != mesh.Topology || !vertex.IsValid || mesh.Positions[vertex].Equals( position ) ) return;

			changed = true;
			mesh.Positions[vertex] = position;
			var first = vertex.Edge;
			if ( !first.IsValid ) return;
			var outgoing = first;
			do
			{
				var face = outgoing.Face;
				if ( face.IsValid && mesh._dirtyVertexFaces.GetValueOrDefault( face ) != VertexChange.Geometry )
				{
					if ( mesh.CornerNormals is not null ) mesh.ClearCornerNormals( outgoing );
					mesh._dirtyVertexFaces[face] = VertexChange.Geometry;
					// Smooth normals on neighboring faces also depend on this face's plane.
					if ( !mesh.FlatShading ) MarkNeighbors( face, gridsOnly: false );
				}
				outgoing = outgoing.OppositeEdge.NextEdge;
			} while ( outgoing != first );
		}

		public Span<Vector3> EditOffsets( FaceHandle face )
		{
			ObjectDisposedException.ThrowIf( mesh is null, this );
			if ( mesh.GetSubdivisionLevel( face ) == 0 ) return default;
			changed = true;

			MarkNeighbors( face, gridsOnly: true );
			return mesh.GetOrCreateOffsets( face );
		}

		void MarkNeighbors( FaceHandle face, bool gridsOnly )
		{
			// Neighboring patches share edge and corner samples, including the
			// diagonally opposite face in a regular quad grid.
			var start = face.Edge;
			var edge = start;
			do
			{
				var corner = edge;
				do
				{
					var neighbor = corner.Face;
					if ( neighbor.IsValid && (!gridsOnly || mesh.GetSubdivisionLevel( neighbor ) > 0)
						&& mesh._dirtyVertexFaces.GetValueOrDefault( neighbor ) != VertexChange.Geometry )
						mesh._dirtyVertexFaces[neighbor] = VertexChange.Surface;
					corner = corner.NextEdge.OppositeEdge;
				}
				while ( corner != edge );
				edge = edge.NextEdge;
			}
			while ( edge != start );
		}

		public void Dispose()
		{
			if ( changed && mesh is not null ) mesh._isDirty = true;
			mesh = null;
		}
	}

	/// <summary>Local offsets in surface vertex order. Finish the edit before rebuilding the mesh.</summary>
	public Span<Vector3> EditSubdivisionOffsets( FaceHandle face )
	{
		int level = GetSubdivisionLevel( face );
		if ( level == 0 ) return default;
		_isDirty = true;
		return GetOrCreateOffsets( face );
	}

	Span<Vector3> GetOrCreateOffsets( FaceHandle face )
	{
		int count = GridFor( face, GetSubdivisionLevel( face ) ).VertexCount;
		return EditDetail( face, count ).Offsets ??= new Vector3[count];
	}

	internal bool HasSubdivisionPositions( FaceHandle face, ReadOnlySpan<Vector3> positions ) =>
		!IsDirty && !_dirtyVertexFaces.ContainsKey( face ) && GetSubdivisionSurface( face ).Positions.SequenceEqual( positions );

	internal ReadOnlySpan<Vector3> GetSubdivisionOffsets( FaceHandle face ) => _detail?.GetValueOrDefault( face.Index )?.Offsets;

	internal void ClearSubdivisionOffsets( FaceHandle face )
	{
		if ( _detail?.GetValueOrDefault( face.Index ) is not { Offsets: not null } data ) return;
		data.Offsets = null;
		if ( data.Segments is null && data.Colors is null && data.Blends is null ) _detail.Remove( face.Index );
		_isDirty = true;
	}

	/// <summary>Painted samples, or an empty span while the surface inherits its corner paint.</summary>
	public ReadOnlySpan<Color32> GetSubdivisionPaint( FaceHandle face, bool blend )
	{
		int level = GetSubdivisionLevel( face );
		if ( level == 0 || _detail?.GetValueOrDefault( face.Index ) is not { } data ) return default;
		if ( data.Count != GridFor( face, level ).VertexCount ) return default;
		return blend ? data.Blends : data.Colors;
	}

	/// <summary>Edit the tint or material weights in surface vertex order, starting at the interpolated corner values.</summary>
	public Span<Color32> EditSubdivisionPaint( FaceHandle face, bool blend )
	{
		int level = GetSubdivisionLevel( face );
		if ( level == 0 ) return default;
		var grid = GridFor( face, level );
		var data = EditDetail( face, grid.VertexCount );
		ref var channel = ref (blend ? ref data.Blends : ref data.Colors);
		if ( channel is null )
		{
			using var points = new PooledSpan<MeshVertex>( grid.VertexCount );
			EvaluateSubdivision( face, grid, points.Span );
			channel = new Color32[grid.VertexCount];
			for ( int i = 0; i < channel.Length; i++ )
				channel[i] = blend ? points.Span[i].Blend : points.Span[i].Color;
		}

		if ( !_isDirty ) _dirtyVertexFaces.TryAdd( face, VertexChange.Samples );
		return channel;
	}

	// A seam only needs a reference to the original neighbor's offsets. Capture this
	// before baking, since splitting a shared edge changes the neighbor's corner order.
	readonly record struct Seam( int Segments, Vector3 Start, Vector3 End, SubdivisionGrid Grid = default, int Patch = 0, Vector3[] Offsets = null, HalfEdgeHandle Chain = default, Vector3 Corner = default );

	// All patches incident to a cut vertex must agree, including diagonally opposite
	// ones. A regular polygon at the vertex anchors the fan to the cage.
	Vector3 CornerOffset( HalfEdgeHandle start )
	{
		Vector3 sum = default;
		int count = 0;
		var corner = start;
		do
		{
			var face = corner.Face;
			if ( face.IsValid )
			{
				if ( GetSubdivisionLevel( face ) == 0 ) return default;
				if ( _detail.GetValueOrDefault( face.Index )?.Offsets is { } offsets )
				{
					int index = GetSubdivisionCornerIndex( corner );
					if ( (uint)index < offsets.Length )
					{
						sum += offsets[index];
						count++;
					}
				}
			}
			corner = corner.NextEdge.OppositeEdge;
		}
		while ( corner != start );
		return count > 0 ? sum / count : default;
	}

	Seam GetSeam( HalfEdgeHandle start, int side, SubdivisionGrid grid, bool displaced )
	{
		var edge = start.NextEdge;
		int segments = grid.Segments( side );
		if ( segments > 1 ) return new( segments, Positions[start.Vertex], default, Chain: edge );

		var opposite = edge.OppositeEdge;
		var neighbor = opposite.Face;
		if ( !neighbor.IsValid ) return new( 0, default, default, Corner: CornerOffset( start ) );
		int level = GetSubdivisionLevel( neighbor );
		if ( level == 0 ) return displaced ? new( 1, Positions[opposite.Vertex], Positions[edge.Vertex] ) : default;

		var offsets = _detail.GetValueOrDefault( neighbor.Index )?.Offsets;
		if ( !displaced && offsets is null ) return new( 0, default, default, Corner: CornerOffset( start ) );

		var other = GridFor( neighbor, level );
		int patch = 0;
		if ( offsets?.Length == other.VertexCount )
		{
			patch = FindControlSide( neighbor, other, opposite );
		}
		else offsets = null;
		return new( 2 * Math.Min( grid.Steps, other.Steps ), Positions[opposite.Vertex], Positions[edge.Vertex], other, patch, offsets, Corner: CornerOffset( start ) );
	}

	void ApplyDetail( FaceHandle face, SubdivisionGrid grid, Span<MeshVertex> points, Seam[] seams = null )
	{
		if ( seams is null && _detail is not { Count: > 0 } ) return;
		var data = _detail.GetValueOrDefault( face.Index );
		if ( data?.Count != grid.VertexCount ) data = null;
		var own = data?.Offsets;
		if ( data is not null )
		{
			for ( int i = 0; i < points.Length; i++ )
			{
				if ( own is not null && i % (grid.Steps * (grid.Steps + 1)) != 0 ) points[i].Position += own[i];
				if ( data.Colors is not null ) points[i].Color = data.Colors[i];
				if ( data.Blends is not null ) points[i].Blend = data.Blends[i];
			}
		}

		if ( own is not null ) points[^1].Position += own[^1];
		bool displaced = own is not null;
		var edge = face.Edge;
		for ( int p = 0; p < grid.Sides; p++ )
		{
			var seam = seams is null ? GetSeam( edge, p, grid, own is not null ) : seams[p];
			edge = grid.Next( edge, p );
			points[grid.Index( p, 0, 0 )].Position += seam.Corner;
			displaced |= seam.Corner != default;
			if ( seam.Segments == 0 ) continue;
			Stitch( grid, p, points, own, seam );
			displaced = true;
		}

		// Baked topology generates its own normals.
		if ( !displaced || seams is not null ) return;
		foreach ( ref var point in points ) point.Normal = default;
		for ( int i = 0; i < grid.QuadCount; i++ )
		{
			var (a, b, c, d) = grid.Quad( i );
			var normal = (points[c].Position - points[a].Position).Cross( points[d].Position - points[b].Position );
			points[a].Normal += normal;
			points[b].Normal += normal;
			points[c].Normal += normal;
			points[d].Normal += normal;
		}
		foreach ( ref var point in points )
		{
			point.Normal = point.Normal.Normal;
			var u = (Vector3)point.Tangent;
			point.Tangent = new Vector4( (u - point.Normal * point.Normal.Dot( u )).Normal, point.Tangent.w );
		}
	}

	// Both faces evaluate the same piecewise linear edge at the coarser resolution.
	void Stitch( SubdivisionGrid grid, int patch, Span<MeshVertex> points, Vector3[] own, Seam seam )
	{
		int steps = 2 * grid.Steps;
		if ( seam.Chain.IsValid )
		{
			var edge = seam.Chain;
			var start = seam.Start;
			for ( int j = 0; j < seam.Segments; j++, edge = edge.NextEdge )
			{
				var end = Positions[edge.Vertex];
				for ( int i = j * steps / seam.Segments + 1; i <= (j + 1) * steps / seam.Segments && i < steps; i++ )
					points[grid.Edge( patch, i )].Position = Vector3.Lerp( start, end, (float)i * seam.Segments / steps - j );
				start = end;
			}
			return;
		}
		int stride = steps / seam.Segments;
		var a = seam.Start;
		var b = seam.End;
		Vector3 previous = a;
		for ( int segment = 1; segment <= seam.Segments; segment++ )
		{
			int index = segment * stride;
			var end = b;
			if ( segment < seam.Segments )
			{
				var delta = own?[grid.Edge( patch, index )] ?? default;
				if ( seam.Offsets is not null )
				{
					int across = 2 * seam.Grid.Steps * (seam.Segments - segment) / seam.Segments;
					var offset = seam.Offsets[seam.Grid.Edge( seam.Patch, across )];
					delta = own is null ? offset : (delta + offset) * 0.5f;
				}
				end = Vector3.Lerp( a, b, (float)segment / seam.Segments ) + delta;
			}
			for ( int j = 1; j <= stride && index - stride + j < steps; j++ )
				points[grid.Edge( patch, index - stride + j )].Position = Vector3.Lerp( previous, end, (float)j / stride );
			previous = end;
		}
	}
}
