namespace Sandbox.Audio;

/// <summary>Advance a voice once per mix block and share the result across listeners.</summary>
internal sealed class AudioSampler( PcmSource source ) : IDisposable
{
	double position;
	readonly MultiChannelBuffer buffer = new( source.Channels );

	public int ChannelCount => source.Channels;
	public bool IsReadyToMix => source.Ready;
	public bool ShouldContinueMixing => !source.Finished( position );

	public int SamplePosition
	{
		get => Math.Max( 0, (int)position );
		set => position = source.Seek( Math.Max( 0, value ) );
	}

	internal void DelayOrSkipSamples( int numSamples ) => position = source.Seek( -(double)numSamples );

	public int Sample( float pitch, bool mixSamples = true )
	{
		position = source.Sample( position, pitch, mixSamples ? buffer : null );
		return SamplePosition;
	}

	public MultiChannelBuffer GetLastReadSamples() => buffer;

	public void Dispose()
	{
		buffer.Dispose();
		(source as IDisposable)?.Dispose();
	}
}
