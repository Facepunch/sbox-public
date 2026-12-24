using HalfEdgeMesh;

namespace Editor.MeshEditor;

partial class EdgeTool
{
	readonly record struct SlideVertex( MeshVertex Vertex, Vector3 Start, Vector3 Left, Vector3 Right );
	readonly List<SlideVertex> _slide = [];

	void BeginSlide( MeshEdge[] edges )
	{
		if ( edges.Length == 0 || edges.Any( e => !e.IsValid ) ) return;

		var selected = edges.ToHashSet();
		var visited = new HashSet<MeshVertex>();

		// Follow each chain in both directions. Selection order and the stored
		// half-edge orientation can change from one edge to the next.
		foreach ( var edge in edges )
		{
			if ( !Walk( edge.Component, edge.Handle, false ) || !Walk( edge.Component, edge.Handle.OppositeEdge, true ) )
			{
				_slide.Clear();
				return;
			}
		}

		BeginVertexDrag( "Slide Edges" );

		bool Walk( MeshComponent component, HalfEdgeHandle incoming, bool reverse )
		{
			while ( incoming.IsValid )
			{
				var vertex = new MeshVertex( component, incoming.Vertex );
				if ( !visited.Add( vertex ) ) break;

				var back = incoming.OppositeEdge;
				var left = incoming.NextEdge;
				var right = left;
				var next = HalfEdgeHandle.Invalid;
				for ( var edge = left; edge != back; edge = edge.OppositeEdge.NextEdge )
				{
					right = edge;
					if ( !selected.Contains( new MeshEdge( component, edge ) ) ) continue;
					if ( next.IsValid ) return false;
					next = edge;
				}

				var start = vertex.PositionLocal;
				var a = incoming.Face.IsValid && left != next ? component.Mesh.GetVertexPosition( left.Vertex ) : start;
				var b = back.Face.IsValid && right != next ? component.Mesh.GetVertexPosition( right.Vertex ) : start;
				if ( reverse ) (a, b) = (b, a);
				_slide.Add( new SlideVertex( vertex, start, a, b ) );
				incoming = next;
			}

			return true;
		}
	}

	void UpdateSlide( float amount )
	{
		if ( _slide.Count == 0 ) return;

		foreach ( var (vertex, start, left, right) in _slide )
		{
			var target = amount < 0 ? left : right;
			vertex.Component.Mesh.SetVertexPosition( vertex.Handle, Vector3.Lerp( start, target, MathF.Abs( amount ) ) );
		}

		OnUpdateDrag();
		Tool.MoveMode?.OnBegin( this );
	}

	void EndSlide()
	{
		if ( _slide.Count == 0 ) return;
		_slide.Clear();
		OnEndDrag();
	}
}
