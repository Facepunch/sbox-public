namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Encodes 20 ms frames as CELT, with as many bits as each needs to sound as good as the others.</summary>
sealed class CeltEncoder
{
	const int Bands = CeltMode.Bands;
	const int Overlap = CeltMode.Overlap;
	const int Count = CeltMode.LongestFrame;
	const int Size = 3;
	const int Blocks = 1 << Size;
	const int MostBytes = 1275;

	/// <summary>How much of a sound there has to be before a frame. It can be silence.</summary>
	public const int History = PitchFinder.LongestPeriod + 8;

	readonly int channels;
	readonly int bitrate;
	readonly byte[] buffer = new byte[MostBytes];
	readonly byte[] trial = new byte[MostBytes];
	readonly RangeCoder coder = new();
	readonly BandCoder bands;
	readonly BitAllocation allocation = new();
	readonly PitchFinder pitch = new();
	readonly Mdct whole = new( Count );
	readonly Mdct part = new( CeltMode.ShortFrame );
	readonly float[][] input;
	readonly float[] scratch = new float[Count];
	readonly float[] spectrum = new float[2 * Count];
	readonly float[] shapes = new float[2 * Count];
	readonly float[] amplitudes = new float[2 * Bands];
	readonly float[] energies = new float[2 * Bands];
	readonly float[] wholeEnergies = new float[2 * Bands];
	readonly float[] error = new float[2 * Bands];
	readonly float[] otherError = new float[2 * Bands];
	readonly float[] otherKnown = new float[2 * Bands];
	readonly byte[] filled = new byte[2 * Bands];

	// What the next frame needs of the last

	/// <summary>Bands' energies as a decoder has them.</summary>
	readonly float[] known = new float[2 * Bands];
	readonly float[] lastError = new float[2 * Bands];
	int lastPeriod = PitchFinder.ShortestPeriod;
	float lastGain;
	int lastTapset;
	CeltAnalysis.Spreading spreading = new();
	float usualLevel;
	float stereoSaving;
	int intensity;
	int lastCoded;
	int transients;
	uint seed;

	public CeltEncoder( int channels, int bitrate )
	{
		this.channels = channels;
		this.bitrate = bitrate;
		bands = new BandCoder( coder );
		input = new float[channels][];
		for ( var c = 0; c < channels; c++ ) input[c] = new float[Overlap + Count];
	}

