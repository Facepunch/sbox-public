namespace Sandbox.ConvexHulls;

/// <summary>The sum of squared distances from planes, each with a weight, as a function of a point.</summary>
readonly record struct Quadric( float XX, float XY, float XZ, float X, float YY, float YZ, float Y, float ZZ, float Z, float Constant )
{
	public static Quadric operator +( Quadric a, Quadric b ) => new(
		a.XX + b.XX, a.XY + b.XY, a.XZ + b.XZ, a.X + b.X, a.YY + b.YY, a.YZ + b.YZ, a.Y + b.Y, a.ZZ + b.ZZ, a.Z + b.Z, a.Constant + b.Constant );

	public static Quadric FromPlane( FacePlane plane, float weight )
	{
		var (n, d, twice) = (plane.Normal, -plane.Offset, weight * 2);
		return new( n.x * n.x * weight, n.x * n.y * twice, n.x * n.z * twice, n.x * d * twice, n.y * n.y * weight,
			n.y * n.z * twice, n.y * d * twice, n.z * n.z * weight, n.z * d * twice, d * d * weight );
	}

	public float At( Vector3 p ) => Constant + p.x * p.x * XX + p.x * p.y * XY + p.x * p.z * XZ + p.x * X
		+ p.y * p.y * YY + p.y * p.z * YZ + p.y * Y + p.z * p.z * ZZ + p.z * Z;

	/// <summary>Where it's the least, or a point that's far away when that's a whole line or plane of them.</summary>
	public Vector3 Minimum
	{
		get
		{
			// Cholesky decomposition. It's often nearly flat, so results depend on how each step rounds.
			static float Root( float square ) => MathF.Max( MathF.Sqrt( MathF.Max( square, 0 ) ), 1e-8f );

			var (xy, xz, yz) = (XY * 0.5f, XZ * 0.5f, YZ * 0.5f);
			var root0 = Root( XX );
			var l10 = xy / root0;
			var root1 = Root( YY - l10 * l10 );
			var l20 = xz / root0;
			var l21 = (yz - l20 * l10) / root1;
			var root2 = Root( ZZ - l20 * l20 - l21 * l21 );
			var (inverse0, inverse1, inverse2) = (1 / root0, 1 / root1, 1 / root2);

			var a = inverse0 * (X * -0.5f);
			var b = inverse1 * (Y * -0.5f - l10 * a);
			var c = inverse2 * (Z * -0.5f - l20 * a - l21 * b);
			var z = inverse2 * c;
			var y = inverse1 * (b - l21 * z);
			return new Vector3( inverse0 * (a - l20 * z - l10 * y), y, z );
		}
	}
}
