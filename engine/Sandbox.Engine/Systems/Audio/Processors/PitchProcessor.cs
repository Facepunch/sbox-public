using NativeEngine;

namespace Sandbox.Audio;

[Expose]
public sealed class PitchProcessor : AudioProcessor<PitchProcessor.State>
{
	[Range( 0.5f, 2.0f )]
	public float Pitch { get; set; } = 1;

	public class State : ListenerState
	{
		readonly PitchShift[] shifts = new PitchShift[8];

		protected override void OnDestroy()
		{
			foreach ( var shift in shifts )
				if ( shift.IsValid ) MainThread.QueueDispose( shift );
			Array.Clear( shifts );
		}

		internal unsafe void Process( MultiChannelBuffer input, MultiChannelBuffer output, float pitch )
		{
			int channels = Math.Min( input.ChannelCount, output.ChannelCount );
			for ( int c = 0; c < channels; ++c )
			{
				if ( shifts[c].IsNull ) shifts[c] = PitchShift.Create();
				fixed ( float* src = input.Get( c ).Buffer, dst = output.Get( c ).Buffer )
					shifts[c].Process( (IntPtr)src, (IntPtr)dst, pitch );
			}
			GC.KeepAlive( this );
		}
	}

	internal override void Process( MultiChannelBuffer input, MultiChannelBuffer output )
		=> CurrentState.Process( input, output, Pitch );
}