	/// <summary>
	/// Encodes the frame that starts at <paramref name="at"/> of each channel's <paramref name="sound"/>, which has had
	/// its highs raised. One that has to be decoded without the last is <paramref name="alone"/>, and the last before that
	/// mustn't be <paramref name="pitched"/>. What's returned is only there until the next frame.
	/// </summary>
	public ReadOnlySpan<byte> Encode( float[][] sound, int at, Tonality tonality, bool alone, bool pitched )
	{
		coder.StartEncoding( buffer, MostBytes );
		var peak = 0f;
		foreach ( var one in sound ) peak = Math.Max( peak, Vectors.Peak( one.AsSpan( at - Overlap, Overlap + Count ) ) );
		if ( coder.Flag( peak <= 32768f / (1 << 24), 15 ) ) return EncodeSilence( sound, at );

		var budget = MostBytes * 8;
		var tapset = spreading.Tapset;
		var (period, gain, pitchChanged) = (PitchFinder.ShortestPeriod, 0f, false);
		if ( pitched )
		{
			(period, gain) = pitch.Find( sound, at, lastPeriod, lastGain );
			if ( tonality.Valid ) gain *= tonality.PitchRatio;
			gain = WorthwhileGain( .7f * gain, period );
			pitchChanged = Math.Max( gain, lastGain ) > .4f && (!tonality.Valid || tonality.Tonal > .3f) && (period > 1.26f * lastPeriod || period < .79f * lastPeriod);
		}
		WritePitch( period, gain, tapset );
		RemovePitch( sound, at, period, gain, tapset );

		var transient = CeltAnalysis.IsTransient( input, scratch, out var suddenness, out var suddenChannel );
		Transform( false );
		energies.CopyTo( wholeEnergies, 0 );
		if ( !transient && CeltAnalysis.IsSuddenlyLouder( energies, known, channels ) )
		{
			transient = true;
			suddenness = .2f;
			suddenChannel = 0;
		}
		if ( transient )
		{
			// Short blocks have fewer coefficients to divide the same energy between
			for ( var i = 0; i < channels * Bands; i++ ) wholeEnergies[i] += Size * .5f;
			Transform( true );
		}
		var louder = TrackLevel( transient );
		coder.Flag( transient, 3 );
		Normalize();

		Span<int> boosts = stackalloc int[Bands];
		Span<int> importance = stackalloc int[Bands];
		Span<int> weight = stackalloc int[Bands];
		var extra = new CeltAnalysis.Boosts { Steps = boosts, Importance = importance, Weight = weight };
		CeltAnalysis.FindBoosts( energies, wholeEnergies, channels, tonality, ref extra );

		var usualBits = (int)((long)bitrate * Count * 8 / 48000);
		Span<int> resolutions = stackalloc int[Bands];
		var change = Math.Max( 80, 20480 / (usualBits >> 6) + 2 );
		var select = CeltAnalysis.FindResolutions( shapes.AsSpan( suddenChannel * Count, Count ), transient, suddenness, change, importance, resolutions );

		// A steady error is better than one that comes and goes
		for ( var i = 0; i < channels * Bands; i++ )
		{
			if ( Math.Abs( energies[i] - known[i] ) < 2 ) energies[i] -= .25f * lastError[i];
		}
		WriteRoughEnergies( budget, alone );
		WriteResolutions( resolutions, transient, select, budget );

		if ( transient ) spreading.Spread = 2;
		else spreading.Update( shapes, channels, weight, gain > 0 );
		coder.EncodeSymbol( spreading.Spread, CeltMode.SpreadTable, 5 );

		Span<int> caps = stackalloc int[Bands];
		CeltMode.GetCaps( caps, Size, channels );
		var boosted = CeltDecoder.CodeBoosts( coder, 0, Bands, channels, Size, budget << 3, caps, boosts );

		var left = shapes.AsSpan( 0, Count );
		var right = channels == 2 ? shapes.AsSpan( Count, Count ) : default;
		var dual = false;
		if ( channels == 2 )
		{
			dual = CeltAnalysis.IsDual( left, right );
			intensity = FirstIntensity( bitrate / 1000, intensity );
		}
		var trim = CeltAnalysis.FindTrim( left, right, energies, intensity, bitrate, suddenness, tonality, ref stereoSaving );
		coder.EncodeSymbol( trim, CeltMode.TrimTable, 7 );

		// Everything so far has to fit with a little to spare, or a decoder would think that some of it isn't there
		var wanted = FindBits( usualBits, tonality, extra, suddenness, pitchChanged, louder ) + coder.TellFraction;
		var least = ((coder.TellFraction + boosted + 63) >> 6) + 2;
		var size = Math.Min( MostBytes, Math.Max( least, (wanted + 32) >> 6 ) );
		coder.Shrink( size );

		var bits = (size << 6) - coder.TellFraction - 1;
		var fillBit = transient && bits >= (Size + 2) << 3 ? 8 : 0;
		var bandwidth = bitrate < 32000 * channels ? 13 : bitrate < 48000 * channels ? 16 : bitrate < 60000 * channels ? 18 : bitrate < 80000 * channels ? 19 : 20;
		if ( tonality.Valid ) bandwidth = Math.Max( bandwidth, tonality.Bandwidth );
		else bandwidth = Bands - 1;
		allocation.Divide( coder, 0, Bands, boosts, caps, trim, bits - fillBit, channels, Size, new( intensity, dual, lastCoded, bandwidth ) );
		if ( channels == 2 ) intensity = allocation.Intensity;
		lastCoded = lastCoded > 0 ? Math.Clamp( allocation.Coded, lastCoded - 1, lastCoded + 1 ) : allocation.Coded;

		BandEnergy.CodeFine( coder, 0, Bands, known, error, allocation.Fine, channels );
		bands.Code( new BandCoder.Frame
		{
			Size = Size,
			Start = 0,
			End = Bands,
			Coded = allocation.Coded,
			Transient = transient,
			Spread = spreading.Spread,
			Dual = allocation.Dual,
			Intensity = allocation.Intensity,
			Resolutions = resolutions,
			Bits = allocation.Shape,
			Total = (size << 6) - fillBit,
			Balance = allocation.Balance,
			Amplitudes = amplitudes,
			CanInvert = true,
		}, left, right, filled, ref seed );
		if ( fillBit > 0 ) coder.Bits( transients < 2 ? 1u : 0, 1 );
		BandEnergy.CodeRest( coder, 0, Bands, known, error, allocation, size * 8 - coder.Tell, channels );

		for ( var i = 0; i < channels * Bands; i++ ) lastError[i] = Math.Clamp( error[i], -.5f, .5f );
		transients = transient ? transients + 1 : 0;
		(lastPeriod, lastGain, lastTapset) = (period, gain, tapset);
		return Finish( size );
	}

