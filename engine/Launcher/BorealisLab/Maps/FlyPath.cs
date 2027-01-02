using Borealis.Source2.Models;
using Borealis.Source2.World;
using System.Diagnostics;
using NumericsMatrix = System.Numerics.Matrix4x4;
using V3 = System.Numerics.Vector3;

namespace Sandbox.BorealisLab.Maps;

/// <summary>
/// A camera path through a map, to time frames while flying round it as a player would. <see cref="FromGrid"/> marks the
/// map's triangles in a grid of cells, keeps the open cells at eye height over a floor (with room above), and routes a loop
/// through them from one of the map's lights to the next (they hang where people go), round walls and through doorways,
/// keeping off walls where it can; the camera looks ahead along it. <c>-fly</c> times one lap at <c>-fly-speed</c> units a
/// frame (10); <see cref="FromLights"/> (straight through walls) is the fallback for a map the grid finds no room in.
/// </summary>
internal sealed class FlyPath
{
	readonly V3[] points;
	readonly float[] distance;

	/// <summary>How long one lap is, in map units.</summary>
	public float Length { get; }

	/// <summary>How many stops the loop goes through.</summary>
	public int Stops { get; }

	FlyPath( V3[] points, int stops )
	{
		this.points = points;
		distance = new float[points.Length];
		for ( int i = 1; i < points.Length; i++ ) distance[i] = distance[i - 1] + V3.Distance( points[i - 1], points[i] );
		Length = distance[^1];
		Stops = stops;
	}

	/// <summary>
	/// The loop through <paramref name="entities"/>' lights (not the sun), <paramref name="drop"/> below them (they hang near
	/// ceilings; this is nearer eye height), or null with fewer than three stops.
	/// </summary>
	public static FlyPath FromLights( IEnumerable<MapEntity> entities, float merge = 256, float drop = 32 )
	{
		var lights = entities.Where( e => e.ClassName is { } name && name.StartsWith( "light_", StringComparison.Ordinal ) && name != "light_environment" )
			.Select( e => e.Origin - new V3( 0, 0, drop ) ).ToList();

		// Lights within merge of a stop join it (a stop is the mean of its lights)
		var stops = new List<(V3 Sum, int Count)>();
		foreach ( var p in lights )
		{
			var at = stops.FindIndex( s => V3.Distance( s.Sum / s.Count, p ) < merge );
			if ( at < 0 ) stops.Add( (p, 1) );
			else stops[at] = (stops[at].Sum + p, stops[at].Count + 1);
		}

		var at3 = stops.Select( s => s.Sum / s.Count ).ToList();
		if ( at3.Count < 3 ) return null;

		var tour = Tour( at3 );

		// A closed Catmull-Rom spline through the stops, 16 points a span
		var points = new List<V3>();
		int n = tour.Count;
		for ( int i = 0; i < n; i++ )
		{
			var (p0, p1, p2, p3) = (tour[(i + n - 1) % n], tour[i], tour[(i + 1) % n], tour[(i + 2) % n]);
			for ( int k = 0; k < 16; k++ )
			{
				float t = k / 16f, t2 = t * t, t3 = t2 * t;
				points.Add( 0.5f * (2 * p1 + (p2 - p0) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 + (3 * p1 - p0 - 3 * p2 + p3) * t3) );
			}
		}

		points.Add( tour[0] );
		return new FlyPath( points.ToArray(), n );
	}

