namespace Sandbox.AssetCompiler.Sources;

/// <summary>
/// Splits polygons into triangles by taking corners off one at a time, the best shaped first. Which diagonals it picks
/// shows in how bent polygons look, so it does its sums in the order the engine's own editing tools do.
/// </summary>
public static class Triangulation
{
	const float Epsilon = 0.0000001f;

	/// <summary>
	/// Adds three indices into <paramref name="polygon"/> for each triangle. False, and none added, if it has no area or
	/// goes over itself so that it can't be split.
	/// </summary>
	public static bool Add( ReadOnlySpan<Vector3> polygon, List<int> triangles )
	{
		if ( polygon.Length < 3 ) return false;
		if ( polygon.Length == 3 )
		{
			triangles.AddRange( 0, 1, 2 );
			return true;
		}

		var normal = NormalOf( polygon );
		var left = polygon.Length;
		var corners = left <= 64 ? stackalloc int[left] : new int[left];
		var scores = left <= 64 ? stackalloc float[left] : new float[left];
		for ( var i = 0; i < left; i++ ) corners[i] = i;
		for ( var i = 0; i < left; i++ ) scores[i] = Score( polygon, corners, i, normal );

		var first = triangles.Count;
		while ( left > 2 )
		{
			var best = -1;
			var most = 0f;
			for ( var i = 0; i < left; i++ )
			{
				if ( scores[i] > most ) (best, most) = (i, scores[i]);
			}
			if ( best < 0 )
			{
				triangles.RemoveRange( first, triangles.Count - first );
				return false;
			}

			triangles.AddRange( corners[(best + left - 1) % left], corners[best], corners[(best + 1) % left] );
			corners[(best + 1)..left].CopyTo( corners[best..] );
			scores[(best + 1)..left].CopyTo( scores[best..] );
			left--;

			var remaining = corners[..left];
			var (before, after) = ((best + left - 1) % left, best % left);
			scores[before] = Score( polygon, remaining, before, normal );
			scores[after] = Score( polygon, remaining, after, normal );
		}
		return true;
	}

	/// <summary>The way a polygon faces, on average if it's bent. Zero if it has no area.</summary>
	public static Vector3 NormalOf( ReadOnlySpan<Vector3> polygon )
	{
		var normal = Vector3.Zero;
		for ( var i = 0; i < polygon.Length; i++ )
		{
			var (u, v) = (polygon[i], polygon[(i + 1) % polygon.Length]);
			normal.x += (u.y - v.y) * (u.z + v.z);
			normal.y += (u.z - v.z) * (u.x + v.x);
			normal.z += (u.x - v.x) * (u.y + v.y);
		}
		return normal * (1f / (MathF.Sqrt( Dot( normal, normal ) ) + 1.1920929e-7f));
	}

	/// <summary>How good a triangle taking off a corner makes, or -1 if it can't be.</summary>
	static float Score( ReadOnlySpan<Vector3> polygon, ReadOnlySpan<int> corners, int corner, Vector3 normal )
	{
		var count = corners.Length;
		var (ia, ib, ic) = ((corner + count - 1) % count, corner % count, (corner + 1) % count);
		var (a, b, c) = (polygon[corners[ia]], polygon[corners[ib]], polygon[corners[ic]]);
		var (ab, ac) = (b - a, c - a);
		var area = Dot( Cross( ab, ac ), normal );
		if ( Epsilon > area ) return -1;

		for ( var i = 0; i < count; i++ )
		{
			if ( i == ia || i == ib || i == ic ) continue;

			var point = polygon[corners[i]];
			if ( !IsSame( point, a ) && !IsSame( point, b ) && !IsSame( point, c ) && IsInside( a, b, c, point, normal ) ) return -1;
		}

		// Counting the corners beside it too keeps one that's between points in a line from being left until nothing fits it
		if ( count > 3 )
		{
			var next = polygon[corners[(ic + 1) % count]];
			area = MathF.Min( area, Dot( Cross( b - next, c - next ), normal ) );
		}
		if ( count > 4 )
		{
			var last = polygon[corners[(corner + count - 2) % count]];
			area = MathF.Min( area, Dot( Cross( a - last, b - last ), normal ) );
		}

		var bc = Unit( c - b );
		ab = Unit( ab );
		ac = Unit( ac );
		var sharpest = MathF.Max( Dot( ab, ac ), MathF.Max( Dot( ab, bc ), Dot( ac, bc ) ) );
		return 2f * (1f - sharpest) + 1f / MathF.Max( area, 1f );
	}

	static bool IsInside( Vector3 a, Vector3 b, Vector3 c, Vector3 point, Vector3 normal )
	{
		if ( Dot( Cross( c - b, point - b ), normal ) > -Epsilon && Dot( Cross( a - c, point - c ), normal ) > -Epsilon && Dot( Cross( b - a, point - a ), normal ) > -Epsilon ) return true;
		return IsOn( a, b, point ) || IsOn( b, c, point ) || IsOn( c, a, point );
	}

	static bool IsOn( Vector3 from, Vector3 to, Vector3 point )
	{
		var along = to - from;
		var squared = Dot( along, along );
		var t = squared < 0.00001f ? 0f : (Dot( along, point ) - Dot( along, from )) / squared;
		var offset = point - (from + along * t);
		return Dot( offset, offset ) < Epsilon * Epsilon && t is >= 0 and <= 1;
	}

	// Vector3's own compare within a tolerance and use other orders
	static bool IsSame( Vector3 a, Vector3 b ) => a.x == b.x && a.y == b.y && a.z == b.z;

	static float Dot( Vector3 a, Vector3 b ) => a.x * b.x + a.y * b.y + a.z * b.z;

	static Vector3 Cross( Vector3 a, Vector3 b ) => new( a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x );

	static Vector3 Unit( Vector3 v ) => v * (1f / (MathF.Sqrt( Dot( v, v ) ) + 1.1920929e-7f));
}
