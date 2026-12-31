namespace Sandbox.Audio;

/// <summary>
/// Contains 512 samples of audio data, this is used when mixing a single channel
/// </summary>
public sealed unsafe class MixBuffer : IDisposable
{
	readonly Memory<float> samples;
	internal readonly MultiChannelBuffer Owner;
	bool disposed;

	public MixBuffer() : this( Allocate( 1 ), null ) { }

	internal MixBuffer( Memory<float> samples, MultiChannelBuffer owner )
	{
		this.samples = samples;
		Owner = owner;
	}

	// A managed byref keeps the array live even if the buffer is disposed during a mix.
	// Native SIMD kernels require a stable 16-byte aligned address for each channel.
	internal static Memory<float> Allocate( int channels )
	{
		int length = channels * AudioEngine.MixBufferSize;
		var data = GC.AllocateArray<float>( length + 3, pinned: true );
		fixed ( float* p = data )
		{
			int offset = (int)((16 - ((nuint)p & 15)) & 15) / sizeof( float );
			return data.AsMemory( offset, length );
		}
	}

	internal bool IsDisposed => disposed;

	public void Dispose() => disposed = true;

	public void Silence() => Buffer.Clear();

	internal Span<float> Buffer
	{
		get
		{
			ObjectDisposedException.ThrowIf( disposed, this );
			return samples.Span;
		}
	}

	/// <summary>
	/// Set this buffer to this value 
	/// </summary>
	public void CopyFrom( MixBuffer other )
	{
		other.Buffer.CopyTo( Buffer );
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
	}

	public float LevelMax => Buffer.AsFloatSpan().Max();
	public float LevelAvg => Buffer.AsFloatSpan().Average();

	public void RandomFill()
	{
		var span = Buffer;
		var rand = new Random();

		for ( int i = 0; i < span.Length; i++ )
		{
			span[i] = (float)rand.NextDouble() * 100f; // Random float values
		}
	}
}
