using Borealis.Source2.Sounds;
using NativeEngine;
using System.Buffers.Binary;
using System.IO;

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
		/// Bits per sample (8 or 16).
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

	internal Audio.PcmClip Pcm { get; private set; }
	internal int SampleCount { get; private set; }
	public SoundFormat Format { get; private set; }
	public int Channels { get; private set; }
	public int Rate { get; private set; }
	public float Duration { get; private set; }
	public int BitsPerSample => Format == SoundFormat.PCM8 ? 8 : 16;
	public int BytesPerSample => Format == SoundFormat.ADPCM ? 1 : BitsPerSample / 8;
	public int SampleFrameSize => Format == SoundFormat.ADPCM ? 1 : BytesPerSample * Channels;

	bool destroyed;
	public override bool IsValid => !destroyed;
	public bool IsLoaded => Pcm is not null || !encoded.IsEmpty;
	public bool IsValidForPlayback => IsLoaded;

	// Generated sounds have no backing file. Compiled samples live as long as
	// their event, playing handle or other caller holds the SoundFile.
	static readonly Dictionary<string, SoundFile> runtime = new( StringComparer.OrdinalIgnoreCase );
	static readonly Dictionary<string, WeakReference<SoundFile>> compiled = new( StringComparer.OrdinalIgnoreCase );

	private SoundFile() { }

	static string SoundPath( string filename )
	{
		filename = FixPath( filename );
		return filename.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) ? filename : System.IO.Path.ChangeExtension( filename, "vsnd" );
	}

	internal static bool TryGetLoaded( string filename, out SoundFile file )
	{
		if ( runtime.TryGetValue( filename, out file ) && !file.destroyed ) return true;
		if ( compiled.TryGetValue( filename, out var entry ) && entry.TryGetTarget( out file ) && !file.destroyed ) return true;
		file = null;
		return false;
	}

	internal static void Init() => Shutdown();

	internal static void Shutdown()
	{
		foreach ( var entry in compiled.Values )
			if ( entry.TryGetTarget( out var file ) ) file.Destroy();
		foreach ( var file in runtime.Values ) file.Destroy();
		compiled.Clear();
		runtime.Clear();
	}

	internal override void Destroy()
	{
		destroyed = true;
		var path = ResourcePath;
		if ( !string.IsNullOrEmpty( path ) )
		{
			MainThread.Queue( () =>
			{
				if ( compiled.TryGetValue( path, out var entry ) && !entry.TryGetTarget( out _ ) )
					compiled.Remove( path );
			} );
		}
		ForgetSamples();
		base.Destroy();
	}

	/// <summary>
	/// Its compiled file changed: if it's loaded, stops it and loads the new one.
	/// </summary>
	internal static void ReloadIfLoaded( string filename )
	{
		if ( !TryGetLoaded( filename, out var file ) ) return;

		SoundHandle.StopAll( file );
		file.ForgetSamples();
		file.Preload();
	}

	/// <summary>
	/// Load a new sound from disk. Includes automatic caching.
	/// </summary>
	/// <param name="filename">The file path to load the sound from.</param>
	/// <returns>The loaded sound file, or null if failed.</returns>
	public static SoundFile Load( string filename )
	{
		ThreadSafe.AssertIsMainThread( "SoundFile.Load" );

		filename = SoundPath( filename );

		if ( TryGetLoaded( filename, out var soundFile ) )
			return soundFile;

		if ( Mounting.Directory.TryLoad( filename, out object sound ) && sound is SoundFile s )
			return s;

		soundFile = new SoundFile();
		soundFile.RegisterWeakResourceId( filename );
		compiled[soundFile.ResourcePath] = new( soundFile );

		return soundFile;
	}

	/// <summary>
	/// Create a sound from interleaved PCM or a self-contained encoded stream.
	/// </summary>
	internal static SoundFile Create( string filename, ReadOnlySpan<byte> data, int channels, uint rate, int format, uint sampleCount, float duration, int loopStart, int loopEnd )
	{
		if ( Application.IsHeadless ) return null;

		var file = FromData( data, channels, rate, format, sampleCount, duration, loopStart, loopEnd );
		file.RegisterWeakResourceId( SoundPath( filename ) );
		runtime[file.ResourcePath] = file;
		return file;
	}

	internal static SoundFile FromData( ReadOnlySpan<byte> data, int channels, uint rate, int format, uint sampleCount, float duration, int loopStart, int loopEnd )
	{
		ValidateSoundLayout( data.Length, channels, format, sampleCount, ref loopStart, ref loopEnd );
		if ( channels > 8 || rate is 0 or > int.MaxValue || sampleCount == 0 )
			throw new ArgumentException( "Invalid sound layout" );

		var file = new SoundFile
		{
			Channels = channels,
			Rate = (int)rate,
			Format = (SoundFormat)format,
			SampleCount = (int)sampleCount,
			Duration = duration,
			loopStart = loopStart,
			loopEnd = loopEnd > 0 ? loopEnd : (int)sampleCount
		};

		if ( file.Format is SoundFormat.PCM16 or SoundFormat.PCM8 )
			file.Pcm = new Audio.PcmClip( data, file.Format, channels, file.Rate, file.SampleCount, loopStart, loopEnd );
		else
		{
			var bytes = GC.AllocateUninitializedArray<byte>( data.Length, pinned: true );
			data.CopyTo( bytes );
			file.encoded = bytes;
		}
		return file;
	}

	internal static void ValidateSoundLayout( int dataLength, int channels, int format, uint sampleCount, ref int loopStart, ref int loopEnd )
	{
		if ( channels is < 1 or > byte.MaxValue )
			throw new ArgumentException( $"Unsupported channel count: {channels}" );

		if ( sampleCount > int.MaxValue )
			throw new ArgumentException( "Sample count is too large" );

		// MP3 and Vorbis use variable-size packets, so there's no fixed byte count per frame.
		long frameSize = format switch
		{
			(int)SoundFormat.PCM16 => channels * 2L,
			(int)SoundFormat.PCM8 => channels,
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

		filename = SoundPath( filename );

		if ( TryGetLoaded( filename, out var sf ) )
			return sf;

		if ( data.Length <= 0 )
			throw new ArgumentException( "Invalid data" );

		var loopStart = options.LoopStart >= 0 ? options.LoopStart : (options.Loop ? 0 : -1);
		var loopEnd = options.LoopEnd;
		if ( options.Channels is < 1 or > 8 ) throw new ArgumentOutOfRangeException( nameof( pcmOptions ) );
		var bits = options.Bits;
		var format = bits == 8 ? 1 : bits == 16 ? 0 : throw new ArgumentException( $"Unsupported bits: {bits}" );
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

		filename = SoundPath( filename );

		if ( TryGetLoaded( filename, out var soundFile ) )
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

		filename = SoundPath( filename );

		if ( TryGetLoaded( filename, out var soundFile ) )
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
		filename = SoundPath( filename );
		if ( TryGetLoaded( filename, out var cached ) ) return cached;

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

		filename = SoundPath( filename );

		if ( TryGetLoaded( filename, out var soundFile ) )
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

	Task<bool> pendingLoad;
	AudioRead read;
	int generation;
	ReadOnlyMemory<byte> encoded;
	byte[] header;
	uint[] seekTable;
	int loopStart, loopEnd;

	void ForgetSamples()
	{
		generation++;
		using var cancelledRead = read;
		read = default;
		pendingLoad = null;
		Pcm = null;
		encoded = default;
		header = null;
		seekTable = null;
	}

	/// <summary>Share a single read between simultaneous plays.</summary>
	public Task<bool> LoadAsync()
	{
		if ( !ThreadSafe.IsMainThread ) return LoadOnMainThreadAsync();
		if ( destroyed ) return Task.FromResult( false );
		if ( IsLoaded ) return Task.FromResult( true );
		if ( pendingLoad is { IsCompleted: false } ) return pendingLoad;
		return pendingLoad = LoadSamplesAsync( generation );
	}

	// Keep the native read and its cancellation on the same thread as reload.
	async Task<bool> LoadOnMainThreadAsync()
	{
		await MainThread.Wait();
		return await LoadAsync();
	}

	async Task<bool> LoadSamplesAsync( int version )
	{
		// In tools, keep a resource dependency for compilation and hot reload.
		if ( Application.IsEditor && Manifest is null )
		{
			Manifest = AsyncResourceLoader.Load( ResourcePath );
			if ( Manifest is null ) return false;
			await Manifest.WaitForLoad();
			if ( version != generation || Application.IsShuttingDown ) return false;
		}

		read = AudioRead.Begin( ResourcePath + "_c" );
		if ( read.IsNull ) return false;
		try
		{
			while ( !read.IsComplete() )
			{
				await Task.Yield();
				if ( version != generation ) return false;
			}
			return ReadCompiled();
		}
		catch ( Exception e ) when ( e is InvalidDataException or ArgumentException or OverflowException )
		{
			Log.Warning( $"Invalid sound {ResourcePath}: {e.Message}" );
			return false;
		}
		finally
		{
			if ( version == generation )
			{
				using var completedRead = read;
				read = default;
			}
		}
	}

	unsafe bool ReadCompiled()
	{
		int size = read.Size();
		if ( size <= 0 || size > Array.MaxLength ) return false;
		var bytes = GC.AllocateUninitializedArray<byte>( size, pinned: true );
		fixed ( byte* ptr = bytes )
		{
			if ( !read.CopyTo( (IntPtr)ptr, size ) ) return false;
		}
		var sound = SoundResource.Read( bytes );
		fixed ( byte* ptr = bytes )
			OnLoaded( new ResourceLoadContext( ResourcePath, (IntPtr)ptr, size ) );
		Format = (SoundFormat)sound.Format;
		Channels = sound.Channels;
		Rate = sound.Rate;
		Duration = sound.Duration;
		SampleCount = sound.SampleCount;
		if ( Channels is < 1 or > 8 || Rate <= 0 || sound.Samples.IsEmpty ) return false;

		var data = sound.Samples.Span;
		if ( Format == SoundFormat.ADPCM )
		{
			var wave = sound.WaveHeader.AsSpan();
			if ( wave.Length < 22 || BinaryPrimitives.ReadUInt16LittleEndian( wave[2..] ) != Channels
				|| BinaryPrimitives.ReadUInt16LittleEndian( wave[12..] ) > 4096 ) return false;
			var decoded = SoundData.DecodeAdpcm( wave, data, null );
			data = decoded.Data;
			SampleCount = checked((int)decoded.Samples);
		}

		if ( SampleCount <= 0 || SampleCount > Array.MaxLength / Channels ) return false;
		// Compiled loop ends are inclusive.
		loopEnd = sound.LoopEnd > 0 && sound.LoopEnd < SampleCount ? sound.LoopEnd + 1 : SampleCount;
		loopStart = sound.LoopStart >= 0 && sound.LoopStart < loopEnd ? sound.LoopStart : -1;
		if ( Format is SoundFormat.PCM8 or SoundFormat.PCM16 or SoundFormat.ADPCM )
		{
			var pcmFormat = Format == SoundFormat.PCM8 ? SoundFormat.PCM8 : SoundFormat.PCM16;
			if ( (long)SampleCount * Channels * (pcmFormat == SoundFormat.PCM8 ? 1 : 2) > data.Length ) return false;
			Pcm = new Audio.PcmClip( data, pcmFormat, Channels, Rate, SampleCount, loopStart, loopEnd );
			return true;
		}

		if ( Channels > 2 ) return false;
		header = sound.WaveHeader;
		seekTable = sound.SeekTable;
		encoded = sound.Samples;
		return true;
	}

	public void Preload() => _ = LoadAsync();

	internal Audio.PcmSource CreateVoice()
	{
		if ( Pcm is not null ) return Pcm;
		return encoded.IsEmpty ? null : new Audio.DecodedVoice( this, encoded, header, seekTable, loopStart, loopEnd );
	}

	/// <summary>Request decompressed audio samples. Multi-channel sounds are downmixed to mono.</summary>
	public Task<short[]> GetSamplesAsync() => GetSamplesAsync( false );

	/// <summary>Keep stereo channels interleaved. Other layouts are downmixed to mono.</summary>
	public Task<short[]> GetSamplesInterleavedAsync() => GetSamplesAsync( true );

	async Task<short[]> GetSamplesAsync( bool interleaved )
	{
		await MainThread.Wait();
		if ( !await LoadAsync() ) return null;
		if ( Pcm is { } pcm ) return pcm.GetSamples( interleaved );
		using var voice = CreateVoice() as Audio.DecodedVoice;
		return voice?.DecodeAll( SampleCount, interleaved );
	}
}
