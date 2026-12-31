using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Codes the shape of a band as a number of unit pulses spread over its coefficients, with signs.</summary>
sealed class PulseCoder
{
	/// <summary>The longest band, or part of one: the last in the longest frame.</summary>
	public const int LongestBand = 176;

	const int Rows = 16;
	const int Columns = LongestBand + 4;

	/// <summary>
	/// How many ways there are to place pulses in coefficients when the first is taken as positive and there is one. It's the
	/// same with the two swapped, so rows go by the smaller. What doesn't fit 32 bits is never coded.
	/// </summary>
	static readonly uint[] ways = CreateWays();

	readonly int[] pulses = new int[LongestBand];
	readonly float[] sizes = new float[LongestBand + 8];
	readonly float[] doubled = new float[LongestBand + 8];
	readonly bool[] negative = new bool[LongestBand];

	static uint[] CreateWays()
	{
		var table = new uint[Rows * Columns];
		table[0] = 1;
		for ( var row = 1; row < Rows; row++ )
		{
			for ( var column = 1; column < Columns; column++ )
			{
				ulong sum = table[row * Columns + column - 1];
				sum += table[(row - 1) * Columns + column];
				sum += table[(row - 1) * Columns + column - 1];
				table[row * Columns + column] = (uint)Math.Min( sum, uint.MaxValue );
			}
		}
		return table;
	}

	static uint Ways( int coefficients, int pulses ) =>
		ways[Math.Min( coefficients, pulses ) * Columns + Math.Max( coefficients, pulses )];

	static uint All( int coefficients, int pulses ) => Ways( coefficients, pulses ) + Ways( coefficients, pulses + 1 );

	/// <summary>Spreads pulses out between coefficients, or undoes it, so few pulses don't sound like tones.</summary>
	static void Rotate( Span<float> x, bool undo, int blocks, int count, int spread )
	{
		if ( 2 * count >= x.Length || spread == 0 ) return;
		var factor = spread switch { 1 => 15, 2 => 10, _ => 5 };
		var gain = (float)x.Length / (x.Length + factor * count);
		var theta = .5f * gain * gain;
		var cosine = MathF.Cos( .5f * MathF.PI * theta );
		var sine = MathF.Cos( .5f * MathF.PI * (1 - theta) );

		var far = 0;
		if ( x.Length >= 8 * blocks )
		{
			far = 1;
			while ( (far * far + far) * blocks + (blocks >> 2) < x.Length ) far++;
		}
		var length = x.Length / blocks;
		for ( var i = 0; i < blocks; i++ )
		{
			var block = x.Slice( i * length, length );
			if ( undo )
			{
				if ( far > 0 ) Rotate( block, far, sine, cosine );
				Rotate( block, 1, cosine, sine );
			}
			else
			{
				Rotate( block, 1, cosine, -sine );
				if ( far > 0 ) Rotate( block, far, sine, -cosine );
			}
		}
	}

	static void Rotate( Span<float> x, int stride, float cosine, float sine )
	{
		for ( var i = 0; i < x.Length - stride; i++ )
		{
			var (a, b) = (x[i], x[i + stride]);
			x[i + stride] = cosine * b + sine * a;
			x[i] = cosine * a - sine * b;
		}
		for ( var i = x.Length - 2 * stride - 1; i >= 0; i-- )
		{
			var (a, b) = (x[i], x[i + stride]);
			x[i + stride] = cosine * b + sine * a;
			x[i] = cosine * a - sine * b;
		}
	}

	/// <summary>
	/// Finds the pulses closest to <paramref name="x"/> in shape and writes them. Returns which blocks got any.
	/// <paramref name="x"/> becomes what a decoder makes of them if <paramref name="keep"/>, or is left as anything.
	/// </summary>
	public uint Encode( RangeCoder coder, Span<float> x, int count, int spread, int blocks, float gain, bool keep )
	{
		Rotate( x, false, blocks, count, spread );
		var energy = Search( x, count );
		coder.Uniform( Index( x.Length ), All( x.Length, count ) );
		if ( keep )
		{
			Scale( x, energy, gain );
			Rotate( x, true, blocks, count, spread );
		}
		return Filled( x.Length, blocks );
	}

	public uint Decode( RangeCoder coder, Span<float> x, int count, int spread, int blocks, float gain )
	{
		var energy = Place( x.Length, count, coder.Uniform( 0, All( x.Length, count ) ) );
		Scale( x, energy, gain );
		Rotate( x, true, blocks, count, spread );
		return Filled( x.Length, blocks );
	}

	void Scale( Span<float> x, float energy, float gain )
	{
		var scale = gain / MathF.Sqrt( energy );
		for ( var i = 0; i < x.Length; i++ ) x[i] = scale * pulses[i];
	}

