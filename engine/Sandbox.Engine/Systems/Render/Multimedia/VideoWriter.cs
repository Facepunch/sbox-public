using NativeEngine;
using System.IO;
using System.Threading;
namespace Sandbox;

/// <summary>
/// Allows the creation of video content by encoding a sequence of frames.
/// </summary>
[Expose]
public sealed class VideoWriter : IDisposable
{
	/// <summary>
	/// Encoding settings. Zero frame rate and bitrate select the defaults of 60 fps and 8 Mbps.
	/// </summary>
	public struct Config
	{
		/// <summary>
		/// Source width in pixels, between 2 and 7680.
		/// </summary>
		public int Width;

		/// <summary>
		/// Source height in pixels, between 2 and 4320.
		/// </summary>
		public int Height;

		/// <summary>
		/// Frames per second, from 1 to 240, or zero for 60.
		/// </summary>
		public int FrameRate;

		/// <summary>
		/// Megabits per second, from 1 to 100, or zero for 8.
		/// </summary>
		public int Bitrate;

		/// <summary>
		/// Video codec.
		/// </summary>
		public Codec Codec;

		/// <summary>
		/// Output container.
		/// </summary>
		public Container Container;

		/// <summary>
		/// Encoding speed and quality.
		/// </summary>
		public EncodingPreset Preset;

		/// <summary>
		/// Audio codec.
		/// </summary>
		public AudioCodec AudioCodec;

		/// <summary>
		/// Whether to encode transparency when supported by the codec.
		/// </summary>
		public bool Transparency;

		/// <summary>Record the game's sound with the frames, through <see cref="SteppedCapture"/>.</summary>
		internal bool GameAudio;

		/// <summary>With <see cref="GameAudio"/>: engine frames rendered per video frame, such as sub-frames blended for motion blur. 0 means 1.</summary>
		internal int TicksPerFrame;

		/// <summary>
		/// Can this container hold the video and audio codecs.
		/// </summary>
		public bool IsCodecSupported()
		{
			// Validate codec support based on container
#pragma warning disable CS0618 // Intentional: H265/VP8 are obsolete but still accepted for backward compat
			var video = Container switch
			{
				Container.MP4 => Codec is Codec.AV1 or Codec.VP9 or Codec.H264 or Codec.H265,
				Container.WebM => Codec is Codec.AV1 or Codec.VP9 or Codec.VP8,
				Container.WebP => Codec == Codec.WebP,
				_ => false,
			};
#pragma warning restore CS0618

			// WebM holds Opus audio only
			return video && !(Container == Container.WebM && AudioCodec != AudioCodec.Opus);
		}

#pragma warning disable CS0618 // Intentional: obsolete codecs still map for backward compat
		internal string CodecName => Codec switch
		{
			Codec.VP8 or Codec.H265 => "av1",
			Codec.H264 => "h264",
			Codec.VP9 => "vp9",
			Codec.AV1 => "av1",
			Codec.WebP => "webp",
			_ => null,
		};
#pragma warning restore CS0618

		internal string AudioCodecName => AudioCodec switch
		{
			AudioCodec.AAC => "aac",
			_ => "opus",
		};

		internal string ContainerName => Container.ToString().ToLower();
	}

	/// <summary>
	/// Available video codecs.
	/// </summary>
	[Expose]
	public enum Codec
	{
		/// <summary>
		/// H.264 codec, encoded by Windows on the GPU where it can be, else on the CPU. Plays almost
		/// everywhere. MP4 only. Where Windows has no H.264 encoder, AV1 is used instead.
		/// </summary>
		H264,

		/// <summary>
		/// Obsolete: H.265 is no longer supported, if used will map to AV1 instead.
		/// </summary>
		[Obsolete( "H.265 is no longer supported, use VP9 instead" )]
		H265,

		/// <summary>
		/// Obsolete: VP8 is no longer supported, if used will map to VP9 instead.
		/// </summary>
		[Obsolete( "VP8 is no longer supported, use VP9 instead" )]
		VP8,

		/// <summary>
		/// VP9 codec (supports transparency)
		/// </summary>
		VP9,

		/// <summary>
		/// WebP codec (supports transparency)
		/// </summary>
		WebP,

		/// <summary>
		/// AV1 codec — excellent compression, slower encoding.
		/// </summary>
		AV1,
	}

	/// <summary>
	/// Controls the speed/quality tradeoff of video encoding.
	/// </summary>
	[Expose]
	public enum EncodingPreset
	{
		/// <summary>
		/// Optimized for speed. Suitable for real-time recording.
		/// </summary>
		Fast,

