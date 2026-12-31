using System.Runtime.InteropServices;
using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler.Sounds.Opus;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>Turns a source into what's stored: changed as its settings say, and compressed if that makes it smaller.</summary>
static class SoundProcessor
{
	/// <summary>The highest rate that's stored.</summary>
	const int MostRate = OpusEncoder.Rate;

	/// <summary>Longer sounds don't fit in the arrays they're worked on in.</summary>
	const long MostSamples = 1 << 30;

	/// <summary>Kilobits a second.</summary>
	const int LeastBitrate = 48, MostBitrate = 512;

	public static CompiledSound Process( SoundSource source, SoundSettings settings, Action<string> warn, CancellationToken token )
	{
		var original = source.Original;
		var changes = (settings.ForceMono && source.Channels > 1) || settings.TrimSilence || settings.Normalize || settings.Gain != 0
			|| (settings.Rate > 0 && settings.Rate != source.Rate);
		var isPlain = original is { Encoding: SoundEncoding.Pcm16 or SoundEncoding.Pcm8 };
		if ( original is not null && !changes && !isPlain && (settings.Compress || original.Encoding == SoundEncoding.Adpcm) )
		{
			var (start, end) = Loop( settings, original.Frames, original.Rate );
			return original with { LoopStart = start, LoopEnd = end };
		}

		Check( source.Frames, source.Channels );
		var sound = new Samples( source.Decode(), source.Channels, source.Rate );
		if ( settings.ForceMono ) sound = Mix( sound );
		if ( settings.TrimSilence ) sound = Trim( sound, settings, warn );
		if ( settings.Gain != 0 ) Vectors.Scale( sound.Values, Loudness.ToGain( settings.Gain ), sound.Values );
		(sound.LoopStart, sound.LoopEnd) = Loop( settings, sound.Frames, sound.Rate );

		var rate = Math.Min( settings.Rate > 0 ? settings.Rate : source.Rate, MostRate );
		if ( rate != sound.Rate )
		{
			changes = true;
			sound = Resample( sound, rate, Math.Max( 1, (long)sound.Frames * rate / sound.Rate ), 0, token );
		}
		if ( settings.Normalize ) Normalize( sound, settings );
		token.ThrowIfCancellationRequested();

		if ( settings.Compress && sound.Channels <= 2 && Compress( sound, settings.Bitrate, token ) is { } compressed ) return compressed;
		return (changes || !isPlain ? Store( sound ) : original) with { LoopStart = sound.LoopStart, LoopEnd = sound.LoopEnd };
	}

	/// <summary>Samples from -1 to 1 with the channels of each together, and the first and last that repeat.</summary>
	sealed class Samples( float[] values, int channels, int rate )
	{
		public float[] Values => values;
		public int Channels => channels;
		public int Rate => rate;
		public int Frames => values.Length / channels;
		public int LoopStart { get; set; } = -1;
		public int LoopEnd { get; set; }

		/// <summary>What plays after its last sample is what's at the loop's start.</summary>
		public bool LoopsAtEnd => LoopStart >= 0 && (LoopEnd <= 0 || LoopEnd == Frames - 1);
	}

	static void Check( long frames, int channels )
	{
		if ( frames * channels > MostSamples ) throw new CompileException( $"It's too long, with {frames} samples of {channels} channels" );
	}

	static (int Start, int End) Loop( SoundSettings settings, int frames, int rate )
	{
		if ( !settings.Loop ) return (-1, 0);
		var start = (int)Math.Clamp( settings.LoopStart * rate, 0, frames - 1 );
		return (start, settings.LoopEnd > 0 ? (int)Math.Clamp( settings.LoopEnd * rate, start, frames - 1 ) : 0);
	}

	static Samples Mix( Samples sound )
	{
		if ( sound.Channels == 1 ) return sound;
		var result = new float[sound.Frames];
		for ( var i = 0; i < result.Length; i++ )
		{
			foreach ( var value in sound.Values.AsSpan( i * sound.Channels, sound.Channels ) ) result[i] += value;
			result[i] /= sound.Channels;
		}
		return new Samples( result, 1, sound.Rate );
	}

