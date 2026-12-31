namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// Listens for what makes a sound harder or easier to code than its energies say: steady tones, how it changes over time,
/// and how high it goes. Works at 24 kHz on 30 ms at a time.
/// </summary>
sealed class Tonality
{
	const int Bands = 18;
	const int Bins = 240;
	const int Transform = 480;
	const int Remembered = 8;

	/// <summary>Bands the leaks between them are worked out for, with the lowest the others don't cover.</summary>
	public const int LeakBands = Bands + 1;

	static ReadOnlySpan<byte> Edges => [4, 8, 12, 16, 20, 24, 28, 32, 40, 48, 56, 64, 80, 96, 112, 136, 160, 192, 240];

	readonly int channels;
	readonly float[] window = new float[Bins];
	readonly Fourier fourier = new( Transform );
	readonly float[] real = new float[Transform];
	readonly float[] imaginary = new float[Transform];
	readonly float[] sound = new float[Transform + Bins];
	readonly float[] tones = new float[Bins];
	readonly float[] tonesNow = new float[Bins];
	readonly float[] noises = new float[Bins];
	readonly float[] powers = new float[Bins];
	readonly float[] angles = new float[Bins];
	readonly float[] turns = new float[Bins];
	readonly float[] unsteady = new float[Bins];
	readonly float[] lastTones = new float[Bands];
	readonly float[] history = new float[Remembered * Bands];
	readonly float[] lowest = new float[Bands];
	readonly float[] highest = new float[Bands];
	readonly float[] usual = new float[Bands + 1];
	readonly int[] bandwidths = new int[7];
	float last1, last2, last3;
	float lastTonality;
	int count;
	int at;

	/// <summary>Whether there was anything to say. The rest isn't meant to be used otherwise.</summary>
	public bool Valid { get; private set; }

	/// <summary>From 0 for noise to 1 for tones.</summary>
	public float Tonal { get; private set; }

	/// <summary>Positive when tones are high.</summary>
	public float Slope { get; private set; }

	/// <summary>From 0 for something steady and quiet to 1.</summary>
	public float Activity { get; private set; }

	/// <summary>How many bands there's sound in.</summary>
	public int Bandwidth { get; private set; }

	/// <summary>Less than 1 when most of the sound is higher than any pitch.</summary>
	public float PitchRatio { get; private set; }

	/// <summary>More bits bands need for what leaks into or out of them, as powers of two.</summary>
	public float[] Leaks { get; } = new float[LeakBands];

	public Tonality( int channels )
	{
		this.channels = channels;
		for ( var i = 0; i < Bins; i++ )
		{
			var sine = Math.Sin( .5 * Math.PI * (i + 1) / Bins );
			window[i] = (float)(sine * sine);
		}
	}

	/// <summary>Listens to the next 20 ms, which can be less at the end.</summary>
	public void Listen( ReadOnlySpan<float> samples )
	{
		sound.AsSpan( Transform ).CopyTo( sound );
		var high = Halve( samples, sound.AsSpan( Bins, Transform ) );
		if ( Vectors.Peak( sound ) <= 1f / (1 << 24) ) return;

		for ( var i = 0; i < Bins; i++ )
		{
			real[i] = window[i] * sound[i];
			imaginary[i] = window[i] * sound[Bins + i];
			real[Transform - 1 - i] = window[i] * sound[Transform - 1 - i];
			imaginary[Transform - 1 - i] = window[i] * sound[Transform + Bins - 1 - i];
		}
		fourier.Transform( real, imaginary );
		Vectors.Scale( real, 1f / Transform, real );
		Vectors.Scale( imaginary, 1f / Transform, imaginary );

		FindTones();
		Measure( high );
	}

	/// <summary>Mixes to mono at half the rate, and returns the energy of the half of the spectrum that's lost.</summary>
	float Halve( ReadOnlySpan<float> samples, Span<float> result )
	{
		const float First = .6074371f, Second = .15063f;
		var scale = 1f / channels;
		var energy = 0.0;
		for ( var i = 0; i < result.Length; i++ )
		{
			var (even, odd) = (0f, 0f);
			var from = 2 * i * channels;
			if ( from + 2 * channels <= samples.Length )
			{
				for ( var channel = 0; channel < channels; channel++ )
				{
					even += samples[from + channel];
					odd += samples[from + channels + channel];
				}
			}
			even = even * scale + 1e-30f;
			odd = odd * scale + 1e-30f;

			var step = First * (even - last1);
			var low = last1 + step;
			var high = low;
			last1 = even + step;
			step = Second * (odd - last2);
			low += last2 + step;
			last2 = odd + step;
			step = Second * (-odd - last3);
			high += last3 + step;
			last3 = -odd + step;
			energy += (double)high * high;
			result[i] = .5f * low;
		}
		return (float)energy;
	}

