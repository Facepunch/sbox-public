using System.Runtime.InteropServices;

namespace Sandbox.ConvexHulls;

/// <summary>
/// Makes a mesh simpler by joining the ends of edges, those that move its surface the least first. It can do another after
/// that, and then uses the same memory.
/// </summary>
sealed class MeshSimplifier
{
	/// <summary>When to stop. It goes on while any of these are exceeded.</summary>
	/// <param name="Error">How much an edge may add up to, as area times squared distance.</param>
	/// <param name="Vertices">How many there may be.</param>
	/// <param name="Triangles">How many there may be.</param>
	public readonly record struct Limits( float Error, int Vertices = int.MaxValue, int Triangles = int.MaxValue );

	const int FewestVertices = 4;
	const int FewestTriangles = 4;

	/// <summary>Moving an open edge costs this much more than moving a surface.</summary>
	const float OpenEdgePenalty = 2;

	sealed class Edge
	{
		public int A, B;
		public int Triangles;
		public bool Collapsed;
		public bool KeepB;
		public Vector3 Best;
		public float Error;
		public float Fraction;
	}

	readonly List<Vector3> positions = [];
	readonly List<Quadric> errors = [];

	/// <summary>Each vertex's triangles, by their other two vertices.</summary>
	readonly List<List<(int, int)>> triangles = [];
	readonly Pool<List<(int, int)>> trianglePool = new();
	readonly Pool<Edge> edgePool = new();
	readonly List<Edge> edges = [];
	readonly Dictionary<(int, int), Edge> edgeOf = [];

	/// <summary>An edge whose error changes is added again, and the older entry is skipped.</summary>
	readonly Heap<(float Error, Edge Edge)> queue = new( ( a, b ) => a.Error > b.Error );
	readonly List<int> ring = [];
	readonly List<int> otherRing = [];

	readonly List<Vector3> resultVertices = [];
	readonly List<int> resultIndices = [];
	readonly Dictionary<int, int> resultPlaces = [];

	int triangleCount;
	int vertexCount;

	/// <summary>What's left: only the vertices its triangles use. Both are empty when that's nothing solid.</summary>
	public ReadOnlySpan<Vector3> Vertices => CollectionsMarshal.AsSpan( resultVertices );

	/// <inheritdoc cref="Vertices"/>
	public ReadOnlySpan<int> Indices => CollectionsMarshal.AsSpan( resultIndices );

	/// <summary>Simplifies a mesh into new arrays, which are both empty when nothing solid is left.</summary>
	public static (Vector3[] Vertices, int[] Indices) Simplify( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, Limits limits )
	{
		var mesh = new MeshSimplifier();
		mesh.Run( vertices, indices, limits );
		return ([.. mesh.Vertices], [.. mesh.Indices]);
	}

	/// <summary>Simplifies a mesh into <see cref="Vertices"/> and <see cref="Indices"/>.</summary>
	public void Run( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, Limits limits )
	{
		Load( vertices, indices );
		resultVertices.Clear();
		resultIndices.Clear();
		if ( Collapse( limits ) ) Finish();
	}

	void Load( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices )
	{
		queue.Clear();
		edges.Clear();
		edgeOf.Clear();
		edgePool.Reset();
		trianglePool.Reset();
		triangles.Clear();
		errors.Clear();
		positions.Clear();
		positions.AddRange( vertices );
		triangleCount = vertexCount = 0;
		for ( var i = 0; i < positions.Count; i++ )
		{
			var around = trianglePool.Take();
			around.Clear();
			triangles.Add( around );
			errors.Add( default );
		}

		for ( var i = 0; i + 2 < indices.Length; i += 3 )
		{
			var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
			if ( a == b || b == c || c == a ) continue;
			Connect( a, b, c );
			Connect( b, c, a );
			Connect( c, a, b );
			triangleCount++;
		}
		foreach ( var around in triangles ) vertexCount += around.Count > 0 ? 1 : 0;

		for ( var i = 0; i < positions.Count; i++ )
		{
			foreach ( var (b, c) in triangles[i] ) errors[i] += edgeOf[Key( i, b )].Triangles < 2 ? OpenEdgeError( i, b, c ) : SurfaceError( i, b, c );
		}
		foreach ( var edge in edges ) UpdateError( edge );
	}

	void Connect( int a, int b, int c )
	{
		if ( !edgeOf.TryGetValue( Key( a, b ), out var edge ) )
		{
			var (low, high) = Key( a, b );
			edge = edgePool.Take();
			(edge.A, edge.B) = (low, high);
			(edge.Triangles, edge.Collapsed) = (0, false);
			edgeOf[(low, high)] = edge;
			edges.Add( edge );
		}
		edge.Triangles++;
		triangles[a].Add( (b, c) );
	}

	static (int, int) Key( int a, int b ) => a < b ? (a, b) : (b, a);

	Quadric SurfaceError( int a, int b, int c )
	{
		var normal = Geometry.Cross( positions[c] - positions[a], positions[b] - positions[a] );
		var length = Geometry.Length( normal );
		if ( length > 0 ) normal = Geometry.Divide( normal, length );
		return Quadric.FromPlane( new( normal, Geometry.Dot( normal, positions[a] ) ), length * 0.5f );
	}

	/// <summary>The distance from a plane through the edge that stands on its triangle.</summary>
	Quadric OpenEdgeError( int a, int b, int c )
	{
		var along = positions[b] - positions[a];
		var normal = Geometry.Cross( along, Geometry.Cross( positions[c] - positions[a], along ) );
		var length = Geometry.Length( normal );
		if ( length > 0 ) normal = Geometry.Divide( normal, length );
		return Quadric.FromPlane( new( normal, Geometry.Dot( normal, positions[a] ) ), length * 0.5f * OpenEdgePenalty );
	}

