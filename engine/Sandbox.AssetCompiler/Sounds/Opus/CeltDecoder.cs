namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Decodes CELT, which codes music and everything above 8 kHz.</summary>
sealed class CeltDecoder
{
	const int Bands = CeltMode.Bands;
	const int Overlap = CeltMode.Overlap;

	/// <summary>How much of what came before is kept, for the pitch filter.</summary>
	const int History = 2048;

	/// <summary>Adds what was heard a period ago, to make up for the encoder taking it away.</summary>
	readonly record struct PitchFilter( int Period, float Gain, int Tapset );

	readonly int channels;
	readonly BandCoder bands;
	readonly RangeCoder coder;
	readonly BitAllocation allocation = new();
	readonly Mdct[] transforms;
	readonly float[] shapes = new float[2 * CeltMode.LongestFrame];
	readonly float[] spectrum = new float[CeltMode.LongestFrame];
	readonly float[] otherSpectrum = new float[CeltMode.LongestFrame];
	readonly byte[] filled = new byte[2 * Bands];
	readonly float[][] sound;

	// What the next frame needs of the last
	readonly float[] energies = new float[2 * Bands];
	readonly float[] lastEnergies = new float[2 * Bands];
	readonly float[] olderEnergies = new float[2 * Bands];
	readonly float[] background = new float[2 * Bands];
	readonly float[] emphasis = new float[2];
	PitchFilter filter;
	PitchFilter olderFilter;
	uint seed;
	int lost;

	public CeltDecoder( int channels, RangeCoder coder )
	{
		this.channels = channels;
		this.coder = coder;
		bands = new BandCoder( coder );
		transforms = [new( 120 ), new( 240 ), new( 480 ), new( 960 )];
		sound = new float[channels][];
		for ( var i = 0; i < channels; i++ ) sound[i] = new float[History + Overlap];
		Reset();
	}

	public void Reset()
	{
		foreach ( var one in sound ) Array.Clear( one );
		Array.Clear( energies );
		Array.Fill( lastEnergies, -28 );
		Array.Fill( olderEnergies, -28 );
		Array.Clear( background );
		Array.Clear( emphasis );
		filter = olderFilter = default;
		seed = 0;
		lost = 0;
	}

