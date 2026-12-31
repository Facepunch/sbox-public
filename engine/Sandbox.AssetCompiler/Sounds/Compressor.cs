namespace Sandbox.AssetCompiler.Sounds;

/// <summary>
/// Turns down what's louder than a threshold, by a ratio of how much louder it is. A high ratio makes it a limiter.
/// Times are in seconds, and levels in dB.
/// </summary>
/// <param name="Knee">How wide the range is that the ratio sets in over.</param>
/// <param name="Lookahead">How long before a loud sound it starts turning down.</param>
readonly record struct Compressor( float Threshold, float Ratio, float Attack, float Release, float Knee, float Lookahead )
{
	public void Apply( float[] samples, int channels, int rate )
	{
		var frames = samples.Length / channels;
		if ( frames == 0 ) return;
		var ahead = (int)Math.Clamp( Lookahead * rate + .5f, 0, 100 * (float)rate );
		var peaks = new float[frames];
		for ( var i = 0; i < frames; i++ ) peaks[i] = Vectors.Peak( samples.AsSpan( i * channels, channels ) );

		var attack = Rate( Attack, rate );
		var release = Rate( Release, rate );
		var change = 0f;

		// What it's turned down by at the start is what the sound there would have made it
		for ( var i = 0; i < Math.Min( ahead, frames ); i++ ) change = Follow( change, peaks[i], attack, release );
		for ( var i = 0; i < frames; i++ )
		{
			change = Follow( change, peaks[Math.Min( i + ahead, frames - 1 )], attack, release );
			var gain = Loudness.ToGain( change );
			for ( var channel = 0; channel < channels; channel++ ) samples[i * channels + channel] *= gain;
		}
	}

	/// <summary>How much of a change is left after a sample, for nine tenths of it to happen in <paramref name="time"/>.</summary>
	static float Rate( float time, int rate ) => time > 0 ? MathF.Exp( -MathF.Log( 9 ) / (rate * time) ) : 0;

	float Follow( float change, float peak, float attack, float release )
	{
		var wanted = Change( Loudness.ToLevel( peak ) );
		var rest = wanted <= change ? attack : release;
		return rest * change + (1 - rest) * wanted;
	}

	float Change( float level )
	{
		var over = level - Threshold;
		if ( over <= -.5f * Knee ) return 0;
		if ( over > .5f * Knee ) return over / Ratio - over;
		over += .5f * Knee;
		return .5f / Knee * (1 / Ratio - 1) * over * over;
	}
}
