namespace Sandbox.Audio;

/// <summary>
/// A wrapper around CAudioMixer, which is used in c++ to read from a wav etc.
/// This has two parts. 
/// 
///  o Sample - advances the index and reads samples when needed.
///  o GetSamples - returns the samples.
///  
/// The reason it's coded like this is because each mix frame we read all samples, then
/// the mixers can do whatever they want with them. So rather than have the mixers fight
/// over reading and advancing, they can all get the samples if they want to.
/// </summary>
internal class AudioSampler : IDisposable
{
	CAudioMixer _native;
	MultiChannelBuffer buffer;

	internal AudioSampler( CAudioMixer native )
	{
		Assert.NotNull( native );
		_native = native;

		ChannelCount = native.GetChannelCount();
		Assert.True( ChannelCount > 0 );
		Assert.True( ChannelCount <= 8 );

		buffer = new MultiChannelBuffer( ChannelCount );
	}

	public void Dispose()
	{
		MainThread.QueueDispose( buffer );
		buffer = null;

		MainThread.QueueDispose( _native );
		_native = default;
	}

	public int ChannelCount { get; }

	public bool IsReadyToMix => _native.IsReadyToMix();

	public bool ShouldContinueMixing => _native.ShouldContinueMixing();

	public int SamplePosition
	{
		get => _native.GetSamplePosition();
		set => _native.SetSamplePosition( value );
	}

	internal void DelayOrSkipSamples( int numSamples )
	{
		_native.DelayOrSkipSamples( numSamples );
	}

	/// <summary>
	/// Advance the sample position and fill the internal buffer if the mixer needs the samples.
	/// Pitch should be default 1.
	/// </summary>
	public int Sample( float pitch, bool mixSamples = true )
	{
		Assert.True( _native.TrySample( pitch, buffer._native, mixSamples, out var position ), "Audio sampler channel count changed" );
		return position;
	}

	/// <summary>
	/// Get the last read samples. This is called by the mixers.
	/// </summary>
	public MultiChannelBuffer GetLastReadSamples()
	{
		return buffer;
	}
}
