using System.Threading;
using Sandbox.Tasks;

namespace Sandbox;

/// <summary>
/// Records the game's sound into a <see cref="VideoWriter"/> with <see cref="VideoWriter.Config.GameAudio"/>. The game
/// clock holds until the first frame is added, then steps a fixed amount per engine frame, and the device is sent
/// silence while each added frame's sound is mixed into the writer. One at a time.
/// </summary>
internal sealed class SteppedCapture : IDisposable
{
	static SteppedCapture _active;

	readonly VideoWriter _writer;
	readonly double _step;
	readonly FrameSteppedAudioClock _audioClock;
	readonly CancellationTokenSource _stop = new();

	int _framesAdded;
	int _framesMixed;
	ulong _lastTickedFrame;

	internal SteppedCapture( VideoWriter writer, int frameRate, int ticksPerFrame )
	{
		ThreadSafe.AssertIsMainThread();
		if ( _active is not null ) throw new InvalidOperationException( "Another video writer is already recording game audio" );
		if ( Networking.IsClient || Connection.All.Count > 1 ) throw new InvalidOperationException( "Can't record game audio in a network session" );
		if ( !Audio.MultiChannelBuffer.Recordable ) throw new InvalidOperationException( "Can't record game audio: the output device's mix isn't stereo at 4 bytes a sample" );

		_writer = writer;
		_step = 1.0 / ((double)frameRate * ticksPerFrame);
		_audioClock = new FrameSteppedAudioClock( frameRate, (int)Audio.AudioEngine.SamplingRate, Audio.AudioEngine.MixBufferSize );

		// Held until the first frame: frames rendered before it, such as warm-up, are not in the video
		RealTime.SimulatedNow = RealTime.NowDouble;
		Audio.MixingThread.SetCaptured( true );
		_active = this;
		_ = StepClock();
	}

	async Task StepClock()
	{
		while ( _active == this )
		{
			await SyncContext.FrameStage.Update.Await( _stop.Token );

			// Every ticking scene triggers Update: step once per engine frame
			if ( _active != this || Application.FrameCount == _lastTickedFrame || Volatile.Read( ref _framesAdded ) == 0 ) continue;
			_lastTickedFrame = Application.FrameCount;

			RealTime.SimulatedNow = (RealTime.SimulatedNow ?? RealTime.NowDouble) + _step;
			MixAddedFrames();
		}
	}

	/// <summary>A video frame was added to the writer. Any thread.</summary>
	internal void FrameAdded() => Interlocked.Increment( ref _framesAdded );

	void MixAddedFrames()
	{
		for ( var added = Volatile.Read( ref _framesAdded ); _framesMixed < added; _framesMixed++ )
		{
			for ( var buffers = _audioClock.NextFrame(); buffers > 0; buffers-- )
				Audio.MixingThread.MixTo( _writer.AddAudioSamples );
		}
	}

	/// <summary>Mix what's left and hand the clock and sound back. Main thread, before the writer is finished.</summary>
	public void Dispose()
	{
		if ( !ThreadSafe.IsMainThread || ThreadSafe.IsRenderThread ) throw new InvalidOperationException( "Game audio capture must be stopped on the main thread" );
		if ( _active != this ) return;

		MixAddedFrames();

		_active = null;
		_stop.Cancel();
		Audio.MixingThread.SetCaptured( false );
		RealTime.SimulatedNow = null;
	}
}