	/// <summary>
	/// The loop through the open cells over floors where <paramref name="entities"/>' lights are (<paramref name="cell"/> units
	/// a cell), or null where fewer than three lights have such a cell near them. <paramref name="report"/> hears what it found.
	/// </summary>
	public static FlyPath FromGrid( IReadOnlyList<(ModelFile File, NumericsMatrix Transform, int Call)> solids, IEnumerable<MapEntity> entities, Action<string> report, float cell = 32 )
	{
		var timer = Stopwatch.StartNew();

		// The triangles in the world
		var triangles = new List<V3>();
		var calls = new Dictionary<ModelFile, List<(int Mesh, int Call)>>();
		foreach ( var (file, transform, call) in solids )
		{
			if ( !calls.TryGetValue( file, out var numbered ) )
			{
				numbered = calls[file] = new();
				for ( int m = 0; m < file.Meshes.Count; m++ )
				{
					for ( int c = 0; c < file.Meshes[m].DrawCalls.Count; c++ ) numbered.Add( (m, c) );
				}
			}

			for ( int i = 0; i < numbered.Count; i++ )
			{
				var (m, c) = numbered[i];
				if ( call >= 0 ? i != call : !file.DrawsAtLod( m, 0 ) || (file.Meshes[m].MeshGroupMask & file.DefaultMeshGroupMask) == 0 ) continue;
				var mesh = file.Meshes[m];
				var draw = mesh.DrawCalls[c];
				if ( draw.Primitive != PrimitiveKind.Triangles || draw.IndexCount < 3 || draw.VertexBuffers.Count == 0 ) continue;
				var (vb, vbOffset) = draw.VertexBuffers[0];
				var vertices = mesh.VertexBuffers[vb];
				if ( vertices.Find( "POSITION" ) is not { } field ) continue;
				var (ib, ibOffset) = draw.IndexBuffer;
				var indices = mesh.IndexBuffers[ib];
				var firstVertex = vbOffset / vertices.Stride + draw.BaseVertex;
				var firstIndex = ibOffset / indices.Size + draw.StartIndex;
				for ( int k = 0; k < draw.IndexCount / 3 * 3; k++ )
				{
					var v = vertices.Read( field, (int)(firstVertex + indices[firstIndex + k]) );
					triangles.Add( V3.Transform( new V3( v.X, v.Y, v.Z ), transform ) );
				}
			}
		}

		if ( triangles.Count == 0 ) return null;
		var lo = new V3( float.MaxValue );
		var hi = new V3( float.MinValue );
		foreach ( var p in triangles )
		{
			lo = V3.Min( lo, p );
			hi = V3.Max( hi, p );
		}

		// Cells big enough that the grid stays under 512M of them
		lo -= new V3( cell * 4 );
		hi += new V3( cell * 4 );
		while ( (double)((hi.X - lo.X) / cell) * ((hi.Y - lo.Y) / cell) * ((hi.Z - lo.Z) / cell) > 512e6 ) cell *= 1.25f;
		var (nx, ny, nz) = ((int)((hi.X - lo.X) / cell) + 1, (int)((hi.Y - lo.Y) / cell) + 1, (int)((hi.Z - lo.Z) / cell) + 1);
		var solid = new ulong[((long)nx * ny * nz + 63) / 64];
		void Mark( V3 p )
		{
			var (x, y, z) = ((int)((p.X - lo.X) / cell), (int)((p.Y - lo.Y) / cell), (int)((p.Z - lo.Z) / cell));
			var at = x + (long)nx * (y + (long)ny * z);
			solid[at >> 6] |= 1ul << (int)(at & 63);
		}

		// A triangle marks the cells of points spread over it no further apart than half a cell
		for ( int t = 0; t < triangles.Count; t += 3 )
		{
			var (a, b, c) = (triangles[t], triangles[t + 1], triangles[t + 2]);
			var longest = MathF.Max( V3.Distance( a, b ), MathF.Max( V3.Distance( b, c ), V3.Distance( c, a ) ) );
			var steps = Math.Min( (int)MathF.Ceiling( longest / (cell * 0.5f) ), 4096 );
			for ( int i = 0; i <= steps; i++ )
			{
				for ( int j = 0; i + j <= steps; j++ ) Mark( a + (b - a) * (i / (float)steps) + (c - a) * (j / (float)steps) );
			}
		}

		bool Solid( int x, int y, int z )
		{
			if ( x < 0 || y < 0 || z < 0 || x >= nx || y >= ny || z >= nz ) return true;
			var at = x + (long)nx * (y + (long)ny * z);
			return (solid[at >> 6] & (1ul << (int)(at & 63))) != 0;
		}

		// Where the camera can be: open, open above, a floor one to three cells under
		bool Stand( int x, int y, int z ) => !Solid( x, y, z ) && !Solid( x, y, z + 1 ) && (Solid( x, y, z - 1 ) || Solid( x, y, z - 2 ) || Solid( x, y, z - 3 ));

		// How many of its neighbours round it are walls: routes keep off them
		int Walls( int x, int y, int z )
		{
			var n = 0;
			for ( int dx = -1; dx <= 1; dx++ ) for ( int dy = -1; dy <= 1; dy++ ) if ( Solid( x + dx, y + dy, z ) ) n++;
			return n;
		}

		(int X, int Y, int Z) CellOf( V3 p ) => ((int)((p.X - lo.X) / cell), (int)((p.Y - lo.Y) / cell), (int)((p.Z - lo.Z) / cell));
		V3 Centre( (int X, int Y, int Z) c ) => lo + new V3( c.X + 0.5f, c.Y + 0.5f, c.Z + 0.5f ) * cell;
		long Key( (int X, int Y, int Z) c ) => c.X + (long)nx * (c.Y + (long)ny * c.Z);

		// Each light's nearest place to stand within four cells
		var stops = new List<(int X, int Y, int Z)>();
		foreach ( var e in entities )
		{
			if ( e.ClassName is not { } name || !name.StartsWith( "light_", StringComparison.Ordinal ) || name == "light_environment" ) continue;
			var c = CellOf( e.Origin );
			var best = (Cell: (X: 0, Y: 0, Z: 0), Distance: int.MaxValue);
			for ( int dz = -4; dz <= 2; dz++ ) for ( int dy = -4; dy <= 4; dy++ ) for ( int dx = -4; dx <= 4; dx++ )
			{
				var d = dx * dx + dy * dy + dz * dz;
				if ( d < best.Distance && Stand( c.X + dx, c.Y + dy, c.Z + dz ) ) best = ((c.X + dx, c.Y + dy, c.Z + dz), d);
			}

			if ( best.Distance != int.MaxValue ) stops.Add( best.Cell );
		}

		// The places joined to each stop (26 neighbours), as numbered parts; the part with the most stops is flown
		var part = new Dictionary<long, int>();
		var parts = 0;
		var queue = new Queue<(int X, int Y, int Z)>();
		foreach ( var s in stops )
		{
			if ( part.ContainsKey( Key( s ) ) ) continue;
			part[Key( s )] = parts;
			queue.Enqueue( s );
			while ( queue.Count > 0 && part.Count < 20_000_000 )
			{
				var c = queue.Dequeue();
				for ( int dz = -1; dz <= 1; dz++ ) for ( int dy = -1; dy <= 1; dy++ ) for ( int dx = -1; dx <= 1; dx++ )
				{
					var n = (c.X + dx, c.Y + dy, c.Z + dz);
					if ( part.ContainsKey( Key( n ) ) || !Stand( n.Item1, n.Item2, n.Item3 ) ) continue;
					part[Key( n )] = parts;
					queue.Enqueue( n );
				}
			}

			parts++;
		}

		var flown = stops.GroupBy( s => part[Key( s )] ).OrderByDescending( g => g.Count() ).FirstOrDefault()?.Key ?? -1;
		var places = part.Count( p => p.Value == flown );

		// Stops a few cells from one another, in the order of a short tour
		var tour = new List<(int X, int Y, int Z)>();
		foreach ( var s in stops.Where( s => part[Key( s )] == flown ) )
		{
			if ( tour.All( t => V3.Distance( Centre( t ), Centre( s ) ) > cell * 8 ) ) tour.Add( s );
		}

		// A map with few lights gets more stops, each the place furthest from those it has, up to 16
		var lit = tour.Count;
		if ( tour.Count > 0 && tour.Count < 16 )
		{
			var candidates = part.Where( p => p.Value == flown ).Select( p => (X: (int)(p.Key % nx), Y: (int)(p.Key / nx % ny), Z: (int)(p.Key / ((long)nx * ny))) ).ToList();
			var nearest = candidates.Select( c => tour.Min( s => V3.DistanceSquared( Centre( s ), Centre( c ) ) ) ).ToArray();
			while ( tour.Count < 16 )
			{
				var far = Array.IndexOf( nearest, nearest.Max() );
				if ( nearest[far] < cell * cell * 64 ) break;
				tour.Add( candidates[far] );
				for ( int i = 0; i < candidates.Count; i++ ) nearest[i] = MathF.Min( nearest[i], V3.DistanceSquared( Centre( candidates[i] ), Centre( candidates[far] ) ) );
			}
		}

		report?.Invoke( FormattableString.Invariant( $"Fly grid: {triangles.Count / 3:N0} triangles in {nx}x{ny}x{nz} cells of {cell:0} units, {stops.Count} lights with a place to stand near, {parts} parts, flying the one with {tour.Count} stops ({lit} at lights) and {places:N0} places, in {timer.ElapsedMilliseconds} ms" ) );
		if ( tour.Count < 3 ) return null;
		tour = Tour( tour.Select( Centre ).ToList() ).Select( CellOf ).ToList();

		// From each stop to the next: the cheapest way through places (A*), a step costing more beside walls
		var route = new List<V3>();
		for ( int i = 0; i < tour.Count; i++ )
		{
			var (from, to) = (tour[i], tour[(i + 1) % tour.Count]);
			var came = new Dictionary<long, (int X, int Y, int Z)>();
			var cost = new Dictionary<long, float> { [Key( from )] = 0 };
			var open = new PriorityQueue<(int X, int Y, int Z), float>();
			open.Enqueue( from, 0 );
			var reached = false;
			while ( open.TryDequeue( out var c, out _ ) )
			{
				if ( c == to )
				{
					reached = true;
					break;
				}

				var here = cost[Key( c )];
				for ( int dz = -1; dz <= 1; dz++ ) for ( int dy = -1; dy <= 1; dy++ ) for ( int dx = -1; dx <= 1; dx++ )
				{
					var n = (X: c.X + dx, Y: c.Y + dy, Z: c.Z + dz);
					if ( !part.TryGetValue( Key( n ), out var p ) || p != flown ) continue;
					var step = here + MathF.Sqrt( dx * dx + dy * dy + dz * dz ) * (1 + Walls( n.X, n.Y, n.Z ));
					if ( cost.TryGetValue( Key( n ), out var known ) && known <= step ) continue;
					cost[Key( n )] = step;
					came[Key( n )] = c;
					open.Enqueue( n, step + V3.Distance( Centre( n ), Centre( to ) ) / cell );
				}
			}

			if ( !reached ) continue;
			var leg = new List<V3>();
			for ( var c = to; c != from; c = came[Key( c )] ) leg.Add( Centre( c ) );
			leg.Add( Centre( from ) );
			leg.Reverse();
			route.AddRange( leg.Take( leg.Count - 1 ) );
		}

		if ( route.Count < 8 ) return null;

		// Smoothed: each point the mean of the points four either side of it, round the loop
		var smooth = new V3[route.Count];
		for ( int i = 0; i < route.Count; i++ )
		{
			var sum = V3.Zero;
			for ( int k = -4; k <= 4; k++ ) sum += route[((i + k) % route.Count + route.Count) % route.Count];
			smooth[i] = sum / 9;
		}

		return new FlyPath( [.. smooth, smooth[0]], tour.Count );
	}

