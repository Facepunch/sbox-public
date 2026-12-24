using System.Numerics;

namespace Sandbox.Audio;

/// <summary>A borrowed range of interleaved frames. Loop end is exclusive.</summary>
internal readonly ref struct PcmBlock( ReadOnlySpan<short> data, int channels, int end, int loopStart = -1 )
{
	readonly ReadOnlySpan<short> samples = data;

	internal double Normalize( double frame )
	{
		if ( frame < end ) return frame;
		return loopStart < 0 ? end : loopStart + (frame - end) % (end - loopStart);
	}

	// Negative positions are the silent lead-in. Both audible and virtual voices advance
	// once per block so changing audibility cannot change the fractional source position.
	internal double Sample( double position, float ratio, MultiChannelBuffer output )
	{
		double step = ratio;
		if ( output is not null )
		{
			for ( int c = 0; c < channels; c++ )
				ReadChannel( output.Get( c ).Buffer, c, position, step );
			GC.KeepAlive( output );
		}
		return Normalize( position + AudioEngine.MixBufferSize * step );
	}

	void ReadChannel( Span<float> dst, int channel, double position, double step )
	{
		const float scale = 1f / 32768;
		if ( step == 1 && position >= 0 && position == (int)position && position + dst.Length <= end )
		{
			int offset = (int)position * channels + channel;
			if ( channels == 1 && Vector.IsHardwareAccelerated )
			{
				var src = samples.Slice( offset, dst.Length );
				for ( int i = 0; i < dst.Length; i += Vector<short>.Count )
				{
					Vector.Widen( new Vector<short>( src[i..] ), out var lo, out var hi );
					(Vector.ConvertToSingle( lo ) * scale).CopyTo( dst[i..] );
					(Vector.ConvertToSingle( hi ) * scale).CopyTo( dst[(i + Vector<float>.Count)..] );
				}
				return;
			}

			for ( int i = 0; i < dst.Length; i++ )
				dst[i] = samples[offset + i * channels] * scale;
			return;
		}

		for ( int i = 0; i < dst.Length; i++, position += step )
		{
			if ( position < 0 )
			{
				dst[i] = 0;
				continue;
			}

			position = Normalize( position );
			if ( position >= end )
			{
				dst[i..].Clear();
				break;
			}

			int frame = (int)position;
			int next = frame + 1 < end ? frame + 1 : loopStart;
			int a = samples[frame * channels + channel];
			int b = next < 0 ? 0 : samples[next * channels + channel];
			dst[i] = (a + (b - a) * (float)(position - frame)) * scale;
		}
	}
}