	/// <summary>
	/// Decodes what's left of the coder's frame to <paramref name="output"/>, <paramref name="count"/> samples of each
	/// channel. <paramref name="stored"/> is how many channels it was coded with.
	/// </summary>
	public void Decode( int stored, int start, int end, int count, Span<float> output )
	{
		var size = count switch { 120 => 0, 240 => 1, 480 => 2, _ => 3 };
		var many = 1 << size;
		if ( stored == 1 )
		{
			for ( var i = 0; i < Bands; i++ ) energies[i] = Math.Max( energies[i], energies[Bands + i] );
		}

		var total = coder.Storage * 8;
		var tell = coder.Tell;
		var silent = tell >= total || tell == 1 && coder.Flag( false, 15 );
		if ( silent )
		{
			coder.SkipToEnd();
			tell = total;
		}

		var next = default( PitchFilter );
		if ( start == 0 && tell + 16 <= total )
		{
			if ( coder.Flag( false, 1 ) )
			{
				var octave = (int)coder.Uniform( 0, 6 );
				var period = (16 << octave) + (int)coder.Bits( 0, 4 + octave ) - 1;
				var gain = coder.Bits( 0, 3 );
				var tapset = coder.Tell + 2 <= total ? coder.DecodeSymbol( CeltMode.TapsetTable, 2 ) : 0;
				next = new PitchFilter( period, .09375f * (gain + 1), tapset );
			}
			tell = coder.Tell;
		}

		var transient = size > 0 && tell + 3 <= total && coder.Flag( false, 3 );
		var alone = coder.Tell + 3 <= total && coder.Flag( false, 3 );
		if ( !alone && lost > 0 ) FadeEnergies( start, end, size );
		BandEnergy.DecodeRough( coder, start, end, energies, alone, stored, size );

		Span<int> resolutions = stackalloc int[Bands];
		DecodeResolutions( start, end, transient, resolutions, size );
		var spread = coder.Tell + 4 <= total ? coder.DecodeSymbol( CeltMode.SpreadTable, 5 ) : 2;

		Span<int> caps = stackalloc int[Bands];
		Span<int> boosts = stackalloc int[Bands];
		CeltMode.GetCaps( caps, size, stored );
		total <<= 3;
		total -= CodeBoosts( coder, start, end, stored, size, total, caps, boosts );
		var trim = coder.TellFraction + 48 <= total ? coder.DecodeSymbol( CeltMode.TrimTable, 7 ) : 5;
		var bits = (coder.Storage * 8 << 3) - coder.TellFraction - 1;
		var fillBit = transient && size >= 2 && bits >= (size + 2) << 3 ? 8 : 0;
		allocation.Divide( coder, start, end, boosts, caps, trim, bits - fillBit, stored, size );
		BandEnergy.CodeFine( coder, start, end, energies, default, allocation.Fine, stored );

		var shapes = this.shapes.AsSpan( 0, stored * count );
		shapes.Clear();
		bands.Code( new BandCoder.Frame
		{
			Size = size,
			Start = start,
			End = end,
			Coded = allocation.Coded,
			Transient = transient,
			Spread = spread,
			Dual = allocation.Dual,
			Intensity = allocation.Intensity,
			Resolutions = resolutions,
			Bits = allocation.Shape,
			Total = (coder.Storage * 8 << 3) - fillBit,
			Balance = allocation.Balance,
			CanInvert = channels == 2,
		}, shapes[..count], stored == 2 ? shapes[count..] : default, filled, ref seed );
		var fill = fillBit > 0 && coder.Bits( 0, 1 ) != 0;
		BandEnergy.CodeRest( coder, start, end, energies, default, allocation, coder.Storage * 8 - coder.Tell, stored );
		if ( fill ) FillEmpty( shapes, count, start, end, stored, size );
		if ( silent ) energies.AsSpan( 0, stored * Bands ).Fill( -28 );

		Synthesize( shapes, count, start, end, stored, transient, size, silent );
		Filter( count, next, output );
		Remember( start, end, stored, transient, many );
		seed = coder.Range;
		lost = 0;
	}

	/// <summary>Codes which bands get more bits than usual, and returns what that takes from the rest.</summary>
	public static int CodeBoosts( RangeCoder coder, int start, int end, int channels, int size, int total, ReadOnlySpan<int> caps, Span<int> boosts )
	{
		var edges = CeltMode.Edges;
		var usual = 6;
		var taken = 0;
		for ( var i = start; i < end; i++ )
		{
			var width = channels * (edges[i + 1] - edges[i]) << size;
			var step = Math.Min( width << 3, Math.Max( 48, width ) );
			var likely = usual;
			var boost = 0;
			for ( var steps = boosts[i]; coder.TellFraction + (likely << 3) < total - taken && boost < caps[i]; steps-- )
			{
				if ( !coder.Flag( steps > 0, likely ) ) break;
				boost += step;
				taken += step;
				likely = 1;
			}
			if ( boost > 0 ) usual = Math.Max( 2, usual - 1 );
			boosts[i] = boost;
		}
		return taken;
	}

	void DecodeResolutions( int start, int end, bool transient, Span<int> resolutions, int size )
	{
		var budget = coder.Storage * 8;
		var likely = transient ? 2 : 4;
		var select = size > 0 && coder.Tell + likely + 1 <= budget;
		if ( select ) budget--;
		var (current, changed) = (0, 0);
		for ( var i = start; i < end; i++ )
		{
			if ( coder.Tell + likely <= budget )
			{
				if ( coder.Flag( false, likely ) ) current ^= 1;
				changed |= current;
			}
			resolutions[i] = current;
			likely = transient ? 4 : 5;
		}
		var choice = select && CeltMode.Resolution( size, transient, 0, changed ) != CeltMode.Resolution( size, transient, 1, changed ) && coder.Flag( false, 1 ) ? 1 : 0;
		for ( var i = start; i < end; i++ ) resolutions[i] = CeltMode.Resolution( size, transient, choice, resolutions[i] );
	}