	/// <summary>A short tour through <paramref name="stops"/>: nearest neighbour from the one nearest a corner, then 2-opt.</summary>
	static List<V3> Tour( List<V3> stops )
	{
		var tour = new List<V3> { stops.MinBy( p => p.X + p.Y ) };
		var left = stops.Where( p => p != tour[0] ).ToList();
		while ( left.Count > 0 )
		{
			var next = left.MinBy( p => V3.DistanceSquared( p, tour[^1] ) );
			tour.Add( next );
			left.Remove( next );
		}

		for ( bool better = true; better; )
		{
			better = false;
			for ( int i = 0; i < tour.Count - 1; i++ )
			{
				for ( int j = i + 2; j < tour.Count; j++ )
				{
					var (a, b, c, d) = (tour[i], tour[i + 1], tour[j], tour[(j + 1) % tour.Count]);
					if ( V3.Distance( a, c ) + V3.Distance( b, d ) < V3.Distance( a, b ) + V3.Distance( c, d ) - 0.01f )
					{
						tour.Reverse( i + 1, j - i );
						better = true;
					}
				}
			}
		}

		return tour;
	}

	/// <summary>Where the path is <paramref name="along"/> units from its start (wrapping round).</summary>
	public V3 At( float along )
	{
		along %= Length;
		if ( along < 0 ) along += Length;
		var i = Array.BinarySearch( distance, along );
		if ( i >= 0 ) return points[i];
		i = ~i;
		if ( i <= 0 ) return points[0];
		if ( i >= points.Length ) return points[^1];
		var span = distance[i] - distance[i - 1];
		return V3.Lerp( points[i - 1], points[i], span > 0 ? (along - distance[i - 1]) / span : 0 );
	}

	/// <summary>
	/// <paramref name="view"/> moved to <paramref name="along"/> units round the loop, looking where the path goes over the next
	/// <paramref name="ahead"/> units (the mean of five points on it, so it turns with corners rather than into them), with half
	/// its climb, so it doesn't tip to the floor or ceiling.
	/// </summary>
	public MapView View( MapView view, float along, float ahead = 500 )
	{
		var position = At( along );
		var target = V3.Zero;
		for ( int i = 1; i <= 5; i++ ) target += At( along + ahead * i / 5 ) / 5;
		target.Z = position.Z + (target.Z - position.Z) * 0.5f;
		if ( V3.DistanceSquared( target, position ) < 1 ) target = At( along + ahead );
		return view with { Position = position, LookAt = target };
	}
}
