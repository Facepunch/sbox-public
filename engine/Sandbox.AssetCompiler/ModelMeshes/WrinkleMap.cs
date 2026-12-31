using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>Works out where morph targets wrinkle a surface: where its edges get shorter.</summary>
static class WrinkleMap
{
	/// <param name="squeezed">What an inch shorter counts as. It ends at -1.</param>
	/// <param name="stretched">What an inch longer counts as. It ends at 1.</param>
	public static void Compute( ModelMesh model, float squeezed, float stretched )
	{
		var mesh = model.Mesh;
		if ( mesh.Shapes.Count == 0 ) return;

		var (starts, neighbours) = Neighbours( mesh );
		var results = new (int[] Vertices, float[] Values)[mesh.Shapes.Count];
		Parallel.For( 0, results.Length, i => results[i] = Compute( mesh.Shapes[i] ) );
		for ( var i = 0; i < results.Length; i++ )
		{
			if ( results[i].Vertices.Length > 0 ) model.Wrinkles[mesh.Shapes[i].Name] = results[i];
		}

		(int[], float[]) Compute( SourceShape shape )
		{
			var moved = mesh.Positions.AsSpan().ToArray();
			var changes = new SortedSet<int>();
			for ( var i = 0; i < shape.Vertices.Length; i++ )
			{
				var vertex = shape.Vertices[i];
				moved[vertex] += shape.Positions[i];
				changes.Add( vertex );
				foreach ( var neighbour in neighbours.AsSpan( starts[vertex]..starts[vertex + 1] ) ) changes.Add( neighbour );
			}

			var (vertices, values) = (new List<int>(), new List<float>());
			foreach ( var vertex in changes )
			{
				var change = EdgeLength( moved, vertex ) - EdgeLength( mesh.Positions, vertex );
				if ( change == 0 ) continue;
				vertices.Add( vertex );
				values.Add( change < 0 ? Math.Max( change * squeezed, -1 ) : Math.Min( change * stretched, 1 ) );
			}
			return ([.. vertices], [.. values]);
		}

		float EdgeLength( Vector3[] positions, int vertex )
		{
			var around = neighbours.AsSpan( starts[vertex]..starts[vertex + 1] );
			var length = 0f;
			foreach ( var neighbour in around ) length += positions[neighbour].Distance( positions[vertex] );
			return around.Length == 0 ? 0 : length / around.Length;
		}
	}

	/// <summary>The vertices each one has an edge to, once each.</summary>
	static (int[] Starts, int[] Neighbours) Neighbours( SourceMesh mesh )
	{
		var edges = new HashSet<(int From, int To)>( mesh.Corners.Length * 2 );
		var ordered = new List<(int From, int To)>( mesh.Corners.Length * 2 );
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			var size = mesh.FaceSizes[face];
			for ( var i = 0; i < size; i++ )
			{
				var (a, b) = (mesh.Corners[first + i], mesh.Corners[first + (i + 1) % size]);
				if ( a == b ) continue;
				if ( edges.Add( (a, b) ) ) ordered.Add( (a, b) );
				if ( edges.Add( (b, a) ) ) ordered.Add( (b, a) );
			}
		}

		var starts = new int[mesh.Positions.Length + 1];
		foreach ( var (from, _) in ordered ) starts[from + 1]++;
		for ( var i = 1; i < starts.Length; i++ ) starts[i] += starts[i - 1];
		var next = starts.AsSpan( 0, mesh.Positions.Length ).ToArray();
		var neighbours = new int[ordered.Count];
		foreach ( var (from, to) in ordered ) neighbours[next[from]++] = to;
		return (starts, neighbours);
	}
}