	ReadOnlySpan<byte> Finish( int size )
	{
		seed = coder.Range;
		coder.Finish();
		if ( coder.Failed ) throw new InvalidOperationException( "A sound's frame doesn't fit the bits it was given" );
		return buffer.AsSpan( 0, size );
	}

	ReadOnlySpan<byte> EncodeSilence( float[][] sound, int at )
	{
		coder.Shrink( 2 );
		RemovePitch( sound, at, lastPeriod, 0, lastTapset );
		Array.Fill( known, -28 );
		Array.Clear( lastError );
		lastGain = 0;
		transients++;
		return Finish( 2 );
	}

	/// <summary>The gain worth filtering with, in the steps it's written in, or 0. It's less likely to change than to stay.</summary>
	float WorthwhileGain( float gain, int period )
	{
		var enough = .2f;
		if ( Math.Abs( period - lastPeriod ) * 10 > period ) enough += .2f;
		if ( lastGain > .4f ) enough -= .1f;
		if ( lastGain > .55f ) enough -= .1f;
		if ( gain < Math.Max( enough, .2f ) ) return 0;
		if ( Math.Abs( gain - lastGain ) < .1f ) gain = lastGain;
		return .09375f * Math.Clamp( (int)MathF.Floor( .5f + gain * 32 / 3 ), 1, 8 );
	}

	void WritePitch( int period, float gain, int tapset )
	{
		if ( !coder.Flag( gain > 0, 1 ) ) return;
		period++;
		var octave = RangeCoder.Log( (uint)period ) - 5;
		coder.Uniform( (uint)octave, 6 );
		coder.Bits( (uint)(period - (16 << octave)), 4 + octave );
		coder.Bits( (uint)MathF.Round( gain / .09375f ) - 1, 3 );
		coder.EncodeSymbol( tapset, CeltMode.TapsetTable, 2 );
	}

	/// <summary>Takes away what's the same as a period ago, so less is left to code. A decoder puts it back.</summary>
	void RemovePitch( float[][] sound, int at, int period, float gain, int tapset )
	{
		for ( var c = 0; c < channels; c++ )
		{
			input[c].AsSpan( Count ).CopyTo( input[c] );
			CeltMode.Comb( input[c], Overlap, sound[c], at, lastPeriod, period, Count, -lastGain, -gain, lastTapset, tapset );
		}
	}

	/// <summary>Turns the input into a spectrum, of the whole frame or its short blocks, and measures its bands.</summary>
	void Transform( bool transient )
	{
		for ( var c = 0; c < channels; c++ )
		{
			var to = spectrum.AsSpan( c * Count, Count );
			if ( !transient ) whole.Forward( input[c], to, 1 );
			else for ( var block = 0; block < Blocks; block++ ) part.Forward( input[c].AsSpan( block * CeltMode.ShortFrame ), to[block..], Blocks );
			for ( var i = 0; i < Bands; i++ )
			{
				var x = to[(CeltMode.Edges[i] << Size)..(CeltMode.Edges[i + 1] << Size)];
				var amplitude = MathF.Sqrt( 1e-27f + Vectors.Dot( x, x ) );
				amplitudes[c * Bands + i] = amplitude;
				energies[c * Bands + i] = MathF.Log2( amplitude ) - CeltMode.MeanEnergy[i] / 16f;
			}
		}
	}

	void Normalize()
	{
		for ( var c = 0; c < channels; c++ )
		{
			for ( var i = 0; i < Bands; i++ )
			{
				var (from, to) = (c * Count + (CeltMode.Edges[i] << Size), c * Count + (CeltMode.Edges[i + 1] << Size));
				Vectors.Scale( spectrum.AsSpan( from, to - from ), 1 / (1e-27f + amplitudes[c * Bands + i]), shapes.AsSpan( from ) );
			}
		}
	}

	/// <summary>How much louder the frame is than it's been lately.</summary>
	float TrackLevel( bool transient )
	{
		var offset = transient ? Size * .5f : 0;
		var (follow, sum) = (-10f, 0f);
		for ( var i = 0; i < Bands; i++ )
		{
			follow = Math.Max( follow - 1, energies[i] - offset );
			if ( channels == 2 ) follow = Math.Max( follow, energies[i + Bands] - offset );
			sum += follow;
		}
		var louder = Math.Clamp( sum / Bands - usualLevel, -1.5f, 3 );
		usualLevel += .02f * louder;
		return louder;
	}

