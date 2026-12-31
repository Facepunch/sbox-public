using static Sandbox.AssetCompiler.Sounds.Opus.FixedPoint;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Decodes SILK, which codes speech below 8 kHz. Stereo is the middle, and what differs at the sides.</summary>
sealed class SilkDecoder( int channels, RangeCoder coder )
{
	/// <summary>Samples of each channel from the frame before that <see cref="Join"/> looks at, too.</summary>
	const int Before = 2;

	readonly SilkChannel[] parts = [new( coder ), new( coder )];
	readonly short[][] samples = [new short[Before + SilkChannel.LongestFrame], new short[Before + SilkChannel.LongestFrame]];
	readonly short[][] last = [new short[Before], new short[Before]];
	readonly int[] lastWeights = new int[2];
	int lastStored;
	int lastRate;
	bool lastMiddleOnly;

	public void Reset()
	{
		foreach ( var part in parts ) part.Reset();
		foreach ( var end in last ) end.AsSpan().Clear();
		lastWeights.AsSpan().Clear();
		lastMiddleOnly = false;
		lastRate = 0;
	}

	/// <param name="rate">Samples a second it's stored with.</param>
	/// <param name="stored">Channels it's stored with.</param>
	/// <param name="count">Samples to make of each channel, at 48 kHz.</param>
	public bool Decode( int rate, int stored, int count, Span<float> output )
	{
		rate /= 1000;
		var frames = Math.Max( 1, count / 960 );
		if ( stored > lastStored && stored == 2 ) parts[1].Reset();
		var collapses = stored == 1 && lastStored == 2 && rate == lastRate;
		for ( var i = 0; i < stored; i++ ) parts[i].Start( rate, count < 960 ? 2 : 4 );
		if ( stored == 2 && channels == 2 && lastStored < 2 )
		{
			lastWeights.AsSpan().Clear();
			last[1].AsSpan().Clear();
			parts[1].Upsampler.CopyFrom( parts[0].Upsampler );
		}
		(lastStored, lastRate) = (stored, rate);

		ReadFlags( stored, frames );
		Span<int> weights = stackalloc int[2];
		var each = count / frames;
		for ( var frame = 0; frame < frames; frame++ )
		{
			var middleOnly = false;
			if ( stored == 2 )
			{
				ReadWeights( weights );
				middleOnly = !parts[1].Active[frame] && coder.DecodeSymbol( SilkTables.MiddleOnly, 8 ) != 0;
				if ( !middleOnly && lastMiddleOnly ) parts[1].Forget();
			}

			var length = parts[0].FrameSamples;
			parts[0].Decode( frame, frame > 0, true, samples[0].AsSpan( Before ) );
			if ( stored == 2 && middleOnly ) samples[1].AsSpan( Before, length ).Clear();
			else if ( stored == 2 ) parts[1].Decode( frame, frame > 0 && !lastMiddleOnly, frame == 0 || !lastMiddleOnly, samples[1].AsSpan( Before ) );
			lastMiddleOnly = middleOnly;
			Finish( stored, length, weights, collapses, output.Slice( frame * each * channels, each * channels ) );
		}
		return !coder.Failed;
	}

	public void Conceal( int count, Span<float> output )
	{
		if ( lastStored == 0 || lastRate == 0 )
		{
			output[..(count * channels)].Clear();
			return;
		}
		var length = count * lastRate / 48;
		for ( var i = 0; i < lastStored; i++ )
		{
			var to = samples[i].AsSpan( Before, length );
			if ( i == 1 && lastMiddleOnly ) to.Clear();
			else parts[i].Conceal( to );
		}
		Span<int> weights = [lastWeights[0], lastWeights[1]];
		Finish( lastStored, length, weights, false, output[..(count * channels)] );
	}

