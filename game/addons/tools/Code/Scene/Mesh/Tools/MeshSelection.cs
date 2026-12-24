using HalfEdgeMesh;

namespace Editor.MeshEditor;

internal static class MeshSelection
{
	public static void Grow<T>( T[] elements, Func<T, IEnumerable<T>> neighbors ) where T : struct, IMeshElement
	{
		if ( elements.Length == 0 ) return;

		var expanded = new HashSet<T>( elements );
		foreach ( var element in elements )
		{
			if ( element.IsValid )
				expanded.UnionWith( neighbors( element ) );
		}

		expanded.RemoveWhere( static element => !element.IsValid );
		Replace( "Grow Selection", expanded );
	}

	public static void Shrink<T>( T[] elements, Func<T, IEnumerable<T>> neighbors ) where T : struct, IMeshElement
	{
		if ( elements.Length == 0 ) return;

		var selected = new HashSet<T>( elements );
		var interior = new List<T>( elements.Length );
		foreach ( var element in elements )
		{
			if ( element.IsValid && selected.IsSupersetOf( neighbors( element ) ) )
				interior.Add( element );
		}

		Replace( "Shrink Selection", interior );
	}

	static void Replace<T>( string title, IReadOnlyCollection<T> elements ) where T : struct, IMeshElement
	{
		using var scope = SceneEditorSession.Scope();
		var session = SceneEditorSession.Active;
		if ( session.Selection.Count == elements.Count && session.Selection.OfType<T>().SequenceEqual( elements ) )
			return;

		using var undo = session.UndoScope( title ).Push();

		session.Selection.Clear();
		foreach ( var element in elements )
			session.Selection.Add( element );
	}

	public static IEnumerable<MeshFace> Neighbors( MeshFace face )
	{
		var first = face.Handle.Edge;
		var edge = first;
		do
		{
			// A missing neighbor on an open edge makes this a boundary face.
			var adjacent = edge.OppositeEdge.Face;
			yield return adjacent.IsValid ? new MeshFace( face.Component, adjacent ) : default;
			edge = edge.NextEdge;
		}
		while ( edge != first );
	}

	public static IEnumerable<MeshVertex> Neighbors( MeshVertex vertex )
	{
		foreach ( var edge in OutgoingEdges( vertex.Handle ) )
			yield return new MeshVertex( vertex.Component, edge.Vertex );
	}

	public static IEnumerable<MeshEdge> Neighbors( MeshEdge edge )
	{
		edge.Component.Mesh.GetEdgeVertices( edge.Handle, out var a, out var b );
		foreach ( var adjacent in OutgoingEdges( a ) )
			yield return new MeshEdge( edge.Component, adjacent );
		foreach ( var adjacent in OutgoingEdges( b ) )
			yield return new MeshEdge( edge.Component, adjacent );
	}

	static IEnumerable<HalfEdgeHandle> OutgoingEdges( VertexHandle vertex )
	{
		var first = vertex.Edge;
		if ( !first.IsValid ) yield break;

		var edge = first;
		do
		{
			yield return edge;
			edge = edge.OppositeEdge.NextEdge;
		}
		while ( edge != first );
	}
}
