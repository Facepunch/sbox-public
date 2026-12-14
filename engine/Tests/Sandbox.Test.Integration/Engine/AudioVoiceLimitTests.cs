using Sandbox.Audio;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace EngineTests;

/// <summary>
/// Voices past a mixer's limit, through the real mixer and sound simulation: sines in, clicks counted on the mixer's output.
/// Each run also writes its output to a wav in %TEMP%/sbox-voice-limit to listen to.
/// </summary>
[TestClass, DoNotParallelize]
public unsafe class AudioVoiceLimitTests
{
	const int Rate = 48000;
	static readonly int[] LoopHz = [110, 138, 165, 196, 220, 247, 262, 294, 330];
	static readonly ReverbSnapshot Room = new() { DecayTimeLow = 1.2f, DecayTimeMid = 1.0f, DecayTimeHigh = 0.6f, Mix = 0.6f, CriticalDistanceMeters = 3f, MfpMeters = 5f };

	static double BufferSeconds => AudioEngine.MixBufferSize / (double)AudioEngine.SamplingRate;

	/// <summary>A whole number of cycles a second, so a loop has no seam. One shots get a Hann window.</summary>
	static SoundFile Sine( string name, int hz, float seconds, bool loop )
	{
		var samples = new short[(int)(Rate * seconds)];
		for ( int i = 0; i < samples.Length; i++ )
		{
			var window = loop ? 1.0 : 0.5 - 0.5 * Math.Cos( 2 * Math.PI * i / (samples.Length - 1) );
			samples[i] = (short)(6000 * window * Math.Sin( 2 * Math.PI * hz * i / Rate ));
		}

		var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() );
		return SoundFile.FromPcm( name, pcm, new SoundFile.PcmOptions { Channels = 1, Rate = Rate, Bits = 16, Loop = loop } );
	}

	sealed class Rig : IDisposable
	{
		public readonly Mixer Mixer;
		public readonly Scene Scene;
		readonly IDisposable _scope;
		public readonly Listener Listener;
		readonly bool _simulate;
		public readonly List<SoundHandle> Handles = new();
		double _now;
		readonly double? _previousNow;

		public Rig( int maxVoices, bool simulate = false )
		{
			_previousNow = RealTime.SimulatedNow;
			_now = RealTime.NowDouble;
			RealTime.SimulatedNow = _now;

			Mixer = Mixer.Master.AddChild();
			Mixer.Name = "VoiceLimitTest";
			Mixer.MaxVoices = maxVoices;
			Scene = new Scene();
			_scope = Scene.Push();
			Listener = new Listener( Scene );
			Listener.Transform = new Transform( Vector3.Zero );
			Scene.Listener = Listener;

			// A wall between the listener and the sounds far on the -x side, so the simulation occludes a quarter of them.
			_simulate = simulate;
			if ( simulate )
			{
				var wall = Scene.CreateObject();
				wall.WorldPosition = new Vector3( -120, 0, 0 );
				wall.AddComponent<BoxCollider>().Scale = new Vector3( 16, 2000, 800 );
			}
		}

		public SoundHandle Play( SoundFile file, int index, float distance = 200 )
		{
			var h = Sound.PlayFile( file );
			h.TargetMixer = Mixer;
			var angle = index * 2.39996f;
			h.Position = new Vector3( MathF.Cos( angle ) * distance, MathF.Sin( angle ) * distance, 0 );
			h.OcclusionEnabled = _simulate;
			h.SourceRoom = Room;
			Handles.Add( h );
			return h;
		}

		/// <summary>
		/// Mixes per frame, in turn. The device pulls buffers at its own pace, so a snapshot can be mixed twice or never.
		/// </summary>
		public int[] MixesPerFrame = [1];
		int _frame;

		public void Step( ClickMeter meter = null )
		{
			if ( _simulate ) Scene.GameTick( BufferSeconds );
			MixingThread.UpdateGlobals();

			var mixes = MixesPerFrame[_frame++ % MixesPerFrame.Length];
			for ( int i = 0; i < mixes; i++ )
			{
				MixingThread.MixOneBuffer();
				meter?.Add( Mixer.Output );
			}

			MixingThread.ApplyWritebacks();
			_now += BufferSeconds;
			RealTime.SimulatedNow = _now;
		}

		public void Dispose()
		{
			foreach ( var h in Handles ) h.Dispose();
			MixingThread.UpdateGlobals();
			MixingThread.MixOneBuffer();
			Listener.Dispose();
			Scene.Destroy();
			_scope.Dispose();
			Mixer.Destroy();
			RealTime.SimulatedNow = _previousNow;
		}
	}

	/// <summary>
	/// Clicks in the output: second differences that spike far above the curvature around them. Sines up to
	/// <see cref="MaxHz"/> bend smoothly, a voice cut off or started mid-wave bends in one sample. Also records the output
	/// to a float wav.
	/// </summary>
	sealed class ClickMeter
	{
		const int Window = 512;
		const float Spike = 8;
		const float Floor = 1e-5f;

		readonly List<float>[] _channels = [new(), new()];

		public void Add( MultiChannelBuffer output )
		{
			for ( int ch = 0; ch < 2; ch++ )
			{
				using var pin = output.Get( Math.Min( ch, output.ChannelCount - 1 ) ).DataPointer( out var ptr );
				_channels[ch].AddRange( new Span<float>( (float*)ptr, AudioEngine.MixBufferSize ) );
			}
		}

		public (int Clicks, float WorstRatio, float Peak) Result()
		{
			int clicks = 0;
			float worst = 0, peak = 0;
			foreach ( var x in _channels )
			{
				Assert.IsTrue( x.All( float.IsFinite ), "Mixed samples must be finite." );
				var d2 = new float[x.Count];
				for ( int i = 2; i < x.Count; i++ ) d2[i] = MathF.Abs( x[i] - 2 * x[i - 1] + x[i - 2] );

				// Running sum of squares for the RMS around each sample, the sample itself left out.
				var sq = new double[d2.Length + 1];
				for ( int i = 0; i < d2.Length; i++ ) sq[i + 1] = sq[i] + d2[i] * (double)d2[i];

				for ( int i = 2; i < d2.Length; i++ )
				{
					peak = MathF.Max( peak, MathF.Abs( x[i] ) );
					int lo = Math.Max( 2, i - Window ), hi = Math.Min( d2.Length, i + Window + 1 );
					// Clamp rounding error during silence.
					var energy = Math.Max( 0, sq[hi] - sq[lo] - d2[i] * (double)d2[i] );
					var rms = (float)Math.Sqrt( energy / (hi - lo - 1) );
					var ratio = d2[i] / MathF.Max( rms, Floor );
					worst = MathF.Max( worst, ratio );
					if ( ratio > Spike && d2[i] > Floor ) clicks++;
				}
			}
			return (clicks, worst, peak);
		}

		public string Save( string name )
		{
			var dir = Path.Combine( Path.GetTempPath(), "sbox-voice-limit" );
			Directory.CreateDirectory( dir );
			var path = Path.Combine( dir, name + ".wav" );

			using var w = new BinaryWriter( File.Create( path ) );
			int frames = _channels[0].Count;
			int bytes = frames * 8;
			w.Write( "RIFF"u8 ); w.Write( 36 + bytes ); w.Write( "WAVEfmt "u8 );
			var rate = (int)AudioEngine.SamplingRate;
			w.Write( 16 ); w.Write( (short)3 ); w.Write( (short)2 ); w.Write( rate ); w.Write( rate * 8 ); w.Write( (short)8 ); w.Write( (short)32 );
			w.Write( "data"u8 ); w.Write( bytes );
			for ( int i = 0; i < frames; i++ )
			{
				w.Write( _channels[0][i] );
				w.Write( _channels[1][i] );
			}
			return path;
		}
	}

	/// <summary>How often the given sounds gained or lost their voice: a voice-less sound writes back no amplitude.</summary>
	sealed class SwapCounter
	{
		readonly Dictionary<SoundHandle, bool> _heard = new();
		public int Swaps;

		public void Add( IEnumerable<SoundHandle> handles )
		{
			foreach ( var h in handles )
			{
				if ( !h.IsValid() ) continue;
				var heard = h.Amplitude > 0;
				if ( _heard.TryGetValue( h, out var was ) && was != heard ) Swaps++;
				_heard[h] = heard;
			}
		}
	}

	static void Run( Rig rig, ClickMeter meter, SwapCounter swaps, IReadOnlyList<SoundHandle> watched, int buffers, Action<int> perBuffer = null )
	{
		for ( int i = 0; i < buffers; i++ )
		{
			perBuffer?.Invoke( i );
			rig.Step( meter );
			swaps?.Add( watched );
		}
	}

	static void Report( string name, ClickMeter meter, SwapCounter swaps = null )
	{
		var (clicks, worst, peak) = meter.Result();
		var path = meter.Save( name );
		Console.WriteLine( $"{name}: {clicks} clicking samples, worst bend {worst:F1}x the smooth limit, peak {peak:F3}{(swaps is null ? "" : $", {swaps.Swaps} voice swaps")} -> {path}" );
	}

	static void RequireMixing( SoundFile file )
	{
		if ( file is null || Application.IsHeadless )
			Assert.Inconclusive( "Requires the native sound system to create and mix PCM audio." );
	}

	/// <summary>
	/// The meter itself: 16 sines playing on must not count as clicks, one of them disposed mid-wave (gone from the next
	/// snapshot, like a voice losing its slot) must.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MeterHearsACutAndNothingElse( bool cut )
	{
		var files = new SoundFile[LoopHz.Length];
		for ( int i = 0; i < files.Length; i++ ) files[i] = Sine( $"voicelimit_meter{i}.vsnd", LoopHz[i], 1, true );
		RequireMixing( files[0] );

		using var rig = new Rig( 64 );
		var loops = new List<SoundHandle>();
		for ( int i = 0; i < 16; i++ ) loops.Add( rig.Play( files[i % files.Length], i ) );
		Run( rig, null, null, null, 50 );

		var meter = new ClickMeter();
		Run( rig, meter, null, null, 100, i =>
		{
			if ( cut && i == 40 ) loops[3].Dispose();
		} );

		Report( cut ? "meter_cut" : "meter_steady", meter );
		var (clicks, _, _) = meter.Result();
		if ( cut ) Assert.IsTrue( clicks > 0, "A voice stopped dead must register as a click." );
		else Assert.AreEqual( 0, clicks, "Steady sines must not register as clicks." );
	}

	/// <summary>
	/// Zero and near-zero volume must resume without clicks.
	/// </summary>
	[TestMethod]
	[DataRow( 0f, 0.15 )]
	[DataRow( 0.001f, 0.15 )]
	[DataRow( 0f, 1.5 )]
	[DataRow( 0.001f, 1.5 )]
	public void LoopResumesFromSilenceWithoutClicks( float offVolume, double halfPeriodSeconds )
	{
		var loop = Sine( $"silence_resume_{offVolume}.vsnd", 220, 1, true );
		RequireMixing( loop );

		using var rig = new Rig( 64 );
		rig.Mixer.Reverb = 0;
		var h = rig.Play( loop, 0 );
		h.Volume = 0.7f;
		Run( rig, null, null, null, 50 );

		var meter = new ClickMeter();
		var halfPeriod = (int)Math.Round( halfPeriodSeconds / BufferSeconds );
		Run( rig, meter, null, null, halfPeriod * 20, i =>
		{
			h.Volume = i / halfPeriod % 2 == 0 ? offVolume : 0.7f;
		} );

		Report( $"silence_resume_{offVolume}_{halfPeriodSeconds}", meter );
		Assert.IsTrue( meter.Result().Peak > 0.001f, "The loop must produce audible output." );
		Assert.AreEqual( 0, meter.Result().Clicks, "Muting and resuming a loop must not click." );
	}

	/// <summary>
	/// Silent PCM must still let the gain settle before skipping.
	/// </summary>
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 220 )]
	public void SilentVoiceWaitsForGainAndTail( int hz )
	{
		var loop = Sine( $"silence_settle_{hz}.vsnd", hz, 1, true );
		RequireMixing( loop );
		using var rig = new Rig( 64 );
		rig.Mixer.Reverb = 0;
		var h = rig.Play( loop, 0 );
		h.Volume = 0.7f;
		Run( rig, null, null, null, 50 );

		var model = h.GetDirectSoundModel( rig.Listener );
		Assert.IsNotNull( model );
		var parameters = model.GetParams();
		h.Volume = 0;
		rig.Step();
		Assert.IsFalse( model.SkipSilent( rig.Listener, 0, rig.Mixer.Occlusion, in parameters ), "One buffer cannot settle the gain, even with silent PCM." );

		Run( rig, null, null, null, 200 );
		Assert.IsTrue( model.SkipSilent( rig.Listener, 0, rig.Mixer.Occlusion, in parameters ), "A settled silent voice should skip its effects." );
		Assert.IsFalse( model.SkipSilent( rig.Listener, 0.7f, rig.Mixer.Occlusion, in parameters ), "An audible target must wake the voice immediately." );
	}

	/// <summary>
	/// Occluded voices must sleep and resume without clicks.
	/// </summary>
	[TestMethod]
	[DataRow( 0f )]
	[DataRow( 1e-9f )]
	public void OccludedVoiceSleepsAndResumesWithoutClicks( float transmission )
	{
		var loop = Sine( $"occluded_resume_{transmission}.vsnd", 220, 1, true );
		RequireMixing( loop );
		using var rig = new Rig( 64 );
		rig.Mixer.Reverb = 0;
		rig.Mixer.Occlusion = 1;
		var h = rig.Play( loop, 0 );
		h.Volume = 0.7f;
		h.OcclusionEnabled = true;
		Run( rig, null, null, null, 50 );

		var model = h.GetDirectSoundModel( rig.Listener );
		Assert.IsNotNull( model );
		var meter = new ClickMeter();
		for ( int cycle = 0; cycle < 3; cycle++ )
		{
			model.SetInitialOcclusion( new FrequencyBands( transmission, transmission, transmission ), markTraced: true );
			rig.Step( meter );
			var parameters = model.GetParams();
			Assert.IsFalse( model.SkipSilent( rig.Listener, h.Volume, rig.Mixer.Occlusion, in parameters ), "Occlusion must let the previous audible gain settle." );

			Run( rig, meter, null, null, 200 );
			parameters = model.GetParams();
			Assert.IsTrue( model.SkipSilent( rig.Listener, h.Volume, rig.Mixer.Occlusion, in parameters ), "An occluded voice must sleep even with nonzero Volume." );
			Assert.IsFalse( model.SkipSilent( rig.Listener, h.Volume, 0.5f, in parameters ), "Partial mixer occlusion must keep the voice audible." );
			Assert.IsFalse( model.SkipSilent( rig.Listener, h.Volume, 0, in parameters ), "Bypassing mixer occlusion must wake the voice." );
			parameters.OcclusionEnabled = false;
			Assert.IsFalse( model.SkipSilent( rig.Listener, h.Volume, rig.Mixer.Occlusion, in parameters ), "Disabling voice occlusion must wake the voice." );
			parameters.OcclusionEnabled = true;

			// Each band must wake the voice.
			foreach ( var bands in new[] { new FrequencyBands( 1, 0, 0 ), new FrequencyBands( 0, 1, 0 ), new FrequencyBands( 0, 0, 1 ) } )
			{
				parameters.TransmissionBands = bands;
				Assert.IsFalse( model.SkipSilent( rig.Listener, h.Volume, rig.Mixer.Occlusion, in parameters ), "A transmitting band must wake the voice." );
			}

			model.SetInitialOcclusion( FrequencyBands.One, markTraced: true );
			Run( rig, meter, null, null, 200 );
		}

		Report( $"occluded_resume_{transmission}", meter );
		Assert.IsTrue( meter.Result().Peak > 0.001f, "The resumed loop must be audible." );
		Assert.AreEqual( 0, meter.Result().Clicks, "Occlusion sleep and resume must not click." );
	}

	/// <summary>
	/// A sound stopped with a fade must be silent by the time it's removed.
	/// </summary>
	[TestMethod]
	public void FadedStopEndsSilent()
	{
		var loop = Sine( "voicelimit_fade.vsnd", 220, 1, true );
		RequireMixing( loop );

		using var rig = new Rig( 64 );
		var h = rig.Play( loop, 0 );
		Run( rig, null, null, null, 50 );

		var meter = new ClickMeter();
		Run( rig, meter, null, null, 100, i =>
		{
			if ( i == 40 ) h.Stop( 0.1f );
		} );

		Report( "fade_stop", meter );
		Assert.AreEqual( 0, meter.Result().Clicks, "A faded stop must not end in a click." );
		Assert.IsFalse( h.IsValid(), "A faded stop must finish the sound." );
	}

	/// <summary>
	/// A full mixer of near sounds: a far, quiet new sound must not take a voice from one of them.
	/// </summary>
	[TestMethod]
	public void QuieterSoundDoesNotSteal()
	{
		var shot = Sine( "voicelimit_quiet.vsnd", 247, 0.25f, false );
		RequireMixing( shot );

		using var rig = new Rig( 8 );
		var loops = new List<SoundHandle>();
		for ( int i = 0; i < 8; i++ ) loops.Add( rig.Play( Sine( $"voicelimit_near{i}.vsnd", LoopHz[i], 1, true ), i, 100 ) );

		var swaps = new SwapCounter();
		Run( rig, null, swaps, loops, 50 );
		swaps.Swaps = 0;

		Run( rig, null, swaps, loops, 200, i =>
		{
			if ( i % 40 == 0 ) rig.Play( shot, 100 + i, 3000 ).Volume = 0.5f;
		} );

		Console.WriteLine( $"quiet newcomers: {swaps.Swaps} voice swaps" );
		Assert.AreEqual( 0, swaps.Swaps, "A quieter sound must not take a louder one's voice." );
	}

	/// <summary>
	/// 16 looping voices on a mixer of <paramref name="maxVoices"/> and a new one shot every 40 buffers: past the limit each
	/// one takes a looping voice's slot and gives it back when it ends. <paramref name="irregular"/> mixes 0 to 3 buffers a
	/// frame, so snapshots are skipped or mixed more than once.
	/// </summary>
	[TestMethod]
	[DataRow( 64, false, false )]
	[DataRow( 8, false, false )]
	[DataRow( 64, true, false )]
	[DataRow( 8, true, false )]
	[DataRow( 8, false, true )]
	[DataRow( 8, true, true )]
	public void StealingVoicesDoesNotClick( int maxVoices, bool simulate, bool irregular )
	{
		var shot = Sine( "voicelimit_shot.vsnd", 247, 0.25f, false );
		RequireMixing( shot );

		using var rig = new Rig( maxVoices, simulate );
		if ( irregular ) rig.MixesPerFrame = [1, 2, 0, 1, 3, 0, 1];
		var loops = new List<SoundHandle>();
		for ( int i = 0; i < 16; i++ )
		{
			loops.Add( rig.Play( Sine( $"voicelimit_loop{i}.vsnd", LoopHz[i % LoopHz.Length], 1, true ), i ) );
			rig.Step();
		}

		// The counter watches the warm up too, so a swap in the first buffer measured counts.
		var swaps = new SwapCounter();
		Run( rig, null, swaps, loops, 50 );
		swaps.Swaps = 0;

		var meter = new ClickMeter();
		// Closer than the loops, so louder and newer: each shot takes a looping voice's slot whatever the ranking.
		Run( rig, meter, swaps, loops, 400, i =>
		{
			if ( i % 40 == 0 ) rig.Play( shot, 100 + i, 80 );
		} );

		Report( $"steal_{maxVoices}{(simulate ? "_sim" : "")}{(irregular ? "_irregular" : "")}", meter, swaps );
		if ( simulate )
		{
			var occluded = loops.Count( h => h.GetDirectSoundModel( rig.Listener )?.SmoothedTransmission?.Mid < 0.9f );
			Console.WriteLine( $"  {occluded} of {loops.Count} looping voices occluded by the wall" );
			Assert.IsTrue( occluded > 0, "The simulation must occlude the voices behind the wall." );
		}
		if ( maxVoices < loops.Count ) Assert.IsTrue( swaps.Swaps >= 10, "The one shots must take looping voices' slots." );
		Assert.AreEqual( 0, meter.Result().Clicks, "Voices taking or losing a slot must fade instead of cutting." );
	}

	/// <summary>
	/// 100 looping voices started in the same frame on a mixer of 64. Sounds coming and going on another mixer must not change
	/// which of them are heard.
	/// </summary>
	[TestMethod]
	[DataRow( false, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void EqualVoicesKeepTheirSlots( bool simulate, bool churn )
	{
		var other = Sine( "voicelimit_other.vsnd", 247, 0.05f, false );
		RequireMixing( other );

		using var rig = new Rig( 64, simulate );
		var files = new SoundFile[LoopHz.Length];
		for ( int i = 0; i < files.Length; i++ ) files[i] = Sine( $"voicelimit_tie{i}.vsnd", LoopHz[i], 1, true );

		// Same frame, same creation time.
		var loops = new List<SoundHandle>();
		for ( int i = 0; i < 100; i++ ) loops.Add( rig.Play( files[i % files.Length], i ) );

		// Long enough for the reverb's onset to die down. The counter watches it too, so a swap in the first buffer measured counts.
		var swaps = new SwapCounter();
		Run( rig, null, swaps, loops, 200 );
		swaps.Swaps = 0;

		var others = new List<SoundHandle>();
		var meter = new ClickMeter();
		try
		{
			Run( rig, meter, swaps, loops, 300, i =>
			{
				if ( !churn || i % 3 != 0 ) return;
				var h = Sound.PlayFile( other );
				h.TargetMixer = Mixer.Master;
				h.Volume = 0;
				others.Add( h );
				if ( others.Count > 4 )
				{
					others[0].Dispose();
					others.RemoveAt( 0 );
				}
			} );
		}
		finally
		{
			foreach ( var h in others ) h.Dispose();
		}

		Report( $"ties{(simulate ? "_sim" : "")}{(churn ? "_churn" : "")}", meter, swaps );
		Assert.AreEqual( 0, swaps.Swaps, "Voices of equal priority must keep their slots while other mixers' sounds come and go." );
		Assert.AreEqual( 0, meter.Result().Clicks );
	}

	static SoundFile LoadOpus( string name, out HResourceManifest manifest )
	{
		manifest = NativeEngine.g_pResourceSystem.LoadResourceInManifest( name );
		var timer = Stopwatch.StartNew();
		while ( !NativeEngine.g_pResourceSystem.IsManifestLoaded( manifest ) )
		{
			Assert.IsTrue( timer.Elapsed.TotalSeconds < 10, name );
			NativeEngine.g_pResourceSystem.UpdateSimple();
			System.Threading.Thread.Sleep( 1 );
		}

		var file = SoundFile.Load( name );
		RequireMixing( file );
		file.Preload();
		// Hold a reference while the native sound update delivers the async sample data.
		using var prime = new AudioSampler( file.native.CreateMixer() );
		while ( !prime.IsReadyToMix )
		{
			Assert.IsTrue( timer.Elapsed.TotalSeconds < 10, name );
			g_pSoundSystem.Update( false );
			System.Threading.Thread.Sleep( 1 );
		}
		Assert.AreEqual( SoundFormat.Opus, file.Format );
		return file;
	}

	[TestMethod]
	public void UnheardOpusTracksPlayback()
	{
		const string name = "sounds/water/enter_small_01.vsnd";
		if ( !File.Exists( Path.Combine( TestAppSystem.GameFolder(), "core", name + "_c" ) ) )
			Missing.Content( $"Missing compiled sound {name}" );

		HResourceManifest manifest = default;
		try
		{
			var file = LoadOpus( name, out manifest );
			using var reference = new AudioSampler( file.native.CreateMixer() );
			using var sampled = new AudioSampler( file.native.CreateMixer() );
			for ( int i = 0; i < 250; i++ )
			{
				var pitch = i % 2 == 0 ? 1.21f : 0.83f;
				var audible = i is >= 24 and < 37 or >= 66 and < 80;
				if ( i == 52 )
					sampled.SamplePosition = reference.SamplePosition = 17000;

				Assert.AreEqual( reference.Sample( pitch ), sampled.Sample( pitch, audible ), $"Buffer {i}" );
				Assert.AreEqual( reference.ShouldContinueMixing, sampled.ShouldContinueMixing );
				if ( audible )
				{
					// Opus seeks use a bounded preroll, so compare alignment rather than exact PCM.
					var expected = reference.GetLastReadSamples().Get( 0 ).Buffer;
					var actual = sampled.GetLastReadSamples().Get( 0 ).Buffer;
					double dot = 0, energy = 0, other = 0;
					for ( int j = 0; j < actual.Length; j++ )
					{
						dot += actual[j] * expected[j];
						energy += actual[j] * actual[j];
						other += expected[j] * expected[j];
					}
					Assert.IsTrue( dot > 0.95 * Math.Sqrt( energy * other ), $"Buffer {i}" );
				}
				if ( !reference.ShouldContinueMixing ) break;
			}
			Assert.IsFalse( sampled.ShouldContinueMixing );
		}
		finally
		{
			NativeEngine.g_pResourceSystem.DestroyResourceManifest( manifest );
		}
	}
}
