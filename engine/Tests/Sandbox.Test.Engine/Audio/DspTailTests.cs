using Sandbox.Audio;
using Sandbox.Engine;
using System;
using System.Reflection;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class DspTailTests
{
	[TestMethod]
	public void ZeroDelayHasNoFeedbackAndClearsHistory()
	{
		using var buffer = new MultiChannelBuffer( 1 );
		var state = new DelayProcessor.State();
		buffer.Silence();
		buffer.Get( 0 ).Buffer[0] = 0.5f;
		state.Process( buffer, buffer, 0.02f, 1 );
		state.Process( buffer, buffer, 0, 1 );
		Assert.AreEqual( 1f, buffer.Get( 0 ).Buffer[0] );
		Assert.AreEqual( 0f, buffer.Get( 0 ).Buffer[1] );
		buffer.Silence();
		state.Process( buffer, buffer, 0, 1 );
		Assert.AreEqual( 0f, buffer.Get( 0 ).LevelMax );
		state.Process( buffer, buffer, 0.02f, 1 );
		Assert.AreEqual( 0f, buffer.Get( 0 ).LevelMax );
	}

	[TestMethod]
	public void DelayFollowsControlsAcrossBufferBoundaries()
	{
		using var buffer = new MultiChannelBuffer( 2 );
		var effect = new DelayProcessor { Delay = 0.02f, Volume = 1 };
		effect.SetListener( Listener.Local );
		buffer.Silence();
		buffer.Get( 0 ).Buffer[0] = 0.5f;
		effect.Process( buffer, buffer );
		Assert.AreEqual( 0.5f, buffer.Get( 0 ).Buffer[0] );
		buffer.Silence();
		effect.Process( buffer, buffer );
		Assert.AreEqual( 0.5f, buffer.Get( 0 ).Buffer[882 - AudioEngine.MixBufferSize] );
		Assert.AreEqual( 0f, buffer.Get( 1 ).LevelMax );
	}

	[TestMethod]
	public void PitchShiftKeepsChannelsIndependent()
	{
		using var buffer = new MultiChannelBuffer( 2 );
		var state = new PitchProcessor.State();
		float peak = 0;
		try
		{
			for ( int block = 0; block < 20; ++block )
			{
				buffer.Silence();
				var left = buffer.Get( 0 ).Buffer;
				for ( int i = 0; i < left.Length; ++i )
					left[i] = MathF.Sin( i * MathF.PI / 32 );
				state.Process( buffer, buffer, 1.5f );
				Assert.AreEqual( 0f, buffer.Get( 1 ).LevelMax );
				peak = Math.Max( peak, buffer.Get( 0 ).LevelMax );
			}
			Assert.IsTrue( peak > 0 && float.IsFinite( peak ) );
		}
		finally
		{
			state.Destroy();
		}
	}

	[TestMethod]
	public void DelayInstancesDoNotShareOrExhaustState()
	{
		var preset = new Sandbox.Audio.DspPreset( "test.independent-delays" );
		preset.AddDelay( Sandbox.Audio.DspPreset.DelayType.Plain, 100, 0.5f, 1, Sandbox.Audio.DspPreset.FilterType.LowPass, 4000 );
		// Exceed the previous shared pool of 128 delay lines.
		var instances = new Sandbox.Audio.DspInstance[129];
		using var input = new MixBuffer();
		using var output = new MixBuffer();
		try
		{
			for ( int i = 0; i < instances.Length; ++i )
				instances[i] = preset.Instantiate( 1 );

			input.Silence();
			input.Buffer[0] = 0.5f;
			instances[^1].Process( input, output, 0 );
			input.Silence();
			float peak = 0;
			for ( int block = 0; block < 12; ++block )
			{
				instances[0].Process( input, output, 0 );
				Assert.AreEqual( 0f, output.LevelMax );
				instances[^1].Process( input, output, 0 );
				peak = Math.Max( peak, output.LevelMax );
			}
			Assert.IsTrue( peak > 0 );
		}
		finally
		{
			foreach ( var instance in instances ) instance?.Dispose();
		}
	}

	[TestMethod]
	[DataRow( "reverb", 0.5f )]
	[DataRow( "reverb", -0.5f )]
	[DataRow( "delay", 0.5f )]
	[DataRow( "delay", -0.5f )]
	[DataRow( "long-delay", 0.5f )]
	[DataRow( "room.diffuse.huge", 0.5f )]
	[DataRow( "room.diffuse.huge", -0.5f )]
	public void DspContinuesAfterLastVoiceEnds( string effect, float impulse )
	{
		var wasMainThread = ThreadSafe.IsMainThread;
		ThreadSafe.MarkMainThread();
		var dspNames = Sound.DspNames;
		var preset = new Sandbox.Audio.DspPreset( "test.dsp-tail" );
		if ( effect == "room.diffuse.huge" )
		{
			preset.AddDiffusor( 1.0f, 3.0f, 0.15f, 0.0f );
			preset.AddReverb( 240, 50, 12, 0.97f, 2.4f, 1600, true );
		}
		else if ( effect is "delay" or "long-delay" )
			preset.AddDelay( Sandbox.Audio.DspPreset.DelayType.Plain, effect == "long-delay" ? 1000 : 100, 0.5f, 1,
				Sandbox.Audio.DspPreset.FilterType.LowPass, 4000 );
		else
			preset.AddReverb();
		var mixer = new Mixer( null );
		var master = Mixer.Master;
		typeof( Mixer ).GetProperty( nameof( Mixer.Master ) ).SetValue( null, mixer );
		var processor = new DspProcessor( preset.Name );
		var counter = new CountingProcessor();
		var reference = new DspProcessor( preset.Name );
		using var input = new MultiChannelBuffer( AudioEngine.ChannelCount );
		var snapshot = new VoiceFrameSnapshot();
		var listener = Listener.Local;
		snapshot.Listeners.Add( new ListenerState { Listener = listener } );
		var getBuffer = typeof( Mixer ).GetMethod( "GetListenerBuffer", BindingFlags.Instance | BindingFlags.NonPublic );
		double expectedTail = 0, actualTail = 0;
		try
		{
			mixer.AddProcessor( processor );
			mixer.AddProcessor( counter );
			reference.SetListener( listener );
			for ( int frame = 0; frame < 100; frame++ )
			{
				input.Silence();
				if ( frame == 0 )
				{
					for ( int channel = 0; channel < input.ChannelCount; channel++ )
					{
						input.Get( channel ).Buffer[0] = impulse;
					}
				}

				mixer.StartMixing( snapshot );
				// Only the first buffer has a voice; the reference keeps receiving silence.
				if ( frame == 0 )
					((MultiChannelBuffer)getBuffer.Invoke( mixer, new object[] { listener } )).CopyFrom( input );
				mixer.FinishMixing();
				reference.ProcessInPlace( input );
				if ( frame == 0 ) continue;
				expectedTail += Energy( input );
				actualTail += Energy( mixer.Output );
			}

			Console.WriteLine( $"Tail energy: mixer={actualTail:G9}, continuous DSP={expectedTail:G9}" );
			Assert.IsTrue( expectedTail > 0.0001, "The native DSP must produce an audible tail for this impulse." );
			Assert.AreEqual( expectedTail, actualTail, expectedTail * 0.001,
				"Ending the last voice must not cut off the DSP tail." );

			for ( int frame = 0; frame < 10000; frame++ )
			{
				mixer.StartMixing( snapshot );
				mixer.FinishMixing();
				input.Silence();
				reference.ProcessInPlace( input );
				expectedTail += Energy( input );
				actualTail += Energy( mixer.Output );
			}
			Assert.AreEqual( expectedTail, actualTail, expectedTail * 0.001,
				"Silence between delayed echoes must not retire an unfinished tail." );
			var residual = Energy( mixer.Output );
			Console.WriteLine( $"Residual energy after 10000 silent buffers: {residual:G9}" );
			Assert.AreEqual( 0.0, residual, 1e-10, "A finished tail must not leave a permanent hum." );

			var calls = counter.Calls;
			for ( int frame = 0; frame < 200; frame++ )
			{
				mixer.StartMixing( snapshot );
				mixer.FinishMixing();
			}
			Assert.AreEqual( calls, counter.Calls, "An idle listener must stop running the processor chain." );

			mixer.StartMixing( snapshot );
			var resumed = (MultiChannelBuffer)getBuffer.Invoke( mixer, new object[] { listener } );
			resumed.Get( 0 ).Buffer[0] = impulse;
			mixer.FinishMixing();
			Assert.IsTrue( counter.Calls > calls, "A new voice must wake the listener's processors." );

			// Removing a listener must stop its effect rather than retaining a ghost output buffer.
			snapshot.Listeners.Clear();
			snapshot.RemovedListeners.Add( listener );
			mixer.StartMixing( snapshot );
			mixer.FinishMixing();
			Assert.AreEqual( 0.0, Energy( mixer.Output ) );
		}
		finally
		{
			processor.OnRemovedInternal();
			counter.OnRemovedInternal();
			reference.OnRemovedInternal();
			DspFactory.All.Remove( preset.Name );
			Sound.DspNames = dspNames;
			typeof( Mixer ).GetProperty( nameof( Mixer.Master ) ).SetValue( null, master );
			typeof( ThreadSafe ).GetField( "isMainThread", BindingFlags.Static | BindingFlags.NonPublic ).SetValue( null, wasMainThread );
		}
	}

	sealed class CountingProcessor : AudioProcessor
	{
		public int Calls;
		protected override void ProcessSingleChannel( AudioChannel channel, Span<float> input ) => Calls++;
	}

	static double Energy( MultiChannelBuffer buffer )
	{
		double energy = 0;
		for ( int channel = 0; channel < buffer.ChannelCount; channel++ )
		{
			var samples = buffer.Get( channel ).Buffer;
			foreach ( var sample in samples ) energy += sample * sample;
		}
		return energy;
	}
}
