namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Finds the period a sound repeats with, and how strongly it does.</summary>
sealed class PitchFinder
{
	public const int LongestPeriod = 1024;
	public const int ShortestPeriod = 15;

	const int Count = CeltMode.LongestFrame / 2;
	const int Longest = LongestPeriod / 2;
	const int Shortest = ShortestPeriod / 2;

	/// <summary>Periods shorter than this are only found as fractions of longer ones: what's close together is always alike.</summary>
	const int Searched = LongestPeriod - 3 * ShortestPeriod;

	readonly float[] low = new float[Longest + Count];
	readonly float[] lowest = new float[(Count + Searched / 2) / 2 + 1];
	readonly float[] lowestNow = new float[Count / 2];
	readonly float[] matches = new float[Searched / 2];
	readonly float[] energies = new float[Longest + 1];

	/// <summary>
	/// The period of the frame at <paramref name="at"/> in <paramref name="sound"/>, which has at least the longest period
	/// before it. The last frame's period and gain make the same pitch again more likely.
	/// </summary>
	public (int Period, float Gain) Find( float[][] sound, int at, int lastPeriod, float lastGain )
	{
		Flatten( sound, at - LongestPeriod );
		return Shorten( Search(), lastPeriod, lastGain );
	}

	/// <summary>Halves the rate, and evens out the spectrum so formants aren't taken for a pitch.</summary>
	void Flatten( float[][] sound, int from )
	{
		Array.Clear( low );
		foreach ( var channel in sound )
		{
			var x = channel.AsSpan( from, low.Length * 2 );
			low[0] += .25f * x[1] + .5f * x[0];
			for ( var i = 1; i < low.Length; i++ ) low[i] += .25f * (x[2 * i - 1] + x[2 * i + 1]) + .5f * x[2 * i];
		}

		Span<float> alike = stackalloc float[5];
		for ( var i = 0; i < 5; i++ ) alike[i] = Vectors.Dot( low.AsSpan( i ), low );
		alike[0] *= 1.0001f;
		for ( var i = 1; i < 5; i++ ) alike[i] -= alike[i] * (.008f * i) * (.008f * i);

		Span<float> predictor = stackalloc float[4];
		Predict( alike, predictor );
		var fade = 1f;
		foreach ( ref var one in predictor ) one *= fade *= .9f;

		const float Zero = .8f;
		var (a, b, c, d, e) = (predictor[0] + Zero, predictor[1] + Zero * predictor[0], predictor[2] + Zero * predictor[1], predictor[3] + Zero * predictor[2], Zero * predictor[3]);
		var (x1, x2, x3, x4, x5) = (0f, 0f, 0f, 0f, 0f);
		foreach ( ref var x in low.AsSpan() )
		{
			var now = x;
			x = now + a * x1 + b * x2 + c * x3 + d * x4 + e * x5;
			(x5, x4, x3, x2, x1) = (x4, x3, x2, x1, now);
		}
	}

	static void Predict( ReadOnlySpan<float> alike, Span<float> predictor )
	{
		predictor.Clear();
		var error = alike[0];
		if ( error <= 1e-10f ) return;
		for ( var i = 0; i < predictor.Length; i++ )
		{
			var sum = alike[i + 1];
			for ( var j = 0; j < i; j++ ) sum += predictor[j] * alike[i - j];
			var reflection = -sum / error;
			predictor[i] = reflection;
			for ( var j = 0; j < (i + 1) >> 1; j++ )
			{
				var (p, q) = (predictor[j], predictor[i - 1 - j]);
				predictor[j] = p + reflection * q;
				predictor[i - 1 - j] = q + reflection * p;
			}
			error -= reflection * reflection * error;
			if ( error <= .001f * alike[0] ) return;
		}
	}

	int Search()
	{
		var now = low.AsSpan( Longest, Count );
		for ( var i = 0; i < lowestNow.Length; i++ ) lowestNow[i] = now[2 * i];
		for ( var i = 0; i < lowest.Length; i++ ) lowest[i] = low[2 * i];

		var few = matches.AsSpan( 0, Searched / 4 );
		for ( var i = 0; i < few.Length; i++ ) few[i] = Vectors.Dot( lowestNow, lowest.AsSpan( i ) );
		var (first, second) = Best( few, lowest, lowestNow.Length );

		// Then closely around the best two
		for ( var i = 0; i < matches.Length; i++ )
		{
			var near = Math.Abs( i - 2 * first ) <= 2 || Math.Abs( i - 2 * second ) <= 2;
			matches[i] = near ? Math.Max( -1, Vectors.Dot( now, low.AsSpan( i ) ) ) : 0;
		}
		(first, _) = Best( matches, low, Count );
		var offset = first > 0 && first < matches.Length - 1 ? Lean( matches[first - 1], matches[first], matches[first + 1] ) : 0;
		return LongestPeriod - (2 * first - offset);
	}

