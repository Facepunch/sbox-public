using Sandbox.Audio;
using Sandbox.Engine;
using System;
using System.Reflection;

namespace EngineTests;

[TestClass, DoNotParallelize]
public unsafe class DspTailTests
{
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
			preset.AddReverb( 240, 50, 12, 0.97f, 2.4f, 1600, true, 6, 2 );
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
						using var pin = input.Get( channel ).DataPointer( out var ptr );
						((float*)ptr)[0] = impulse;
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
			using var pin = buffer.Get( channel ).DataPointer( out var ptr );
			var samples = new Span<float>( (float*)ptr, AudioEngine.MixBufferSize );
			foreach ( var sample in samples ) energy += sample * sample;
		}
		return energy;
	}
}
