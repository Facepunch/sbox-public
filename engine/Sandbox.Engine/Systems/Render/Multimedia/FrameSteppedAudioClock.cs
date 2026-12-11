namespace Sandbox;

/// <summary>
/// The audio clock of a frame-stepped recording: how many mix buffers to add after each frame so the sound keeps pace
/// with the frame count. A frame's samples rarely fill whole buffers, so each frame's target is worked out from the frame
/// count rather than summed per frame, and the sound stays within one buffer of the picture however long the recording
/// runs.
/// </summary>
internal sealed class FrameSteppedAudioClock
{
	readonly int _frameRate;
	readonly int _sampleRate;
	readonly int _bufferSize;
	long _frames;

	public FrameSteppedAudioClock( int frameRate, int sampleRate, int bufferSize )
	{
		if ( frameRate <= 0 || sampleRate <= 0 || bufferSize <= 0 ) throw new ArgumentOutOfRangeException();
		_frameRate = frameRate;
		_sampleRate = sampleRate;
		_bufferSize = bufferSize;
	}

	/// <summary>Samples mixed so far.</summary>
	public long MixedSamples { get; private set; }

	/// <summary>Samples the frames so far are due, by the end of the last one.</summary>
	public long DueSamples => _frames * _sampleRate / _frameRate;

	/// <summary>One more frame: the buffers to mix for it, after which <see cref="MixedSamples"/> covers it.</summary>
	public int NextFrame()
	{
		_frames++;

		var count = 0;
		while ( MixedSamples < DueSamples )
		{
			MixedSamples += _bufferSize;
			count++;
		}

		return count;
	}
}
