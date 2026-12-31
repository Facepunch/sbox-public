using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>A type 4 cosine transform of <paramref name="size"/> values.</summary>
sealed class CosineTransform
{
	readonly int size;
	readonly Fourier fourier;
	readonly float[] twiddleReal;
	readonly float[] twiddleImaginary;
	readonly float[] real;
	readonly float[] imaginary;

	public CosineTransform( int size )
	{
		this.size = size;
		var half = size / 2;
		fourier = new Fourier( half );
		real = new float[half];
		imaginary = new float[half];
		twiddleReal = new float[half];
		twiddleImaginary = new float[half];
		for ( var i = 0; i < half; i++ )
		{
			var angle = -Math.PI * (8 * i + 1) / (8 * size);
			twiddleReal[i] = (float)Math.Cos( angle );
			twiddleImaginary[i] = (float)Math.Sin( angle );
		}
	}

	/// <summary>Transforms <paramref name="values"/> in place, through a complex transform of half the size.</summary>
	public void Run( Span<float> values, float scale )
	{
		values = values[..size];
		for ( var i = 0; i < real.Length; i++ )
		{
			var a = values[2 * i] * scale;
			var b = values[size - 1 - 2 * i] * scale;
			real[i] = a * twiddleReal[i] - b * twiddleImaginary[i];
			imaginary[i] = a * twiddleImaginary[i] + b * twiddleReal[i];
		}
		fourier.Transform( real, imaginary );
		for ( var i = 0; i < real.Length; i++ )
		{
			var a = real[i];
			var b = imaginary[i];
			values[2 * i] = a * twiddleReal[i] - b * twiddleImaginary[i];
			values[size - 1 - 2 * i] = -(a * twiddleImaginary[i] + b * twiddleReal[i]);
		}
	}
}

/// <summary>A complex Fourier transform of a size with no factors but 2, 3, 4 and 5.</summary>
sealed class Fourier
{
	/// <summary>One pass, which joins transforms of <c>Stride</c> into ones <c>Radix</c> times as long.</summary>
	readonly record struct Pass( int Radix, int Stride, int Count, float[] Cosines, float[] Sines );

	readonly int size;
	readonly Pass[] passes;
	readonly float[] otherReal;
	readonly float[] otherImaginary;

	public Fourier( int size )
	{
		this.size = size;
		otherReal = new float[size];
		otherImaginary = new float[size];

		// The odd ones first: the wider the stride, the more of a pass is done at once
		var factors = new List<int>();
		var left = size;
		foreach ( var radix in (ReadOnlySpan<int>)[5, 3, 2, 4] )
		{
			while ( radix switch { 2 => BitOperations.TrailingZeroCount( left ) % 2 == 1, _ => left % radix == 0 } )
			{
				factors.Add( radix );
				left /= radix;
			}
		}
		if ( left != 1 ) throw new ArgumentException( $"Can't transform {size} values" );

		passes = new Pass[factors.Count];
		var stride = 1;
		for ( var i = 0; i < passes.Length; i++ )
		{
			var radix = factors[i];
			var count = size / (stride * radix);
			var cosines = new float[(radix - 1) * stride];
			var sines = new float[(radix - 1) * stride];
			for ( var j = 1; j < radix; j++ )
			{
				for ( var k = 0; k < stride; k++ )
				{
					var angle = -2 * Math.PI * j * k / (stride * radix);
					cosines[(j - 1) * stride + k] = (float)Math.Cos( angle );
					sines[(j - 1) * stride + k] = (float)Math.Sin( angle );
				}
			}
			passes[i] = new Pass( radix, stride, count, cosines, sines );
			stride *= radix;
		}
	}

	public void Transform( float[] real, float[] imaginary )
	{
		var (fromReal, fromImaginary, toReal, toImaginary) = (real, imaginary, otherReal, otherImaginary);
		foreach ( var pass in passes )
		{
			Run( pass, fromReal, fromImaginary, toReal, toImaginary );
			(fromReal, fromImaginary, toReal, toImaginary) = (toReal, toImaginary, fromReal, fromImaginary);
		}
		if ( fromReal == real ) return;
		fromReal.AsSpan( 0, size ).CopyTo( real );
		fromImaginary.AsSpan( 0, size ).CopyTo( imaginary );
	}

