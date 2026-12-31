using static Sandbox.AssetCompiler.Sounds.Opus.FixedPoint;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// One channel of SILK: pulses, through a filter that repeats them at the voice's pitch and one that gives them its shape.
/// </summary>
sealed class SilkChannel( RangeCoder coder )
{
	/// <summary>Samples in the longest frame, which is also how much is remembered.</summary>
	public const int LongestFrame = 320;

	const int LongestPart = 80;
	const int Voiced = 2;
	const int Block = 16;

	/// <summary>Weights of the pitch filter, which are around where the last period was.</summary>
	const int PitchOrder = 5;

	/// <summary>Whether each frame of a packet has a voice in it, or anything else worth hearing.</summary>
	public readonly bool[] Active = new bool[3];

	/// <summary>Whether the packet has another copy of each frame of the one before, for when that's lost.</summary>
	public readonly bool[] Repeats = new bool[3];

	public readonly SilkUpsampler Upsampler = new();

	int rate;
	int order;
	int parts;
	int partSamples;
	int memory;

	readonly short[] past = new short[LongestFrame + 2 * LongestPart];
	readonly int[] shaped = new int[SilkFilter.MostOrder + LongestPart];
	readonly short[] lastLines = new short[SilkFilter.MostOrder];
	int lastGain = 1 << 16;
	int lastGainStep = 10;
	int lastLag = 100;
	bool lastVoiced;
	bool fresh = true;
	int concealed;

	int kind;
	int offset;
	int seed;
	int filterSet;
	int interpolation;
	int storedLag;
	int contour;
	int pitchScale;
	bool storedVoiced;
	readonly short[] lines = new short[SilkFilter.MostOrder];
	readonly int[] gainSteps = new int[4];
	readonly int[] pitchFilters = new int[4];
	readonly int[] lags = new int[4];
	readonly int[] gains = new int[4];
	readonly short[] pitchWeights = new short[4 * PitchOrder];
	readonly short[] pulses = new short[LongestFrame];
	readonly int[] excitation = new int[LongestFrame];
	readonly short[] whitened = new short[LongestFrame];
	readonly int[] repeated = new int[2 * LongestFrame];

	public int FrameSamples => parts * partSamples;

	/// <summary>Forgets everything.</summary>
	public void Reset()
	{
		rate = 0;
		lastGain = 1 << 16;
		fresh = true;
		storedLag = 0;
		storedVoiced = false;
		concealed = 0;
		lastLines.AsSpan().Clear();
	}

	/// <summary>Gets ready for frames of 5 ms <paramref name="parts"/> at a rate in kHz.</summary>
	public void Start( int rate, int parts )
	{
		this.parts = parts;
		if ( this.rate == rate ) return;
		this.rate = rate;
		partSamples = 5 * rate;
		memory = 20 * rate;
		order = rate == 16 ? 16 : 10;
		Upsampler.Start( rate );
		Forget();
	}

	/// <summary>Starts again after not being in the sound for a while.</summary>
	public void Forget()
	{
		fresh = true;
		lastLag = 100;
		lastGainStep = 10;
		lastVoiced = false;
		past.AsSpan().Clear();
		shaped.AsSpan().Clear();
	}

	/// <summary>Reads past the copy of an earlier frame.</summary>
	public void Skip( int frame ) => Read( true, frame > 0 && Repeats[frame - 1] );

	/// <param name="follows">It's stored as how it differs from the frame before.</param>
	/// <param name="scaled">It says how much of the frame before to repeat, in case that's lost.</param>
	public void Decode( int frame, bool follows, bool scaled, Span<short> output )
	{
		Read( Active[frame], follows, scaled );
		ReadGains( follows );
		Synthesize( output[..FrameSamples] );
		Remember( output[..FrameSamples] );
		lastVoiced = kind == Voiced;
		lastLag = lastVoiced ? lags[parts - 1] : 0;
		fresh = false;
		concealed = 0;
	}

