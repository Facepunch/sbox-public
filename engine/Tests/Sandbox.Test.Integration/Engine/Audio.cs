using Sandbox.Audio;
using System;
using System.Threading.Tasks;

namespace EngineTests;

[TestClass]
public class AudioTest
{
	[TestMethod]
	public void Silence()
	{
		using var buffer = new MixBuffer();
		buffer.RandomFill();
		Assert.AreNotEqual( 0, buffer.LevelMax );
		buffer.Silence();
		Assert.AreEqual( 0, buffer.LevelMax );
	}

	[TestMethod]
	public void LevelMax()
	{
		using var buffer = new MixBuffer();
		buffer.RandomFill();
		Assert.AreEqual( buffer.LevelMax, buffer.Buffer.ToArray().Max() );
	}

	[TestMethod]
	public void LevelAvg()
	{
		using var buffer = new MixBuffer();
		buffer.RandomFill();
		Assert.AreEqual( buffer.LevelAvg, buffer.Buffer.ToArray().Average(), 0.001f );
	}

	[TestMethod]
	public void Copy()
	{
		using var buffer = new MixBuffer();
		using var bufferTarget = new MixBuffer();
		bufferTarget.Silence();
		Assert.IsTrue( bufferTarget.LevelAvg == 0 );

		buffer.RandomFill();

		Assert.IsFalse( buffer.LevelAvg == 0 );

		bufferTarget.CopyFrom( buffer );

		Assert.AreEqual( buffer.LevelAvg, bufferTarget.LevelAvg, 0.001f );
	}


	[TestMethod]
	public void MixFrom()
	{
		using var buffer = new MixBuffer();
		using var bufferTarget = new MixBuffer();
		bufferTarget.Silence();
		Assert.IsTrue( bufferTarget.LevelAvg == 0 );

		buffer.RandomFill();

		Assert.IsFalse( buffer.LevelAvg == 0 );

		bufferTarget.MixFrom( buffer, 0.5f );
		Assert.AreEqual( buffer.LevelAvg * 0.5f, bufferTarget.LevelAvg, 0.001f );
	}

	/// <summary>
	/// Records the peak sample it was handed, so a test can assert which audio reached a
	/// mixer's processor chain.
	/// </summary>
	class LevelProbe : AudioProcessor
	{
		public float PeakSeen;
		public int RunCount;

		protected override void ProcessSingleChannel( AudioChannel channel, Span<float> input )
		{
			RunCount++;

			foreach ( var sample in input )
				PeakSeen = Math.Max( PeakSeen, Math.Abs( sample ) );
		}
	}

	/// <summary>
	/// Counts its removals: <see cref="AudioProcessor.OnDestroy"/> runs once the mix is done with it.
	/// </summary>
	class RemovalProbe : AudioProcessor
	{
		public int Destroyed;

		protected override void ProcessSingleChannel( AudioChannel channel, Span<float> input ) { }

		protected override void OnDestroy() => Destroyed++;
	}

	/// <summary>
	/// With no output device nothing mixes, so a removed processor waited in the mix's removal queue for good, and with it
	/// whatever owned it (a closed game's whole assembly context). Once nothing has mixed for a while, the main thread
	/// disposes it.
	/// </summary>
	[TestMethod]
	public void RemovedProcessorsAreDisposedWhenNothingMixes()
	{
		Mixer.ResetToDefault();

		// A mix first, so the idle time counts from now
		MixingThread.MixOneBuffer();
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		MixingThread.DrainWhenNotMixing( now );

		var probe = new RemovalProbe();
		Mixer.Master.AddProcessor( probe );
		Mixer.Master.RemoveProcessor( probe );

		MixingThread.DrainWhenNotMixing( now + (long)(MixingThread.IdleSeconds * 2 * System.Diagnostics.Stopwatch.Frequency) );
		Assert.AreEqual( 1, probe.Destroyed );
	}

	/// <summary>
	/// Built in memory rather than loaded from disk, so the mix graph tests don't have to wait
	/// on an async resource load to produce a sampler.
	/// </summary>
	static SoundFile CreateTestTone()
	{
		const int sampleCount = 44100;

		var samples = new short[sampleCount];

		// Full scale, so the level survives the direct mix gain ramp.
		for ( var i = 0; i < sampleCount; i++ )
			samples[i] = (i / 220) % 2 == 0 ? short.MaxValue : short.MinValue;

		var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() );

