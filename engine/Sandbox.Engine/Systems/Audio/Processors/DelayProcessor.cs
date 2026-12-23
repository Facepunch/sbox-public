namespace Sandbox.Audio;

[Expose]
public sealed class DelayProcessor : AudioProcessor<DelayProcessor.State>
{
	[Range( 0, 1 )]
	public float Delay { get; set; } = 0.2f;

	[Range( 0, 1 )]
	public float Volume { get; set; } = 0.5f;

	public class State : ListenerState
	{
		float[] history = [];
		int position;

		internal void Process( MultiChannelBuffer input, MultiChannelBuffer output, float delay, float volume )
		{
			int channels = Math.Min( input.ChannelCount, output.ChannelCount );
			int frames = (int)MathF.Ceiling( Math.Clamp( delay, 0, 3 ) * AudioEngine.SamplingRate );
			if ( history.Length != frames * channels )
			{
				history = new float[frames * channels];
				position = 0;
			}

			// The same gain applies to the mix and the delayed feedback.
			float gain = MathF.Pow( 10, Math.Clamp( volume, 0, 1 ) - 1 );
			for ( int c = 0; c < channels; ++c )
			{
				var src = input.Get( c ).Buffer;
				var dst = output.Get( c ).Buffer;
				if ( frames == 0 )
				{
					// The zero-delay tap is the current input, with no feedback history.
					for ( int i = 0; i < src.Length; ++i )
						dst[i] = src[i] * (2 * gain);
					continue;
				}

				var line = history.AsSpan( c * frames, frames );
				int cursor = position;
				for ( int i = 0; i < src.Length; ++i )
				{
					float sample = src[i];
					float echo = line[cursor] * gain;
					line[cursor] = sample + echo;
					dst[i] = sample * gain + echo;
					if ( ++cursor == frames ) cursor = 0;
				}
			}
			if ( frames > 0 ) position = (position + AudioEngine.MixBufferSize) % frames;
		}
	}

	internal override void Process( MultiChannelBuffer input, MultiChannelBuffer output )
		=> CurrentState.Process( input, output, Delay, Volume );
}
