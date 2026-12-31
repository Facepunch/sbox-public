using Sandbox.Audio;

namespace Sandbox;

public sealed partial class SoundStream : IValid, IDisposable
{
	volatile PcmStream queue;
	readonly System.Threading.Lock streamLock = new();
	IntPtr voiceDecoder;

	bool IValid.IsValid => queue is not null;

	/// <summary>Number of samples per second, as set during creation.</summary>
	public int SampleRate { get; internal set; }

	/// <summary>Number of audio channels, as set during creation.</summary>
	public int Channels { get; internal set; }

	public int QueuedSampleCount => queue?.QueuedFrames ?? 0;
	public int MaxWriteSampleCount => queue is null ? 0 : 8192;
	public int LatencySamplesCount => queue is null ? 0 : AudioEngine.MixBufferSize;

	public SoundStream( int sampleRate = 44100, int channels = 1 )
	{
		if ( Application.IsHeadless ) return;
		if ( channels is < 1 or > 8 ) throw new ArgumentException( "Invalid number of channels" );
		if ( sampleRate < 1024 ) throw new ArgumentException( "Invalid sample rate" );

		Channels = channels;
		SampleRate = sampleRate;
		queue = new PcmStream( channels, sampleRate );
	}

	~SoundStream()
	{
		queue?.Close();
		if ( voiceDecoder != IntPtr.Zero ) MainThread.QueueDispose( this );
	}

	/// <inheritdoc cref="WriteData(ReadOnlySpan{short})"/>
	public void WriteData( Span<short> data ) => WriteData( (ReadOnlySpan<short>)data );

	public void WriteData( ReadOnlySpan<short> data )
	{
		lock ( streamLock )
		{
			if ( queue is null ) throw new ArgumentException( "Invalid sound stream" );
			queue.Write( data );
		}
	}

	/// <summary>
	/// Decode a voice packet and queue it. Each stream has its own decoder, so use one stream
	/// per speaker, created at <see cref="Sound.VoiceSampleRate"/>. Returns the number of samples written.
	/// </summary>
	public int WriteVoiceData( ReadOnlySpan<byte> data )
	{
		lock ( streamLock )
		{
			if ( queue is null || data.Length < 2 || queue.IsClosed ) return 0;
			if ( voiceDecoder == IntPtr.Zero )
				voiceDecoder = VoiceManager.CreateDecoder();

			var output = System.Buffers.ArrayPool<short>.Shared.Rent( VoiceManager.MaxPacketSamples );
			try
			{
				var samples = VoiceManager.Decode( voiceDecoder, data, output );
				if ( samples > 0 ) queue.Write( output.AsSpan( 0, samples ) );
				return samples;
			}
			finally
			{
				System.Buffers.ArrayPool<short>.Shared.Return( output );
			}
		}
	}

	/// <summary>Ignore further writes and finish playback when the queued audio drains.</summary>
	public void Close()
	{
		lock ( streamLock ) queue?.Close();
	}

	public void Dispose()
	{
		lock ( streamLock )
		{
			queue?.Close();
			queue = null;
			if ( voiceDecoder != IntPtr.Zero )
			{
				VoiceManager.DestroyDecoder( voiceDecoder );
				voiceDecoder = IntPtr.Zero;
			}
			GC.SuppressFinalize( this );
		}
	}

	/// <summary>Play sound of the stream.</summary>
	public SoundHandle Play( float volume = 1.0f, float pitch = 1.0f )
	{
		lock ( streamLock )
		{
			return queue is null ? default : Sound.PlayFile( default, volume, pitch, 0, 0, "Sound Stream", queue );
		}
	}

	/// <summary>Play sound of the stream.</summary>
	[Obsolete( "Decibels are obsolete" )]
	public SoundHandle Play( float volume, float pitch, float decibels ) => Play( volume, pitch );
}