	/// <summary>Reads what every channel's frames have, and past copies of earlier ones.</summary>
	void ReadFlags( int stored, int frames )
	{
		Span<bool> repeats = stackalloc bool[2];
		for ( var i = 0; i < stored; i++ )
		{
			for ( var frame = 0; frame < frames; frame++ ) parts[i].Active[frame] = coder.Flag( false, 1 );
			repeats[i] = coder.Flag( false, 1 );
		}
		for ( var i = 0; i < stored; i++ )
		{
			var flags = !repeats[i] ? 0 : frames == 1 ? 1 : 1 + coder.DecodeSymbol( frames == 2 ? SilkTables.TwoRepeats : SilkTables.ThreeRepeats, 8 );
			for ( var frame = 0; frame < parts[i].Repeats.Length; frame++ ) parts[i].Repeats[frame] = (flags >> frame & 1) != 0;
		}

		Span<int> weights = stackalloc int[2];
		for ( var frame = 0; frame < frames; frame++ )
		{
			for ( var i = 0; i < stored; i++ )
			{
				if ( !parts[i].Repeats[frame] ) continue;
				if ( stored == 2 && i == 0 )
				{
					ReadWeights( weights );
					if ( !parts[1].Repeats[frame] ) coder.DecodeSymbol( SilkTables.MiddleOnly, 8 );
				}
				parts[i].Skip( frame );
			}
		}
	}

	/// <summary>Reads how much of the middle is in the sides, in 8192ths: of its lows, and of all of it.</summary>
	void ReadWeights( Span<int> weights )
	{
		var both = coder.DecodeSymbol( SilkTables.StereoWeights, 8 );
		Span<int> coarse = [both / 5, both % 5];
		for ( var i = 0; i < 2; i++ )
		{
			var level = coarse[i] * 3 + coder.DecodeSymbol( SilkTables.Even3, 8 );
			var step = coder.DecodeSymbol( SilkTables.Even5, 8 );
			var low = SilkTables.StereoLevels[level];
			weights[i] = low + Mul16( SilkTables.StereoLevels[level + 1] - low, 6554 ) * (2 * step + 1);
		}
		weights[0] -= weights[1];
	}

	void Finish( int stored, int length, Span<int> weights, bool collapses, Span<float> output )
	{
		var (first, second) = (samples[0], samples[1]);
		Carry( first, last[0], length );
		if ( stored == 2 && channels == 2 )
		{
			Carry( second, last[1], length );
			Join( length, weights );
		}

		parts[0].Upsampler.Process( first.AsSpan( 1, length ), output, channels );
		if ( channels == 1 ) return;
		if ( stored == 2 ) parts[1].Upsampler.Process( second.AsSpan( 1, length ), output[1..], channels );
		else if ( collapses ) parts[1].Upsampler.Process( first.AsSpan( 1, length ), output[1..], channels );
		else for ( var i = 0; i < output.Length; i += 2 ) output[i + 1] = output[i];
	}

	/// <summary>Puts the last samples of the frame before in front, and keeps this one's.</summary>
	static void Carry( short[] samples, short[] last, int length )
	{
		last.CopyTo( samples, 0 );
		samples.AsSpan( length, Before ).CopyTo( last );
	}

	/// <summary>Turns the middle and sides into left and right.</summary>
	void Join( int length, Span<int> weights )
	{
		var (middle, side) = (samples[0], samples[1]);
		var change = 8 * lastRate;
		var (low, all) = (lastWeights[0], lastWeights[1]);
		var each = (1 << 16) / change;
		var (lowStep, allStep) = (Round( (short)(weights[0] - low) * each, 16 ), Round( (short)(weights[1] - all) * each, 16 ));
		for ( var i = 0; i < length; i++ )
		{
			(low, all) = i < change ? (low + lowStep, all + allStep) : (weights[0], weights[1]);
			var sum = middle[i] + middle[i + 2] + (middle[i + 1] << 1) << 9;
			sum = (side[i + 1] << 8) + Mul16( sum, low );
			sum += Mul16( middle[i + 1] << 11, all );
			side[i + 1] = To16( Round( sum, 8 ) );
		}
		weights.CopyTo( lastWeights );
		for ( var i = 1; i <= length; i++ ) (middle[i], side[i]) = (To16( middle[i] + side[i] ), To16( middle[i] - side[i] ));
	}
}