	/// <summary>Writes energies by how they differ from the last frame's and by themselves, and keeps what's closer or smaller.</summary>
	void WriteRoughEnergies( int budget, bool alone )
	{
		const float MostDecay = 16;
		if ( alone )
		{
			BandEnergy.EncodeRough( coder, 0, Bands, energies, known, error, true, channels, Size, budget, MostDecay );
			return;
		}
		var before = coder.Save();
		known.CopyTo( otherKnown, 0 );
		var offAlone = BandEnergy.EncodeRough( coder, 0, Bands, energies, otherKnown, otherError, true, channels, Size, budget, MostDecay );
		var after = coder.Save();
		buffer.AsSpan( before.Offset, after.Offset - before.Offset ).CopyTo( trial );
		var sizeAlone = coder.TellFraction;

		coder.Restore( before );
		var off = BandEnergy.EncodeRough( coder, 0, Bands, energies, known, error, false, channels, Size, budget, MostDecay );
		if ( offAlone > off || offAlone == off && coder.TellFraction <= sizeAlone ) return;
		coder.Restore( after );
		trial.AsSpan( 0, after.Offset - before.Offset ).CopyTo( buffer.AsSpan( before.Offset ) );
		otherKnown.CopyTo( known, 0 );
		otherError.CopyTo( error, 0 );
	}

	/// <summary>Writes bands' flags, and makes them the resolutions they stand for.</summary>
	void WriteResolutions( Span<int> flags, bool transient, int select, int budget )
	{
		var likely = transient ? 2 : 4;
		var (current, changed) = (0, 0);
		foreach ( var flag in flags )
		{
			coder.Flag( flag != current, likely );
			current = flag;
			changed |= flag;
			likely = transient ? 4 : 5;
		}
		if ( CeltMode.Resolution( Size, transient, 0, changed ) != CeltMode.Resolution( Size, transient, 1, changed ) ) coder.Flag( select != 0, 1 );
		else select = 0;
		foreach ( ref var flag in flags ) flag = CeltMode.Resolution( Size, transient, select, flag );
	}

	/// <summary>The first band where how the channels differ isn't worth its bits. It stays where it is unless the bitrate clearly changes.</summary>
	static int FirstIntensity( int rate, int last )
	{
		ReadOnlySpan<byte> thresholds = [1, 2, 3, 4, 5, 6, 7, 8, 16, 24, 36, 44, 50, 56, 62, 67, 72, 79, 88, 106, 134];
		ReadOnlySpan<byte> margins = [1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 3, 3, 4, 5, 6, 8, 8];
		var band = 0;
		while ( band < thresholds.Length && rate >= thresholds[band] ) band++;
		if ( band > last && rate < thresholds[last] + margins[last] ) return last;
		return band < last && rate > thresholds[last - 1] - margins[last - 1] ? last : Math.Min( Bands, band );
	}

	/// <summary>How many bits the frame needs to sound as good as others, in eighths.</summary>
	int FindBits( int usualBits, Tonality tonality, in CeltAnalysis.Boosts boosts, float suddenness, bool pitchChanged, float louder )
	{
		var edges = CeltMode.Edges;
		var usual = usualBits - ((40 * channels + 20) << 3);
		var coded = lastCoded > 0 ? lastCoded : Bands;
		var coefficients = edges[coded] << Size;
		if ( channels == 2 ) coefficients += edges[Math.Min( intensity, coded )] << Size;

		var target = usual;
		if ( tonality.Valid && tonality.Activity < .4f ) target -= (int)((coefficients << 3) * (.4f - tonality.Activity));
		if ( channels == 2 )
		{
			var stereo = Math.Min( intensity, coded );
			var freedom = (edges[stereo] << Size) - stereo;
			var most = .8f * freedom / coefficients;
			target -= (int)Math.Min( most * target, (Math.Min( stereoSaving, 1 ) - .1f) * (freedom << 3) );
		}
		target += boosts.Bits - (19 << Size);
		target += (int)((suddenness - .044f) * target);
		if ( tonality.Valid )
		{
			var tonal = Math.Max( 0, tonality.Tonal - .15f ) - .12f;
			target += (int)((coefficients << 3) * 1.2f * tonal);
			if ( pitchChanged ) target += (int)((coefficients << 3) * .8f);
		}

		// There's no use for more than it takes to get down to the quietest there can be
		target = Math.Min( target, Math.Max( (int)(channels * (edges[Bands - 2] << Size << 3) * boosts.Depth), target >> 2 ) );
		if ( suddenness < .2f ) target += (int)(louder * .0000031f * Math.Clamp( 96000 - bitrate, 0, 32000 ) * target);
		return Math.Min( 2 * usual, target );
	}
}