	/// <summary>Fills short blocks that got no pulses with a little noise, so they don't drop out.</summary>
	void FillEmpty( Span<float> shapes, int count, int start, int end, int stored, int size )
	{
		var edges = CeltMode.Edges;
		var many = 1 << size;
		for ( var i = start; i < end; i++ )
		{
			var width = edges[i + 1] - edges[i];
			var depth = (1 + allocation.Shape[i]) / width >> size;
			var most = .5f * float.Exp2( -.125f * depth );
			for ( var channel = 0; channel < stored; channel++ )
			{
				var at = channel * Bands + i;
				var (last, older) = (lastEnergies[at], olderEnergies[at]);
				if ( stored == 1 )
				{
					last = Math.Max( last, lastEnergies[Bands + i] );
					older = Math.Max( older, olderEnergies[Bands + i] );
				}
				var drop = Math.Max( 0, energies[at] - Math.Min( last, older ) );
				var noise = 2 * float.Exp2( -drop ) * (size == 3 ? 1.41421356f : 1);
				noise = Math.Min( most, noise ) / MathF.Sqrt( width << size );

				var x = shapes.Slice( channel * count + (edges[i] << size), width << size );
				var added = false;
				for ( var block = 0; block < many; block++ )
				{
					if ( (filled[i * stored + channel] >> block & 1) != 0 ) continue;
					for ( var j = 0; j < width; j++ )
					{
						seed = BandCoder.Next( seed );
						x[(j << size) + block] = (seed & 0x8000) != 0 ? noise : -noise;
					}
					added = true;
				}
				if ( added ) BandCoder.Normalize( x, 1 );
			}
		}
	}

	/// <summary>Gives the bands their energy back, and turns the spectrum into sound after what's there.</summary>
	void Synthesize( ReadOnlySpan<float> shapes, int count, int start, int end, int stored, bool transient, int size, bool silent )
	{
		foreach ( var one in sound )
		{
			// The end of the last frame is still fading into this one
			one.AsSpan( count ).CopyTo( one );
			one.AsSpan( History + Overlap - count ).Clear();
		}
		Louden( shapes, spectrum, energies, count, start, end, size, silent );
		if ( stored == 2 && channels == 1 )
		{
			Louden( shapes[count..], otherSpectrum, energies.AsSpan( Bands ), count, start, end, size, silent );
			for ( var i = 0; i < count; i++ ) spectrum[i] = .5f * (spectrum[i] + otherSpectrum[i]);
		}
		for ( var channel = 0; channel < channels; channel++ )
		{
			if ( channel == 1 && stored == 2 ) Louden( shapes[count..], spectrum, energies.AsSpan( Bands ), count, start, end, size, silent );
			var to = sound[channel].AsSpan( History - count );
			if ( !transient ) transforms[size].Inverse( spectrum, 1, to );
			else for ( var block = 0; block < 1 << size; block++ ) transforms[0].Inverse( spectrum.AsSpan( block ), 1 << size, to[(block * 120)..] );
		}
	}

	static void Louden( ReadOnlySpan<float> shapes, float[] spectrum, ReadOnlySpan<float> energies, int count, int start, int end, int size, bool silent )
	{
		var edges = CeltMode.Edges;
		spectrum.AsSpan( 0, count ).Clear();
		if ( silent ) return;
		for ( var i = start; i < end; i++ )
		{
			var gain = float.Exp2( Math.Min( 32, energies[i] + CeltMode.MeanEnergy[i] / 16f ) );
			var (from, to) = (edges[i] << size, edges[i + 1] << size);
			Vectors.Scale( shapes[from..to], gain, spectrum.AsSpan( from ) );
		}
	}

