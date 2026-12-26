using System.Threading;
using NativeEngine;

namespace Sandbox.Audio;

/// <summary>Feeds SDL ahead of playback. The device callback covers a late feeder.</summary>
internal static class AudioOutput
{
	static IntPtr stream;
	static bool initialized;
	static long nextDeviceCheck;
	static bool deviceListDirty;
	static double silentFrames;
	const int DeviceCheckIntervalMs = 2000;
	internal static bool IsOpen => stream != IntPtr.Zero;
	internal static string DeviceId { get; private set; } = "";
	internal static int QueuedFrames => AudioNative.QueuedFrames( stream );
	internal static bool DeviceListDirty => deviceListDirty;
	internal static long NextDeviceCheck => nextDeviceCheck;

	internal static void Initialize()
	{
		initialized = AudioNative.Initialize();
		deviceListDirty = false;
		if ( initialized ) SetDevice( "" );
	}

	internal static void Shutdown()
	{
		if ( !initialized ) return;
		Disconnect();
		initialized = false;
		deviceListDirty = false;
		nextDeviceCheck = 0;
		AudioNative.Shutdown();
	}

	internal static void SetDevice( string id )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !initialized ) return;
		uint.TryParse( id, out var device );

		// Close the existing stream first so exclusive ALSA devices do not fail with EBUSY
		// or briefly hold two open PCM handles and playback threads.
		Disconnect();

		var next = AudioNative.Open( device, (int)AudioEngine.SamplingRate );
		if ( next == IntPtr.Zero && device != 0 )
		{
			device = 0;
			next = AudioNative.Open( 0, (int)AudioEngine.SamplingRate );
		}

		if ( next == IntPtr.Zero )
		{
			nextDeviceCheck = Environment.TickCount64 + DeviceCheckIntervalMs;
			return;
		}

		stream = next;
		DeviceId = device == 0 ? "" : device.ToString();
		deviceListDirty = false;
	}

	// Only the main thread may close a stream, after both mixing paths have stopped.
	internal static void Disconnect()
	{
		ThreadSafe.AssertIsMainThread();
		Stop();
		if ( IsOpen ) AudioNative.Close( stream );
		stream = default;
		silentFrames = 0;
		DeviceId = "";
		nextDeviceCheck = Environment.TickCount64 + DeviceCheckIntervalMs;
	}

	/// <summary>
	/// SDL reported an audio device arrival or removal. Check the active device on the next
	/// update and allow immediate reconnection if output is currently disconnected.
	/// </summary>
	internal static void OnAudioDevicesChanged()
	{
		deviceListDirty = true;
		nextDeviceCheck = 0;
	}

	internal static unsafe List<(string Id, string Name)> Devices()
	{
		List<(string, string)> devices = [("", "System Default")];
		if ( !initialized ) return devices;
		var ids = AudioNative.GetDevices( out int count );
		if ( ids == IntPtr.Zero ) return devices;
		try
		{
			foreach ( uint id in new ReadOnlySpan<uint>( (void*)ids, count ) )
				devices.Add( (id.ToString(), AudioNative.DeviceName( id )) );
		}
		finally
		{
			AudioNative.FreeDevices( ids );
		}
		return devices;
	}

	internal static void ClearBuffer()
	{
		if ( IsOpen ) AudioNative.ClearBuffer( stream );
	}

	static Thread feeder;
	static volatile bool running;
	static volatile bool muted;
	static float gain;
	static readonly float[] interleaved = new float[2 * AudioEngine.MixBufferSize];

	// Main thread. Muted voices still advance and finish.
	internal static void Update( bool mute, float delta )
	{
		muted = mute;
		if ( running )
		{
			// SDL follows the default device, but a selected device can disappear while its stream still drains.
			if ( !deviceListDirty ) return;
			deviceListDirty = false;
			if ( DeviceId.Length == 0 || Devices().Exists( device => device.Id == DeviceId ) ) return;
			Disconnect();
		}

		// A feeder that exited on a queue error still owns the failed stream.
		if ( feeder is not null ) Disconnect();
		if ( initialized && !IsOpen && Environment.TickCount64 >= nextDeviceCheck ) SetDevice( "" );
		if ( IsOpen && !AudioNative.Resume( stream ) ) Disconnect();
		if ( !IsOpen )
		{
			if ( Application.IsHeadless ) return;

			// Keep the voice clock moving without decoding or running DSP. Bound catch-up after a stall.
			silentFrames += Math.Clamp( delta, 0, 0.25f ) * AudioEngine.SamplingRate;
			while ( silentFrames >= AudioEngine.MixBufferSize )
			{
				MixingThread.MixOneBuffer( silent: true );
				silentFrames -= AudioEngine.MixBufferSize;
			}
			return;
		}

		gain = 0;

		running = true;
		feeder = new Thread( Feed )
		{
			IsBackground = true,
			Name = "Audio Mix Feeder",
			Priority = ThreadPriority.Highest
		};
		feeder.Start();
	}

	// Called before SDL destroys the stream, including during device changes.
	internal static void Stop()
	{
		running = false;
		feeder?.Join();
		feeder = null;
		// Drain a callback already inside the mixer before closing the device.
		lock ( MixingThread.LockObject ) { }
	}

	static void Feed()
	{
		while ( running )
		{
			int target = AudioEngine.Loading ? (int)(AudioEngine.SamplingRate * 0.5f) : 4 * AudioEngine.MixBufferSize;
			int queued = QueuedFrames;
			if ( queued < 0 )
			{
				running = false;
				return;
			}
			if ( queued >= target )
			{
				Thread.Sleep( 1 );
				continue;
			}

			if ( !TryMix() || QueuedFrames <= queued )
				Thread.Sleep( 10 );
		}
	}

	internal static void OnDemand( int frames )
	{
		while ( running && frames > 0 && TryMix() )
			frames -= AudioEngine.MixBufferSize;
	}

	static bool TryMix()
	{
		// SDL holds the stream lock during OnDemand. Never wait here for a feeder
		// trying to submit a block, or for a hotload which has paused mixing.
		if ( !MixingThread.LockObject.TryEnter() ) return false;
		try
		{
			if ( !running ) return false;
			MixingThread.MixOneBuffer();
			return true;
		}
		finally
		{
			MixingThread.LockObject.Exit();
		}
	}

	internal static unsafe void Submit( MultiChannelBuffer output )
	{
		if ( !IsOpen || output.ChannelCount != 2 ) return;

		float delta = AudioEngine.MixBufferSize / (AudioEngine.SamplingRate * 0.1f);
		float next = Math.Clamp( gain + (muted ? -delta : delta), 0f, 1f );
		if ( gain != 1 || next != 1 ) output.Ramp( gain, next );
		gain = next;

		Interleave( output, interleaved );
		fixed ( float* data = interleaved )
			AudioNative.Submit( stream, (IntPtr)data, AudioEngine.MixBufferSize );

		if ( ScreenRecorder.IsRecording() )
			ScreenRecorder.RecordAudioSample( output );
	}

	internal static void Interleave( MultiChannelBuffer input, Span<float> dst )
	{
		if ( input.ChannelCount == 2 )
		{
			var left = input.Get( 0 ).Buffer;
			var right = input.Get( 1 ).Buffer;
			for ( int i = 0; i < left.Length; i++ )
			{
				dst[2 * i] = left[i];
				dst[2 * i + 1] = right[i];
			}
			return;
		}

		for ( int c = 0; c < input.ChannelCount; c++ )
		{
			var samples = input.Get( c ).Buffer;
			for ( int i = 0; i < samples.Length; i++ )
				dst[i * input.ChannelCount + c] = samples[i];
		}
	}
}
