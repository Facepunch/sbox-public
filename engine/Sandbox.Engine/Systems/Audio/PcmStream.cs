namespace Sandbox.Audio;

/// <summary>Single consumable stream. The playing voice can drain it after its writer is disposed.</summary>
internal sealed class PcmStream : PcmSource
{
	readonly System.Threading.Lock gate = new();
	readonly Func<Span<short>, bool> read;
	short[] samples;
	int start;
	int count;
	double fraction;
	bool closed;

	internal PcmStream( int channels, int rate, Func<Span<short>, bool> read = null ) : base( channels, rate )
	{
		this.read = read;
		// Pull callbacks always write whole blocks, even when only one more frame is needed.
		samples = read is null ? [] : new short[(MaxBlockFrames + AudioEngine.MixBufferSize) * channels];
	}

	internal int QueuedFrames
	{
		get { lock ( gate ) return count / Channels; }
	}

	internal bool IsClosed
	{
		get { lock ( gate ) return closed; }
	}

	internal void Close()
	{
		lock ( gate ) closed = true;
	}

	internal override bool Finished( double position )
	{
		lock ( gate ) return closed && count == 0;
	}

	internal void Write( ReadOnlySpan<short> data )
	{
		data = data[..(data.Length / Channels * Channels)];
		if ( data.IsEmpty ) return;

		lock ( gate )
		{
			if ( closed ) return;

			// Push streams grow on the producer thread. The mixer borrows one contiguous span.
			int needed = checked(count + data.Length);
			if ( samples.Length - start < needed )
			{
				var target = samples.Length >= needed ? samples : new short[Math.Max( needed, Math.Max( 4096, samples.Length * 2 ) )];
				samples.AsSpan( start, count ).CopyTo( target );
				samples = target;
				start = 0;
			}

			data.CopyTo( samples.AsSpan( start + count ) );
			count = needed;
		}
	}

	protected override double Read( double position, float ratio, MultiChannelBuffer output )
	{
		lock ( gate )
		{
			if ( read is not null && !closed )
			{
				int required = (int)(fraction + AudioEngine.MixBufferSize * ratio) + 2;
				int size = AudioEngine.MixBufferSize * Channels;
				if ( samples.Length - start < required * Channels + size )
				{
					samples.AsSpan( start, count ).CopyTo( samples );
					start = 0;
				}

				while ( count < required * Channels )
				{
					if ( !read( samples.AsSpan( start + count, size ) ) )
					{
						closed = true;
						break;
					}
					count += size;
				}
			}

			var block = new PcmBlock( samples.AsSpan( start, count ), Channels, count / Channels );
			var next = block.Sample( fraction, ratio, output );
			int consumed = (int)next * Channels;
			start += consumed;
			count -= consumed;
			fraction = next - (int)next;
			if ( count == 0 ) start = 0;
		}

		// The stream clock keeps ticking across underruns.
		return position + AudioEngine.MixBufferSize * ratio;
	}
}