	/// <summary>Goes on with what was heard last, quieter and quieter.</summary>
	public void Conceal( Span<short> output )
	{
		const int Fade = 40;
		if ( rate == 0 )
		{
			output.Clear();
			return;
		}
		var period = lastVoiced && lastLag > 0 ? lastLag : 10 * rate;
		for ( var i = 0; i < output.Length; i++ )
		{
			var left = Math.Max( 0, Fade * rate - concealed );
			output[i] = (short)((i < period ? past[memory - period + i] : output[i - period]) * left / Math.Max( 1, left + 1 ));
			concealed++;
		}
		Remember( output );
		lastGainStep = 10;
	}

	void Remember( ReadOnlySpan<short> output )
	{
		past.AsSpan( output.Length, memory - output.Length ).CopyTo( past );
		output.CopyTo( past.AsSpan( memory - output.Length ) );
	}

	void Read( bool active, bool follows, bool scaled = true )
	{
		var both = active ? 2 + coder.DecodeSymbol( SilkTables.ActiveKind, 8 ) : coder.DecodeSymbol( SilkTables.InactiveKind, 8 );
		(kind, offset) = (both >> 1, both & 1);

		gainSteps[0] = follows ? coder.DecodeSymbol( SilkTables.GainChange, 8 )
			: coder.DecodeSymbol( SilkTables.Gain.Slice( kind * 8, 8 ), 8 ) * 8 + coder.DecodeSymbol( SilkTables.Even8, 8 );
		for ( var i = 1; i < parts; i++ ) gainSteps[i] = coder.DecodeSymbol( SilkTables.GainChange, 8 );

		SilkFilter.DecodeLines( coder, rate == 16, kind == Voiced, lines.AsSpan( 0, order ) );
		interpolation = parts == 4 ? coder.DecodeSymbol( SilkTables.Interpolation, 8 ) : 4;
		if ( kind == Voiced ) ReadPitch( follows, scaled );
		storedVoiced = kind == Voiced;
		seed = coder.DecodeSymbol( SilkTables.Even4, 8 );
		ReadPulses();
	}

	void ReadPitch( bool follows, bool scaled )
	{
		var change = follows && storedVoiced ? coder.DecodeSymbol( SilkTables.LagChange, 8 ) : 0;
		if ( change > 0 ) storedLag += change - 9;
		else storedLag = coder.DecodeSymbol( SilkTables.Lag, 8 ) * (rate >> 1) + coder.DecodeSymbol( rate switch { 16 => SilkTables.Even8, 12 => SilkTables.Even6, _ => SilkTables.Even4 }, 8 );

		contour = coder.DecodeSymbol( rate == 8
			? parts == 4 ? SilkTables.NarrowContour : SilkTables.NarrowShortContour
			: parts == 4 ? SilkTables.Contour : SilkTables.ShortContour, 8 );
		filterSet = coder.DecodeSymbol( SilkTables.PitchFilterSet, 8 );
		for ( var i = 0; i < parts; i++ )
			pitchFilters[i] = coder.DecodeSymbol( filterSet switch { 0 => SilkTables.PitchFilter0, 1 => SilkTables.PitchFilter1, _ => SilkTables.PitchFilter2 }, 8 );
		pitchScale = scaled && !follows ? coder.DecodeSymbol( SilkTables.PitchScale, 8 ) : 0;
	}