	uint Filled( int length, int blocks )
	{
		if ( blocks <= 1 ) return 1;
		var filled = 0u;
		var each = length / blocks;
		for ( var i = 0; i < blocks; i++ )
		{
			if ( pulses.AsSpan( i * each, each ).ContainsAnyExcept( 0 ) ) filled |= 1u << i;
		}
		return filled;
	}

	/// <summary>Places pulses one at a time where they bring the shape closest, after the ones any good choice has.</summary>
	float Search( Span<float> x, int count )
	{
		var length = x.Length;
		var sum = 0f;
		for ( var i = 0; i < length; i++ )
		{
			negative[i] = x[i] < 0;
			sizes[i] = Math.Abs( x[i] );
			sum += sizes[i];
			pulses[i] = 0;
			doubled[i] = 0;
		}
		// Past the end nothing is ever the best place
		for ( var i = length; i < length + 8; i++ ) (sizes[i], doubled[i]) = (-1e9f, 0);

		var match = 0f;
		var energy = 0f;
		var left = count;
		if ( count > length / 2 )
		{
			if ( !(sum > 1e-15f && sum < 64) )
			{
				sizes.AsSpan( 0, length ).Clear();
				sizes[0] = 1;
				sum = 1;
			}
			var scale = (count + .8f) / sum;
			for ( var i = 0; i < length; i++ )
			{
				var many = (int)(scale * sizes[i]);
				pulses[i] = many;
				energy += (float)many * many;
				match += sizes[i] * many;
				doubled[i] = 2 * many;
				left -= many;
			}
		}
		if ( left > length + 3 )
		{
			energy += (float)left * left + left * doubled[0];
			pulses[0] += left;
			left = 0;
		}

		var lanes = Vector<float>.Count <= 8 ? Vector<float>.Count : 1;
		for ( ; left > 0; left-- )
		{
			energy += 1;
			var best = 0;
			if ( lanes > 1 && length >= 8 )
			{
				var bestScore = new Vector<float>( -1 );
				var bestAt = Vector<int>.Zero;
				var at = Vector<int>.Indices;
				var wideMatch = new Vector<float>( match );
				var wideEnergy = new Vector<float>( energy );
				for ( var i = 0; i < length; i += lanes )
				{
					var with = Vector.Max( wideMatch + new Vector<float>( sizes, i ), Vector<float>.Zero );
					var score = with * with / (wideEnergy + new Vector<float>( doubled, i ));
					var better = Vector.GreaterThan( score, bestScore );
					bestScore = Vector.ConditionalSelect( better, score, bestScore );
					bestAt = Vector.ConditionalSelect( better, at, bestAt );
					at += new Vector<int>( lanes );
				}
				var top = bestScore[0];
				best = bestAt[0];
				for ( var i = 1; i < lanes; i++ )
				{
					if ( bestScore[i] > top || bestScore[i] == top && bestAt[i] < best ) (top, best) = (bestScore[i], bestAt[i]);
				}
			}
			else
			{
				var (bestNumber, bestDivisor) = (-1f, 1f);
				for ( var i = 0; i < length; i++ )
				{
					var with = match + sizes[i];
					var number = with * with;
					var divisor = energy + doubled[i];
					if ( bestDivisor * number > divisor * bestNumber ) (bestNumber, bestDivisor, best) = (number, divisor, i);
				}
			}
			match += sizes[best];
			energy += doubled[best];
			doubled[best] += 2;
			pulses[best]++;
		}
		for ( var i = 0; i < length; i++ )
		{
			if ( negative[i] ) pulses[i] = -pulses[i];
		}
		return energy;
	}

	/// <summary>Which of all the ways to place them these pulses are.</summary>
	uint Index( int length )
	{
		var at = length - 1;
		var index = pulses[at] < 0 ? 1u : 0;
		var count = Math.Abs( pulses[at] );
		while ( at-- > 0 )
		{
			index += Ways( length - at, count );
			count += Math.Abs( pulses[at] );
			if ( pulses[at] < 0 ) index += Ways( length - at, count + 1 );
		}
		return index;
	}

	/// <summary>The pulses for an index. Returns their energy.</summary>
	float Place( int length, int count, uint index )
	{
		var energy = 0f;
		var at = 0;
		for ( var left = length; left > 1; left-- )
		{
			// Negative ones come after all the others
			var negatives = Ways( left, count + 1 );
			var isNegative = index >= negatives;
			if ( isNegative ) index -= negatives;
			var before = count;
			uint first;
			while ( (first = Ways( left, count )) > index ) count--;
			index -= first;
			var many = before - count;
			pulses[at++] = isNegative ? -many : many;
			energy += (float)many * many;
		}
		pulses[at] = index != 0 ? -count : count;
		return energy + (float)count * count;
	}
}
