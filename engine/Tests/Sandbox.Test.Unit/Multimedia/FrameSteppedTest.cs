using Sandbox;

namespace EngineTests;

/// <summary>A frame-stepped recording's sound keeps pace with its frame count.</summary>
[TestClass]
public class FrameSteppedTest
{
	[TestMethod]
	[DataRow( 30 ), DataRow( 60 ), DataRow( 144 )]
	public void SoundStaysWithinOneBufferOfThePictureForAnHour( int fps )
	{
		var clock = new FrameSteppedAudioClock( fps, 44100, 512 );

		for ( long frame = 1; frame <= fps * 3600L; frame++ )
		{
			clock.NextFrame();
			var lead = clock.MixedSamples - frame * 44100 / fps;
			if ( lead is < 0 or >= 512 ) Assert.Fail( $"frame {frame}: sound leads by {lead} samples" );
		}
	}
}
