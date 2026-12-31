namespace Sandbox.AssetCompiler.Sounds;

/// <summary>Measures how loud a sound is to the ear (ITU-R BS.1770, EBU R 128).</summary>
static class Loudness
{
	/// <summary>The quietest a level is said to be, in dB.</summary>
	const float Quietest = -90;

	const float QuietestGain = .000032f;

	public static float ToGain( float level ) => level <= Quietest ? 0 : MathF.Pow( 10, level / 20 );

	public static float ToLevel( float gain ) => gain <= QuietestGain ? Quietest : 20 * MathF.Log10( gain );

	/// <summary>
	/// The loudness of a whole sound in LUFS, without its quiet parts. One that's too short, quiet or low in rate for that has its
	/// average level instead.
	/// </summary>
	public static float Measure( float[] samples, int channels, int rate )
	{
		var tenth = (rate + 5) / 10;
		var frames = samples.Length / channels;

		// Lower rates don't have the frequencies it weighs
		var blocks = rate < 4000 ? 0 : frames / tenth - 3;
		if ( blocks > 0 )
		{
			var energies = new double[blocks + 3];
			// What's behind counts for more, and low effects and channels nobody has a place for don't
			var behind = channels switch { 4 => 2, 5 => 3, _ => 4 };
			for ( var channel = 0; channel < Math.Min( channels, 6 ); channel++ )
			{
				if ( channels > 5 && channel == 3 ) continue;
				Weigh( samples, channels, channel, rate, tenth, energies, channel >= behind ? 1.41 : 1 );
			}
			if ( Gate( energies, tenth ) is { } loudness ) return loudness;
		}

		var sum = 0.0;
		for ( var i = 0; i < frames; i++ )
		{
			var loudest = 0f;
			for ( var channel = 0; channel < channels; channel++ ) loudest = Math.Max( loudest, samples[i * channels + channel] * samples[i * channels + channel] );
			sum += loudest;
		}
		return ToLevel( (float)Math.Sqrt( sum / frames ) );
	}

	/// <summary>Adds up a channel's energy in each tenth of a second, with frequencies weighed as they're heard.</summary>
	static void Weigh( float[] samples, int channels, int channel, int rate, int tenth, double[] energies, double weight )
	{
		// What a head does to highs, then less of the lows
		var k = Math.Tan( Math.PI * 1681.974450955533 / rate );
		const double Q = .7071752369554196;
		var high = Math.Pow( 10, 3.999843853973347 / 20 );
		var band = Math.Pow( high, .4996667741545416 );
		var a0 = 1 + k / Q + k * k;
		var (b0, b1, b2) = ((high + band * k / Q + k * k) / a0, 2 * (k * k - high) / a0, (high - band * k / Q + k * k) / a0);
		var (a1, a2) = (2 * (k * k - 1) / a0, (1 - k / Q + k * k) / a0);

		k = Math.Tan( Math.PI * 38.13547087602444 / rate );
		const double LowQ = .5003270373238773;
		a0 = 1 + k / LowQ + k * k;
		var (c1, c2) = (2 * (k * k - 1) / a0, (1 - k / LowQ + k * k) / a0);

		var (x1, x2, y1, y2, z1, z2) = (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
		for ( var block = 0; block < energies.Length; block++ )
		{
			var sum = 0.0;
			for ( var i = block * tenth; i < (block + 1) * tenth; i++ )
			{
				var x = (double)samples[i * channels + channel];
				var y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
				var z = y - 2 * y1 + y2 - c1 * z1 - c2 * z2;
				(x2, x1, y2, y1, z2, z1) = (x1, x, y1, y, z1, z);
				sum += z * z;
			}
			energies[block] += weight * sum;
			if ( Math.Abs( z1 ) < 1e-30 ) (z1, z2) = (0, 0);
			if ( Math.Abs( y1 ) < 1e-30 ) (y1, y2) = (0, 0);
		}
	}

	/// <summary>The average of what isn't far quieter than the rest, 400 ms at a time.</summary>
	static float? Gate( double[] tenths, int tenth )
	{
		var blocks = new double[tenths.Length - 3];
		for ( var i = 0; i < blocks.Length; i++ ) blocks[i] = (tenths[i] + tenths[i + 1] + tenths[i + 2] + tenths[i + 3]) / (4.0 * tenth);

		var gate = Math.Pow( 10, (-70 + .691) / 10 );
		for ( var pass = 0; pass < 2; pass++ )
		{
			var (sum, count) = (0.0, 0);
			foreach ( var energy in blocks )
			{
				if ( energy < gate ) continue;
				sum += energy;
				count++;
			}
			if ( count == 0 ) return null;
			if ( pass == 1 ) return (float)(10 * Math.Log10( sum / count ) - .691);
			gate = Math.Max( gate, sum / count / 10 );
		}
		return null;
	}
}