	/// <summary>A tone's phase turns at a steady rate. Two transforms at once are 10 ms apart, so each frame has two steps of it.</summary>
	void FindTones()
	{
		const float Turn = (float)(.5 / Math.PI);
		const float Steep = (float)(40 * 16 * Math.PI * Math.PI * Math.PI * Math.PI);
		for ( var i = 1; i < Bins; i++ )
		{
			var j = Transform - i;
			powers[i] = real[i] * real[i] + real[j] * real[j] + imaginary[i] * imaginary[i] + imaginary[j] * imaginary[j];
			var angle1 = Turn * MathF.Atan2( imaginary[i] - imaginary[j], real[i] + real[j] );
			var angle2 = Turn * MathF.Atan2( real[j] - real[i], imaginary[i] + imaginary[j] );
			var turn1 = angle1 - angles[i];
			var turn2 = angle2 - angle1;
			var change1 = turn1 - turns[i];
			var change2 = turn2 - turn1;
			change1 -= MathF.Round( change1 );
			change2 -= MathF.Round( change2 );
			noises[i] = Math.Abs( change1 ) + Math.Abs( change2 );
			change1 *= change1;
			change1 *= change1;
			change2 *= change2;
			change2 *= change2;
			tones[i] = 1 / (1 + Steep * .25f * (unsteady[i] + change1 + 2 * change2)) - .015f;
			tonesNow[i] = 1 / (1 + Steep * change2) - .015f;
			(angles[i], turns[i], unsteady[i]) = (angle2, turn2, change2);
		}
		for ( var i = 2; i < Bins - 1; i++ )
		{
			var now = Math.Min( tonesNow[i], Math.Max( tonesNow[i - 1], tonesNow[i + 1] ) );
			tones[i] = .9f * Math.Max( tones[i], now - .1f );
		}
	}

	void Measure( float high )
	{
		Span<float> energies = stackalloc float[Bands];
		Span<float> logs = stackalloc float[Bands + 1];
		Span<float> tonalities = stackalloc float[Bands];
		var first = 4 * (real[0] * real[0] + imaginary[0] * imaginary[0]);
		for ( var i = 1; i < 4; i++ ) first += powers[i];
		logs[0] = .5f * MathF.Log2( first + 1e-10f );

		var (noisiness, relative, sum, most, slope) = (0f, 0f, 0f, 0f, 0f);
		var now = history.AsSpan( at * Bands, Bands );
		at = (at + 1) % Remembered;
		for ( var b = 0; b < Bands; b++ )
		{
			var (energy, tonal, noise) = (0f, 0f, 0f);
			for ( var i = (int)Edges[b]; i < Edges[b + 1]; i++ )
			{
				energy += powers[i];
				tonal += powers[i] * Math.Max( 0, tones[i] );
				noise += powers[i] * 2 * (.5f - noises[i]);
			}
			energies[b] = now[b] = energy;
			noisiness += noise / (1e-15f + energy);
			var log = MathF.Log( energy + 1e-10f );
			logs[b + 1] = .5f * MathF.Log2( energy + 1e-10f );
			relative += Track( b, log );

			var (roots, all) = (0f, 0f);
			for ( var i = 0; i < Remembered; i++ )
			{
				roots += MathF.Sqrt( history[i * Bands + b] );
				all += history[i * Bands + b];
			}
			var steady = Math.Min( .99f, roots / MathF.Sqrt( 1e-15f + Remembered * all ) );
			steady *= steady;
			steady *= steady;
			var tonality = Math.Max( tonal / (1e-15f + energy), steady * lastTones[b] );

			// The loudest half of the bands says how tonal it is
			sum += tonality;
			if ( b >= 9 ) sum -= tonalities[b - 9];
			tonalities[b] = tonality;
			most = Math.Max( most, (1 + .03f * (b - Bands)) * sum );
			slope += tonality * (b - 8);
			lastTones[b] = tonality;
		}
		FindLeaks( logs );
		FindBandwidth( energies, high );

		if ( count < 10 ) relative = .5f * Bands;
		noisiness /= Bands;
		Activity = noisiness + (1 - noisiness) * relative / Bands;
		Tonal = lastTonality = Math.Max( most / 9, lastTonality * .8f );
		Slope = slope / 64;
		Valid = true;
		count++;
	}

