namespace Sandbox.ConvexHulls;

/// <summary>A plane whose normal points out of what it bounds.</summary>
readonly record struct FacePlane( Vector3 Normal, float Offset )
{
	public float Distance( Vector3 point ) => Geometry.Dot( Normal, point ) - Offset;

	public FacePlane Moved( Vector3 by ) => new( Normal, Offset + Geometry.Dot( Normal, by ) );

	public bool IsFinite => Normal.IsFinite && float.IsFinite( Offset );
}

/// <summary>
/// Vector maths a component at a time. The vector types may fuse multiplies and adds where the processor can, and which of
/// two equally good points or edges a hull takes would then depend on the machine.
/// </summary>
static class Geometry
{
	public static float Dot( Vector3 a, Vector3 b ) => a.x * b.x + a.y * b.y + a.z * b.z;

	public static Vector3 Cross( Vector3 a, Vector3 b ) => new( a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x );

	/// <summary>Rounds differently from dividing each component, which is enough to change which of two edges goes first.</summary>
	public static Vector3 Divide( Vector3 a, float by ) => a * (1 / by);

	public static float Length( Vector3 a ) => MathF.Sqrt( Dot( a, a ) );

	/// <summary>Six times the volume of the tetrahedron these make with the origin.</summary>
	public static float Determinant( Vector3 a, Vector3 b, Vector3 c ) => Dot( a, Cross( b, c ) );

	/// <summary>Zero if it has no length.</summary>
	public static Vector3 Normalized( Vector3 a ) => Length( a ) is > 0 and var length ? Divide( a, length ) : default;

	public static Vector3 Mean( ReadOnlySpan<Vector3> points )
	{
		var sum = Vector3.Zero;
		foreach ( var point in points ) sum += point;
		return points.Length > 0 ? Divide( sum, points.Length ) : sum;
	}

	public static (Vector3 Min, Vector3 Max) Bounds( ReadOnlySpan<Vector3> points )
	{
		if ( points.IsEmpty ) return default;
		var (min, max) = (points[0], points[0]);
		foreach ( var point in points )
		{
			min = Vector3.Min( min, point );
			max = Vector3.Max( max, point );
		}
		return (min, max);
	}

	/// <summary>Finite, and small enough that squares of distances are too.</summary>
	public static bool IsUsable( ReadOnlySpan<Vector3> points )
	{
		const float limit = 1e9f;
		foreach ( var point in points )
		{
			if ( !(MathF.Abs( point.x ) < limit && MathF.Abs( point.y ) < limit && MathF.Abs( point.z ) < limit) ) return false;
		}
		return true;
	}
}
