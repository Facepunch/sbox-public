using System.Runtime.InteropServices;

namespace Sandbox.ConvexHulls;

/// <summary>
/// Simplifies a hull as a mesh by how far that moves its surface, and then merges faces that face nearly the same way, or
/// as many as it takes to stay within the limits.
/// </summary>
sealed class HullQuadricSimplifier
{
	/// <summary>Triangles that make about as many half edges as the engine can have.</summary>
	const int MaxTriangles = 85;

	const float Weld = 1e-6f;

	readonly MeshSimplifier mesh = new();
	readonly FaceClusters clusters = new();
	readonly QuickHull simple = new();
	readonly QuickHull result = new();
	readonly QuickHull dual = new();
	readonly List<Vector3> vertices = [];
	readonly List<int> triangles = [];

	/// <summary>Null if nothing's left of it.</summary>
	public QuickHull Simplify( QuickHull source, HullOptions options )
	{
		vertices.Clear();
		foreach ( var vertex in source.Vertices ) vertices.Add( vertex.Position );
		triangles.Clear();
		foreach ( var face in source.Faces )
		{
			var first = face.First;
			for ( var edge = first.Next; edge.Next != first; edge = edge.Next )
			{
				triangles.Add( first.Origin.Index );
				triangles.Add( edge.Origin.Index );
				triangles.Add( edge.Next.Origin.Index );
			}
		}

		var limits = new MeshSimplifier.Limits( options.Precision * options.Precision, options.VertexLimit, MaxTriangles );
		mesh.Run( CollectionsMarshal.AsSpan( vertices ), CollectionsMarshal.AsSpan( triangles ), limits );
		return simple.Build( mesh.Vertices, Weld ) ? MergeFaces( options ) : null;
	}

	QuickHull MergeFaces( HullOptions options )
	{
		clusters.Merge( simple, MathF.Tan( options.FaceMergeAngle.DegreeToRadian() ) );
		for ( var limit = options.FaceLimit; ; )
		{
			// Every plane is relative to the middle, so that's a point inside of them
			if ( !result.BuildFromPlanes( clusters.PlanesFor( limit ), Weld, Vector3.Zero, dual ) ) return null;
			if ( limit <= 4 || result.Faces.Count <= 4 || !result.Exceeds( options.FaceLimit, options.HalfEdgeLimit, options.VertexLimit ) )
			{
				result.Move( clusters.Center );
				return result;
			}

			limit -= 1 + limit / 16;
			if ( limit > result.Faces.Count ) limit = result.Faces.Count - 1;
		}
	}
}
