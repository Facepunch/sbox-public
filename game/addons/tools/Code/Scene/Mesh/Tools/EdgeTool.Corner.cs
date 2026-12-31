using HalfEdgeMesh;

namespace Editor.MeshEditor;

partial class EdgeTool
{
	static HalfEdgeHandle BoundarySide( MeshEdge edge ) =>
		edge.Handle.Face.IsValid ? edge.Handle : edge.Handle.OppositeEdge;

	static void SnapCorner( MeshEdge first, MeshEdge second )
	{
		var a = new Boundary( first );
		var b = new Boundary( second );

		// Match the nearest endpoints. Only opposite windings can be welded.
		var canWeld = a.Start.Position.DistanceSquared( b.End.Position ) <= a.Start.Position.DistanceSquared( b.Start.Position );
		var start = Meet( a.Start, canWeld ? b.End : b.Start );
		var end = Meet( a.End, canWeld ? b.Start : b.End );
		var (startB, endB) = canWeld ? (end, start) : (start, end);

		if ( !a.CanMoveTo( start, end ) || !b.CanMoveTo( startB, endB ) )
		{
			EditorWindow.StatusBar.ShowMessage( "Cannot form a corner without collapsing or inverting a face." );
			return;
		}

		var session = SceneEditorSession.Active;
		using ( session.UndoScope( "Snap Edges to Corner" )
			.WithComponentChanges( [first.Component, second.Component] )
			.Push() )
		{
			a.MoveTo( start, end );
			b.MoveTo( startB, endB );

			if ( first.Component != second.Component || !canWeld ) return;

			if ( first.Component.Mesh.MergeEdges( first.Handle, second.Handle, out var edge ) )
				session.Selection.Set( new MeshEdge( first.Component, edge ) );
			else
				EditorWindow.StatusBar.ShowMessage( "Snapped to corner. The edges could not be welded." );
		}
	}

	// Extend each neighboring edge as an infinite line. Skew lines meet halfway
	// between their closest points. Parallel lines have no unique intersection.
	static Vector3 Meet( Ray a, Ray b )
	{
		var normal = a.Forward.Cross( b.Forward );
		var det = normal.LengthSquared;
		if ( det < 0.0001f )
			return (a.Position + b.Position) * 0.5f;

		var offset = normal.Cross( b.Position - a.Position ) / det;
		return (a.Project( offset.Dot( b.Forward ) ) + b.Project( offset.Dot( a.Forward ) )) * 0.5f;
	}

	readonly struct Boundary
	{
		readonly MeshEdge edge;
		readonly VertexHandle[] vertices;
		readonly HalfEdgeHandle Side;
		public readonly Ray Start;
		public readonly Ray End;

		public Boundary( MeshEdge edge )
		{
			this.edge = edge;
			Side = BoundarySide( edge );
			vertices = edge.Component.Mesh.GetFaceVertices( Side.Face );
			var i = Array.IndexOf( vertices, Side.Vertex );
			var before = vertices[(i + vertices.Length - 2) % vertices.Length];
			var after = Side.NextEdge.Vertex;
			var start = World( Side.OppositeEdge.Vertex );
			var end = World( Side.Vertex );
			Start = new Ray( start, (start - World( before )).Normal );
			End = new Ray( end, (end - World( after )).Normal );

			Vector3 World( VertexHandle vertex ) => edge.Transform.PointToWorld( edge.Component.Mesh.GetVertexPosition( vertex ) );
		}

		public bool CanMoveTo( Vector3 start, Vector3 end )
		{
			if ( !start.IsFinite || !end.IsFinite || start.AlmostEqual( end ) ) return false;

			var axis = (End.Position - Start.Position).Normal;
			if ( (end - start).Dot( axis ) <= 0 ) return false;

			// Reject a cut that would pull the boundary past the entire face.
			var mesh = edge.Component.Mesh;
			var center = edge.Transform.PointToWorld( mesh.GetFaceCenter( Side.Face ) );
			var inward = Vector3.VectorPlaneProject( center - Start.Position, axis ).Normal;
			var target = (start + end) * 0.5f;

			foreach ( var vertex in vertices )
			{
				var point = edge.Transform.PointToWorld( mesh.GetVertexPosition( vertex ) );
				if ( (point - target).Dot( inward ) > 0 ) return true;
			}

			return false;
		}

		public void MoveTo( Vector3 start, Vector3 end )
		{
			edge.Component.Mesh.SetVertexPosition( Side.OppositeEdge.Vertex, edge.Transform.PointToLocal( start ) );
			edge.Component.Mesh.SetVertexPosition( Side.Vertex, edge.Transform.PointToLocal( end ) );
		}
	}
}
