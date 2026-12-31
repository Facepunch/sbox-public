using NativeEngine;

namespace Sandbox.Audio;

/// <summary>One decoder per compressed voice. Only audible blocks need decoded samples.</summary>
internal sealed class DecodedVoice : PcmSource, IDisposable
{
	readonly ReadOnlyMemory<byte> encoded;
	readonly int end;
	readonly int loopStart;
	readonly short[] window;
	AudioDecoder decoder;
	int cursor;
	int buffered;
	int first;
	bool failed;

	internal unsafe DecodedVoice( SoundFile sound, ReadOnlyMemory<byte> data, byte[] header, uint[] seek, int start, int loopEnd )
		: base( sound.Channels, sound.Rate )
	{
		int frames = sound.SampleCount;
		int channels = sound.Channels;
		encoded = data;
		end = start >= 0 ? loopEnd : frames;
		loopStart = start;
		fixed ( byte* ptr = encoded.Span, wave = header )
		fixed ( uint* offsets = seek )
			decoder = AudioDecoder.Open( (int)sound.Format, sound.Rate, channels, frames, (IntPtr)ptr, encoded.Length,
				(IntPtr)wave, header?.Length ?? 0, (IntPtr)offsets, seek?.Length ?? 0 );
		failed = decoder.IsNull;
		if ( !failed ) window = new short[MaxBlockFrames * channels];
	}

	public void Dispose()
	{
		using var released = decoder;
		decoder = default;
		GC.KeepAlive( this );
	}

	internal override bool Ready => !failed && !decoder.IsNull;
	internal override bool Finished( double frame ) => !Ready || frame >= end;
	internal override double Seek( double frame )
	{
		if ( frame < end ) return frame;
		return loopStart < 0 ? end : loopStart + (frame - end) % (end - loopStart);
	}

	protected override double Read( double position, float ratio, MultiChannelBuffer output )
	{
		double next = Seek( position + AudioEngine.MixBufferSize * (double)ratio );
		if ( output is null ) return next;

		int frame = Math.Max( 0, (int)position );
		double offset = position - frame;
		int needed = (int)Math.Floor( offset + (AudioEngine.MixBufferSize - 1) * (double)ratio ) + 2;
		// Decode through the next block boundary so high pitches do not force a seek.
		needed = Math.Max( needed, (int)(offset + AudioEngine.MixBufferSize * (double)ratio) );
		if ( loopStart < 0 ) needed = Math.Min( needed, end - frame );
		if ( !Ready || needed <= 0 || !Fill( frame, needed ) )
		{
			for ( int i = 0; i < Channels; ++i ) output.Get( i ).Buffer.Clear();
			return next;
		}

		new PcmBlock( window, Channels, buffered ).Sample( offset, ratio, output );
		return next;
	}

	unsafe bool Fill( int frame, int needed )
	{
		// Carry the interpolation samples across blocks. A seek or virtual voice can
		// jump outside the window, in which case seek just once on the next read.
		int consumed = frame - first;
		if ( consumed < 0 && loopStart >= 0 && frame >= loopStart ) consumed += end - loopStart;
		if ( consumed < 0 || consumed >= buffered )
			buffered = 0;
		else if ( consumed > 0 )
		{
			buffered -= consumed;
			window.AsSpan( consumed * Channels, buffered * Channels ).CopyTo( window );
		}
		first = frame;
		while ( buffered < needed )
		{
			int at = (int)Seek( (double)frame + buffered );
			int count = Math.Min( needed - buffered, end - at );
			if ( cursor != at && !decoder.Seek( at ) ) return Fail();
			int read;
			fixed ( short* dst = &window[buffered * Channels] )
				read = decoder.Read( (IntPtr)dst, count );
			if ( read <= 0 || read > count ) return Fail();
			buffered += read;
			cursor = at + read;
		}
		GC.KeepAlive( this );
		return true;
	}

	bool Fail()
	{
		failed = true;
		return false;
	}

	internal unsafe short[] DecodeAll( int frames, bool stereo )
	{
		if ( !Ready ) return null;
		var result = new short[checked(frames * Channels)];
		fixed ( short* dst = result )
		{
			int done = 0;
			while ( done < frames )
			{
				int read = decoder.Read( (IntPtr)(dst + done * Channels), frames - done );
				if ( read <= 0 ) return null;
				done += read;
			}
		}

		if ( Channels == 1 || stereo ) return result;
		var mono = new short[frames];
		for ( int i = 0; i < frames; ++i )
			mono[i] = (short)((result[2 * i] + result[2 * i + 1]) / 2);
		return mono;
	}
}
