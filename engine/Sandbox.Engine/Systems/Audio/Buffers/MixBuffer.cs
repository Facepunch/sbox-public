namespace Sandbox.Audio;

/// <summary>
/// Contains 512 samples of audio data, this is used when mixing a single channel
/// </summary>
public sealed unsafe class MixBuffer : IDisposable
{
	// 512 floats, about 2kb
	internal CAudioMixBuffer _native;
	float* _buffer;
	const int bufferLengthBytes = 512 * sizeof( float );

	// The memory is freed only once nothing can reach it, so a span taken before Dispose stays valid:
	// our own allocation by our finalizer, a channel of a MultiChannelBuffer by its owner's
	readonly CAudioMixBuffer _owned;
	internal readonly MultiChannelBuffer Owner;

	/// <summary>
	/// This is locked from being disposed
	/// </summary>
	bool _locked;

	public MixBuffer()
	{
		_native = _owned = CAudioMixBuffer.Create();
		_buffer = (float*)_native.GetDataPointer();
		GC.AddMemoryPressure( bufferLengthBytes );
	}

	internal MixBuffer( CAudioMixBuffer buffer, MultiChannelBuffer owner )
	{
		_native = buffer;
		_buffer = (float*)_native.GetDataPointer();
		Owner = owner;
		GC.SuppressFinalize( this );
	}

	internal void ClearPointer()
	{
		_native = default;
		_buffer = default;
	}

	~MixBuffer()
	{
		MainThread.QueueDispose( _owned );
		GC.RemoveMemoryPressure( bufferLengthBytes );
	}

	public void Dispose()
	{
		if ( _locked )
		{
			throw new MethodAccessException( "MixBuffer is locked, can't be disposed" );
		}

		_native = default;
		_buffer = default;
	}

	/// <summary>
	/// Silence this buffer
	/// </summary>
	public void Silence()
	{
		Buffer.Clear();
		GC.KeepAlive( this );
	}

	//
	// The start of the floats
	//
	internal MixBufferLock DataPointer( out IntPtr ptr )
	{
		// Already locked - cannot lock twice!

		if ( _locked )
			throw new ArgumentException();

		_locked = true;
		ptr = _native.GetDataPointer();

		return new MixBufferLock( this );
	}

	internal ref struct MixBufferLock
	{
		private MixBuffer mixBuffer;

		public MixBufferLock( MixBuffer mixBuffer )
		{
			this.mixBuffer = mixBuffer;
		}

		public void Dispose()
		{
			mixBuffer._locked = false;
		}
	}

	/// <summary>
	/// Get direct access to the memory. Keep this buffer alive while using it.
	/// </summary>
	internal unsafe Span<float> Buffer
	{
		get
		{
			var buffer = _buffer;
			ObjectDisposedException.ThrowIf( buffer is null, this );
			return new Span<float>( buffer, 512 );
		}
	}

	/// <summary>
	/// Set this buffer to this value 
	/// </summary>
	public void CopyFrom( MixBuffer other )
	{
		other.Buffer.CopyTo( Buffer );
		GC.KeepAlive( this );
		GC.KeepAlive( other );
	}

	/// <summary>
	/// Mix this buffer with another
	/// </summary>
	public void MixFrom( MixBuffer other, float scale )
	{
		if ( scale.AlmostEqual( 1.0f, 0.001f ) )
			Buffer.AsFloatSpan().Add( other.Buffer );
		else
			Buffer.AsFloatSpan().AddScaled( other.Buffer, scale );

		GC.KeepAlive( this );
		GC.KeepAlive( other );
	}

	/// <summary>
	/// Mix this buffer with another
	/// </summary>
	public void MixFrom( MultiChannelBuffer other, float scale )
	{
		scale = scale / ((float)other.ChannelCount);

		for ( int i = 0; i < other.ChannelCount; i++ )
		{
			MixFrom( other.Get( i ), scale );
		}
	}

	/// <summary>
	/// Scale the buffer by volume
	/// </summary>
	public void Scale( float volume )
	{
		Buffer.AsFloatSpan().Scale( volume );
		GC.KeepAlive( this );
	}

	/// <summary>
	/// Clamp each sample to [-1, 1] to prevent digital clipping from multiple voices accumulating.
	/// </summary>
	public void HardLimit()
	{
		var span = Buffer;
		for ( var i = 0; i < span.Length; i++ )
		{
			if ( span[i] > 1.0f ) span[i] = 1.0f;
			else if ( span[i] < -1.0f ) span[i] = -1.0f;
		}

		GC.KeepAlive( this );
	}

	public float LevelMax
	{
		get
		{
			var level = Buffer.AsFloatSpan().Max();
			GC.KeepAlive( this );
			return level;
		}
	}

	public float LevelAvg
	{
		get
		{
			var level = Buffer.AsFloatSpan().Average();
			GC.KeepAlive( this );
			return level;
		}
	}

	public void RandomFill()
	{
		var span = Buffer;
		var rand = new Random();

		for ( int i = 0; i < span.Length; i++ )
		{
			span[i] = (float)rand.NextDouble() * 100f; // Random float values
		}

		GC.KeepAlive( this );
	}
}