	static Samples Trim( Samples sound, SoundSettings settings, Action<string> warn )
	{
		var values = sound.Values.AsSpan();
		var threshold = Loudness.ToGain( settings.TrimThreshold );
		var first = 0;
		while ( first < values.Length && !(Math.Abs( values[first] ) > threshold) ) first++;
		if ( first == values.Length )
		{
			warn( $"All of it is quieter than {settings.TrimThreshold} dB, so its silence isn't trimmed" );
			return sound;
		}
		var last = values.Length - 1;
		while ( !(Math.Abs( values[last] ) > threshold) ) last--;

		var padding = (int)Math.Clamp( settings.TrimPad * .001f * sound.Rate, 0, sound.Frames );
		var start = Math.Max( 0, first / sound.Channels - padding );
		var end = Math.Min( sound.Frames, last / sound.Channels + 1L + padding );
		if ( start == 0 && end == sound.Frames ) return sound;
		return new Samples( values[(start * sound.Channels)..(int)(end * sound.Channels)].ToArray(), sound.Channels, sound.Rate );
	}

	/// <param name="more">Samples to make after the <paramref name="count"/> that are the sound, of what plays then.</param>
	static Samples Resample( Samples sound, int rate, long count, int more, CancellationToken token )
	{
		Check( count + more, sound.Channels );
		var values = Resampler.Resample( sound.Values, sound.Channels, sound.Rate, rate, (int)count + more, sound.LoopsAtEnd ? sound.LoopStart : -1, token );
		var ratio = (double)rate / sound.Rate;
		var last = (int)count - 1;
		return new Samples( values, sound.Channels, rate )
		{
			LoopStart = sound.LoopStart < 0 ? -1 : (int)Math.Min( sound.LoopStart * ratio, last ),
			LoopEnd = sound.LoopEnd <= 0 ? 0 : (int)Math.Clamp( (sound.LoopEnd + 1) * ratio - 1, 0, last ),
		};
	}

	static void Normalize( Samples sound, SoundSettings settings )
	{
		if ( settings.RemoveOffset ) RemoveOffset( sound.Values );
		var loudness = Loudness.Measure( sound.Values, sound.Channels, sound.Rate );
		var gain = loudness == settings.Level ? 1 : Loudness.ToGain( settings.Level ) / Loudness.ToGain( loudness );
		if ( gain == 1 || !float.IsFinite( gain ) ) return;

		Vectors.Scale( sound.Values, gain, sound.Values );
		if ( gain < 1 ) return;
		if ( settings.Compressor.Ratio != 1 ) settings.Compressor.Apply( sound.Values, sound.Channels, sound.Rate );
		settings.Limiter.Apply( sound.Values, sound.Channels, sound.Rate );
	}

	static void RemoveOffset( Span<float> values )
	{
		var sum = 0.0;
		foreach ( var value in values ) sum += value;
		var offset = (float)(sum / values.Length);
		foreach ( ref var value in values ) value -= offset;
	}

	/// <summary>The sound as Opus, or null if it would take as much space as samples do.</summary>
	static CompiledSound Compress( Samples sound, int bitrate, CancellationToken token )
	{
		var frames = ((long)sound.Frames * OpusEncoder.Rate + sound.Rate - 1) / sound.Rate;
		var full = Resample( sound, OpusEncoder.Rate, frames, OpusEncoder.Delay + OpusEncoder.FrameSamples, token );
		var bits = (int)Math.Clamp( (long)bitrate * sound.Channels / 2, LeastBitrate, MostBitrate ) * 1000;
		var packets = OpusEncoder.Encode( full.Values, sound.Channels, (int)frames, bits, token );
		var result = OpusSound.Create( [.. packets.Select( x => (ReadOnlyMemory<byte>)x )], sound.Channels, (int)frames, OpusEncoder.Delay, 0 );
		var size = result.Data.Length + result.Header.Length + result.SeekTable.Length * sizeof( uint );
		return size < (long)sound.Frames * sound.Channels * sizeof( short ) ? result with { LoopStart = full.LoopStart, LoopEnd = full.LoopEnd } : null;
	}

	static CompiledSound Store( Samples sound )
	{
		var data = new byte[sound.Values.Length * sizeof( short )];
		var shorts = MemoryMarshal.Cast<byte, short>( data );
		for ( var i = 0; i < shorts.Length; i++ ) shorts[i] = (short)Math.Clamp( MathF.Round( sound.Values[i] * 32768 ), short.MinValue, short.MaxValue );
		return new CompiledSound( SoundEncoding.Pcm16, sound.Rate, sound.Channels, sound.Frames, data );
	}
}