	/// <summary>Where a band is between the quietest and loudest it's been, which slowly close in on it.</summary>
	float Track( int b, float log )
	{
		if ( count == 0 ) lowest[b] = highest[b] = log;
		if ( highest[b] > lowest[b] + 7.5f )
		{
			if ( highest[b] - log > log - lowest[b] ) highest[b] -= .01f;
			else lowest[b] += .01f;
		}
		if ( log > highest[b] )
		{
			highest[b] = log;
			lowest[b] = Math.Max( log - 15, lowest[b] );
		}
		else if ( log < lowest[b] )
		{
			lowest[b] = log;
			highest[b] = Math.Min( log + 15, highest[b] );
		}
		return (log - lowest[b]) / (1e-5f + highest[b] - lowest[b]);
	}

	/// <summary>Bands beside much louder ones have to be coded with what leaks from those in them.</summary>
	void FindLeaks( ReadOnlySpan<float> logs )
	{
		const float Offset = 2.5f, Fall = .5f;
		Span<float> from = stackalloc float[LeakBands];
		Span<float> to = stackalloc float[LeakBands];
		from[0] = logs[0];
		to[0] = logs[0] - Offset;
		for ( var b = 1; b < LeakBands; b++ )
		{
			var slope = Fall * (Edges[b] - Edges[b - 1]);
			from[b] = Math.Min( from[b - 1] + slope, logs[b] );
			to[b] = Math.Max( to[b - 1] - slope, logs[b] - Offset );
		}
		for ( var b = Bands - 2; b >= 0; b-- )
		{
			var slope = Fall * (Edges[b + 1] - Edges[b]);
			from[b] = Math.Min( from[b + 1] + slope, from[b] );
			to[b] = Math.Max( to[b + 1] - slope, to[b] );
		}
		for ( var b = 0; b < LeakBands; b++ )
			Leaks[b] = Math.Min( 4, Math.Max( 0, to[b] - logs[b] ) + Math.Max( 0, logs[b] - (from[b] + Offset) ) );
	}

	/// <summary>The last band there's sound in that isn't just what leaks from lower ones, or too quiet to matter.</summary>
	void FindBandwidth( ReadOnlySpan<float> energies, float high )
	{
		// 16 bits' noise is far above this, so only what's really empty is left out
		const float Floor = 5.7e-4f / (1 << 16) * (5.7e-4f / (1 << 16));
		var keep = count <= 1 ? 0 : 1 - 1f / Math.Min( 100, 1 + count );
		var last = bandwidths[0];
		var (bandwidth, loudest, mask, masked) = (0, 0f, 0f, 0u);
		var (pitched, unpitched) = (0f, 0f);
		for ( var b = 0; b < Bands; b++ )
		{
			var energy = energies[b];
			var width = Edges[b + 1] - Edges[b];
			loudest = Math.Max( loudest, energy );
			if ( Edges[b] < 64 ) pitched += energy;
			else unpitched += energy;
			usual[b] = Math.Max( keep * usual[b], energy );
			if ( energy * 1e9f > loudest && (Math.Max( energy, usual[b] ) > 3 * Floor * width || energy > Floor * width) ) bandwidth = b + 1;
			if ( energy < (last >= b + 1 ? .01f : .05f) * mask ) masked |= 1u << b;
			mask = Math.Max( .05f * mask, energy );
		}

		// What's above 12 kHz isn't in the spectrum, only its energy, with a little of what's below
		high *= 1f / (60 * 60);
		unpitched += high;
		usual[Bands] = Math.Max( keep * usual[Bands], high );
		var ratio = last == 20 ? 10 : 30;
		if ( Math.Max( high, usual[Bands] ) > 3 * ratio * Floor * 160 || high > ratio * Floor * 160 ) bandwidth = 20;
		if ( high < (last == 20 ? .01f : .05f) * mask ) masked |= 1u << Bands;
		PitchRatio = unpitched > pitched ? pitched / unpitched : 1;

		if ( bandwidth == 20 && (masked >> Bands & 1) != 0 ) bandwidth -= 2;
		else if ( bandwidth > 0 && bandwidth <= Bands && (masked >> (bandwidth - 1) & 1) != 0 ) bandwidth--;
		if ( count <= 2 ) bandwidth = 20;
		bandwidths.AsSpan( 0, bandwidths.Length - 1 ).CopyTo( bandwidths.AsSpan( 1 ) );
		bandwidths[0] = bandwidth;
		Bandwidth = bandwidths.Max();
	}
}
