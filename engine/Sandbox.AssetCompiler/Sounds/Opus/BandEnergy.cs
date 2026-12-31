namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// Codes how loud each band is, as powers of two from its usual level: roughly first, by how it differs from what the last
/// frame and the band below suggest, then more finely.
/// </summary>
static class BandEnergy
{
	const int Bands = CeltMode.Bands;

	/// <summary>The least likely a value can be, out of 32768.</summary>
	const int Least = 1;

	/// <summary>How many values either way are sure to be possible.</summary>
	const int Always = 16;

	/// <summary>A number that's likely 0, and less likely the further it is from it. What's written can be closer to it than what was asked for.</summary>
	static int Falling( RangeCoder coder, int value, int zero, int decay )
	{
		var share = zero;
		var low = 0;
		var first = (32768 - Least * 2 * Always - zero) * (16384 - decay) >> 15;
		if ( coder.Encoding )
		{
			if ( value != 0 )
			{
				var sign = value < 0 ? -1 : 0;
				var size = Math.Abs( value );
				low = zero;
				share = first;
				var i = 1;
				for ( ; share > 0 && i < size; i++ )
				{
					share *= 2;
					low += share + 2 * Least;
					share = share * decay >> 15;
				}
				if ( share == 0 )
				{
					var most = (32768 - low + Least - 1 - sign) >> 1;
					var beyond = Math.Min( size - i, most - 1 );
					low += (2 * beyond + 1 + sign) * Least;
					share = Math.Min( Least, 32768 - low );
					value = (i + beyond + sign) ^ sign;
				}
				else
				{
					share += Least;
					low += share & ~sign;
				}
			}
			coder.Encode( (uint)low, (uint)(low + share), 32768 );
			return value;
		}

		var at = (int)coder.Decode( 32768 );
		value = 0;
		if ( at >= share )
		{
			value++;
			low = share;
			share = first + Least;
			while ( share > Least && at >= low + 2 * share )
			{
				share *= 2;
				low += share;
				share = ((share - 2 * Least) * decay >> 15) + Least;
				value++;
			}
			if ( share <= Least )
			{
				var beyond = (at - low) >> 1;
				value += beyond;
				low += 2 * beyond * Least;
			}
			if ( at < low + share ) value = -value;
			else low += share;
		}
		coder.Accept( (uint)low, (uint)Math.Min( low + share, 32768 ), 32768 );
		return value;
	}

	/// <summary>One band's step, in as many bits as there are left for it.</summary>
	static int Step( RangeCoder coder, int value, int band, ReadOnlySpan<byte> model, int budget )
	{
		var left = budget - coder.Tell;
		if ( left >= 15 )
		{
			var at = 2 * Math.Min( band, 20 );
			return Falling( coder, value, model[at] << 7, model[at + 1] << 6 );
		}
		if ( left >= 2 )
		{
			value = Math.Clamp( value, -1, 1 );
			var symbol = coder.Symbol( 2 * value ^ (value < 0 ? -1 : 0), CeltMode.SmallEnergy, 2 );
			return symbol >> 1 ^ -(symbol & 1);
		}
		if ( left >= 1 ) return coder.Flag( value < 0, 1 ) ? -1 : 0;
		return -1;
	}

	static ReadOnlySpan<byte> Model( int size, bool alone ) => CeltMode.EnergyModel.Slice( (size * 2 + (alone ? 1 : 0)) * 42, 42 );

	/// <summary>Reads rough energies into <paramref name="energies"/>, which has the last frame's.</summary>
	public static void DecodeRough( RangeCoder coder, int start, int end, Span<float> energies, bool alone, int channels, int size )
	{
		var model = Model( size, alone );
		var fromLast = alone ? 0 : CeltMode.EnergyFromLast[size];
		var fromBelow = alone ? CeltMode.EnergyFromBelowAlone : CeltMode.EnergyFromBelow[size];
		Span<float> below = [0, 0];
		for ( var i = start; i < end; i++ )
		{
			for ( var channel = 0; channel < channels; channel++ )
			{
				var step = Step( coder, 0, i, model, coder.Storage * 8 );
				ref var energy = ref energies[i + channel * Bands];
				energy = fromLast * Math.Max( -9, energy ) + below[channel] + step;
				below[channel] += step - fromBelow * step;
			}
		}
	}

