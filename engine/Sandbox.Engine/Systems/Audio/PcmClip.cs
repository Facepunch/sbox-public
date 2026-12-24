using System.Runtime.InteropServices;

namespace Sandbox.Audio;

internal abstract class PcmSource
{
	internal int Channels { get; }
	internal int Rate { get; }

	protected PcmSource( int channels, int rate )
	{
		Channels = channels;
		Rate = rate;
	}

	const float MaxPitch = 4;
	float SourceStep( float pitch ) => Rate * pitch / AudioEngine.SamplingRate;

	// Include a fractional start and the next sample for interpolation.
	protected int MaxBlockFrames => (int)MathF.Ceiling( AudioEngine.MixBufferSize * SourceStep( MaxPitch ) ) + 2;

	internal double Sample( double position, float pitch, MultiChannelBuffer output )
	{
		if ( float.IsNaN( pitch ) ) pitch = 1;
		return Read( position, SourceStep( Math.Clamp( pitch, 0.125f, MaxPitch ) ), output );
	}

	protected abstract double Read( double position, float ratio, MultiChannelBuffer output );
	internal virtual bool Ready => true;
	internal abstract bool Finished( double position );
	internal virtual double Seek( double frame ) => frame;
}

/// <summary>Immutable sample storage shared by all voices of a runtime sound.</summary>
internal sealed class PcmClip : PcmSource
{
	readonly short[] samples;
	internal int Frames => samples.Length / Channels;
	internal SoundFormat Format { get; }
	internal int LoopStart { get; }
	internal int End { get; }

	internal PcmClip( short[] decoded, SoundFormat format, int channels, int rate, int start, int end ) : base( channels, rate )
	{
		samples = decoded;
		Format = format;
		LoopStart = start;
		End = start >= 0 ? end : Frames;
	}

	internal PcmClip( ReadOnlySpan<byte> data, SoundFormat format, int channels, int rate, int frames, int loopStart, int loopEnd ) : base( channels, rate )
	{
		Format = format;
		LoopStart = loopStart;
		End = loopStart >= 0 && loopEnd > 0 ? loopEnd : frames;

		int count = checked(frames * channels);
		if ( format == SoundFormat.PCM16 )
		{
			samples = MemoryMarshal.Cast<byte, short>( data )[..count].ToArray();
			return;
		}

		samples = new short[count];
		for ( int i = 0; i < count; i++ )
		{
			// Shift unsigned PCM to signed, then duplicate the byte like the compiled PCM8 reader.
			int value = data[i] ^ 0x80;
			samples[i] = unchecked((short)((value << 8) | value));
		}
	}

	internal short[] GetSamples( bool interleaved )
	{
		if ( Channels == 1 || (interleaved && Channels == 2) )
			return (short[])samples.Clone();

		var mono = new short[Frames];
		for ( int i = 0; i < mono.Length; i++ )
		{
			int sum = 0;
			for ( int c = 0; c < Channels; c++ )
				sum += samples[i * Channels + c];
			mono[i] = (short)(sum / Channels);
		}
		return mono;
	}

	PcmBlock Block => new( samples, Channels, End, LoopStart );
	internal override double Seek( double frame ) => Block.Normalize( frame );
	internal override bool Finished( double position ) => position >= End;
	protected override double Read( double position, float ratio, MultiChannelBuffer output )
		=> Block.Sample( position, ratio, output );
}
