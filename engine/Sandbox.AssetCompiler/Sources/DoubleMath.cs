namespace Sandbox.AssetCompiler.Sources;

/// <summary>Files are turned to the engine's axes in doubles: long chains of transforms need them, and FBX has them.</summary>
readonly record struct Double3( double X, double Y, double Z )
{
	public static readonly Double3 One = new( 1, 1, 1 );

	public double Length => Math.Sqrt( Dot( this, this ) );

	public Double3 Normal => Length is > 0 and var length ? this * (1 / length) : default;

	public double this[int axis] => axis switch { 0 => X, 1 => Y, _ => Z };

	public static Double3 operator +( Double3 a, Double3 b ) => new( a.X + b.X, a.Y + b.Y, a.Z + b.Z );
	public static Double3 operator -( Double3 a, Double3 b ) => new( a.X - b.X, a.Y - b.Y, a.Z - b.Z );
	public static Double3 operator -( Double3 a ) => new( -a.X, -a.Y, -a.Z );
	public static Double3 operator *( Double3 a, Double3 b ) => new( a.X * b.X, a.Y * b.Y, a.Z * b.Z );
	public static Double3 operator *( Double3 a, double b ) => new( a.X * b, a.Y * b, a.Z * b );

	public static double Dot( Double3 a, Double3 b ) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
	public static Double3 Cross( Double3 a, Double3 b ) => new( a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X );

	public Vector3 ToVector3() => new( (float)X, (float)Y, (float)Z );
}

/// <summary>The order Euler angles are applied in, as FBX numbers them.</summary>
enum RotationOrder { XYZ, XZY, YZX, YXZ, ZXY, ZYX, Spheric }

readonly record struct DoubleRotation( double X, double Y, double Z, double W )
{
	public static readonly DoubleRotation Identity = new( 0, 0, 0, 1 );

	public DoubleRotation Inverse => new( -X, -Y, -Z, W );

	/// <summary><paramref name="b"/>, then <paramref name="a"/>.</summary>
	public static DoubleRotation operator *( DoubleRotation a, DoubleRotation b ) => new(
		a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
		a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
		a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
		a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z );

	public static Double3 operator *( DoubleRotation q, Double3 v )
	{
		var axis = new Double3( q.X, q.Y, q.Z );
		var t = Double3.Cross( axis, v ) * 2;
		return v + t * q.W + Double3.Cross( axis, t );
	}

	/// <summary>The axes an order turns around, first to last, and whether they go around the same way as XYZ.</summary>
	static (int First, int Middle, int Last, double Sign) Axes( RotationOrder order ) => order switch
	{
		RotationOrder.XYZ => (0, 1, 2, 1),
		RotationOrder.XZY => (0, 2, 1, -1),
		RotationOrder.YZX => (1, 2, 0, 1),
		RotationOrder.YXZ => (1, 0, 2, -1),
		RotationOrder.ZXY => (2, 0, 1, 1),
		_ => (2, 1, 0, -1),
	};

	double this[int axis] => axis switch { 0 => X, 1 => Y, _ => Z };

	public static DoubleRotation FromEuler( Double3 degrees, RotationOrder order )
	{
		if ( order >= RotationOrder.Spheric || degrees == default ) return Identity;

		var (first, middle, last, _) = Axes( order );
		return Around( last, degrees[last] ) * Around( middle, degrees[middle] ) * Around( first, degrees[first] );
	}

	static DoubleRotation Around( int axis, double degrees )
	{
		var (sin, cos) = Math.SinCos( degrees * (Math.PI / 360) );
		return new( axis == 0 ? sin : 0, axis == 1 ? sin : 0, axis == 2 ? sin : 0, cos );
	}

	public Double3 ToEuler( RotationOrder order )
	{
		if ( order >= RotationOrder.Spheric ) return default;

		var (first, middle, last, sign) = Axes( order );
		var angles = (Span<double>)stackalloc double[3];
		var sin = 2 * (W * this[middle] - sign * this[first] * this[last]);
		if ( Math.Abs( sin ) < 0.999999999 )
		{
			angles[middle] = Math.Asin( sin );
			angles[last] = Math.Atan2( 2 * (W * this[last] + sign * this[first] * this[middle]), 2 * (W * W + this[first] * this[first]) - 1 );
			angles[first] = Math.Atan2( 2 * (W * this[first] + sign * this[middle] * this[last]), 2 * (W * W + this[last] * this[last]) - 1 );
		}
		else
		{
			angles[middle] = Math.CopySign( Math.PI / 2, sin );
			angles[last] = Math.Atan2( -2 * sign * sin * (W * this[first] - sign * this[middle] * this[last]), 2 * sin * (W * this[middle] + sign * this[first] * this[last]) );
		}
		return new Double3( angles[0], angles[1], angles[2] ) * (180 / Math.PI);
	}

	public static DoubleRotation Slerp( DoubleRotation a, DoubleRotation b, double t )
	{
		var dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
		var sign = dot < 0 ? -1.0 : 1.0;
		var angle = Math.Acos( Math.Min( Math.Abs( dot ), 1 ) );
		if ( angle <= 1e-12 ) return a;

		var scale = 1 / Math.Sin( angle );
		var from = Math.Sin( (1 - t) * angle ) * scale;
		var to = Math.Sin( t * angle ) * scale * sign;
		return new DoubleRotation( from * a.X + to * b.X, from * a.Y + to * b.Y, from * a.Z + to * b.Z, from * a.W + to * b.W ).Normalized();
	}

	public DoubleRotation Normalized()
	{
		var length = Math.Sqrt( X * X + Y * Y + Z * Z + W * W );
		return length > 0 ? new( X / length, Y / length, Z / length, W / length ) : Identity;
	}

	public Rotation ToRotation() => new( (float)X, (float)Y, (float)Z, (float)W );
}