		/// <summary>
		/// Balanced speed and quality.
		/// </summary>
		Balanced,

		/// <summary>
		/// Optimized for quality. Suitable for offline export.
		/// </summary>
		Quality,
	}

	/// <summary>
	/// Audio codec to use for encoding.
	/// </summary>
	[Expose]
	public enum AudioCodec
	{
		/// <summary>
		/// Opus — high quality, open codec.
		/// </summary>
		Opus,

		/// <summary>
		/// AAC, encoded by Windows. Plays almost everywhere. MP4 only. Where Windows has no AAC
		/// encoder, Opus is used instead.
		/// </summary>
		AAC,
	}

	/// <summary>
	/// Supported video containers.
	/// </summary>
	[Expose]
	public enum Container
	{
		/// <summary>
		/// MP4 container (does not support transparency)
		/// </summary>
		MP4,

		/// <summary>
		/// WebM container (supports transparency)
		/// </summary>
		WebM,

		/// <summary>
		/// WebP container (supports transparency)
		/// </summary>
		WebP,
	}


	private CVideoRecorder native;
	private Task finishTask;
	private SteppedCapture gameAudio;

	// Audio samples arrive on the audio thread, so native is only touched under this lock.
	private readonly Lock _lock = new();

	private readonly string path;
	private readonly int width;
	private readonly int height;
	private readonly int frameRate;
	private readonly int bitrate;

	/// <summary>
	/// Highest frame rate the encoders accept.
	/// </summary>
	internal const int MaxFrameRate = 240;

	/// <summary>
	/// Highest bitrate the encoders accept, in megabits per second.
	/// </summary>
	internal const int MaxBitrate = 100;

	/// <summary>
	/// Source width in pixels.
	/// </summary>
	public int Width => width;

	/// <summary>
	/// Source height in pixels.
	/// </summary>
	public int Height => height;

	/// <summary>
	/// The file this video is written to.
	/// </summary>
	public string Filename => path;

	/// <summary>
	/// Do we have space in the encoding queue for another frame?
	/// </summary>
	public bool ReadyForVideoFrame
	{
		get
		{
			lock ( _lock ) return native.IsValid && native.ReadyForVideoFrame();
		}
	}

	/// <summary>
	/// Creates a video with a unique name in the screenshots folder.
	/// </summary>
	public static VideoWriter Create( Config config )
	{
		var filename = ScreenCaptureUtility.GenerateScreenshotFilename( config.ContainerName );
		Directory.CreateDirectory( Path.GetDirectoryName( filename ) );
		return new VideoWriter( filename, config );
	}

	internal VideoWriter( string path, Config config )
	{
		// A null string is marshalled as a null pointer, which native Initialize copies without checking
		ArgumentNullException.ThrowIfNull( path );
		ValidateConfig( config );

		this.path = path;

		width = config.Width;
		height = config.Height;
		frameRate = config.FrameRate > 0 ? config.FrameRate : 60;
		bitrate = config.Bitrate > 0 ? config.Bitrate : 8;

		var audioSampleRate = (int)Audio.AudioEngine.SamplingRate;
		var audioChannels = 2;

		native = CVideoRecorder.Create();
		if ( !native.Initialize( this.path, width, height, frameRate, bitrate, audioSampleRate, audioChannels, config.CodecName, config.ContainerName, (int)config.Preset, config.AudioCodecName, config.Transparency ) )
		{
			Dispose();
			throw new InvalidOperationException( "Failed to initialize the video encoder." );
		}

		if ( config.GameAudio )
		{
			try
			{
				gameAudio = new SteppedCapture( this, frameRate, Math.Max( 1, config.TicksPerFrame ) );
			}
			catch
			{
				Dispose();
				throw;
			}
		}
	}

	internal static void ValidateConfig( Config config )
	{
		if ( config.Width is < 2 or > 7680 ) throw new ArgumentOutOfRangeException( nameof( config.Width ) );
		if ( config.Height is < 2 or > 4320 ) throw new ArgumentOutOfRangeException( nameof( config.Height ) );
		if ( config.FrameRate is < 0 or > MaxFrameRate ) throw new ArgumentOutOfRangeException( nameof( config.FrameRate ) );
		if ( config.Bitrate is < 0 or > MaxBitrate ) throw new ArgumentOutOfRangeException( nameof( config.Bitrate ) );
		if ( !Enum.IsDefined( config.Preset ) ) throw new ArgumentOutOfRangeException( nameof( config.Preset ) );
		if ( !Enum.IsDefined( config.AudioCodec ) ) throw new ArgumentOutOfRangeException( nameof( config.AudioCodec ) );
		if ( config.TicksPerFrame < 0 ) throw new ArgumentOutOfRangeException( nameof( config.TicksPerFrame ) );
		if ( !config.IsCodecSupported() )
			throw new ArgumentException( $"{config.Container} container does not support {config.Codec} video with {config.AudioCodec} audio", nameof( config ) );
	}

