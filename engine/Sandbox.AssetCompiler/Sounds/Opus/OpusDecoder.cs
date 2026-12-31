namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Decodes Opus packets to samples at 48 kHz.</summary>
sealed class OpusDecoder
{
	const int Fade = CeltMode.Overlap;
	const int Redundant = 240;

	readonly int channels;
	readonly RangeCoder coder = new();
	readonly CeltDecoder celt;
	readonly SilkDecoder silk;
	readonly float[] redundant;
	readonly float[] transition;
	readonly float[] low;

	bool started;
	OpusMode lastMode;
	bool lastRedundant;
	int lastEnd = 21;

	public OpusDecoder( int channels )
	{
		this.channels = channels;
		celt = new CeltDecoder( channels, coder );
		silk = new SilkDecoder( channels, coder );
		redundant = new float[Redundant * channels];
		transition = new float[Redundant * channels];
		low = new float[OpusPacket.MostSamples / 2 * channels];
	}

	/// <summary>
	/// Decodes a packet to <paramref name="output"/>, which has room for <see cref="OpusPacket.MostSamples"/>. Returns how many
	/// samples of each channel it has, or -1 when it isn't valid.
	/// </summary>
	public int Decode( byte[] data, int start, int length, Span<float> output )
	{
		Span<short> sizes = stackalloc short[OpusPacket.MostFrames];
		if ( !OpusPacket.TryRead( data.AsSpan( start, length ), sizes, out var packet ) ) return -1;
		var at = start + packet.Start;
		for ( var i = 0; i < packet.Count; i++ )
		{
			var to = output.Slice( i * packet.FrameSamples * channels, packet.FrameSamples * channels );
			if ( packet.Size( i ) <= 1 ) Conceal( to );
			else if ( !DecodeFrame( packet, data, at, packet.Size( i ), to ) ) return -1;
			at += packet.Size( i );
		}
		return packet.Samples;
	}

	bool DecodeFrame( in OpusPacket packet, byte[] data, int start, int length, Span<float> output )
	{
		var mode = packet.Mode;
		var count = packet.FrameSamples;
		var stored = packet.Stereo ? 2 : 1;
		coder.StartDecoding( data, start, length );

		// Changing between SILK and CELT without a frame to go between them fades from what the old one would have gone on with
		var changes = started && (mode == OpusMode.Celt ? lastMode != OpusMode.Celt && !lastRedundant : lastMode == OpusMode.Celt);
		var bridge = Math.Min( Redundant, count ) * channels;
		if ( changes && mode == OpusMode.Celt ) Conceal( transition.AsSpan( 0, bridge ) );

		if ( mode != OpusMode.Celt )
		{
			if ( started && lastMode == OpusMode.Celt ) silk.Reset();
			if ( !silk.Decode( packet.SilkRate, stored, count, low ) ) return false;
		}

		var redundancy = 0;
		var toSilk = false;
		if ( mode != OpusMode.Celt && coder.Tell + 17 + (mode == OpusMode.Hybrid ? 20 : 0) <= 8 * length && (mode == OpusMode.Silk || coder.Flag( false, 12 )) )
		{
			toSilk = coder.Flag( false, 1 );
			redundancy = mode == OpusMode.Hybrid ? (int)coder.Uniform( 0, 256 ) + 2 : length - (coder.Tell + 7 >> 3);
			length -= redundancy;
			if ( length * 8 < coder.Tell ) (length, redundancy) = (0, 0);
			coder.Storage -= redundancy;
		}
		if ( redundancy > 0 ) changes = false;
		if ( changes && mode != OpusMode.Celt ) Conceal( transition.AsSpan( 0, bridge ) );

		lastEnd = packet.EndBand > 0 ? packet.EndBand : packet.SilkRate == 8000 ? 13 : 17;
		if ( redundancy > 0 && toSilk ) DecodeRedundant( data, start + length, redundancy, stored );

		if ( mode != OpusMode.Silk )
		{
			if ( started && mode != lastMode && !lastRedundant ) celt.Reset();
			celt.Decode( stored, mode == OpusMode.Hybrid ? 17 : 0, lastEnd, count, output );
		}
		else
		{
			output.Clear();
			if ( started && lastMode == OpusMode.Hybrid && !(redundancy > 0 && toSilk && lastRedundant) )
			{
				// Silence, for the last frame to fade out into
				var saved = coder.Save();
				coder.StartDecoding( [255, 255], 0, 2 );
				celt.Decode( stored, 0, lastEnd, 120, output );
				coder.Restore( saved );
			}
		}
		if ( mode != OpusMode.Celt )
		{
			for ( var i = 0; i < output.Length; i++ ) output[i] += low[i];
		}

		if ( redundancy > 0 && !toSilk )
		{
			celt.Reset();
			DecodeRedundant( data, start + length, redundancy, stored );
			var end = output[((count - Fade) * channels)..];
			Blend( end, redundant.AsSpan( Fade * channels ), end );
		}
		else if ( redundancy > 0 && (!started || lastMode != OpusMode.Silk || lastRedundant) ) BlendFrom( redundant, output );
		if ( changes )
		{
			if ( count >= Redundant ) BlendFrom( transition, output );
			else Blend( transition, output, output );
		}

		started = true;
		lastMode = mode;
		lastRedundant = redundancy > 0 && !toSilk;
		return !coder.Failed;
	}

	void DecodeRedundant( byte[] data, int start, int length, int stored )
	{
		var saved = coder.Save();
		coder.StartDecoding( data, start, length );
		celt.Decode( stored, 0, lastEnd, Redundant, redundant );
		coder.Restore( saved );
	}

	/// <summary>Starts with all of one sound, and fades into the other after it.</summary>
	void BlendFrom( ReadOnlySpan<float> from, Span<float> output )
	{
		from[..(Fade * channels)].CopyTo( output );
		Blend( from[(Fade * channels)..], output[(Fade * channels)..], output[(Fade * channels)..] );
	}

	void Blend( ReadOnlySpan<float> from, ReadOnlySpan<float> to, Span<float> output )
	{
		for ( var i = 0; i < Fade; i++ )
		{
			var weight = CeltMode.Window[i] * CeltMode.Window[i];
			for ( var channel = 0; channel < channels; channel++ )
			{
				var at = i * channels + channel;
				output[at] = weight * to[at] + (1 - weight) * from[at];
			}
		}
	}

	/// <summary>Fills in for sound that was left out: quiet parts, or what there is no packet for.</summary>
	void Conceal( Span<float> output )
	{
		if ( !started )
		{
			output.Clear();
			return;
		}
		var mode = lastRedundant ? OpusMode.Celt : lastMode;
		var count = output.Length / channels;
		for ( var at = 0; at < count; )
		{
			var left = count - at;
			var each = left >= 960 ? 960 : left >= 480 ? 480 : left >= 240 ? 240 : 120;
			var part = output.Slice( at * channels, each * channels );
			if ( mode == OpusMode.Silk ) part.Clear();
			else celt.Conceal( mode == OpusMode.Hybrid ? 17 : 0, lastEnd, each, part );
			if ( mode != OpusMode.Celt )
			{
				silk.Conceal( each, low );
				for ( var i = 0; i < part.Length; i++ ) part[i] += low[i];
			}
			at += each;
		}
	}
}