	/// <summary>
	/// Writes rough energies. <paramref name="known"/> has the last frame's and gets what a decoder will, and
	/// <paramref name="error"/> how much more there is to it. Returns how far it had to go off for want of bits.
	/// </summary>
	public static int EncodeRough( RangeCoder coder, int start, int end, ReadOnlySpan<float> energies, Span<float> known, Span<float> error, bool alone, int channels, int size, int budget, float mostDecay )
	{
		if ( coder.Tell + 3 <= budget ) coder.Flag( alone, 3 );
		var model = Model( size, alone );
		var fromLast = alone ? 0 : CeltMode.EnergyFromLast[size];
		var fromBelow = alone ? CeltMode.EnergyFromBelowAlone : CeltMode.EnergyFromBelow[size];
		var off = 0;
		Span<float> below = [0, 0];
		for ( var i = start; i < end; i++ )
		{
			for ( var channel = 0; channel < channels; channel++ )
			{
				var at = i + channel * Bands;
				var energy = energies[at];
				var last = Math.Max( -9, known[at] );
				var difference = energy - fromLast * last - below[channel];
				var step = (int)MathF.Floor( .5f + difference );

				// Falling too fast would be heard in the last frame's fade
				var least = Math.Max( -28, known[at] ) - mostDecay;
				if ( step < 0 && energy < least ) step = Math.Min( 0, step + (int)(least - energy) );
				var wanted = step;

				var left = budget - coder.Tell - 3 * channels * (end - i);
				if ( i != start && left < 30 )
				{
					if ( left < 24 ) step = Math.Min( 1, step );
					if ( left < 16 ) step = Math.Max( -1, step );
				}
				step = Step( coder, step, i, model, budget );
				off += Math.Abs( wanted - step );
				error[at] = difference - step;
				known[at] = fromLast * last + below[channel] + step;
				below[channel] += step - fromBelow * step;
			}
		}
		return off;
	}

	/// <summary>Codes each band's fine energy. Writing, <paramref name="error"/> is what's left to code.</summary>
	public static void CodeFine( RangeCoder coder, int start, int end, Span<float> energies, Span<float> error, ReadOnlySpan<int> bits, int channels )
	{
		for ( var i = start; i < end; i++ )
		{
			if ( bits[i] <= 0 ) continue;
			var steps = 1 << bits[i];
			for ( var channel = 0; channel < channels; channel++ )
			{
				var at = i + channel * Bands;
				var step = coder.Encoding ? Math.Clamp( (int)MathF.Floor( (error[at] + .5f) * steps ), 0, steps - 1 ) : 0;
				step = (int)coder.Bits( (uint)step, bits[i] );
				var offset = (step + .5f) / steps - .5f;
				energies[at] += offset;
				if ( coder.Encoding ) error[at] -= offset;
			}
		}
	}

	/// <summary>Uses bits nothing else needed for one more bit of bands' energy, the ones that would gain most first.</summary>
	public static void CodeRest( RangeCoder coder, int start, int end, Span<float> energies, Span<float> error, BitAllocation allocation, int left, int channels )
	{
		foreach ( var later in (ReadOnlySpan<bool>)[false, true] )
		{
			for ( var i = start; i < end && left >= channels; i++ )
			{
				if ( allocation.Fine[i] >= CeltMode.MaxFineBits || allocation.FineLater[i] != later ) continue;
				for ( var channel = 0; channel < channels; channel++ )
				{
					var at = i + channel * Bands;
					var up = coder.Bits( coder.Encoding && error[at] >= 0 ? 1u : 0, 1 );
					var offset = (up - .5f) / (2 << allocation.Fine[i]);
					energies[at] += offset;
					if ( coder.Encoding ) error[at] -= offset;
					left--;
				}
			}
		}
	}
}