	/// <summary>Which way a peak leans, by the values beside it.</summary>
	static int Lean( float before, float at, float after )
	{
		if ( after - before > .7f * (at - before) ) return 1;
		return before - after > .7f * (at - after) ? -1 : 0;
	}

	/// <summary>The two places that match best for how loud they are.</summary>
	static (int First, int Second) Best( ReadOnlySpan<float> matches, ReadOnlySpan<float> sound, int count )
	{
		var energy = 1 + Vectors.Dot( sound[..count], sound );
		var (first, second) = (0, 1);
		var (match1, match2) = (-1f, -1f);
		var (energy1, energy2) = (0f, 0f);
		for ( var i = 0; i < matches.Length; i++ )
		{
			if ( matches[i] > 0 )
			{
				var match = matches[i] * 1e-12f;
				match *= match;
				if ( match * energy2 > match2 * energy )
				{
					if ( match * energy1 > match1 * energy )
					{
						(second, match2, energy2) = (first, match1, energy1);
						(first, match1, energy1) = (i, match, energy);
					}
					else (second, match2, energy2) = (i, match, energy);
				}
			}
			energy = Math.Max( 1, energy + sound[i + count] * sound[i + count] - sound[i] * sound[i] );
		}
		return (first, second);
	}

	/// <summary>What repeats with a period does with twice it, so looks whether a fraction of what was found is as good.</summary>
	(int Period, float Gain) Shorten( int found, int lastPeriod, float lastGain )
	{
		ReadOnlySpan<byte> alsoTry = [0, 0, 3, 2, 3, 2, 5, 2, 3, 2, 3, 2, 5, 2, 3, 2];
		found = Math.Min( found / 2, Longest - 1 );
		lastPeriod /= 2;
		var now = low.AsSpan( Longest, Count );
		var energy = Vectors.Dot( now, now );
		var sum = energy;
		energies[0] = energy;
		for ( var i = 1; i <= Longest; i++ )
		{
			sum += low[Longest - i] * low[Longest - i] - low[Longest + Count - i] * low[Longest + Count - i];
			energies[i] = Math.Max( 0, sum );
		}

		var period = found;
		var match = Vectors.Dot( now, low.AsSpan( Longest - found ) );
		var other = energies[found];
		var gain = match / MathF.Sqrt( 1 + energy * other );
		var foundGain = gain;
		for ( var k = 2; k <= 15; k++ )
		{
			var one = (2 * found + k) / (2 * k);
			if ( one < Shortest ) break;
			var two = k == 2
				? one + found > Longest ? found : found + one
				: (2 * alsoTry[k] * found + k) / (2 * k);
			var oneMatch = .5f * (Vectors.Dot( now, low.AsSpan( Longest - one ) ) + Vectors.Dot( now, low.AsSpan( Longest - two ) ));
			var oneEnergy = .5f * (energies[one] + energies[two]);
			var oneGain = oneMatch / MathF.Sqrt( 1 + energy * oneEnergy );

			var apart = Math.Abs( one - lastPeriod );
			var same = apart <= 1 ? lastGain : apart <= 2 && 5 * k * k < found ? .5f * lastGain : 0;
			var enough = one < 2 * Shortest ? Math.Max( .5f, .9f * foundGain - same )
				: one < 3 * Shortest ? Math.Max( .4f, .85f * foundGain - same )
				: Math.Max( .3f, .7f * foundGain - same );
			if ( oneGain > enough ) (match, other, period, gain) = (oneMatch, oneEnergy, one, oneGain);
		}

		match = Math.Max( 0, match );
		gain = Math.Min( gain, other <= match ? 1 : match / (other + 1) );
		var lean = Lean( Vectors.Dot( now, low.AsSpan( Longest - (period - 1) ) ), Vectors.Dot( now, low.AsSpan( Longest - period ) ), Vectors.Dot( now, low.AsSpan( Longest - (period + 1) ) ) );
		return (Math.Clamp( 2 * period + lean, ShortestPeriod, LongestPeriod - 2 ), gain);
	}
}
