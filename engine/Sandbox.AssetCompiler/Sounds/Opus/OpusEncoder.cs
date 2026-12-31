using System.Threading;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Encodes a whole sound at 48 kHz as Opus packets of 20 ms.</summary>
static class OpusEncoder
{
	public const int Rate = 48000;
	public const int FrameSamples = CeltMode.LongestFrame;

	/// <summary>Samples that come out of a decoder before the sound does.</summary>
	public const int Delay = Wait + CeltMode.Overlap;

	/// <summary>Leaves analysis hear a frame a little before it's coded.</summary>
	const int Wait = 192;

	/// <summary>Frames that are encoded one after the other. Others are at the same time.</summary>
	const int Run = 500;

	/// <summary>Frames before a run that are only encoded so what's remembered of them settles.</summary>
	const int Settle = 25;

	/// <summary>All 20 ms fullband music.</summary>
	const byte Kind = 0xf8;

	/// <summary>
	/// Encodes the first <paramref name="frames"/> of <paramref name="samples"/>, with the channels of each together, in
	/// packets that have at least all of them after the delay. The rest of the last packet has what follows them.
	/// <paramref name="bitrate"/> is an average for ordinary sounds: quiet and simple ones take less.
	/// </summary>
	public static byte[][] Encode( float[] samples, int channels, int frames, int bitrate, CancellationToken token = default )
	{
		var packets = new byte[(frames + Delay + FrameSamples - 1) / FrameSamples][];
		var sound = new float[channels][];
		Parallel.For( 0, channels, channel => sound[channel] = Prepare( samples, channel, channels, packets.Length * FrameSamples ) );

		Parallel.For( 0, (packets.Length + Run - 1) / Run, new ParallelOptions { CancellationToken = token }, run =>
		{
			var encoder = new CeltEncoder( channels, bitrate );
			var tonality = new Tonality( channels );
			var first = run * Run;
			for ( var i = Math.Max( 0, first - Settle ); i < Math.Min( packets.Length, first + Run ); i++ )
			{
				token.ThrowIfCancellationRequested();
				var from = Math.Min( samples.Length, i * FrameSamples * channels );
				tonality.Listen( samples.AsSpan( from, Math.Min( samples.Length - from, FrameSamples * channels ) ) );

				// The first of a run can't build on the last of the one before, which is encoded without knowing it
				var data = encoder.Encode( sound, CeltEncoder.History + i * FrameSamples, tonality, i > 0 && i % Run == 0, i % Run != Run - 1 );
				if ( i < first ) continue;
				var packet = new byte[data.Length + 1];
				packet[0] = (byte)(channels == 2 ? Kind | 4 : Kind);
				data.CopyTo( packet.AsSpan( 1 ) );
				packets[i] = packet;
			}
		} );
		return packets;
	}

	/// <summary>One channel after silence, without what's too low to hear and with its highs raised, which decoders undo.</summary>
	static float[] Prepare( float[] samples, int channel, int channels, int count )
	{
		const float Low = 6.3f * 3 / Rate;
		var result = new float[CeltEncoder.History + count];
		var to = result.AsSpan( CeltEncoder.History + Wait );
		var (low, last) = (0f, 0f);
		for ( var i = 0; i < to.Length; i++ )
		{
			var at = i * channels + channel;
			var x = at < samples.Length ? samples[at] : 0;
			var value = (x - low) * 32768;
			low = Low * x + 1e-30f + (1 - Low) * low;
			to[i] = value - CeltMode.PreEmphasis * last;
			last = value;
		}
		return result;
	}
}
