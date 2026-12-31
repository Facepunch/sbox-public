namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Reorders triangles so that GPUs draw them faster, the way meshoptimizer does.</summary>
static class TriangleOrder
{
	const uint None = uint.MaxValue;
	const int CacheSize = 16;

	/// <summary>How good a vertex is to use next by its place in the cache, the first being for one that isn't in it.</summary>
	static ReadOnlySpan<float> CacheScores => [0, 0.779f, 0.791f, 0.789f, 0.981f, 0.843f, 0.726f, 0.847f, 0.882f, 0.867f, 0.799f, 0.642f, 0.613f, 0.6f, 0.568f, 0.372f, 0.234f];

	/// <summary>And by how many triangles still need it: ones that are nearly done with are finished off.</summary>
	static ReadOnlySpan<float> UseScores => [0, 0.995f, 0.713f, 0.45f, 0.404f, 0.059f, 0.005f, 0.147f, 0.006f];

	/// <summary>
	/// Puts triangles that share vertices one after another, so that few are transformed twice (Tom Forsyth, "Linear-Speed
	/// Vertex Cache Optimisation").
	/// </summary>
	public static uint[] ForVertexCache( ReadOnlySpan<uint> indices, int vertexCount )
	{
		var result = new uint[indices.Length];
		var faces = indices.Length / 3;
		if ( faces == 0 ) return result;

		// The triangles each vertex still has to be drawn with
		var counts = new int[vertexCount];
		foreach ( var index in indices ) counts[index]++;
		var starts = new int[vertexCount];
		for ( var i = 1; i < vertexCount; i++ ) starts[i] = starts[i - 1] + counts[i - 1];
		var users = new int[indices.Length];
		var filled = new int[vertexCount];
		for ( var i = 0; i < faces * 3; i++ ) users[starts[indices[i]] + filled[indices[i]]++] = i / 3;

		var vertexScores = new float[vertexCount];
		for ( var i = 0; i < vertexCount; i++ ) vertexScores[i] = CacheScores[0] + UseScores[Math.Min( counts[i], UseScores.Length - 1 )];
		var scores = new float[faces];
		for ( var i = 0; i < faces; i++ ) scores[i] = vertexScores[indices[i * 3]] + vertexScores[indices[i * 3 + 1]] + vertexScores[indices[i * 3 + 2]];

		Span<uint> cache = stackalloc uint[CacheSize + 4];
		Span<uint> newCache = stackalloc uint[CacheSize + 4];
		var cached = 0;
		var done = new bool[faces];
		var (current, cursor) = (0, 1);
		for ( var output = 0; output < faces; output++ )
		{
			var triangle = indices.Slice( current * 3, 3 );
			triangle.CopyTo( result.AsSpan( output * 3 ) );
			done[current] = true;
			scores[current] = 0;

			triangle.CopyTo( newCache );
			var written = 3;
			foreach ( var index in cache[..cached] )
			{
				if ( !triangle.Contains( index ) ) newCache[written++] = index;
			}
			var swap = cache;
			cache = newCache;
			newCache = swap;
			cached = Math.Min( written, CacheSize );

			foreach ( var index in triangle )
			{
				var left = users.AsSpan( starts[index], counts[index] );
				if ( left.IndexOf( current ) is >= 0 and var at )
				{
					left[at] = left[^1];
					counts[index]--;
				}
			}

			var (best, bestScore) = (-1, 0f);
			for ( var i = 0; i < written; i++ )
			{
				var index = cache[i];
				if ( counts[index] == 0 ) continue;

				var score = CacheScores[i < CacheSize ? i + 1 : 0] + UseScores[Math.Min( counts[index], UseScores.Length - 1 )];
				var change = score - vertexScores[index];
				vertexScores[index] = score;
				foreach ( var user in users.AsSpan( starts[index], counts[index] ) )
				{
					var total = scores[user] + change;
					scores[user] = total;
					if ( bestScore < total ) (best, bestScore) = (user, total);
				}
			}

			// Nothing near is left, so it carries on from the first one that is
			if ( best < 0 )
			{
				while ( cursor < faces && done[cursor] ) cursor++;
				best = cursor;
			}
			current = best;
		}
		return result;
	}

	/// <summary>
	/// Puts groups of triangles that face away from the middle of the mesh first, as they hide others, where that doesn't
	/// make the vertex cache more than <paramref name="threshold"/> times worse (Sander, Nehab and Barczak, "Fast Triangle
	/// Reordering for Vertex Locality and Reduced Overdraw").
	/// </summary>
	/// <param name="indices">Ordered for the vertex cache.</param>
	/// <param name="positions">Of every vertex there is, whose average is taken for the middle.</param>
	public static uint[] ForOverdraw( ReadOnlySpan<uint> indices, ReadOnlySpan<Vector3> positions, float threshold )
	{
		if ( indices.Length == 0 ) return [];

		var clusters = SoftBoundaries( indices, HardBoundaries( indices, positions.Length ), positions.Length, threshold );
		var order = Enumerable.Range( 0, clusters.Count ).ToArray();
		var keys = SortKeys( indices, clusters, positions );
		Array.Sort( order, ( a, b ) => keys[a] != keys[b] ? keys[a].CompareTo( keys[b] ) : a.CompareTo( b ) );

		var result = new uint[indices.Length];
		var at = 0;
		foreach ( var cluster in order )
		{
			var triangles = Cluster( indices, clusters, cluster );
			triangles.CopyTo( result.AsSpan( at ) );
			at += triangles.Length;
		}
		return result;
	}

