namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// Where all the triangles of a draw face away from, so that it can be skipped there: inside the cone from
/// <paramref name="Apex"/> that points against <paramref name="Axis"/>.
/// </summary>
/// <param name="Axis">Each part is from -127 to 127.</param>
/// <param name="Cutoff">Sine of half the cone's angle, from 0 to 127.</param>
readonly record struct DrawCulling( Vector3 Apex, (int X, int Y, int Z) Axis, int Cutoff )
{
	/// <summary>With normals spread wider than this around the axis there's hardly anywhere to be behind all of them.</summary>
	const float LeastAlongAxis = 0.1f;

	/// <summary>Null when some triangle faces wherever it's seen from.</summary>
	public static DrawCulling? Create( ReadOnlySpan<uint> indices, ReadOnlySpan<Vector3> positions )
	{
		var normals = new List<Vector3>( indices.Length / 3 );
		var corners = new List<Vector3>( indices.Length );
		for ( var i = 0; i < indices.Length; i += 3 )
		{
			var (a, b, c) = (positions[(int)indices[i]], positions[(int)indices[i + 1]], positions[(int)indices[i + 2]]);
			var normal = Vector3.Cross( b - a, c - a );
			var area = normal.Length;
			if ( area == 0 ) continue;
			normals.Add( normal / area );
			corners.AddRange( [a, b, c] );
		}
		if ( normals.Count == 0 ) return null;

		// The middle of the sphere around the normals as points is the direction the furthest are the least from
		var axis = MiddleOf( normals );
		var length = axis.Length;
		if ( length <= 1e-3f ) return null;
		axis /= length;

		var least = 1f;
		foreach ( var normal in normals ) least = Math.Min( least, Vector3.Dot( axis, normal ) );
		if ( least <= LeastAlongAxis ) return null;

		// The apex is as far back as it takes to be behind every triangle
		var middle = MiddleOf( corners );
		var back = 0f;
		for ( var i = 0; i < normals.Count; i++ ) back = Math.Max( back, Vector3.Dot( middle - corners[i * 3], normals[i] ) / Vector3.Dot( axis, normals[i] ) );

		// Whatever the axis is off by once it's rounded makes the cone narrower
		var (x, y, z) = (Round( axis.x ), Round( axis.y ), Round( axis.z ));
		var error = Math.Abs( x / 127f - axis.x ) + Math.Abs( y / 127f - axis.y ) + Math.Abs( z / 127f - axis.z );
		var cutoff = (int)(127 * (MathF.Sqrt( 1 - least * least ) + error) + 1);
		return new( middle - axis * back, (x, y, z), Math.Min( cutoff, 127 ) );

		static int Round( float value ) => (int)(value * 127 + (value < 0 ? -0.5f : 0.5f));
	}

	/// <summary>The middle of a sphere around points that's nearly as small as it can be.</summary>
	static Vector3 MiddleOf( List<Vector3> points )
	{
		Span<int> min = [0, 0, 0];
		Span<int> max = [0, 0, 0];
		for ( var i = 0; i < points.Count; i++ )
		{
			for ( var axis = 0; axis < 3; axis++ )
			{
				if ( points[i][axis] < points[min[axis]][axis] ) min[axis] = i;
				if ( points[i][axis] > points[max[axis]][axis] ) max[axis] = i;
			}
		}

		var widest = 0;
		var width = 0f;
		for ( var axis = 0; axis < 3; axis++ )
		{
			var length = Vector3.DistanceBetweenSquared( points[min[axis]], points[max[axis]] );
			if ( length > width ) (widest, width) = (axis, length);
		}

		var middle = (points[min[widest]] + points[max[widest]]) / 2;
		var radius = MathF.Sqrt( width ) / 2;
		foreach ( var point in points )
		{
			var distance = middle.Distance( point );
			if ( distance <= radius ) continue;
			middle = Vector3.Lerp( point, middle, 0.5f + radius / distance / 2 );
			radius = (radius + distance) / 2;
		}
		return middle;
	}
}