	void UpdateError( Edge edge )
	{
		var error = errors[edge.A] + errors[edge.B];
		var (a, b) = (positions[edge.A], positions[edge.B]);
		var (errorA, errorB) = (error.At( a ), error.At( b ));
		edge.KeepB = errorB < errorA;
		(edge.Error, edge.Best, edge.Fraction) = edge.KeepB ? (errorB, b, 1f) : (errorA, a, 0f);

		var minimum = error.Minimum;
		var least = error.At( minimum );
		if ( least < edge.Error )
		{
			var along = b - a;
			var length = Geometry.Length( along );
			if ( Geometry.Length( minimum - a ) < length || Geometry.Length( minimum - b ) < length )
			{
				edge.Best = minimum;
				edge.Error = least;
				edge.Fraction = Math.Clamp( Geometry.Dot( minimum - a, Geometry.Divide( along, length ) ) / length, 0, 1 );
			}
		}

		edge.Error = MathF.Max( 0, edge.Error );
		queue.Add( (edge.Error, edge) );
	}

	bool Collapse( Limits limits )
	{
		while ( NextEdge() is { } edge )
		{
			var wanted = edge.Error < limits.Error || vertexCount > limits.Vertices || triangleCount > limits.Triangles;
			if ( !wanted || vertexCount <= FewestVertices || triangleCount <= FewestTriangles ) break;

			Collapse( edge );
			vertexCount--;
			if ( vertexCount <= FewestVertices ) return false;
		}
		return true;
	}

	Edge NextEdge()
	{
		while ( queue.Count > 0 )
		{
			var (error, edge) = queue.TakeFirst();
			if ( !edge.Collapsed && edge.Error == error && CanCollapse( edge ) ) return edge;
		}
		return null;
	}

	bool CanCollapse( Edge edge )
	{
		// Sharing more neighbours than the two across it would leave a fin
		FindRing( edge.A, ring );
		FindRing( edge.B, otherRing );
		var shared = 0;
		foreach ( var vertex in otherRing ) shared += ring.Contains( vertex ) ? 1 : 0;
		return shared <= 2 && !Flips( edge.A, edge.B, edge.Best ) && !Flips( edge.B, edge.A, edge.Best );
	}

	/// <summary>Whether moving a vertex turns one of its triangles over, other than those at the edge.</summary>
	bool Flips( int vertex, int other, Vector3 to )
	{
		var from = positions[vertex];
		foreach ( var (b, c) in CollectionsMarshal.AsSpan( triangles[vertex] ) )
		{
			if ( b == other || c == other ) continue;
			var before = Geometry.Cross( positions[c] - from, positions[b] - from );
			var after = Geometry.Cross( positions[c] - to, positions[b] - to );
			if ( Geometry.Dot( before, after ) < 0 ) return true;
		}
		return false;
	}

	void FindRing( int vertex, List<int> into )
	{
		into.Clear();
		foreach ( var (b, c) in CollectionsMarshal.AsSpan( triangles[vertex] ) )
		{
			if ( !into.Contains( b ) ) into.Add( b );
			if ( !into.Contains( c ) ) into.Add( c );
		}
	}

	void Collapse( Edge edge )
	{
		edge.Collapsed = true;
		var (keep, remove) = edge.KeepB ? (edge.B, edge.A) : (edge.A, edge.B);
		var merged = positions[edge.A] + (positions[edge.B] - positions[edge.A]) * edge.Fraction;
		errors[keep] += errors[remove];

		var gone = 0;
		FindRing( remove, ring );
		foreach ( var vertex in ring )
		{
			var around = triangles[vertex];
			for ( var i = around.Count - 1; i >= 0; i-- )
			{
				var (b, c) = around[i];
				if ( b != remove && c != remove ) continue;
				around[i] = (b, c) = (b == remove ? keep : b, c == remove ? keep : c);
				if ( b != c && b != vertex && c != vertex ) continue;
				gone++;
				around[i] = around[^1];
				around.RemoveAt( around.Count - 1 );
			}
		}

		// The kept vertex only moves once its new edges' errors are worked out, so they're for where it was
		foreach ( var vertex in ring ) Reattach( remove, vertex, keep );

		foreach ( var (b, c) in triangles[remove] )
		{
			if ( b == keep || c == keep ) gone++;
			else triangles[keep].Add( (b, c) );
		}
		triangles[remove].Clear();
		triangleCount -= gone / 3;

		positions[keep] = merged;
	}

	/// <summary>An edge of a vertex that's gone belongs to the one that stays, unless that already has it.</summary>
	void Reattach( int from, int vertex, int to )
	{
		if ( !edgeOf.Remove( Key( from, vertex ), out var edge ) ) return;
		if ( edge.A == from ) edge.A = to;
		if ( edge.B == from ) edge.B = to;
		if ( edge.A == edge.B )
		{
			edge.Collapsed = true;
			return;
		}
		UpdateError( edge );
		edge.Collapsed |= !edgeOf.TryAdd( Key( to, vertex ), edge );
	}

	void Finish()
	{
		resultPlaces.Clear();
		for ( var i = 0; i < triangles.Count; i++ )
		{
			foreach ( var (b, c) in triangles[i] )
			{
				// Each is listed at all three of its vertices
				if ( b < i || c < i ) continue;
				foreach ( var vertex in (ReadOnlySpan<int>)[i, b, c] )
				{
					if ( resultPlaces.TryAdd( vertex, resultVertices.Count ) ) resultVertices.Add( positions[vertex] );
					resultIndices.Add( resultPlaces[vertex] );
				}
			}
		}
	}
}