	void ReadPulses()
	{
		var blocks = (FrameSamples + Block - 1) / Block;
		Span<int> totals = stackalloc int[blocks], lowBits = stackalloc int[blocks];
		lowBits.Clear();
		var level = coder.DecodeSymbol( SilkTables.PulseRate.Slice( (kind >> 1) * 9, 9 ), 8 );
		for ( var i = 0; i < blocks; i++ )
		{
			totals[i] = coder.DecodeSymbol( SilkTables.Pulses.Slice( level * 18, 18 ), 8 );
			while ( totals[i] == 17 )
			{
				lowBits[i]++;
				totals[i] = coder.DecodeSymbol( SilkTables.Pulses[(9 * 18 + (lowBits[i] == 10 ? 1 : 0))..], 8 );
			}
		}
		for ( var i = 0; i < blocks; i++ ) Split( pulses.AsSpan( i * Block, Block ), totals[i] );
		for ( var i = 0; i < blocks; i++ )
		{
			if ( lowBits[i] == 0 ) continue;
			foreach ( ref var pulse in pulses.AsSpan( i * Block, Block ) )
			{
				int value = pulse;
				for ( var bit = 0; bit < lowBits[i]; bit++ ) value = value * 2 + coder.DecodeSymbol( SilkTables.LowBit, 8 );
				pulse = (short)value;
			}
		}

		var signs = SilkTables.Sign.Slice( 7 * (offset + kind * 2), 7 );
		Span<byte> odds = stackalloc byte[2];
		odds[1] = 0;
		for ( var i = 0; i < blocks; i++ )
		{
			if ( totals[i] == 0 && lowBits[i] == 0 ) continue;
			odds[0] = signs[Math.Min( totals[i], 6 )];
			foreach ( ref var pulse in pulses.AsSpan( i * Block, Block ) )
			{
				if ( pulse > 0 && coder.DecodeSymbol( odds, 8 ) == 0 ) pulse = (short)-pulse;
			}
		}
	}

	/// <summary>Reads how many of a run's pulses are in its first half, and so on down to single samples.</summary>
	void Split( Span<short> run, int total )
	{
		if ( total == 0 ) run.Clear();
		else if ( run.Length == 1 ) run[0] = (short)total;
		else
		{
			var odds = run.Length switch { 2 => SilkTables.Split2, 4 => SilkTables.Split4, 8 => SilkTables.Split8, _ => SilkTables.Split16 };
			var first = coder.DecodeSymbol( odds[SilkTables.SplitStart[total]..], 8 );
			Split( run[..(run.Length / 2)], first );
			Split( run[(run.Length / 2)..], total - first );
		}
	}

	void ReadGains( bool follows )
	{
		const int Highest = 63, MostChange = 36, LeastChange = -4;
		for ( var i = 0; i < parts; i++ )
		{
			if ( i == 0 && !follows ) lastGainStep = Math.Max( gainSteps[0], lastGainStep - 16 );
			else
			{
				var change = gainSteps[i] + LeastChange;
				var fast = 2 * MostChange - (Highest + 1) + lastGainStep;
				lastGainStep += change > fast ? change * 2 - fast : change;
			}
			lastGainStep = Math.Clamp( lastGainStep, 0, Highest );
			gains[i] = Power( Math.Min( Mul16( 1907825, lastGainStep ) + 2090, 3967 ) );
		}
	}

