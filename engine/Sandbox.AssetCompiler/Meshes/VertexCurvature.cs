namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// How sharply the surface bends at each vertex, which skin shaders blur light by. The more it turns along the edges there,
/// the higher it is, evened out over a few edges around.
/// </summary>
static class VertexCurvature
{
	const int Smoothing = 3;

	/// <summary>Edges shorter than a tenth of an inch count as that long.</summary>
	const float ShortestSquared = 0.01f;

	/// <summary>How alike the normals of vertices in the same place are for the surface to be smooth there.</summary>
	const float SmoothSeam = 0.95f;

	public static void Add( VertexMesh mesh )
	{
		if ( mesh.Find( "normal" ) is not { Components: 3 } normals || mesh.Find( "curvature" ) is not null ) return;

		var lowest = new float[mesh.VertexCount];
		var highest = new float[mesh.VertexCount];
		Array.Fill( lowest, float.MaxValue );
		for ( var i = 0; i < mesh.Indices.Length; i++ )
		{
			var (a, b) = ((int)mesh.Indices[i], (int)mesh.Indices[i % 3 == 2 ? i - 2 : i + 1]);
			var bend = MathF.Sqrt( (normals.Vector3( b ) - normals.Vector3( a )).LengthSquared / Math.Max( ShortestSquared, (mesh.Positions[b] - mesh.Positions[a]).LengthSquared ) );
			(lowest[a], lowest[b]) = (Math.Min( lowest[a], bend ), Math.Min( lowest[b], bend ));
			(highest[a], highest[b]) = (Math.Max( highest[a], bend ), Math.Max( highest[b], bend ));
		}

		var curvature = new float[mesh.VertexCount];
		for ( var i = 0; i < curvature.Length; i++ ) curvature[i] = 0.5f * (lowest[i] + highest[i]);

		var seams = Enumerable.Range( 0, mesh.VertexCount ).GroupBy( x => mesh.Positions[x] ).Select( x => x.ToArray() ).Where( x => x.Length > 1 ).ToArray();
		for ( var i = 0; i < Smoothing; i++ )
		{
			Smooth( mesh, curvature );
			foreach ( var seam in seams ) Join( seam, normals, curvature );
		}
		mesh.Streams.Add( new( "curvature", 0, 1 ) { Values = curvature } );
	}

	/// <summary>Gives each vertex the radius around it on average, rather than the curvature, so that one crease doesn't spread.</summary>
	static void Smooth( VertexMesh mesh, float[] curvature )
	{
		var sums = new float[curvature.Length];
		var counts = new int[curvature.Length];
		for ( var i = 0; i < mesh.Indices.Length; i++ )
		{
			var vertex = mesh.Indices[i];
			var first = i / 3 * 3;
			sums[vertex] += 1 / curvature[mesh.Indices[first + (i + 1) % 3]] + 1 / curvature[mesh.Indices[first + (i + 2) % 3]];
			counts[vertex] += 2;
		}
		for ( var i = 0; i < curvature.Length; i++ ) curvature[i] = counts[i] / sums[i];
	}

	static void Join( int[] seam, VertexStream normals, float[] curvature )
	{
		Span<float> joined = seam.Length <= 64 ? stackalloc float[seam.Length] : new float[seam.Length];
		for ( var i = 0; i < seam.Length; i++ )
		{
			var (sum, count) = (0f, 0);
			foreach ( var other in seam )
			{
				if ( Vector3.Dot( normals.Vector3( seam[i] ), normals.Vector3( other ) ) <= SmoothSeam ) continue;
				sum += curvature[other];
				count++;
			}
			joined[i] = count > 0 ? sum / count : curvature[seam[i]];
		}
		for ( var i = 0; i < seam.Length; i++ ) curvature[seam[i]] = joined[i];
	}
}