/// <summary>Where three axes and the origin go: columns of a matrix that transforms column vectors.</summary>
readonly record struct DoubleMatrix( Double3 X, Double3 Y, Double3 Z, Double3 Origin )
{
	public static readonly DoubleMatrix Identity = new( new( 1, 0, 0 ), new( 0, 1, 0 ), new( 0, 0, 1 ), default );

	public double Determinant => Double3.Dot( X, Double3.Cross( Y, Z ) );

	public static DoubleMatrix From( Double3 position, DoubleRotation rotation, Double3 scale ) => new(
		rotation * new Double3( scale.X, 0, 0 ), rotation * new Double3( 0, scale.Y, 0 ), rotation * new Double3( 0, 0, scale.Z ), position );

	/// <summary>An FBX matrix: 16 numbers, column by column.</summary>
	public static DoubleMatrix From( ReadOnlySpan<double> m ) => new( new( m[0], m[1], m[2] ), new( m[4], m[5], m[6] ), new( m[8], m[9], m[10] ), new( m[12], m[13], m[14] ) );

	public Double3 Direction( Double3 v ) => X * v.X + Y * v.Y + Z * v.Z;

	public Double3 Point( Double3 v ) => Direction( v ) + Origin;

	public static DoubleMatrix operator *( DoubleMatrix a, DoubleMatrix b ) => new( a.Direction( b.X ), a.Direction( b.Y ), a.Direction( b.Z ), a.Point( b.Origin ) );

	public DoubleMatrix Scaled( Double3 scale ) => new( X * scale.X, Y * scale.Y, Z * scale.Z, Origin );

	/// <summary>Turns normals the way this turns surfaces, but not to unit length.</summary>
	public DoubleMatrix ForNormals()
	{
		var sign = Determinant >= 0 ? 1 : -1;
		return new( Double3.Cross( Y, Z ) * sign, Double3.Cross( Z, X ) * sign, Double3.Cross( X, Y ) * sign, default );
	}

	public (Double3 Position, DoubleRotation Rotation, Double3 Scale) Decompose()
	{
		var scale = new Double3( X.Length, Y.Length, Z.Length );
		var x = X.Normal;
		var y = Y.Normal;
		var z = Z.Normal;

		// A mirrored matrix isn't a rotation until one of its axes is turned back
		if ( Determinant < 0 ) x = -x;

		DoubleRotation rotation;
		var trace = x.X + y.Y + z.Z;
		if ( trace > 0 ) rotation = new( y.Z - z.Y, z.X - x.Z, x.Y - y.X, 1 + trace );
		else if ( x.X > y.Y && x.X > z.Z ) rotation = new( 1 + x.X - y.Y - z.Z, y.X + x.Y, z.X + x.Z, y.Z - z.Y );
		else if ( y.Y > z.Z ) rotation = new( y.X + x.Y, 1 - x.X + y.Y - z.Z, z.Y + y.Z, z.X - x.Z );
		else rotation = new( z.X + x.Z, z.Y + y.Z, 1 - x.X - y.Y + z.Z, x.Y - y.X );
		return (Origin, rotation.Normalized(), scale);
	}

	/// <summary>Only where it is and which way it faces.</summary>
	public DoubleMatrix Rigid
	{
		get
		{
			var (position, rotation, _) = Decompose();
			return From( position, rotation, Double3.One );
		}
	}

	/// <summary>The inverse of one that's <see cref="Rigid"/>.</summary>
	public DoubleMatrix RigidInverse
	{
		get
		{
			var x = new Double3( X.X, Y.X, Z.X );
			var y = new Double3( X.Y, Y.Y, Z.Y );
			var z = new Double3( X.Z, Y.Z, Z.Z );
			return new( x, y, z, -(x * Origin.X + y * Origin.Y + z * Origin.Z) );
		}
	}

	public Transform ToTransform()
	{
		var (position, rotation, _) = Decompose();
		return new( position.ToVector3(), rotation.ToRotation() );
	}
}

/// <summary>A position and a rotation, for formats that keep transforms as those.</summary>
readonly record struct DoubleTransform( Double3 Position, DoubleRotation Rotation )
{
	public static readonly DoubleTransform Identity = new( default, DoubleRotation.Identity );

	/// <summary><paramref name="b"/>, which is relative to <paramref name="a"/>, in what that's relative to.</summary>
	public static DoubleTransform operator *( DoubleTransform a, DoubleTransform b ) => new( a.Position + a.Rotation * b.Position, a.Rotation * b.Rotation );

	public Transform ToTransform() => new( Position.ToVector3(), Rotation.Normalized().ToRotation() );
}
