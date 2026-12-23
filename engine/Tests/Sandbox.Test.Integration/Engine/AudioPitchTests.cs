using System;
using System.Linq;
using Sandbox.Audio;

namespace EngineTests;

[TestClass]
public class AudioPitchTests
{
	[TestMethod]
	public async Task RuntimePcmOwnsItsSamplesAndDrainsAfterDelay()
	{
		short[] samples = [1000, -500, 3000, 1000];
		var sound = SoundFile.FromPcm( $"{Guid.NewGuid():N}.vsnd", System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() ),
			new SoundFile.PcmOptions { Channels = 2 } );
		Array.Clear( samples );
		Assert.IsTrue( sound.Pcm is not null && sound.IsLoaded && sound.IsValidForPlayback );
		CollectionAssert.AreEqual( new short[] { 250, 2000 }, await sound.GetSamplesAsync() );
		CollectionAssert.AreEqual( new short[] { 1000, -500, 3000, 1000 }, await sound.GetSamplesInterleavedAsync() );

		using var voice = new AudioSampler( sound.Pcm );
		voice.DelayOrSkipSamples( 511 );
		Assert.AreEqual( 1, voice.Sample( 1 ) );
		Assert.AreEqual( -500f / 32768, voice.GetLastReadSamples().Get( 1 ).Buffer[511] );
		Assert.AreEqual( 2, voice.Sample( 1 ) );
		Assert.IsFalse( voice.ShouldContinueMixing );
		Assert.AreEqual( 3000f / 32768, voice.GetLastReadSamples().Get( 0 ).Buffer[0] );
		Assert.AreEqual( 0f, voice.GetLastReadSamples().Get( 1 ).Buffer[511] );
	}

	[TestMethod]
	public void FractionalPitchInterpolatesAcrossLoopEnd()
	{
		short[] samples = [0, 1000, 3000, 12000];
		var sound = SoundFile.FromPcm( $"{Guid.NewGuid():N}.vsnd", System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() ),
			new SoundFile.PcmOptions { LoopStart = 1, LoopEnd = 3 } );
		using var voice = new AudioSampler( sound.Pcm );
		voice.SamplePosition = 2;
		Assert.AreEqual( 2, voice.Sample( 0.5f ) );
		var output = voice.GetLastReadSamples().Get( 0 ).Buffer;
		Assert.AreEqual( 2000f / 32768, output[1] );
		Assert.AreEqual( 1000f / 32768, output[2] );
	}

	[TestMethod]
	[DataRow( 4000, 1f )]
	[DataRow( 48000, 4f )]
	[DataRow( 96000, 4f )]
	public void StreamPitchIsIndependentOfSampleRate( int rate, float pitch )
	{
		var push = new PcmStream( 1, rate );
		var pull = new PcmStream( 1, rate, samples =>
		{
			samples.Fill( 8192 );
			return true;
		} );
		short[] data = new short[rate];
		Array.Fill( data, (short)8192 );
		push.Write( data );
		using var output = new MultiChannelBuffer( 1 );
		double position = 0;
		for ( int i = 1; i <= 8; ++i )
		{
			push.Sample( position, pitch, null );
			position = pull.Sample( position, pitch, output );
			double expected = i * AudioEngine.MixBufferSize * (double)rate * pitch / AudioEngine.SamplingRate;
			Assert.AreEqual( expected, position, 0.01 );
			Assert.AreEqual( rate - (int)expected, push.QueuedFrames );
			Assert.AreEqual( 0.25f, output.Get( 0 ).Buffer[^1] );
		}
	}

	[TestMethod]
	public void ClosedStreamIgnoresLateWritesAndDrainsQueuedAudio()
	{
		using var stream = new SoundStream( Sound.VoiceSampleRate );
		using var handle = stream.Play();
		short[] samples = [8192, 4096];
		stream.WriteData( samples.AsSpan() );
		stream.Close();

		stream.WriteData( samples.AsSpan() );
		Assert.AreEqual( 0, stream.WriteVoiceData( [0xf8, 0xff, 0xfe] ) );
		Assert.AreEqual( 2, stream.QueuedSampleCount );

		var voice = handle.sampler;
		voice.Sample( 1 );
		Assert.AreEqual( 0.25f, voice.GetLastReadSamples().Get( 0 ).Buffer[0] );
		Assert.IsFalse( voice.ShouldContinueMixing );
		stream.WriteData( samples.AsSpan() );
		Assert.AreEqual( 0, stream.QueuedSampleCount );
	}

	[TestMethod]
	public void StreamSurvivesUnderrunAndDrainsAfterDispose()
	{
		using var stream = new SoundStream( 22050, 2 );
		using var handle = stream.Play();
		var voice = handle.sampler;
		voice.Sample( 1 );
		Assert.IsTrue( voice.ShouldContinueMixing );

		short[] samples = [1000, -1000, 2000, -2000];
		stream.WriteData( samples.AsSpan() );
		Assert.AreEqual( 2, stream.QueuedSampleCount );
		stream.Dispose();
		voice.Sample( 1 );
		var right = voice.GetLastReadSamples().Get( 1 ).Buffer;
		Assert.AreEqual( -1500f / 32768, right[1] );
		Assert.AreEqual( 0f, right[4] );
		Assert.IsFalse( voice.ShouldContinueMixing );
	}

	[TestMethod]
	public async Task Pcm8ExpandsSignedBytesLikeTheNativeMixer()
	{
		byte[] samples = [0, 127, 128, 224, 255];
		var sound = SoundFile.FromPcm( $"{Guid.NewGuid():N}.vsnd", samples, new SoundFile.PcmOptions { Bits = 8 } );
		CollectionAssert.AreEqual( new short[] { -32640, -1, 0, 24672, 32639 }, await sound.GetSamplesAsync() );
	}

	// NaN passes the resampler's ratio clamp and becomes its sample count and step
	[TestMethod]
	public void NaNPitchSamplesAsUnitPitch()
	{
		var pitch = float.NaN;
		var data = new short[8192];
		for ( int i = 0; i < data.Length; i++ )
			data[i] = (short)((i * 29 & 0x7fff) - 16384);

		var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes( data.AsSpan() );
		var sound = SoundFile.FromPcm( $"pitch_test_{Guid.NewGuid():N}.vsnd", pcm,
			new SoundFile.PcmOptions { Channels = 1, Rate = 44100, Bits = 16, Loop = true } );

		using var reference = new AudioSampler( sound.Pcm );
		using var sampled = new AudioSampler( sound.Pcm );
		Assert.IsTrue( reference.IsReadyToMix && sampled.IsReadyToMix );

		for ( int i = 0; i < 4; i++ )
		{
			Assert.AreEqual( reference.Sample( 1f ), sampled.Sample( pitch ) );
			Assert.IsTrue( reference.GetLastReadSamples().Get( 0 ).Buffer.SequenceEqual( sampled.GetLastReadSamples().Get( 0 ).Buffer ) );
		}

		Assert.AreEqual( reference.Sample( 1f, mixSamples: false ), sampled.Sample( pitch, mixSamples: false ) );
	}
}