	/// <summary>Puts back the pitch the encoder filtered out, and the balance between high and low it changed.</summary>
	void Filter( int count, PitchFilter next, Span<float> output )
	{
		for ( var channel = 0; channel < channels; channel++ )
		{
			var one = sound[channel];
			var at = History - count;
			CeltMode.Comb( one, at, one, at, olderFilter.Period, filter.Period, 120, olderFilter.Gain, filter.Gain, olderFilter.Tapset, filter.Tapset );
			if ( count > 120 )
				CeltMode.Comb( one, at + 120, one, at + 120, filter.Period, next.Period, count - 120, filter.Gain, next.Gain, filter.Tapset, next.Tapset );

			var memory = emphasis[channel];
			for ( var i = 0; i < count; i++ )
			{
				var value = one[at + i] + memory;
				memory = CeltMode.PreEmphasis * value;
				output[i * channels + channel] = value * (1 / 32768f);
			}
			emphasis[channel] = Math.Abs( memory ) < 1e-20f ? 0 : memory;
		}
		olderFilter = count > 120 ? next : filter;
		filter = next;
	}

	void Remember( int start, int end, int stored, bool transient, int many )
	{
		if ( stored == 1 ) energies.AsSpan( 0, Bands ).CopyTo( energies.AsSpan( Bands ) );
		if ( !transient )
		{
			lastEnergies.CopyTo( olderEnergies, 0 );
			energies.CopyTo( lastEnergies, 0 );
		}
		else for ( var i = 0; i < 2 * Bands; i++ ) lastEnergies[i] = Math.Min( lastEnergies[i], energies[i] );

		var rise = Math.Min( 160, lost + many ) * .001f;
		for ( var i = 0; i < 2 * Bands; i++ )
		{
			background[i] = Math.Min( background[i] + rise, energies[i] );
			if ( i % Bands >= start && i % Bands < end ) continue;
			energies[i] = 0;
			lastEnergies[i] = olderEnergies[i] = -28;
		}
	}

	/// <summary>After frames that weren't there, energies are only a guess: a safe one is quieter.</summary>
	void FadeEnergies( int start, int end, int size )
	{
		var missing = Math.Min( 10, lost >> size );
		var safety = size switch { 0 => 1.5f, 1 => .5f, _ => 0 };
		for ( var i = 0; i < 2 * Bands; i++ )
		{
			if ( i % Bands < start || i % Bands >= end ) continue;
			var (now, last, older) = (energies[i], lastEnergies[i], olderEnergies[i]);
			if ( now < Math.Max( last, older ) ) now = Math.Max( -20, now - Math.Max( 0, (1 + missing) * Math.Max( last - now, .5f * (older - now) ) ) );
			else now = Math.Min( now, Math.Min( last, older ) );
			energies[i] = now - safety;
		}
	}

	/// <summary>Makes up <paramref name="count"/> samples for a frame that isn't there: noise that dies down to the background's level.</summary>
	public void Conceal( int start, int end, int count, Span<float> output )
	{
		var size = count switch { 120 => 0, 240 => 1, 480 => 2, _ => 3 };
		var edges = CeltMode.Edges;
		var decay = lost == 0 ? 1.5f : .5f;
		for ( var i = 0; i < 2 * Bands; i++ )
		{
			if ( i % Bands >= start && i % Bands < end ) energies[i] = Math.Max( background[i], energies[i] - decay );
		}
		var shapes = this.shapes.AsSpan( 0, channels * count );
		shapes.Clear();
		for ( var channel = 0; channel < channels; channel++ )
		{
			for ( var i = start; i < end; i++ )
			{
				var x = shapes.Slice( channel * count + (edges[i] << size), edges[i + 1] - edges[i] << size );
				foreach ( ref var value in x )
				{
					seed = BandCoder.Next( seed );
					value = (int)seed >> 20;
				}
				BandCoder.Normalize( x, 1 );
			}
		}
		Synthesize( shapes, count, start, end, channels, false, size, false );
		Filter( count, filter with { Gain = filter.Gain * .5f }, output );
		lost = Math.Min( 10000, lost + (1 << size) );
	}
}
