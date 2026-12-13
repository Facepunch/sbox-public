using NativeEngine;

namespace Sandbox;

public enum SoundFormat : byte
{
	PCM16 = 0,
	PCM8,
	MP3,
	ADPCM,
	Opus,
	Vorbis,
};

/// <summary>
/// A sound resource.
/// </summary>
public partial class SoundFile : Resource, IValid
{
	/// <summary>
	/// Options for creating a sound from raw PCM data via <see cref="FromPcm(string, Span{byte}, PcmOptions?)"/>.
	/// </summary>
	public struct PcmOptions()
	{
		/// <summary>
		/// Number of channels (1 = mono, 2 = stereo).
		/// </summary>
		public int Channels { get; set; } = 1;

		/// <summary>
		/// Sample rate in Hz (e.g. 44100).
		/// </summary>
		public uint Rate { get; set; } = 44100;

		/// <summary>
		/// Bits per sample (8, 16, or 32).
		/// </summary>
		public int Bits { get; set; } = 16;

		/// <summary>
		/// Whether the sound should loop. Overridden by <see cref="LoopStart"/>/<see cref="LoopEnd"/> if set.
		/// </summary>
		public bool Loop { get; set; } = false;

		/// <summary>
		/// Start sample of the loop region. -1 means no loop.
		/// </summary>
		public int LoopStart { get; set; } = -1;

		/// <summary>
		/// End sample of the loop region. 0 means end of sound.
		/// </summary>
		public int LoopEnd { get; set; } = 0;
	}

	/// <summary>
	/// Options for creating a sound from WAV or MP3 data via <see cref="FromWav(string, Span{byte}, LoadOptions?)"/> or <see cref="FromMp3(string, Span{byte}, LoadOptions?)"/>.
	/// Left alone, a WAV loops as its own "cue " chunk declares.
	/// </summary>
	public struct LoadOptions()
	{
		/// <summary>
		/// Extract a zero-based source channel as mono; null preserves the file's channels.
		/// Sounds are cached by filename, so give each channel its own filename.
		/// </summary>
		public int? Channel { get; set; }
		/// <summary>
		/// Loop the whole sound. Overridden by <see cref="LoopStart"/>/<see cref="LoopEnd"/> if set.
		/// </summary>
		public bool Loop { get; set; } = false;

		/// <summary>
		/// Start sample of the loop region. -1 uses whatever the file declares.
		/// </summary>
		public int LoopStart { get; set; } = -1;

		/// <summary>
		/// End sample of the loop region. 0 uses whatever the file declares.
		/// </summary>
		public int LoopEnd { get; set; } = 0;
	}

	internal CSfxTable native;
	internal VSound_t sound;

	// Keyed by resource path ("sounds/foo.vsnd"). Wrappers are created here both by
	// game code asking for a sound and by the resource system loading one - the key
	// has to match either way, so normalize case and slashes.
	internal static Dictionary<string, SoundFile> Loaded = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// true if sound is loaded
	/// </summary>
	public bool IsLoaded => sound.IsValid;

	/// <summary>
	/// Format of the audio file.
	/// </summary>
	public SoundFormat Format => sound.format();

	/// <summary>
	/// Bits per each sample of this sound file.
	/// </summary>
	public int BitsPerSample => sound.BitsPerSample();

	/// <summary>
	/// Number of channels this audio file has.
	/// </summary>
	public int Channels => sound.channels();

	/// <summary>
	/// Bytes per each sample of this sound file.
	/// </summary>
	public int BytesPerSample => sound.BytesPerSample();

	/// <summary>
	/// Size of one sample, typically this would be "sample size * channel count", but can vary on audio format.
	/// </summary>
	public int SampleFrameSize => sound.m_sampleFrameSize();

	/// <summary>
	/// Sample rate of this sound file, per second.
	/// </summary>
	public int Rate => sound.m_rate();

	/// <summary>
	/// Duration of the sound this sound file contains, in seconds.
	/// </summary>
	public float Duration => sound.Duration();

	public override bool IsValid => native.IsValid;

	// Can be played
	public bool IsValidForPlayback => IsValid && native.IsValidForPlayback();

