using HalfEdgeMesh;

namespace Sandbox;

partial class PolygonMesh
{
	// A slice can insert several vertices before making its first cut. Sample the original
	// surface once at the end, rather than repeatedly filtering the paint at every split.
	SubdivisionEdit _subdivisionEdit;

	SubdivisionEdit BeginSubdivisionEdit()
	{
		if ( _subdivisionLevels is null || _subdivisionEdit is not null ) return null;
		return _subdivisionEdit = new( this );
	}

	sealed class SubdivisionEdit( PolygonMesh mesh ) : IDisposable
	{
		readonly Dictionary<FaceHandle, List<SourceGrid>> sources = [];

		public void Capture( FaceHandle face )
		{
			int level = mesh.GetSubdivisionLevel( face );
			if ( level == 0 || sources.ContainsKey( face ) ) return;
			sources.Add( face, [new SourceGrid( mesh, face, level )] );
		}

		public void Capture( VertexHandle vertex )
		{
			if ( !vertex.IsValid ) return;
			mesh.GetFacesConnectedToVertex( vertex, out var faces );
			foreach ( var face in faces ) Capture( face );
		}

		public void Split( FaceHandle face, HalfEdgeHandle cut )
		{
			if ( sources.TryGetValue( face, out var source ) )
				sources[cut.Face == face ? cut.OppositeEdge.Face : cut.Face] = source;
		}

		public void Merge( FaceHandle a, FaceHandle b, FaceHandle merged )
		{
			sources.Remove( a, out var left );
			sources.Remove( b, out var right );
			if ( left is null && right is null ) return;
			mesh._detail?.Remove( a.Index );
			mesh._detail?.Remove( b.Index );
			sources[merged] = left is null ? right : right is null || left == right ? left : [.. left, .. right];
		}

		public void Dispose()
		{
			mesh._subdivisionEdit = null;
			foreach ( var (face, originals) in sources )
			{
				if ( face.IsValid && originals.Count == 1 && originals[0].Matches( mesh, face ) ) continue;
				mesh._detail?.Remove( face.Index );
				if ( !face.IsValid ) continue;
				int level = originals.Max( s => s.Level );
				var children = new List<FaceHandle>();
				mesh.SubdivisionLevels[face] = 0;
				mesh.SetSubdivisionLevel( face, level, children );
				if ( mesh.GetSubdivisionLevel( face ) == 0 ) continue;
				mesh.TransferSubdivision( face, level, originals );
				foreach ( var child in children ) mesh.TransferSubdivision( child, level, originals );
			}
		}
	}

	// The patch coordinates live on the undisplaced cage. Project onto that plane
	// so even a tall sculpt cannot move paint onto the wrong side of a cut.
	sealed class SourceGrid
	{
		public readonly int Level;
		public readonly SubdivisionDetail Data;
		readonly SubdivisionGrid grid;
		readonly Vector3[] corners;
		readonly Vector3 center, normal;

		public SourceGrid( PolygonMesh mesh, FaceHandle face, int level )
		{
			Level = level;
			grid = mesh.GridFor( face, level );
			Data = mesh._detail?.GetValueOrDefault( face.Index );
			corners = new Vector3[grid.Sides];
			var edge = face.Edge;
			for ( int p = 0; p < corners.Length; edge = grid.Next( edge, p++ ) )
			{
				corners[p] = mesh.Positions[edge.Vertex];
				center += corners[p];
			}
			if ( Data is null || Data.Count != grid.VertexCount )
			{
				Data = null;
				return;
			}

			center /= corners.Length;
			normal = PolygonTriangulation.PolygonNormal( corners );
		}

		// A neighboring edit can leave this face untouched. Keep its samples and any
		// extra boundary segments from an earlier partial bake exactly as they were.
		public bool Matches( PolygonMesh mesh, FaceHandle face )
		{
			if ( mesh.GetSubdivisionLevel( face ) != Level || mesh._detail?.GetValueOrDefault( face.Index ) != Data ) return false;
			var edge = face.Edge;
			for ( int p = 0; p < corners.Length; p++ )
			{
				if ( mesh.Positions[edge.Vertex] != corners[p] ) return false;
				edge = grid.Next( edge, p );
			}
			return edge == face.Edge;
		}

		public bool Sample( Vector3 point, SubdivisionDetail target, int index )
		{
			if ( Data is null ) return false;
			var previous = corners[^1];
			for ( int p = 0; p < corners.Length; p++ )
			{
				var origin = corners[p];
				var u = (corners[(p + 1) % corners.Length] - origin) * 0.5f;
				var v = (previous - origin) * 0.5f;
				previous = origin;
				var bend = center - origin - u - v;
				var delta = point - origin;
				if ( u.Cross( delta ).Dot( normal ) < -0.0001f || delta.Cross( v ).Dot( normal ) < -0.0001f ) continue;

				// Invert the bilinear patch. A rectangular patch converges in one step.
				float x = 0.5f, y = 0.5f;
				bool converged = false;
				for ( int iteration = 0; iteration < 8; iteration++ )
				{
					var dx = u + y * bend;
					var dy = v + x * bend;
					var error = delta - x * u - y * v - x * y * bend;
					float det = dx.Cross( dy ).Dot( normal );
					if ( MathF.Abs( det ) < 1e-10f ) break;
					float sx = error.Cross( dy ).Dot( normal ) / det;
					float sy = dx.Cross( error ).Dot( normal ) / det;
					x += sx;
					y += sy;
					if ( MathF.Abs( sx ) + MathF.Abs( sy ) < 1e-6f )
					{
						converged = true;
						break;
					}
				}
				if ( !converged || x is < -0.0001f or > 1.0001f || y is < -0.0001f or > 1.0001f ) continue;
				Data.Sample( grid, p, x.Clamp( 0, 1 ) * grid.Steps, y.Clamp( 0, 1 ) * grid.Steps, target, index );
				return true;
			}
			return false;
		}
	}

	void TransferSubdivision( FaceHandle face, int level, List<SourceGrid> originals )
	{
		if ( !originals.Any( s => s.Data is not null ) ) return;
		var grid = GridFor( face, level );
		var data = EditDetail( face, grid.VertexCount );
		if ( originals.Any( s => s.Data?.Offsets is not null ) ) data.Offsets = new Vector3[data.Count];
		if ( originals.Any( s => s.Data?.Colors is not null ) ) data.Colors = new Color32[data.Count];
		if ( originals.Any( s => s.Data?.Blends is not null ) ) data.Blends = new Color32[data.Count];

		using var buffer = new PooledSpan<MeshVertex>( grid.VertexCount );
		EvaluateCage( face, grid, buffer.Span );
		for ( int i = 0; i < data.Count; i++ )
		{
			ref var point = ref buffer.Span[i];
			if ( data.Colors is not null ) data.Colors[i] = point.Color;
			if ( data.Blends is not null ) data.Blends[i] = point.Blend;
			foreach ( var source in originals )
				if ( source.Sample( point.Position, data, i ) ) break;
		}
	}
}
