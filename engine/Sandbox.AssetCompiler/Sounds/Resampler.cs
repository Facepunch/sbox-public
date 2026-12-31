namespace Sandbox.AssetCompiler.Sounds;

/// <summary>
/// Changes how many samples a second a sound has. Frequencies are kept to 90% of what both rates can hold, and what the new
/// one can't is taken out rather than turned into others.
/// </summary>
static class Resampler
{
	/// <summary>How far the filter reaches either way, in periods of the lower rate.</summary>
	const int Reach = 64;

	/// <summary>Where the filter is half way down, so that it's all the way down at the lower rate's highest frequency.</summary>
	const double Middle = .95;

	/// <summary>Rates that need more places between two samples than this get what's between the closest two.</summary>
	const int MostPhases = 1024;

	const int Batch = 8192;

	/// <summary>
	/// Makes <paramref name="count"/> samples of each channel. When there's more to make than <paramref name="samples"/>
	/// has, what follows is silence, or continues from <paramref name="loopStart"/> if that isn't negative.
	/// </summary>
	public static float[] Resample( float[] samples, int channels, int from, int to, int count, int loopStart = -1, CancellationToken token = default )
	{
		var frames = samples.Length / channels;
		var result = new float[count * channels];
		if ( from == to )
		{
			for ( var i = 0; i < count && Source( i, frames, loopStart ) is >= 0 and var at; i++ )
				samples.AsSpan( at * channels, channels ).CopyTo( result.AsSpan( i * channels ) );
			return result;
		}

		var divisor = Gcd( from, to );
		var (up, down) = ((long)to / divisor, (long)from / divisor);
		var phases = (int)Math.Min( up, MostPhases );
		var ratio = Math.Min( 1, (double)to / from );
		var half = (int)Math.Ceiling( Reach / ratio );
		var kernels = CreateKernels( phases, half, ratio * Middle );
		var needed = (int)((count - 1) * down / up) + 2 * half;
		for ( var channel = 0; channel < channels; channel++ )
		{
			var input = new float[needed + 1];
			for ( var i = half - 1; i < input.Length && Source( i - (half - 1), frames, loopStart ) is >= 0 and var at; i++ )
				input[i] = samples[at * channels + channel];

			var c = channel;
			Parallel.For( 0, (count + Batch - 1) / Batch, new ParallelOptions { CancellationToken = token }, batch =>
			{
				for ( var i = batch * Batch; i < Math.Min( count, (batch + 1) * Batch ); i++ )
				{
					var position = i * down;
					var x = input.AsSpan( (int)(position / up), 2 * half );
					var phase = Math.DivRem( position % up * phases, up, out var rest );
					var value = Vectors.Dot( kernels.AsSpan( (int)phase * 2 * half, 2 * half ), x );
					if ( rest != 0 )
					{
						var next = Vectors.Dot( kernels.AsSpan( (int)(phase + 1) * 2 * half, 2 * half ), x );
						value += (next - value) * rest / up;
					}
					result[i * channels + c] = value;
				}
			} );
		}
		return result;
	}

	/// <summary>Which sample plays at <paramref name="at"/>, or -1 once the sound is over.</summary>
	static int Source( int at, int frames, int loopStart )
	{
		if ( at < frames ) return at;
		return loopStart < 0 ? -1 : loopStart + (at - frames) % (frames - loopStart);
	}

	static int Gcd( int a, int b )
	{
		while ( b != 0 ) (a, b) = (b, a % b);
		return a;
	}

	/// <summary>A filter for each place between two samples, and for the next sample's.</summary>
	static float[] CreateKernels( int phases, int half, double cutoff )
	{
		// Keeps what's taken out 100 dB down
		const double Beta = 10.06;
		var kernels = new float[(phases + 1) * 2 * half];
		var scale = 1 / Bessel( Beta );
		Parallel.For( 0, phases + 1, phase =>
		{
			var kernel = kernels.AsSpan( phase * 2 * half, 2 * half );
			var sum = 0.0;
			for ( var i = 0; i < kernel.Length; i++ )
			{
				var x = i - (half - 1) - (double)phase / phases;
				var part = x / half;
				if ( Math.Abs( part ) >= 1 ) continue;
				var angle = Math.PI * cutoff * x;
				var value = (angle == 0 ? 1 : Math.Sin( angle ) / angle) * Bessel( Beta * Math.Sqrt( 1 - part * part ) ) * scale;
				kernel[i] = (float)value;
				sum += value;
			}
			Vectors.Scale( kernel, (float)(1 / sum), kernel );
		} );
		return kernels;
	}

	static double Bessel( double x )
	{
		var (sum, term) = (1.0, 1.0);
		for ( var i = 1; term > sum * 1e-16; i++ )
		{
			var half = x / (2 * i);
			term *= half * half;
			sum += term;
		}
		return sum;
	}
}
