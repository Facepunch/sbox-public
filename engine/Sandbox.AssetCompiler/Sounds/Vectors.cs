using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>Arithmetic on runs of samples.</summary>
static class Vectors
{
	public static float Dot( ReadOnlySpan<float> a, ReadOnlySpan<float> b )
	{
		b = b[..a.Length];
		var wide = Vector<float>.Zero;
		var i = 0;
		for ( ; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count ) wide += new Vector<float>( a[i..] ) * new Vector<float>( b[i..] );
		var sum = Vector.Sum( wide );
		for ( ; i < a.Length; i++ ) sum += a[i] * b[i];
		return sum;
	}

	public static void Scale( ReadOnlySpan<float> x, float scale, Span<float> result )
	{
		result = result[..x.Length];
		var i = 0;
		for ( ; i <= x.Length - Vector<float>.Count; i += Vector<float>.Count ) (new Vector<float>( x[i..] ) * scale).CopyTo( result[i..] );
		for ( ; i < x.Length; i++ ) result[i] = x[i] * scale;
	}

	/// <summary>The farthest any sample is from silence.</summary>
	public static float Peak( ReadOnlySpan<float> x )
	{
		var wide = Vector<float>.Zero;
		var i = 0;
		for ( ; i <= x.Length - Vector<float>.Count; i += Vector<float>.Count ) wide = Vector.Max( wide, Vector.Abs( new Vector<float>( x[i..] ) ) );
		var peak = 0f;
		for ( var j = 0; j < Vector<float>.Count; j++ ) peak = Math.Max( peak, wide[j] );
		for ( ; i < x.Length; i++ ) peak = Math.Max( peak, Math.Abs( x[i] ) );
		return peak;
	}
}