	private SoundFile( CSfxTable native )
	{
		if ( native.IsNull ) throw new Exception( "SoundFile pointer cannot be null!" );

		this.native = native;
	}

	~SoundFile()
	{
		Destroy();
	}

	internal static void Init()
	{
		Shutdown();

		Loaded = new Dictionary<string, SoundFile>( StringComparer.OrdinalIgnoreCase );
	}

	internal static void Shutdown()
	{
		if ( Loaded != null )
		{
			foreach ( var file in Loaded.Values )
			{
				file.Destroy();
			}
		}
	}

	internal override void Destroy()
	{
		// Release the native strong handle for the sound resource.
		// Without this the native refcount is never decremented and
		// the SOUND resource leaks on shutdown.
		if ( !sound.IsNull )
		{
			var s = sound;
			sound = default;
			MainThread.Queue( () => s.DestroyStrongHandle() );
		}

		native = default;

		base.Destroy();
	}

	internal void OnReloadInternal()
	{
		SoundHandle.StopAll( native );

		sound = default;
	}

	internal void OnReloadedInternal()
	{
		if ( native.IsValid )
			sound = native.GetSound();
	}

	/// <summary>
	/// Load a new sound from disk. Includes automatic caching.
	/// </summary>
	/// <param name="filename">The file path to load the sound from.</param>
	/// <returns>The loaded sound file, or null if failed.</returns>
	public static SoundFile Load( string filename )
	{
		ThreadSafe.AssertIsMainThread( "SoundFile.Load" );

		filename = filename.Replace( '\\', '/' );

		if ( !filename.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
			filename = System.IO.Path.ChangeExtension( filename, "vsnd" );

		if ( Loaded.TryGetValue( filename, out var soundFile ) )
			return soundFile;

		if ( Mounting.Directory.TryLoad( filename, out object sound ) && sound is SoundFile s )
			return s;

		var soundFilePointer = g_pSoundSystem.PrecacheSound( filename );
		if ( soundFilePointer.IsNull )
			return null;

		soundFile = new SoundFile( soundFilePointer );

		Loaded[filename] = soundFile;

		soundFile.RegisterWeakResourceId( filename );

		return soundFile;
	}

	/// <summary>
	/// Create a sound from interleaved PCM or a self-contained encoded stream.
	/// </summary>
	internal static unsafe SoundFile Create( string filename, ReadOnlySpan<byte> data, int channels, uint rate, int format, uint sampleCount, float duration, int loopStart, int loopEnd )
	{
		if ( Application.IsHeadless )
			return null;

		ValidateSoundLayout( data.Length, channels, format, sampleCount, ref loopStart, ref loopEnd );

		fixed ( byte* pData = data )
		{
			var sfx = g_pSoundSystem.CreateSound( filename, channels, (int)rate, format, (int)sampleCount, duration, loopStart, loopEnd, (IntPtr)pData, data.Length );
			if ( sfx.IsNull )
				return null;

			var soundFile = new SoundFile( sfx );
			Loaded[filename] = soundFile;

			soundFile.RegisterWeakResourceId( filename );

			g_pSoundSystem.PreloadSound( sfx );

			return soundFile;
		}
	}

	internal static void ValidateSoundLayout( int dataLength, int channels, int format, uint sampleCount, ref int loopStart, ref int loopEnd )
	{
		if ( channels is < 1 or > byte.MaxValue )
			throw new ArgumentException( $"Unsupported channel count: {channels}" );

		if ( sampleCount > int.MaxValue )
			throw new ArgumentException( "Sample count is too large" );

		// MP3 and Vorbis are decoded by the mixer, so there's no fixed byte count per frame.
		long frameSize = format switch
		{
			(int)SoundFormat.PCM16 => channels * 2L,
			(int)SoundFormat.PCM8 => channels,
			(int)SoundFormat.ADPCM => 1,
			(int)SoundFormat.MP3 or (int)SoundFormat.Vorbis
				when channels <= 2 && dataLength > 0 && sampleCount > 0 && sampleCount <= int.MaxValue / (channels * 2) => 0,
			_ => throw new ArgumentException( $"Unsupported sound layout for format {format}" )
		};

		if ( sampleCount * frameSize > dataLength )
			throw new ArgumentException( "Sample count exceeds the supplied data" );

		if ( loopEnd < 0 || loopEnd > sampleCount )
			loopEnd = 0;

		long loopLimit = loopEnd > 0 ? loopEnd : sampleCount;
		if ( loopStart < -1 || loopStart >= loopLimit )
			loopStart = -1;
	}

	/// <summary>
	/// Create a sound from raw PCM data.
	/// </summary>
	/// <param name="filename">Sound name</param>
	/// <param name="data">Raw interleaved PCM data</param>
	/// <param name="pcmOptions">PCM format and loop options</param>
	public static unsafe SoundFile FromPcm( string filename, Span<byte> data, PcmOptions? pcmOptions = null )
	{
		ThreadSafe.AssertIsMainThread( "SoundFile.FromPcm" );

		var options = pcmOptions ?? new PcmOptions();

		if ( !filename.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
			filename = System.IO.Path.ChangeExtension( filename, "vsnd" );

		if ( Loaded.TryGetValue( filename, out var sf ) )
			return sf;

		if ( data.Length <= 0 )
			throw new ArgumentException( "Invalid data" );

		var loopStart = options.LoopStart >= 0 ? options.LoopStart : (options.Loop ? 0 : -1);
		var loopEnd = options.LoopEnd;
		var bits = options.Bits;
		var format = bits == 8 ? 1 : bits == 16 ? 0 : bits == 32 ? 3 : throw new ArgumentException( $"Unsupported bits: {bits}" );
		var samples = (uint)(data.Length / (options.Channels * (bits >> 3)));
		var duration = samples / (float)options.Rate;

		return Create( filename, data, options.Channels, options.Rate, format, samples, duration, loopStart, loopEnd );
	}

	/// <summary>
	/// Load from WAV.
	/// </summary>
	/// <param name="filename">Sound name</param>
	/// <param name="data">WAV file data</param>
	/// <param name="loadOptions">Loop options</param>
	public static unsafe SoundFile FromWav( string filename, Span<byte> data, LoadOptions? loadOptions = null )
	{
		ThreadSafe.AssertIsMainThread( "SoundFile.FromWav" );

		var options = loadOptions ?? new LoadOptions();

		if ( !filename.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
			filename = System.IO.Path.ChangeExtension( filename, "vsnd" );

		if ( Loaded.TryGetValue( filename, out var soundFile ) )
			return soundFile;

		if ( data.Length <= 0 )
			throw new ArgumentException( "Invalid data" );

		var soundData = SoundData.FromWav( data );
		if ( options.Channel is { } channel ) soundData.SelectChannel( channel );
		var pcmData = soundData.PCMData ?? throw new ArgumentException( "Invalid WAV" );

		var format = 0;
		if ( soundData.Format == 1 )
		{
			if ( soundData.BitsPerSample == 8 ) format = 1;
			else if ( soundData.BitsPerSample == 16 ) format = 0;
		}
		else if ( soundData.Format == 2 )
		{
			format = 3;
		}

		// A WAV can declare its own loop with a "cue " chunk, which is what sound editors write.
		// An explicit option still wins.
		var loopStart = options.LoopStart >= 0 ? options.LoopStart : (options.Loop ? 0 : soundData.LoopStart);
		var loopEnd = options.LoopEnd != 0 ? options.LoopEnd : soundData.LoopEnd;

		return Create( filename, pcmData, soundData.Channels, soundData.SampleRate, format, soundData.SampleCount, soundData.Duration, loopStart, loopEnd );
	}

	/// <summary>
	/// Load from MP3.
	/// </summary>
	/// <param name="filename">Sound name</param>
	/// <param name="data">MP3 file data</param>
	/// <param name="loadOptions">Loop options</param>
	public static unsafe SoundFile FromMp3( string filename, Span<byte> data, LoadOptions? loadOptions = null )
	{
		ThreadSafe.AssertIsMainThread( "SoundFile.FromMp3" );

		var options = loadOptions ?? new LoadOptions();

		if ( !filename.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
			filename = System.IO.Path.ChangeExtension( filename, "vsnd" );

		if ( Loaded.TryGetValue( filename, out var soundFile ) )
			return soundFile;

		if ( data.Length <= 0 )
			throw new ArgumentException( "Invalid data" );

		var soundData = SoundData.FromMP3( data );
		if ( options.Channel is { } channel ) soundData.SelectChannel( channel );
		var pcmData = soundData.PCMData ?? throw new ArgumentException( "Invalid MP3" );

		var format = 0;
		if ( soundData.Format == 1 )
		{
			if ( soundData.BitsPerSample == 8 ) format = 1;
			else if ( soundData.BitsPerSample == 16 ) format = 0;
		}
		else if ( soundData.Format == 3 )
		{
			format = 3;
		}

		var loopStart = options.LoopStart >= 0 ? options.LoopStart : (options.Loop ? 0 : -1);
		var loopEnd = options.LoopEnd;

		return Create( filename, pcmData, soundData.Channels, soundData.SampleRate, format, soundData.SampleCount, soundData.Duration, loopStart, loopEnd );
	}

	internal const int MaxOpusPackets = 16384;

	/// <summary>Decode mono or stereo Opus packets at 48 kHz.</summary>
	public static SoundFile FromOpusPackets( string filename, int channels, IReadOnlyList<ReadOnlyMemory<byte>> packets )
		=> FromOpusPackets( filename, channels, packets, 48000 );

	/// <summary>Decode mono or stereo Opus packets at an output rate of 8, 12, 16, 24 or 48 kHz.
	/// A sound can contain up to 16,384 packets, 65,535 bytes per packet, 16 MiB of encoded audio and 32 MiB of PCM.
	/// Sounds are cached by filename. Use a separate filename for each output rate.</summary>
	public static SoundFile FromOpusPackets( string filename, int channels, IReadOnlyList<ReadOnlyMemory<byte>> packets, int sampleRate )
		=> FromOpusPackets( filename, packets, new PcmOptions { Channels = channels, Rate = (uint)sampleRate }, 0, null );

	internal static unsafe SoundFile FromOpusPackets( string filename, IReadOnlyList<ReadOnlyMemory<byte>> packets, PcmOptions options, int preSkip, int? sampleCount )
	{
		ThreadSafe.AssertIsMainThread();
		int channels = options.Channels;
		int sampleRate = (int)options.Rate;
		ArgumentException.ThrowIfNullOrWhiteSpace( filename );
		if ( filename.Contains( '\0' ) ) throw new ArgumentException( "Sound names cannot contain a null character.", nameof( filename ) );
		ArgumentNullException.ThrowIfNull( packets );
		if ( channels is not (1 or 2) ) throw new ArgumentOutOfRangeException( nameof( channels ) );
		if ( sampleRate is not (8000 or 12000 or 16000 or 24000 or 48000) ) throw new ArgumentOutOfRangeException( nameof( sampleRate ) );
		if ( Application.IsHeadless ) return null;

		int count = packets.Count;
		if ( count is <= 0 or > MaxOpusPackets ) throw new ArgumentOutOfRangeException( nameof( packets ) );
		filename = System.IO.Path.ChangeExtension( filename.Replace( '\\', '/' ), "vsnd" );
		if ( Loaded.TryGetValue( filename, out var cached ) ) return cached;

		const int maxPacketBytes = ushort.MaxValue;
		const int maxInputBytes = 16 * 1024 * 1024;
		const int maxPcmBytes = 32 * 1024 * 1024;
		int maxFrames = sampleRate * 120 / 1000; // Maximum duration of an Opus packet.
		int frameSize = channels * sizeof( short );
		int encoded = 0;
		byte[] input = new byte[maxPacketBytes];
		byte[] decoded = new byte[maxFrames * frameSize];
		using var pcm = new System.IO.MemoryStream( 32 * 1024 );
		var decoder = NativeEngine.OpusDecoder.Open( sampleRate, channels );
		if ( decoder.IsNull ) throw new InvalidOperationException( "Could not allocate an Opus decoder." );
		try
		{
			for ( int i = 0; i < count; i++ )
			{
				var packet = packets[i].Span;
				int size = packet.Length;
				if ( size is <= 0 or > maxPacketBytes || size > maxInputBytes - encoded )
					throw new ArgumentException( "Opus packet data exceeds the allowed input range.", nameof( packets ) );
				encoded += size;
				packet.CopyTo( input );

				int frames;
				fixed ( byte* src = input, dst = decoded )
				{
					frames = decoder.Decode( (IntPtr)src, size, (IntPtr)dst, maxFrames );
				}
				if ( frames <= 0 || frames > maxFrames ) throw new ArgumentException( "Invalid Opus packet.", nameof( packets ) );
				int bytes = frames * frameSize;
				if ( bytes > maxPcmBytes - pcm.Length ) throw new ArgumentException( "Decoded sound is too large.", nameof( packets ) );
				pcm.Write( decoded, 0, bytes );
			}
			int framesDecoded = (int)pcm.Length / frameSize;
			int samples = sampleCount ?? framesDecoded;
			if ( preSkip < 0 || samples < 0 || samples > framesDecoded - preSkip )
				throw new System.IO.InvalidDataException( "Opus sample range exceeds decoded frames" );

			var data = pcm.GetBuffer().AsSpan( preSkip * frameSize, samples * frameSize );
			return Create( filename, data, channels, (uint)sampleRate, 0, (uint)samples, samples / (float)sampleRate, options.LoopStart, options.LoopEnd );
		}
		finally
		{
			decoder.Close();
		}
	}

	/// <summary>
	/// Load sound from OGG vorbis.
	/// </summary>
	/// <param name="filename">Sound name</param>
	/// <param name="data">OGG file data</param>
	/// <param name="loadOptions">Loop options</param>
	public static unsafe SoundFile FromOgg( string filename, Span<byte> data, LoadOptions? loadOptions = null )
	{
		ThreadSafe.AssertIsMainThread( "SoundFile.FromOgg" );

		var options = loadOptions ?? new LoadOptions();

		if ( !filename.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
			filename = System.IO.Path.ChangeExtension( filename, "vsnd" );

		if ( Loaded.TryGetValue( filename, out var soundFile ) )
			return soundFile;

		if ( data.Length <= 0 )
			throw new ArgumentException( "Invalid data" );

		var soundData = SoundData.FromOGG( data );
		if ( options.Channel is { } channel ) soundData.SelectChannel( channel );
		var pcmData = soundData.PCMData ?? throw new ArgumentException( "Invalid OGG file" );

		var format = 0;
		if ( soundData.Format == 1 )
		{
			if ( soundData.BitsPerSample == 8 ) format = 1;
			else if ( soundData.BitsPerSample == 16 ) format = 0;
		}
		else if ( soundData.Format == 3 )
		{
			format = 3;
		}

		var loopStart = options.LoopStart >= 0 ? options.LoopStart : (options.Loop ? 0 : -1);
		var loopEnd = options.LoopEnd;

		return Create( filename, pcmData, soundData.Channels, soundData.SampleRate, format, soundData.SampleCount, soundData.Duration, loopStart, loopEnd );
	}

	[Obsolete( $"Use {nameof( FromPcm )}( filename, data, {nameof( PcmOptions )} )" )]
	public static SoundFile FromPcm( string filename, Span<byte> data, int channels, uint rate, int bits, bool loop )
		=> FromPcm( filename, data, new PcmOptions { Channels = channels, Rate = rate, Bits = bits, Loop = loop } );

	[Obsolete( $"Use {nameof( FromPcm )}( filename, data, {nameof( PcmOptions )} )" )]
	public static SoundFile FromPcm( string filename, Span<byte> data, int channels, uint rate, int bits, int loopStart, int loopEnd )
		=> FromPcm( filename, data, new PcmOptions { Channels = channels, Rate = rate, Bits = bits, LoopStart = loopStart, LoopEnd = loopEnd } );

	[Obsolete( $"Use {nameof( FromWav )}( filename, data, {nameof( LoadOptions )} )" )]
	public static SoundFile FromWav( string filename, Span<byte> data, bool loop )
		=> FromWav( filename, data, new LoadOptions { Loop = loop } );

	[Obsolete( $"Use {nameof( FromWav )}( filename, data, {nameof( LoadOptions )} )" )]
	public static SoundFile FromWav( string filename, Span<byte> data, int loopStart, int loopEnd )
		=> FromWav( filename, data, new LoadOptions { LoopStart = loopStart, LoopEnd = loopEnd } );

	[Obsolete( $"Use {nameof( FromMp3 )}( filename, data, {nameof( LoadOptions )} )" )]
	public static SoundFile FromMp3( string filename, Span<byte> data, bool loop )
		=> FromMp3( filename, data, new LoadOptions { Loop = loop } );

	[Obsolete( $"Use {nameof( FromMp3 )}( filename, data, {nameof( LoadOptions )} )" )]
	public static SoundFile FromMp3( string filename, Span<byte> data, int loopStart, int loopEnd )
		=> FromMp3( filename, data, new LoadOptions { LoopStart = loopStart, LoopEnd = loopEnd } );

	// this is a fucking mess

	// TODO: Document. What's the difference beetween preloading here and precaching in Load()? What does this do that Load() doesn't?
	public async Task<bool> LoadAsync()
	{
		if ( native.IsNull ) return false;
		if ( sound.IsValid ) return true;

		g_pSoundSystem.PreloadSound( native );

		RealTimeSince timeout = 0;

		// We need to wait until the sound has loaded
		while ( !native.IsValidForPlayback() )
		{

			await Task.Yield();
			if ( !native.IsValid ) return false;

			if ( timeout > 3 )
			{
				return false;
			}
		}

		sound = native.GetSound();

		return true;
	}

	public void Preload()
	{
		if ( native.IsNull ) return;
		if ( sound.IsValid ) return;

		g_pSoundSystem.PreloadSound( native );

		sound = native.GetSound();
	}

	internal enum CacheStatus
	{
		NotLoaded = 0,
		IsLoaded,
		ErrorLoading,
	};

	/// <summary>
	/// Request decompressed audio samples. Multi-channel sounds are downmixed to mono.
	/// </summary>
	public Task<short[]> GetSamplesAsync() => GetSamplesAsync( false );

	/// <summary>
	/// Request decompressed audio samples. Stereo sounds keep both channels, interleaved
	/// (L,R,L,R..). Sounds with any other channel count are downmixed to mono.
	/// </summary>
	public Task<short[]> GetSamplesInterleavedAsync() => GetSamplesAsync( true );

	async Task<short[]> GetSamplesAsync( bool interleaved )
	{
		if ( native.IsNull )
			return null;

		g_pSoundSystem.PreloadSound( native );

		RealTimeSince timeout = 0;

		// We need to wait until the sound has loaded before trying to load the source
		while ( !native.IsValidForPlayback() )
		{
			await Task.Yield();

			if ( timeout > 10 )
			{
				return null;
			}
		}

		// make sure the sound handle is valid so things like Channels work below
		if ( !sound.IsValid )
			sound = native.GetSound();

		timeout = 0;

		using ( var mixer = native.CreateMixer() )
		{
			// Failed to create mixer -> bail to prevent native crash
			if ( mixer.IsNull ) return null;

			while ( !mixer.IsReadyToMix() )
			{
				// A decoder failure is terminal, not an async load still in progress.
				if ( !mixer.ShouldContinueMixing() ) return null;

				await Task.Yield();

				if ( timeout > 10 )
				{
					return null;
				}

				continue;
			}


			return GetSamples( interleaved );
		}
	}

	unsafe short[] GetSamples( bool interleaved )
	{
		int sampleCount = native.GetSampleCount();
		if ( sampleCount == 0 )
		{
			return null;
		}

		// the native interleaved path only preserves stereo - anything else comes back mono
		if ( interleaved && Channels == 2 )
		{
			sampleCount *= 2;
		}

		// TODO: do something better than allocating an array each time?
		var samples = new short[sampleCount];

		fixed ( short* memory = &samples[0] )
		{
			var ok = interleaved
				? native.GetSamplesInterleaved( (IntPtr)memory, (uint)sampleCount )
				: native.GetSamples( (IntPtr)memory, (uint)sampleCount );

			if ( !ok )
				return null;
		}

		return samples;
	}
}
