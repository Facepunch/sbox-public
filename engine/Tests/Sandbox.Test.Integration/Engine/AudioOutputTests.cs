using Sandbox.Audio;
using System;
using System.Threading;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class AudioOutputTests
{
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 8 )]
	public void InterleavePreservesChannelOrder( int channels )
	{
		using var input = new MultiChannelBuffer( channels );
		int frames = AudioEngine.MixBufferSize;
		var output = new float[channels * frames];
		for ( int c = 0; c < channels; c++ )
		{
			for ( int i = 0; i < frames; i++ )
				input.Get( c ).Buffer[i] = i * channels + c;
		}

		AudioOutput.Interleave( input, output );
		for ( int i = 0; i < output.Length; i++ )
			Assert.AreEqual( (float)i, output[i] );
	}

	[TestMethod]
	public void OneShotFinishesWhileDisconnected()
	{
		bool restore = AudioOutput.IsOpen;
		using var handle = Sound.PlayFile( SoundFile.FromPcm( $"{Guid.NewGuid():N}.vsnd", new byte[AudioEngine.MixBufferSize * 2] ) );
		handle.ListenLocal = true;
		try
		{
			AudioOutput.Disconnect();
			MixingThread.UpdateGlobals();
			float halfBlock = AudioEngine.MixBufferSize / (2 * AudioEngine.SamplingRate);
			AudioOutput.Update( false, halfBlock );
			MixingThread.ApplyWritebacks();
			Assert.IsFalse( handle.Finished );
			AudioOutput.Update( false, halfBlock );
			MixingThread.ApplyWritebacks();
			Assert.IsTrue( handle.Finished );
			Assert.IsFalse( AudioOutput.IsOpen );
		}
		finally
		{
			if ( restore ) AudioOutput.SetDevice( "" );
		}
	}

	[TestMethod]
	public void FeederFillsTheLoadingQueue()
	{
		if ( Environment.GetEnvironmentVariable( "SDL_AUDIO_DRIVER" ) != "dummy" )
			Assert.Inconclusive( "Run separately with SDL_AUDIO_DRIVER=dummy to exercise the device thread." );

		Assert.IsTrue( AudioEngine.IsValid );
		try
		{
			AudioEngine.SetLoading( true );
			AudioOutput.Update( true, 0 );
			Assert.IsTrue( SpinWait.SpinUntil( () => AudioOutput.QueuedFrames >= AudioEngine.SamplingRate * 0.4f, 3000 ) );
			AudioOutput.SetDevice( "" );
			Assert.IsTrue( AudioEngine.IsValid );
			AudioOutput.Update( true, 0 );
			Assert.IsTrue( SpinWait.SpinUntil( () => AudioOutput.QueuedFrames >= AudioEngine.SamplingRate * 0.4f, 3000 ) );
			AudioOutput.Disconnect();
			AudioEngine.SetLoading( false );
			AudioOutput.SetDevice( "" );
			AudioOutput.Update( true, 0 );
			Assert.IsTrue( SpinWait.SpinUntil( () => AudioOutput.QueuedFrames > 0, 3000 ) );
			Assert.IsTrue( AudioOutput.QueuedFrames <= 4 * AudioEngine.MixBufferSize );
		}
		finally
		{
			AudioOutput.Stop();
			AudioEngine.SetLoading( false );
		}
	}
}
