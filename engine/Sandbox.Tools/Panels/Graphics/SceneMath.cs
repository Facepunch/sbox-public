using System;
using System.Numerics;

namespace Editor;

/// <summary>
/// Shapes of items against each other and what's in view.
/// </summary>
internal static class SceneMath
{
	/// <summary>
	/// The rectangle around a rectangle that has been transformed.
	/// </summary>
	public static Rect Bounds( in Rect rect, in Matrix3x2 transform )
	{
		var center = System.Numerics.Vector2.Transform( rect.Center, transform );
		var half = rect.Size * 0.5f;

		var x = MathF.Abs( half.x * transform.M11 ) + MathF.Abs( half.y * transform.M21 );
		var y = MathF.Abs( half.x * transform.M12 ) + MathF.Abs( half.y * transform.M22 );
		return new Rect( center.X - x, center.Y - y, x * 2, y * 2 );
	}

	/// <summary>
	/// Whether two rectangles touch, even if one of them is only a line or a point.
	/// </summary>
	public static bool Touches( in Rect a, in Rect b ) => a.Left <= b.Right && a.Right >= b.Left && a.Top <= b.Bottom && a.Bottom >= b.Top;

	/// <summary>
	/// The corners of a rectangle that has been transformed.
	/// </summary>
	public static void Corners( in Rect rect, in Matrix3x2 transform, Span<Vector2> corners )
	{
		corners[0] = System.Numerics.Vector2.Transform( rect.TopLeft, transform );
		corners[1] = System.Numerics.Vector2.Transform( rect.TopRight, transform );
		corners[2] = System.Numerics.Vector2.Transform( rect.BottomRight, transform );
		corners[3] = System.Numerics.Vector2.Transform( rect.BottomLeft, transform );
	}

	/// <summary>
	/// Whether a convex area and a rectangle overlap: they do unless there's a line between them along one of their edges.
	/// </summary>
	public static bool Overlaps( ReadOnlySpan<Vector2> area, in Rect rect )
	{
		var bounds = new Rect( area[0], 0 );
		foreach ( var point in area ) bounds.Add( point );
		if ( !Touches( bounds, rect ) ) return false;

		ReadOnlySpan<Vector2> corners = [rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft];

		for ( var i = 0; i < area.Length; i++ )
		{
			var normal = (area[(i + 1) % area.Length] - area[i]).Perpendicular;
			if ( normal == Vector2.Zero ) continue;

			var (min, max) = Along( area, normal );
			var (otherMin, otherMax) = Along( corners, normal );
			if ( min > otherMax || otherMin > max ) return false;
		}

		return true;
	}

	static (float Min, float Max) Along( ReadOnlySpan<Vector2> points, Vector2 axis )
	{
		var min = float.MaxValue;
		var max = float.MinValue;

		foreach ( var point in points )
		{
			var at = Vector2.Dot( point, axis );
			min = MathF.Min( min, at );
			max = MathF.Max( max, at );
		}

		return (min, max);
	}

	/// <summary>
	/// How far a point is from a line between two others, squared.
	/// </summary>
	public static float DistanceSquared( Vector2 point, Vector2 from, Vector2 to )
	{
		var along = to - from;
		var length = along.LengthSquared;
		var t = length > 0 ? Math.Clamp( Vector2.Dot( point - from, along ) / length, 0, 1 ) : 0;
		return (from + along * t - point).LengthSquared;
	}

	/// <summary>
	/// Whether a line between two points comes within a distance of a convex area.
	/// </summary>
	public static bool IsNear( ReadOnlySpan<Vector2> area, Vector2 from, Vector2 to, float distance )
	{
		if ( IsInside( area, from ) || IsInside( area, to ) ) return true;

		var squared = distance * distance;
		for ( var i = 0; i < area.Length; i++ )
		{
			var a = area[i];
			var b = area[(i + 1) % area.Length];
			if ( Cross( a, b, from, to ) ) return true;

			if ( DistanceSquared( a, from, to ) <= squared || DistanceSquared( from, a, b ) <= squared || DistanceSquared( to, a, b ) <= squared )
				return true;
		}

		return false;
	}

	static bool IsInside( ReadOnlySpan<Vector2> area, Vector2 point )
	{
		var side = 0;

		for ( var i = 0; i < area.Length; i++ )
		{
			var sign = MathF.Sign( Side( area[i], area[(i + 1) % area.Length], point ) );
			if ( sign == 0 ) continue;
			if ( side != 0 && sign != side ) return false;
			side = sign;
		}

		// All of it on one line has no inside
		return side != 0;
	}

	static bool Cross( Vector2 a, Vector2 b, Vector2 c, Vector2 d )
		=> Side( a, b, c ) * Side( a, b, d ) < 0 && Side( c, d, a ) * Side( c, d, b ) < 0;

	static float Side( Vector2 a, Vector2 b, Vector2 point ) => (b.x - a.x) * (point.y - a.y) - (b.y - a.y) * (point.x - a.x);
}
