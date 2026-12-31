using Sandbox.ConvexHulls;

namespace Sandbox.AssetCompiler.Physics;

/// <summary>A convex hull as the engine has it.</summary>
sealed class CollisionHull
{
	/// <summary>One side of an edge. The other side of an even one follows it.</summary>
	public readonly record struct HalfEdge( byte Next, byte Twin, byte Origin, byte Face );

	public Vector3[] Vertices { get; private init; }

	public HalfEdge[] Edges { get; private init; }

	/// <summary>Each face's first edge.</summary>
	public byte[] Faces { get; private init; }

	/// <summary>Each face's plane, pointing out.</summary>
	public (Vector3 Normal, float Offset)[] Planes { get; private init; }

	/// <summary>The mean of its vertices.</summary>
	public Vector3 Center { get; private init; }

	public Vector3 Min { get; private init; }

	public Vector3 Max { get; private init; }

	/// <summary>How far its farthest vertex is from <see cref="Center"/>.</summary>
	public float Radius { get; private init; }

	/// <summary>How far its nearest face is from <see cref="Center"/>.</summary>
	public float InnerRadius { get; private init; }

	public float Volume { get; private init; }

	public Vector3 MassCenter { get; private init; }

	/// <summary>The inertia tensor's rows about <see cref="MassCenter"/>, for a density of one.</summary>
	public (Vector3 X, Vector3 Y, Vector3 Z) Inertia { get; private init; }

	/// <summary>
	/// The hull of these points. Null when there's none, or it's more than the engine can have, and then the error says why.
	/// </summary>
	internal static CollisionHull Create( ReadOnlySpan<Vector3> points, HullOptions options, out string error )
	{
		var hull = new HullBuilder().Build( points, options, out error );
		if ( hull is null ) return null;
		if ( !hull.Exceeds( HullOptions.EngineLimit, HullOptions.EngineLimit, HullOptions.EngineLimit ) ) return From( hull );

		error = TooComplex( hull );
		return null;
	}

	internal static string TooComplex( QuickHull hull ) => $"Hull too complex for runtime ({hull.Vertices.Count} verts, {hull.HalfEdgeCount / 2} edges, {hull.Faces.Count} faces)";

	/// <summary>A hull that's within the engine's limits, as the engine has it.</summary>
	internal static CollisionHull From( QuickHull hull )
	{
		var edges = new List<QuickHull.Edge>( hull.HalfEdgeCount );
		foreach ( var face in hull.Faces )
		{
			foreach ( var edge in face.Edges ) edges.Add( edge );
		}
		var edgeIndices = new Dictionary<QuickHull.Edge, int>( edges.Count );
		for ( var i = 0; i < edges.Count; i++ ) edgeIndices[edges[i]] = i;
		for ( var i = 0; i < edges.Count; i += 2 )
		{
			var (after, twin) = (edges[i + 1], edges[i].Twin);
			var place = edgeIndices[twin];
			(edges[i + 1], edges[place]) = (twin, after);
			(edgeIndices[twin], edgeIndices[after]) = (i + 1, place);
		}

		var vertices = hull.Positions;
		var center = Geometry.Mean( vertices );
		var (min, max) = Geometry.Bounds( vertices );
		var halfEdges = edges.Select( x => new HalfEdge( (byte)edgeIndices[x.Next], (byte)edgeIndices[x.Twin], (byte)x.Origin.Index, (byte)x.Face.Index ) ).ToArray();
		var faces = hull.Faces.Select( x => (byte)edgeIndices[x.First] ).ToArray();
		var (volume, massCenter, inertia) = MassOf( vertices, halfEdges, faces, center );
		return new CollisionHull
		{
			Vertices = vertices,
			Edges = halfEdges,
			Faces = faces,
			Planes = [.. hull.Faces.Select( x => (x.Plane.Normal, x.Plane.Offset) )],
			Center = center,
			Min = min,
			Max = max,
			Radius = vertices.Max( x => Geometry.Length( x - center ) ),
			InnerRadius = hull.Faces.Min( x => -x.Plane.Distance( center ) ),
			Volume = volume,
			MassCenter = massCenter,
			Inertia = inertia,
		};
	}

	/// <summary>
	/// Adds up the tetrahedra between a point and every triangle of the surface (Kallay, "Computing the Moment of Inertia of
	/// a Solid Defined by a Triangle Mesh").
	/// </summary>
	static (float Volume, Vector3 Center, (Vector3, Vector3, Vector3) Inertia) MassOf( Vector3[] vertices, HalfEdge[] edges, byte[] faces, Vector3 about )
	{
		var volume = 0f;
		var (center, squares, products) = (Vector3.Zero, Vector3.Zero, Vector3.Zero);
		foreach ( var first in faces )
		{
			var a = vertices[edges[first].Origin] - about;
			var second = edges[first].Next;
			for ( var third = edges[second].Next; third != first; (second, third) = (third, edges[third].Next) )
			{
				var b = vertices[edges[second].Origin] - about;
				var c = vertices[edges[third].Origin] - about;
				var sum = a + b + c;
				var weight = Geometry.Determinant( a, b, c );
				volume += weight;
				center += weight * sum;
				squares += weight * (a * a + b * b + c * c + sum * sum);
				products += weight * (Shifted( a ) * a + Shifted( b ) * b + Shifted( c ) * c + Shifted( sum ) * sum);
			}
		}

		center /= 4 * volume;
		volume /= 6;
		squares = squares / 120 - volume * (center * center);
		products = products / 120 - volume * (Shifted( center ) * center);
		return (volume, about + center, (
			new Vector3( squares.y + squares.z, -products.x, -products.z ),
			new Vector3( -products.x, squares.x + squares.z, -products.y ),
			new Vector3( -products.z, -products.y, squares.x + squares.y )));

		// With itself this makes xy, yz and zx
		static Vector3 Shifted( Vector3 v ) => new( v.y, v.z, v.x );
	}
}
