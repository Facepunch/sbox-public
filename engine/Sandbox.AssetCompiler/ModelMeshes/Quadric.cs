namespace Sandbox.AssetCompiler.ModelMeshes;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// The sum of a point's squared distances to any number of planes, each counted as much as it weighs. However many there
/// are it's ten numbers, and those of two sets of planes add up to those of both.
/// </summary>
struct Quadric
{
	float xx, yy, zz, xy, xz, yz, x, y, z, constant;

	public float Weight;

	public static Quadric OfPlane( Vector3 normal, float distance, float weight )
	{
		var (scaled, scaledDistance) = (normal * weight, distance * weight);
		return new()
		{
			xx = normal.X * scaled.X,
			yy = normal.Y * scaled.Y,
			zz = normal.Z * scaled.Z,
			xy = normal.X * scaled.Y,
			xz = normal.X * scaled.Z,
			yz = normal.Y * scaled.Z,
			x = normal.X * scaledDistance,
			y = normal.Y * scaledDistance,
			z = normal.Z * scaledDistance,
			constant = distance * scaledDistance,
			Weight = weight,
		};
	}

	/// <summary>The distance to a point rather than a plane.</summary>
	public static Quadric OfPoint( Vector3 point, float weight ) => new()
	{
		xx = weight,
		yy = weight,
		zz = weight,
		x = -point.X * weight,
		y = -point.Y * weight,
		z = -point.Z * weight,
		constant = Dot( point, point ) * weight,
		Weight = weight,
	};

	/// <summary>The plane a triangle is in, counted by about how long its sides are.</summary>
	public static Quadric OfTriangle( Vector3 a, Vector3 b, Vector3 c, float weight )
	{
		var normal = Cross( b - a, c - a );
		var area = Normalize( ref normal );
		return OfPlane( normal, -Dot( normal, a ), MathF.Sqrt( area ) * weight );
	}

	/// <summary>The plane through the side from a to b of a triangle, at a right angle to it.</summary>
	public static Quadric OfSide( Vector3 a, Vector3 b, Vector3 c, float weight )
	{
		var (side, other) = (b - a, c - a);
		var squared = Dot( side, side );
		var normal = other * squared - side * Dot( other, side );
		Normalize( ref normal );
		return OfPlane( normal, -Dot( normal, a ), MathF.Sqrt( squared ) * weight );
	}

	/// <summary>
	/// How far off numbers that change evenly across a triangle are if its values at a point are taken for those there,
	/// counted by its area. What depends on the values themselves is left to <see cref="ErrorOf"/>.
	/// </summary>
	/// <param name="gradients">Gets how each number changes along the axes, and what it is at the origin, times the weight.</param>
	public static Quadric OfAttributes( Vector3 a, Vector3 b, Vector3 c, ReadOnlySpan<float> atA, ReadOnlySpan<float> atB, ReadOnlySpan<float> atC, Span<Vector4> gradients )
	{
		var (toB, toC) = (b - a, c - a);
		var normal = Cross( toB, toC );
		var weight = MathF.Sqrt( Dot( normal, normal ) ) * 0.5f;

		var (bb, bc, cc) = (Dot( toB, toB ), Dot( toB, toC ), Dot( toC, toC ));
		var divisor = bb * cc - bc * bc;
		var scale = divisor == 0 ? 0 : 1 / divisor;
		var (alongB, alongC) = ((toB * cc - toC * bc) * scale, (toC * bb - toB * bc) * scale);

		var sum = new Quadric { Weight = weight };
		for ( var i = 0; i < gradients.Length; i++ )
		{
			var gradient = alongB * (atB[i] - atA[i]) + alongC * (atC[i] - atA[i]);
			var origin = atA[i] - a.X * gradient.X - a.Y * gradient.Y - a.Z * gradient.Z;
			sum.xx += weight * (gradient.X * gradient.X);
			sum.yy += weight * (gradient.Y * gradient.Y);
			sum.zz += weight * (gradient.Z * gradient.Z);
			sum.xy += weight * (gradient.Y * gradient.X);
			sum.xz += weight * (gradient.Z * gradient.X);
			sum.yz += weight * (gradient.Z * gradient.Y);
			sum.x += weight * (gradient.X * origin);
			sum.y += weight * (gradient.Y * origin);
			sum.z += weight * (gradient.Z * origin);
			sum.constant += weight * (origin * origin);
			gradients[i] = new Vector4( gradient, origin ) * weight;
		}
		return sum;
	}

	public void Add( in Quadric other )
	{
		xx += other.xx;
		yy += other.yy;
		zz += other.zz;
		xy += other.xy;
		xz += other.xz;
		yz += other.yz;
		x += other.x;
		y += other.y;
		z += other.z;
		constant += other.constant;
		Weight += other.Weight;
	}

	readonly float At( Vector3 point )
	{
		var alongX = (x + xy * point.Y) * 2 + xx * point.X;
		var alongY = (y + yz * point.Z) * 2 + yy * point.Y;
		var alongZ = (z + xz * point.X) * 2 + zz * point.Z;
		return constant + alongX * point.X + alongY * point.Y + alongZ * point.Z;
	}

	/// <summary>The squared distance from a point to the planes, on average.</summary>
	public readonly float ErrorOf( Vector3 point ) => MathF.Abs( At( point ) ) * (Weight == 0 ? 0 : 1 / Weight);

	/// <summary>How far off numbers are if they're these at a point, squared and added up over the area.</summary>
	public readonly float ErrorOf( Vector3 point, ReadOnlySpan<float> attributes, ReadOnlySpan<Vector4> gradients )
	{
		var error = At( point );
		for ( var i = 0; i < attributes.Length; i++ )
		{
			ref readonly var gradient = ref gradients[i];
			var expected = point.X * gradient.X + point.Y * gradient.Y + point.Z * gradient.Z + gradient.W;
			error += attributes[i] * (attributes[i] * Weight - 2 * expected);
		}
		return MathF.Abs( error );
	}

	/// <summary>Makes a vector 1 long unless it's 0, and returns how long it was.</summary>
	static float Normalize( ref Vector3 vector )
	{
		var length = MathF.Sqrt( Dot( vector, vector ) );
		if ( length > 0 ) vector /= length;
		return length;
	}

	public static float Dot( Vector3 a, Vector3 b ) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

	public static Vector3 Cross( Vector3 a, Vector3 b ) => new( a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X );
}