	void Synthesize( Span<short> output )
	{
		Span<short> first = stackalloc short[order], second = stackalloc short[order];
		SilkFilter.Create( lines.AsSpan( 0, order ), second );
		if ( fresh ) interpolation = 4;
		if ( interpolation < 4 )
		{
			Span<short> between = stackalloc short[order];
			for ( var i = 0; i < order; i++ ) between[i] = (short)(lastLines[i] + (interpolation * (lines[i] - lastLines[i]) >> 2));
			SilkFilter.Create( between, first );
		}
		else second.CopyTo( first );
		lines.AsSpan( 0, order ).CopyTo( lastLines );

		if ( kind == Voiced ) FindPitch();
		Excite();

		var at = memory;
		for ( var part = 0; part < parts; part++ )
		{
			var filter = part < 2 ? first : second;
			var gain = gains[part];
			var inverse = Inverse( gain, 47 );
			var change = gain == lastGain ? 1 << 16 : Divide( lastGain, gain, 16 );
			if ( gain != lastGain )
			{
				foreach ( ref var value in shaped.AsSpan( 0, SilkFilter.MostOrder ) ) value = Mul( change, value );
			}
			lastGain = gain;

			var source = excitation.AsSpan( part * partSamples, partSamples );
			if ( kind == Voiced )
			{
				var lag = lags[part];
				if ( part == 0 || (part == 2 && interpolation < 4) )
				{
					if ( part == 2 ) output[..(2 * partSamples)].CopyTo( past.AsSpan( memory ) );
					Whiten( filter, part * partSamples, memory - lag - order - PitchOrder / 2 );
					if ( part == 0 ) inverse = Mul16( inverse, SilkTables.PitchScales[pitchScale] ) << 2;
					for ( var i = 1; i <= lag + PitchOrder / 2; i++ ) repeated[at - i] = Mul16( inverse, whitened[memory - i] );
				}
				else if ( change != 1 << 16 )
				{
					for ( var i = 1; i <= lag + PitchOrder / 2; i++ ) repeated[at - i] = Mul( change, repeated[at - i] );
				}

				var weights = pitchWeights.AsSpan( part * PitchOrder, PitchOrder );
				for ( var i = 0; i < source.Length; i++, at++ )
				{
					var sum = 2;
					for ( var j = 0; j < PitchOrder; j++ ) sum += Mul16( repeated[at - lag + PitchOrder / 2 - j], weights[j] );
					source[i] += sum << 1;
					repeated[at] = source[i] << 1;
				}
			}
			else at += partSamples;

			var loudness = gain >> 6;
			for ( var i = 0; i < source.Length; i++ )
			{
				var to = SilkFilter.MostOrder + i;
				var sum = order >> 1;
				for ( var j = 0; j < order; j++ ) sum += Mul16( shaped[to - 1 - j], filter[j] );
				shaped[to] = To32( (long)source[i] + To32( (long)sum << 4 ) );
				output[part * partSamples + i] = To16( Round( Mul( shaped[to], loudness ), 8 ) );
			}
			shaped.AsSpan( partSamples, SilkFilter.MostOrder ).CopyTo( shaped );
		}
	}

	/// <summary>Works out each part's lag from the frame's, and its filter.</summary>
	void FindPitch()
	{
		var contours = rate == 8
			? parts == 4 ? SilkTables.NarrowContours : SilkTables.NarrowShortContours
			: parts == 4 ? SilkTables.Contours : SilkTables.ShortContours;
		var count = contours.Length / parts;
		var weights = filterSet switch { 0 => SilkTables.PitchWeights0, 1 => SilkTables.PitchWeights1, _ => SilkTables.PitchWeights2 };
		for ( var i = 0; i < parts; i++ )
		{
			lags[i] = Math.Clamp( 2 * rate + storedLag + contours[i * count + contour], 2 * rate, 18 * rate );
			for ( var j = 0; j < PitchOrder; j++ ) pitchWeights[i * PitchOrder + j] = (short)(weights[pitchFilters[i] * PitchOrder + j] << 7);
		}
	}

	/// <summary>Turns pulses into what goes in the filters: with an offset, and signs that a random sequence flips.</summary>
	void Excite()
	{
		var add = SilkTables.Offsets[(kind >> 1) * 2 + offset] << 4;
		var random = seed;
		for ( var i = 0; i < FrameSamples; i++ )
		{
			random = 907633515 + random * 196314165;
			var value = (pulses[i] << 14) - Math.Sign( pulses[i] ) * (80 << 4) + add;
			excitation[i] = random < 0 ? -value : value;
			random += pulses[i];
		}
	}

	/// <summary>Takes a voice's shape out of what's been heard, which leaves what went into the filter for it.</summary>
	void Whiten( ReadOnlySpan<short> filter, int from, int start )
	{
		whitened.AsSpan( start, order ).Clear();
		for ( var i = start + order; i < memory; i++ )
		{
			var sum = 0;
			for ( var j = 0; j < order; j++ ) sum += past[from + i - 1 - j] * filter[j];
			whitened[i] = To16( Round( (past[from + i] << 12) - sum, 12 ) );
		}
	}
}