		return SoundFile.FromPcm( "mixergraphtest_tone.vsnd", pcm,
			new SoundFile.PcmOptions { Channels = 1, Rate = 44100, Bits = 16, Loop = true } );
	}

	[TestMethod]
	public async Task PreloadReturnsInterleavedPcm()
	{
		var sound = SoundFile.FromPcm( $"preload_{Guid.NewGuid():N}.vsnd", new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 },
			new SoundFile.PcmOptions { Channels = 2 } );

		CollectionAssert.AreEqual( new short[] { 1, 2, 3, 4 }, await sound.GetSamplesInterleavedAsync() );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 3 )]
	[DataRow( 8 )]
	public void ShortStereoLoopMatchesRepeatedPcm( int frames )
	{
		var data = new short[8192];
		for ( int i = 0; i < data.Length; i++ )
			data[i] = (short)(1000 + i % (frames * 2) * 500);

		var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes( data.AsSpan() );
		var loop = SoundFile.FromPcm( $"loop_{Guid.NewGuid():N}.vsnd", pcm[..(frames * 4)],
			new SoundFile.PcmOptions { Channels = 2, Loop = true } );
		var full = SoundFile.FromPcm( $"repeated_{Guid.NewGuid():N}.vsnd", pcm,
			new SoundFile.PcmOptions { Channels = 2 } );

		using var sampled = new AudioSampler( loop.native.CreateMixer() );
		using var reference = new AudioSampler( full.native.CreateMixer() );
		Assert.IsTrue( sampled.IsReadyToMix && reference.IsReadyToMix );
		for ( int i = 0; i < 4; i++ )
		{
			sampled.Sample( 1f );
			reference.Sample( 1f );
			for ( int channel = 0; channel < 2; channel++ )
			{
				var expected = reference.GetLastReadSamples().Get( channel ).Buffer;
				Assert.IsTrue( expected.Length > 0 );
				Assert.IsTrue( expected.SequenceEqual( sampled.GetLastReadSamples().Get( channel ).Buffer ) );
			}
		}
	}

	[TestMethod]
	[DataRow( 11025, 1.0f, 1 )]
	[DataRow( 22050, 1.0f, 2 )]
	[DataRow( 24000, 1.0f, 2 )]
	[DataRow( 44100, 1.0f, 1 )]
	[DataRow( 44100, 0.05f, 1 )]
	[DataRow( 44100, 4.5f, 2 )]
	public void UnmixedSamplerResumesWithIdenticalSamples( int sampleRate, float pitch, int channels )
	{
		var data = new short[4096 * channels];
		for ( int i = 0; i < data.Length; i++ )
			data[i] = (short)((i * 29 & 0x7fff) - 16384);

		var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes( data.AsSpan() );
		var sound = SoundFile.FromPcm( $"unmixed_test_{Guid.NewGuid():N}.vsnd", pcm,
			new SoundFile.PcmOptions { Channels = channels, Rate = (uint)sampleRate, Bits = 16, Loop = true } );

		using var reference = new AudioSampler( sound.native.CreateMixer() );
		using var unmixed = new AudioSampler( sound.native.CreateMixer() );
		Assert.IsTrue( reference.IsReadyToMix && unmixed.IsReadyToMix );
		reference.DelayOrSkipSamples( 17 );
		unmixed.DelayOrSkipSamples( 17 );

		for ( int i = 0; i < 6; i++ )
		{
			int expected = reference.Sample( pitch );
			Assert.AreEqual( expected, unmixed.Sample( pitch, mixSamples: false ) );
			if ( i == 0 ) Assert.IsTrue( expected > 0 );
		}

		Assert.AreEqual( reference.Sample( pitch ), unmixed.Sample( pitch ) );
		for ( int channel = 0; channel < channels; channel++ )
		{
			var expected = reference.GetLastReadSamples().Get( channel ).Buffer;
			var actual = unmixed.GetLastReadSamples().Get( channel ).Buffer;
			Assert.IsTrue( expected.SequenceEqual( actual ) );
		}
	}

	/// <summary>
	/// Scene suspension pauses spatial voices while local UI and music remain usable.
	/// Explicitly paused sounds must still stay paused after the scene resumes.
	/// </summary>
	[TestMethod]
	public void SuspendedScenePausesSpatialSoundsButKeepsLocalAudio()
	{
		var soundFile = CreateTestTone();
		if ( soundFile is null )
		{
			Assert.Inconclusive( "Native sound system can't create sounds on this machine" );
		}

		var scene = new Scene();
		using var scope = scene.Push();
		var handle = Sound.PlayFile( soundFile );

		try
		{
			Assert.IsTrue( handle.IsValid() );
			Assert.IsTrue( handle.PreTick() );

			scene.IsSuspended = true;
			Assert.IsFalse( handle.PreTick() );
			Assert.IsTrue( handle.IsValid() );

			handle.ListenLocal = true;
			Assert.IsTrue( handle.PreTick() );

			handle.ListenLocal = false;
			scene.IsSuspended = false;
			Assert.IsTrue( handle.PreTick() );

			handle.Paused = true;
			scene.IsSuspended = true;
			scene.IsSuspended = false;
			Assert.IsFalse( handle.PreTick() );
		}
		finally
		{
			handle?.Dispose();
			scene.Destroy();
		}
	}

	/// <summary>
	/// Plays a tone on a child mixer and returns the probe installed on Master. Master has no
	/// voices of its own, so everything the probe sees arrived from the child.
	/// </summary>
	static LevelProbe ProbeMasterWithChildAudio( Action<Mixer> configureChild )
	{
		var child = Mixer.FindMixerByName( "Game" );
		Assert.IsNotNull( child, "Default mixer layout should contain a Game mixer" );

		configureChild?.Invoke( child );

		var probe = new LevelProbe();
		Mixer.Master.AddProcessor( probe );

		var soundFile = CreateTestTone();

		// CI runners have no audio device, so the native sound system can't create sounds.
		if ( soundFile is null )
		{
			Assert.Inconclusive( "Native sound system can't create sounds on this machine (no audio device?) - skipping mix graph test" );
		}

		var handle = Sound.PlayFile( soundFile );
		Assert.IsTrue( handle.IsValid(), "Sound should be playing" );

		// ListenLocal routes through Listener.Local, so we don't need a scene listener.
		handle.ListenLocal = true;
		handle.TargetMixer = child;

		// The gain interpolator ramps up, so the first buffers can be silent.
		for ( var i = 0; i < 32 && probe.PeakSeen <= 0f; i++ )
		{
			MixingThread.UpdateGlobals();
			MixingThread.MixOneBuffer();
		}

		handle.Stop( 0 );

		return probe;
	}

	/// <summary>
	/// A processor on a parent mixer must process audio from its child mixers, not just voices
	/// played directly on it. Regressed in 4ab8776fdb.
	/// </summary>
	[TestMethod]
	public void ParentMixerProcessesChildAudio()
	{
		Mixer.ResetToDefault();

		try
		{
			var probe = ProbeMasterWithChildAudio( null );

			Assert.AreNotEqual( 0, probe.RunCount,
				"Master's processor never ran - a bus mixer with no voices of its own applies no processing at all" );

			Assert.IsTrue( probe.PeakSeen > 0f,
				"Master's processor only saw silence - child mixer audio bypassed the parent's processor chain" );
		}
		finally
		{
			Mixer.ResetToDefault();
		}
	}

	/// <summary>
	/// A child mixer's own volume still has to reach its parent, now that the parent reads the
	/// per-listener buffers instead of the collapsed output.
	/// </summary>
	[TestMethod]
	public void ChildMixerVolumeCascadesToParent()
	{
		Mixer.ResetToDefault();

		try
		{
			var probe = ProbeMasterWithChildAudio( child => child.Volume = 0f );

			// RunCount rules out the silence below just being "nothing ever played".
			Assert.AreNotEqual( 0, probe.RunCount, "Child audio should still reach Master's processor chain" );

			Assert.AreEqual( 0f, probe.PeakSeen, "A child mixer at zero volume should reach its parent silent" );
		}
		finally
		{
			Mixer.ResetToDefault();
		}
	}

	/// <summary>
	/// Mixers saved before the filters took a frequency in Hz still have a 0 to 1 Cutoff.
	/// </summary>
	[TestMethod]
	public void FilterProcessorsMigrateLegacyCutoff()
	{
		var lowPass = new LowPassProcessor();
		var defaultLowPassFrequency = lowPass.Frequency;
		lowPass.Deserialize( new System.Text.Json.Nodes.JsonObject { ["Cutoff"] = 0.5f } );
		Assert.AreEqual( defaultLowPassFrequency, lowPass.Frequency, 0.01f );
		Assert.AreEqual( 4865f, lowPass.Frequency, 10f );

		var highPass = new HighPassProcessor();
		var defaultHighPassFrequency = highPass.Frequency;
		highPass.Deserialize( new System.Text.Json.Nodes.JsonObject { ["Cutoff"] = 0.5f } );
		Assert.AreEqual( defaultHighPassFrequency, highPass.Frequency, 0.01f );
		Assert.AreEqual( 7019f, highPass.Frequency, 10f );

		// A saved Frequency wins, and Cutoff is never written again
		lowPass.Frequency = 300;
		var saved = lowPass.Serialize();
		Assert.IsFalse( saved.ContainsKey( "Cutoff" ) );

		var loaded = new LowPassProcessor();
		saved["Cutoff"] = 0.9f;
		loaded.Deserialize( saved );
		Assert.AreEqual( 300f, loaded.Frequency );
	}
}