	~VideoWriter()
	{
		MainThread.QueueDispose( this );
	}

	/// <summary>
	/// Dispose this recorder, the encoder will be flushed and video finalized.
	/// </summary>
	public void Dispose()
	{
		// Game audio's last frames are mixed on the main thread, before the recorder goes
		if ( gameAudio is not null && (!ThreadSafe.IsMainThread || ThreadSafe.IsRenderThread) )
		{
			GC.SuppressFinalize( this );
			MainThread.Queue( Dispose );
			return;
		}

		gameAudio?.Dispose();

		CVideoRecorder recorder;
		lock ( _lock )
		{
			recorder = native;
			native = IntPtr.Zero;
		}

		if ( recorder.IsValid ) recorder.Destroy();
		GC.SuppressFinalize( this );
	}

	/// <summary>
	/// Finish creating this video. The encoder is flushed and the video finalized on a worker thread.
	/// Further frames are rejected immediately, and calling this again returns the same task.
	/// </summary>
	public Task FinishAsync()
	{
		lock ( _lock )
		{
			if ( finishTask is not null ) return finishTask;
			if ( !native.IsValid ) return Task.CompletedTask;

			GC.SuppressFinalize( this );
			if ( gameAudio is not null ) return finishTask = FinishWithGameAudio();

			var recorder = native;
			native = IntPtr.Zero;
			return finishTask = Task.Run( () => recorder.Destroy() );
		}
	}

	private async Task FinishWithGameAudio()
	{
		var mixed = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		MainThread.Queue( () => { try { gameAudio.Dispose(); } finally { mixed.SetResult(); } } );
		await mixed.Task;

		CVideoRecorder recorder;
		lock ( _lock )
		{
			recorder = native;
			native = IntPtr.Zero;
		}

		if ( recorder.IsValid ) await Task.Run( () => recorder.Destroy() );
	}

	/// <summary>
	/// Add a frame of data to be encoded. Timestamp is in microseconds. 
	/// If a timestamp is not specified, it will use an incremented 
	/// frame count as the timestamp.
	/// </summary>
	/// <param name="data">The frame data to be encoded.</param>
	/// <param name="timestamp">The timestamp for the frame in microseconds. If not specified, an incremented frame count will be used.</param>
	public unsafe bool AddFrame( ReadOnlySpan<byte> data, TimeSpan? timestamp = default )
	{
		if ( data.Length != width * height * 4 )
			throw new ArgumentException( "Invalid frame data", nameof( data ) );

		if ( timestamp is { Ticks: < 0 } )
			throw new ArgumentOutOfRangeException( nameof( timestamp ) );

		long mcs = (long)(timestamp?.TotalMicroseconds ?? -1);

		lock ( _lock )
		{
			if ( !native.IsValid || finishTask is not null )
				return false;

			fixed ( byte* dataPtr = data )
			{
				native.AddVideoFrame( (IntPtr)dataPtr, mcs );
			}

			// Under the lock, so a frame encoded before FinishAsync always has its sound mixed
			gameAudio?.FrameAdded();
			return true;
		}
	}

	/// <summary>
	/// Add a frame of data to be encoded. Timestamp is in microseconds. 
	/// If a timestamp is not specified, it will use an incremented 
	/// frame count as the timestamp.
	/// </summary>
	/// <param name="bitmap">The frame data to be encoded.</param>
	/// <param name="timestamp">The timestamp for the frame in microseconds. If not specified, an incremented frame count will be used.</param>
	public unsafe bool AddFrame( Bitmap bitmap, TimeSpan? timestamp = default )
	{
		lock ( bitmap.Sync )
		{
			return AddFrame( bitmap.GetBuffer(), timestamp );
		}
	}

	/// <summary>
	/// Internal for now as I have no idea, how to expose audio recording in a good way yet.
	/// </summary>
	internal void AddAudioSamples( CAudioMixDeviceBuffers buffers )
	{
		lock ( _lock )
		{
			if ( native.IsValid ) native.AddAudioSamples( buffers );
		}
	}
}
