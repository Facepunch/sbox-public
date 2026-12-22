using System;
using System.Linq;
using Sandbox.Audio;

namespace EngineTests;

[TestClass]
public class AudioPitchTests
{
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

		using var reference = new AudioSampler( sound.native.CreateMixer() );
		using var sampled = new AudioSampler( sound.native.CreateMixer() );
		Assert.IsTrue( reference.IsReadyToMix && sampled.IsReadyToMix );

		for ( int i = 0; i < 4; i++ )
		{
			Assert.AreEqual( reference.Sample( 1f ), sampled.Sample( pitch ) );
			Assert.IsTrue( reference.GetLastReadSamples().Get( 0 ).Buffer.SequenceEqual( sampled.GetLastReadSamples().Get( 0 ).Buffer ) );
		}

		Assert.AreEqual( reference.Sample( 1f, mixSamples: false ), sampled.Sample( pitch, mixSamples: false ) );
	}
}