	static ReadOnlySpan<uint> Cluster( ReadOnlySpan<uint> indices, List<int> clusters, int cluster )
	{
		var end = cluster + 1 < clusters.Count ? clusters[cluster + 1] * 3 : indices.Length;
		return indices[(clusters[cluster] * 3)..end];
	}

	/// <summary>Counts vertices that would be transformed again.</summary>
	struct Cache( int vertexCount )
	{
		readonly uint[] used = new uint[vertexCount];
		uint time = CacheSize + 1;

		public void Clear() => time += CacheSize + 1;

		public int Misses( ReadOnlySpan<uint> triangle )
		{
			var misses = 0;
			foreach ( var index in triangle )
			{
				if ( time - used[index] <= CacheSize ) continue;
				used[index] = time++;
				misses++;
			}
			return misses;
		}
	}

	/// <summary>Triangles with nothing in the cache start another part of the mesh.</summary>
	static List<int> HardBoundaries( ReadOnlySpan<uint> indices, int vertexCount )
	{
		var clusters = new List<int>();
		var cache = new Cache( vertexCount );
		for ( var i = 0; i < indices.Length / 3; i++ )
		{
			if ( cache.Misses( indices.Slice( i * 3, 3 ) ) == 3 || i == 0 ) clusters.Add( i );
		}
		return clusters;
	}

	/// <summary>Splits the parts further wherever the cache has done nearly as well as it does for all of the part.</summary>
	static List<int> SoftBoundaries( ReadOnlySpan<uint> indices, List<int> parts, int vertexCount, float threshold )
	{
		var clusters = new List<int>();
		var cache = new Cache( vertexCount );
		for ( var part = 0; part < parts.Count; part++ )
		{
			var (start, end) = (parts[part], part + 1 < parts.Count ? parts[part + 1] : indices.Length / 3);
			cache.Clear();
			var total = 0;
			for ( var i = start; i < end; i++ ) total += cache.Misses( indices.Slice( i * 3, 3 ) );
			var target = threshold * ((float)total / (end - start));

			clusters.Add( start );
			cache.Clear();
			var (misses, faces) = (0, 0);
			for ( var i = start; i < end; i++ )
			{
				misses += cache.Misses( indices.Slice( i * 3, 3 ) );
				faces++;
				if ( (float)misses / faces > target ) continue;
				clusters.Add( i + 1 );
				cache.Clear();
				(misses, faces) = (0, 0);
			}

			// What's left at the end is rarely much, so it stays with the group before
			if ( clusters[^1] != start ) clusters.RemoveAt( clusters.Count - 1 );
		}
		return clusters;
	}

	static int[] SortKeys( ReadOnlySpan<uint> indices, List<int> clusters, ReadOnlySpan<Vector3> positions )
	{
		var middle = Vector3.Zero;
		foreach ( var position in positions ) middle += position;
		middle /= positions.Length;

		var outward = new float[clusters.Count];
		for ( var i = 0; i < outward.Length; i++ )
		{
			var area = 0f;
			var center = Vector3.Zero;
			var normal = Vector3.Zero;
			var triangles = Cluster( indices, clusters, i );
			for ( var t = 0; t < triangles.Length; t += 3 )
			{
				var (a, b, c) = (positions[(int)triangles[t]], positions[(int)triangles[t + 1]], positions[(int)triangles[t + 2]]);
				var cross = Vector3.Cross( b - a, c - a );
				var size = MathF.Sqrt( cross.x * cross.x + cross.y * cross.y + cross.z * cross.z );
				center += (a + b + c) * (size / 3);
				normal += cross;
				area += size;
			}

			center *= area == 0 ? 0 : 1 / area;
			var length = MathF.Sqrt( normal.x * normal.x + normal.y * normal.y + normal.z * normal.z );
			normal *= length == 0 ? 0 : 1 / length;
			outward[i] = Vector3.Dot( center - middle, normal );
		}

		var most = 1e-3f;
		foreach ( var value in outward ) most = Math.Max( most, Math.Abs( value ) );
		return Array.ConvertAll( outward, x => Math.Clamp( (int)((0.5f - 0.5f * (x / most)) * 2047 + 0.5f), 0, 2047 ) );
	}

	/// <summary>
	/// Numbers vertices in the order triangles use them, which is the fastest to read them in. Gives each one's new number,
	/// or <see cref="uint.MaxValue"/> if nothing uses it, and how many are used.
	/// </summary>
	public static (uint[] Numbers, int Count) ForVertexFetch( ReadOnlySpan<uint> indices, int vertexCount )
	{
		var numbers = new uint[vertexCount];
		Array.Fill( numbers, None );
		var next = 0u;
		foreach ( var index in indices )
		{
			if ( numbers[index] == None ) numbers[index] = next++;
		}
		return (numbers, (int)next);
	}
}
