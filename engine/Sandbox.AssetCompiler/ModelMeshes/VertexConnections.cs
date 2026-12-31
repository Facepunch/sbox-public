namespace Sandbox.AssetCompiler.ModelMeshes;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>Where a vertex is on a surface, which decides where it can go without tearing it.</summary>
enum VertexKind : byte
{
	/// <summary>Surrounded by triangles.</summary>
	Inside,
	/// <summary>At the edge of the surface.</summary>
	Border,
	/// <summary>One of two copies along a line where normals or texture coordinates change suddenly.</summary>
	Seam,
	/// <summary>One of any number of copies. They have to go to the same place.</summary>
	Complex,
	/// <summary>One of any number of copies at the edge of the surface.</summary>
	Fringe,
	/// <summary>It has to stay.</summary>
	Locked,
}

/// <summary>
/// How the vertices of a mesh are connected. Several in one place, with other normals or texture coordinates, are copies of
/// each other. The first of them stands for the place.
/// </summary>
sealed class VertexConnections
{
	public const int None = -1;

	/// <summary>The first vertex where each one is.</summary>
	public int[] Places { get; }

	/// <summary>The next vertex where each one is, back to the first after the last.</summary>
	public int[] NextCopies { get; }

	public VertexKind[] Kinds { get; }

	/// <summary>
	/// The vertex each one has an edge to that only has a triangle on one side, as far as the copies at its ends go. It's the
	/// vertex itself if there are several.
	/// </summary>
	public int[] Ahead { get; }

	/// <summary>The vertex that has such an edge to each one.</summary>
	public int[] Behind { get; }

	readonly int[] starts;
	readonly (int Next, int Previous)[] corners;

	/// <param name="triangles">Three vertices for each.</param>
	/// <param name="texCoords">Where these change suddenly, vertices only go along the line even with <paramref name="crossSeams"/>. Can be null.</param>
	/// <param name="crossSeams">Copies can go anywhere if they do together, not only along the line they're on.</param>
	/// <param name="lockBorders">Edges of the surface stay as they are.</param>
	public VertexConnections( Vector3[] positions, int[] triangles, Vector2[] texCoords, bool crossSeams, bool lockBorders )
	{
		var count = positions.Length;
		(starts, corners) = (new int[count + 1], new (int, int)[triangles.Length]);
		(Places, NextCopies, Kinds) = (new int[count], new int[count], new VertexKind[count]);
		(Ahead, Behind) = (new int[count], new int[count]);

		var first = new Dictionary<Vector3, int>( count );
		for ( var i = 0; i < count; i++ )
		{
			(Ahead[i], Behind[i], NextCopies[i]) = (None, None, i);
			if ( first.TryAdd( positions[i], i ) )
			{
				Places[i] = i;
				continue;
			}
			var place = Places[i] = first[positions[i]];
			(NextCopies[i], NextCopies[place]) = (NextCopies[place], i);
		}

		Fill( triangles, null );
		FindOpenEdges();
		for ( var i = 0; i < count; i++ )
		{
			if ( Places[i] != i )
			{
				Kinds[i] = Kinds[Places[i]];
				continue;
			}
			var kind = KindOf( i );
			if ( crossSeams && kind is VertexKind.Seam or VertexKind.Locked && !IsOnTexCoordSeam( i ) ) kind = IsOnBorder( i ) ? VertexKind.Fringe : VertexKind.Complex;
			if ( lockBorders && kind is VertexKind.Border or VertexKind.Fringe ) kind = VertexKind.Locked;
			Kinds[i] = kind;
		}

		bool IsOnTexCoordSeam( int vertex )
		{
			if ( texCoords is null ) return false;
			for ( var copy = NextCopies[vertex]; copy != vertex; copy = NextCopies[copy] )
			{
				if ( texCoords[copy] != texCoords[vertex] ) return true;
			}
			return false;
		}
	}

	/// <summary>Connects places rather than vertices, by the triangles there are now.</summary>
	public void Update( ReadOnlySpan<int> triangles ) => Fill( triangles, Places );

	/// <summary>The other two vertices of each triangle a vertex has, in the order they go around it.</summary>
	public ReadOnlySpan<(int Next, int Previous)> Around( int vertex ) => corners.AsSpan( starts[vertex]..starts[vertex + 1] );

	void Fill( ReadOnlySpan<int> triangles, int[] places )
	{
		// Each start is counted up while its corners are put in, which leaves it where the next one has to be
		var next = starts.AsSpan( 1 );
		next.Clear();
		foreach ( var vertex in triangles ) next[places is null ? vertex : places[vertex]]++;
		var sum = 0;
		foreach ( ref var start in next ) (start, sum) = (sum, sum + start);
		for ( var i = 0; i < triangles.Length; i += 3 )
		{
			var (a, b, c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
			if ( places is not null ) (a, b, c) = (places[a], places[b], places[c]);
			corners[next[a]++] = (b, c);
			corners[next[b]++] = (c, a);
			corners[next[c]++] = (a, b);
		}
	}

	bool HasEdge( int from, int to )
	{
		foreach ( var (next, _) in Around( from ) )
		{
			if ( next == to ) return true;
		}
		return false;
	}

	void FindOpenEdges()
	{
		for ( var vertex = 0; vertex < Places.Length; vertex++ )
		{
			foreach ( var (next, _) in Around( vertex ) )
			{
				// A triangle with a vertex twice has an edge that's its own other side, and would hide one that's open
				if ( next == vertex ) Ahead[vertex] = Behind[vertex] = vertex;
				else if ( !HasEdge( next, vertex ) )
				{
					Behind[next] = Behind[next] == None ? vertex : next;
					Ahead[vertex] = Ahead[vertex] == None ? next : vertex;
				}
			}
		}
	}

	VertexKind KindOf( int vertex )
	{
		var (copy, ahead, behind) = (NextCopies[vertex], Ahead[vertex], Behind[vertex]);
		if ( copy == vertex )
		{
			if ( ahead == None && behind == None ) return VertexKind.Inside;

			// A seam ends where both its sides come to one vertex, which goes along it like the rest do
			if ( IsSingle( vertex ) && Places[ahead] == Places[behind] ) return VertexKind.Seam;
			return ahead != vertex && behind != vertex ? VertexKind.Border : VertexKind.Locked;
		}

		// One side of a seam has to go to where the other comes from
		var isSeam = NextCopies[copy] == vertex && IsSingle( vertex ) && IsSingle( copy ) &&
			Places[behind] == Places[Ahead[copy]] && Places[ahead] == Places[Behind[copy]] && Places[behind] != Places[ahead];
		return isSeam ? VertexKind.Seam : VertexKind.Locked;
	}

	/// <summary>It has one open edge to it and one from it.</summary>
	bool IsSingle( int vertex ) => Ahead[vertex] != None && Ahead[vertex] != vertex && Behind[vertex] != None && Behind[vertex] != vertex;

	/// <summary>Whether an edge from any of the copies has nothing on its other side, whichever copies that would be between.</summary>
	bool IsOnBorder( int vertex )
	{
		var copy = vertex;
		do
		{
			foreach ( var (next, _) in Around( copy ) )
			{
				if ( !HasEdgeBetweenPlaces( next, copy ) ) return true;
			}
			copy = NextCopies[copy];
		}
		while ( copy != vertex );
		return false;
	}

	bool HasEdgeBetweenPlaces( int from, int to )
	{
		var copy = from;
		do
		{
			foreach ( var (next, _) in Around( copy ) )
			{
				if ( Places[next] == Places[to] ) return true;
			}
			copy = NextCopies[copy];
		}
		while ( copy != from );
		return false;
	}
}