	static void Run( in Pass pass, float[] fromReal, float[] fromImaginary, float[] toReal, float[] toImaginary )
	{
		var (radix, stride, count, cosines, sines) = pass;
		Span<Vector<float>> wideReal = stackalloc Vector<float>[5];
		Span<Vector<float>> wideImaginary = stackalloc Vector<float>[5];
		Span<float> oneReal = stackalloc float[5];
		Span<float> oneImaginary = stackalloc float[5];
		var apart = count * stride;
		for ( var block = 0; block < count; block++ )
		{
			var from = block * stride;
			var to = block * radix * stride;
			var k = 0;
			for ( ; k <= stride - Vector<float>.Count; k += Vector<float>.Count )
			{
				wideReal[0] = new Vector<float>( fromReal, from + k );
				wideImaginary[0] = new Vector<float>( fromImaginary, from + k );
				for ( var j = 1; j < radix; j++ )
				{
					var a = new Vector<float>( fromReal, from + k + j * apart );
					var b = new Vector<float>( fromImaginary, from + k + j * apart );
					var c = new Vector<float>( cosines, (j - 1) * stride + k );
					var s = new Vector<float>( sines, (j - 1) * stride + k );
					wideReal[j] = a * c - b * s;
					wideImaginary[j] = a * s + b * c;
				}
				Join( radix, wideReal, wideImaginary );
				for ( var j = 0; j < radix; j++ )
				{
					wideReal[j].CopyTo( toReal, to + k + j * stride );
					wideImaginary[j].CopyTo( toImaginary, to + k + j * stride );
				}
			}
			for ( ; k < stride; k++ )
			{
				oneReal[0] = fromReal[from + k];
				oneImaginary[0] = fromImaginary[from + k];
				for ( var j = 1; j < radix; j++ )
				{
					var a = fromReal[from + k + j * apart];
					var b = fromImaginary[from + k + j * apart];
					var c = cosines[(j - 1) * stride + k];
					var s = sines[(j - 1) * stride + k];
					oneReal[j] = a * c - b * s;
					oneImaginary[j] = a * s + b * c;
				}
				Join( radix, oneReal, oneImaginary );
				for ( var j = 0; j < radix; j++ )
				{
					toReal[to + k + j * stride] = oneReal[j];
					toImaginary[to + k + j * stride] = oneImaginary[j];
				}
			}
		}
	}

	static void Join( int radix, Span<Vector<float>> real, Span<Vector<float>> imaginary )
	{
		switch ( radix )
		{
			case 2:
				(real[0], real[1]) = (real[0] + real[1], real[0] - real[1]);
				(imaginary[0], imaginary[1]) = (imaginary[0] + imaginary[1], imaginary[0] - imaginary[1]);
				break;
			case 4:
				var (r0, r1, r2, r3) = (real[0] + real[2], real[0] - real[2], real[1] + real[3], real[1] - real[3]);
				var (i0, i1, i2, i3) = (imaginary[0] + imaginary[2], imaginary[0] - imaginary[2], imaginary[1] + imaginary[3], imaginary[1] - imaginary[3]);
				(real[0], real[1], real[2], real[3]) = (r0 + r2, r1 + i3, r0 - r2, r1 - i3);
				(imaginary[0], imaginary[1], imaginary[2], imaginary[3]) = (i0 + i2, i1 - r3, i0 - i2, i1 + r3);
				break;
			case 3:
				{
					var half = new Vector<float>( .5f );
					var sine = new Vector<float>( .8660254037844386f );
					var (sum, sumI) = (real[1] + real[2], imaginary[1] + imaginary[2]);
					var (off, offI) = ((real[1] - real[2]) * sine, (imaginary[1] - imaginary[2]) * sine);
					var (mid, midI) = (real[0] - sum * half, imaginary[0] - sumI * half);
					(real[0], real[1], real[2]) = (real[0] + sum, mid + offI, mid - offI);
					(imaginary[0], imaginary[1], imaginary[2]) = (imaginary[0] + sumI, midI - off, midI + off);
					break;
				}
			default:
				{
					var c1 = new Vector<float>( .30901699437494745f );
					var c2 = new Vector<float>( -.8090169943749475f );
					var s1 = new Vector<float>( .9510565162951535f );
					var s2 = new Vector<float>( .5877852522924731f );
					var (a, ai) = (real[1] + real[4], imaginary[1] + imaginary[4]);
					var (b, bi) = (real[2] + real[3], imaginary[2] + imaginary[3]);
					var (c, ci) = (real[1] - real[4], imaginary[1] - imaginary[4]);
					var (d, di) = (real[2] - real[3], imaginary[2] - imaginary[3]);
					var (m, mi) = (real[0] + a * c1 + b * c2, imaginary[0] + ai * c1 + bi * c2);
					var (n, ni) = (real[0] + a * c2 + b * c1, imaginary[0] + ai * c2 + bi * c1);
					var (u, ui) = (c * s1 + d * s2, ci * s1 + di * s2);
					var (v, vi) = (c * s2 - d * s1, ci * s2 - di * s1);
					real[0] += a + b;
					imaginary[0] += ai + bi;
					(real[1], real[4], real[2], real[3]) = (m + ui, m - ui, n + vi, n - vi);
					(imaginary[1], imaginary[4], imaginary[2], imaginary[3]) = (mi - u, mi + u, ni - v, ni + v);
					break;
				}
		}
	}

	static void Join( int radix, Span<float> real, Span<float> imaginary )
	{
		Span<Vector<float>> wideReal = stackalloc Vector<float>[5];
		Span<Vector<float>> wideImaginary = stackalloc Vector<float>[5];
		for ( var i = 0; i < radix; i++ ) (wideReal[i], wideImaginary[i]) = (new( real[i] ), new( imaginary[i] ));
		Join( radix, wideReal, wideImaginary );
		for ( var i = 0; i < radix; i++ ) (real[i], imaginary[i]) = (wideReal[i][0], wideImaginary[i][0]);
	}
}
