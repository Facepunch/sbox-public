namespace Sandbox.Audio;

/// <summary>Borrowed by native processors for a single call. Passed by ref from the buffer owner.</summary>
internal readonly struct MixBufferView( IntPtr data, int channels )
{
	internal readonly IntPtr Data = data;
	internal readonly int Channels = channels;
}

/// <summary>Planar audio with one block per output channel.</summary>
public sealed class MultiChannelBuffer : IDisposable
{
	internal PerChannel<MixBuffer> _buffers;
	MixBufferView view;
	bool disposed;

	internal ref MixBufferView View
	{
		get
		{
			ObjectDisposedException.ThrowIf( disposed, this );
			return ref view;
		}
	}

	public int ChannelCount { get; }

	public unsafe MultiChannelBuffer( int channelCount = 8 )
	{
		if ( channelCount is < 1 or > 8 ) throw new ArgumentOutOfRangeException( nameof( channelCount ) );

		ChannelCount = channelCount;
		var data = MixBuffer.Allocate( channelCount );
		fixed ( float* p = data.Span )
			view = new MixBufferView( (IntPtr)p, channelCount );

		for ( int i = 0; i < channelCount; i++ )
		{
			var samples = data.Slice( i * AudioEngine.MixBufferSize, AudioEngine.MixBufferSize );
#pragma warning disable CA2000 // Disposed with the parent
			_buffers.Set( new AudioChannel( i ), new MixBuffer( samples, this ) );
#pragma warning restore CA2000
		}
	}

	public void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		for ( int i = 0; i < ChannelCount; i++ )
			Get( i ).Dispose();
	}

	/// <summary>
	/// Get MixBuffer number i
	/// </summary>
	public MixBuffer Get( AudioChannel i )
	{
		return _buffers.Get( i );
	}

	/// <summary>
	/// Get MixBuffer number i
	/// </summary>
	public MixBuffer Get( int i ) => Get( new AudioChannel( i ) );

	/// <summary>
	/// Silence all buffers
	/// </summary>
	public void Silence()
	{
		for ( int i = 0; i < ChannelCount; i++ )
		{
			_buffers.Get( new AudioChannel( i ) ).Silence();
		}
	}

	/// <summary>
	/// Set this buffer to this value 
	/// </summary>
	public void CopyFrom( MultiChannelBuffer other )
	{
		for ( int i = 0; i < ChannelCount && i < other.ChannelCount; i++ )
		{
			_buffers.Get( new AudioChannel( i ) ).CopyFrom( other._buffers.Get( new AudioChannel( i ) ) );
		}
	}

	/// <summary>
	/// Copies from one buffer to the other. If the other has less channels, we'll upmix
	/// </summary>
	public void CopyFromUpmix( MultiChannelBuffer other )
	{
		for ( int i = 0; i < ChannelCount; i++ )
		{
			var otherBuffer = other._buffers.Get( new AudioChannel( i % other.ChannelCount ) );

			_buffers.Get( new AudioChannel( i ) ).CopyFrom( otherBuffer );
		}
	}

	/// <summary>
	/// Mix the target buffer into this buffer
	/// </summary>
	public void MixFrom( MultiChannelBuffer samples, float mix )
	{
		for ( int i = 0; i < ChannelCount && i < samples.ChannelCount; i++ )
		{
			_buffers.Get( new AudioChannel( i ) ).MixFrom( samples._buffers.Get( new AudioChannel( i ) ), mix );
		}
	}

	/// <summary>
	/// Scale volume of this buffer
	/// </summary>
	public void Scale( float volume )
	{
		if ( volume <= 0 )
		{
			Silence();
			return;
		}

		if ( volume.AlmostEqual( 1 ) )
			return;

		for ( int i = 0; i < ChannelCount; i++ )
		{
			_buffers.Get( new AudioChannel( i ) ).Scale( volume );
		}
	}

	/// <summary>
	/// Scale by a gain going in a straight line from <paramref name="from"/> to <paramref name="to"/> over the buffer.
	/// </summary>
	internal void Ramp( float from, float to )
	{
		for ( int i = 0; i < ChannelCount; i++ )
		{
			var span = _buffers.Get( new AudioChannel( i ) ).Buffer;
			var step = (to - from) / span.Length;
			for ( int s = 0; s < span.Length; s++ ) span[s] *= from + step * (s + 1);
		}
	}

	/// <summary>
	/// Clamp each sample to [-1, 1] across all channels to prevent digital clipping.
	/// </summary>
	public void HardLimit()
	{
		for ( int i = 0; i < ChannelCount; i++ )
			_buffers.Get( new AudioChannel( i ) ).HardLimit();
	}

	/// <summary>
	/// Mix each channel into the single buffer, using passed in volume
	/// </summary>
	internal void ToMono( MixBuffer monoTarget, float volume )
	{
		for ( int i = 0; i < ChannelCount; i++ )
		{
			monoTarget.MixFrom( _buffers.Get( new AudioChannel( i ) ), volume );
		}
	}
}
