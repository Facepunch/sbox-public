using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>SILK's arithmetic, which is in whole numbers so that every decoder remembers the same sound.</summary>
static class FixedPoint
{
	/// <summary>The product with a number's low 16 bits, over 65536.</summary>
	public static int Mul16( int a, int b ) => (int)((long)a * (short)b >> 16);

	/// <summary>The product over 65536.</summary>
	public static int Mul( int a, int b ) => (int)((long)a * b >> 16);

	/// <summary>The product over 2^32.</summary>
	public static int High( int a, int b ) => (int)((long)a * b >> 32);

	public static int Round( int x, int bits ) => bits == 1 ? (x >> 1) + (x & 1) : (x >> bits - 1) + 1 >> 1;

	public static long Round( long x, int bits ) => bits == 1 ? (x >> 1) + (x & 1) : (x >> bits - 1) + 1 >> 1;

	public static short To16( int x ) => (short)Math.Clamp( x, short.MinValue, short.MaxValue );

	public static int To32( long x ) => (int)Math.Clamp( x, int.MinValue, int.MaxValue );

	/// <summary><c>(1 &lt;&lt; bits) / b</c>, nearly.</summary>
	public static int Inverse( int b, int bits )
	{
		var room = BitOperations.LeadingZeroCount( (uint)Math.Abs( b ) ) - 1;
		var full = b << room;
		var inverse = (int.MaxValue >> 2) / (full >> 16);
		var error = (1 << 29) - Mul16( full, inverse ) << 3;
		return Shift( (inverse << 16) + Mul( error, inverse ), 61 - room - bits );
	}

	/// <summary><c>(a &lt;&lt; bits) / b</c>, nearly.</summary>
	public static int Divide( int a, int b, int bits )
	{
		var roomA = BitOperations.LeadingZeroCount( (uint)Math.Abs( a ) ) - 1;
		var roomB = BitOperations.LeadingZeroCount( (uint)Math.Abs( b ) ) - 1;
		var (fullA, fullB) = (a << roomA, b << roomB);
		var inverse = (int.MaxValue >> 2) / (fullB >> 16);
		var result = Mul16( fullA, inverse );
		fullA -= High( fullB, result ) << 3;
		return Shift( result + Mul16( fullA, inverse ), 29 + roomA - roomB - bits );
	}

	static int Shift( int x, int right ) => right switch
	{
		>= 32 => 0,
		>= 0 => x >> right,
		_ => To32( (long)x << Math.Min( 31, -right ) ),
	};

	/// <summary>2 to the power of <paramref name="x"/> / 128.</summary>
	public static int Power( int x )
	{
		if ( x < 0 ) return 0;
		if ( x >= 3967 ) return int.MaxValue;
		var whole = 1 << (x >> 7);
		var part = x & 127;
		part += Mul16( part * (128 - part), -174 );
		return x < 2048 ? whole + (whole * part >> 7) : whole + (whole >> 7) * part;
	}
}
