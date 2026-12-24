using Sandbox.Audio;
using Sandbox.Tasks;
using System.IO;
using NativeEngine;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;

namespace EngineTests;

/// <summary>
/// What the mixing thread spends per buffer on voices in reverberant rooms, through the real mixer.
/// </summary>
[TestClass, DoNotParallelize]
public class AudioMixBenchmark
{
	static readonly ReverbSnapshot Hall = new() { DecayTimeLow = 2.6f, DecayTimeMid = 2.2f, DecayTimeHigh = 1.4f, Mix = 0.6f, CriticalDistanceMeters = 4f, MfpMeters = 10f };
	static readonly ReverbSnapshot Office = new() { DecayTimeLow = 0.9f, DecayTimeMid = 0.7f, DecayTimeHigh = 0.5f, Mix = 0.6f, CriticalDistanceMeters = 2f, MfpMeters = 3f };

	static SoundFile Noise( string name, float seconds, bool loop )
	{
		var rng = new Random( 1 );
		var samples = new short[(int)(44100 * seconds)];
		for ( int i = 0; i < samples.Length; i++ )
			samples[i] = (short)(rng.Next( -12000, 12000 ) * (loop ? 1f : 1f - i / (float)samples.Length));
		var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() );
		return SoundFile.FromPcm( name, pcm, new SoundFile.PcmOptions { Channels = 1, Rate = 44100, Bits = 16, Loop = loop } );
	}

	static SoundHandle Play( SoundFile file, Mixer mixer, int index, float distance = 400 )
	{
		var h = Sound.PlayFile( file );
		h.TargetMixer = mixer;
		h.Position = new Vector3( distance + index * 13 % 300, (index % 7) * 60 - 180, 0 );
		h.OcclusionEnabled = false;
		h.SourceRoom = index % 2 == 0 ? Hall : Office;
		return h;
	}

	[TestMethod, TestCategory( "Slow" )]
	public void ReverbVoices()
	{
		var loop = Noise( "mixbench_loop.vsnd", 1f, true );
		var shot = Noise( "mixbench_shot.vsnd", 0.25f, false );
		if ( loop is null || shot is null || Application.IsHeadless )
			Assert.Inconclusive( "Requires the native sound system to create and mix PCM audio." );

		var mixer = Mixer.Master.AddChild();
		mixer.Name = "MixBenchmark";
		mixer.MaxVoices = 256;
		var scene = new Scene();
		using var scope = scene.Push();
		using var listener = new Listener( scene );
		scene.Listener = listener;
		var handles = new List<SoundHandle>();

		try
		{
			// Looping voices in two rooms.
			foreach ( var count in new[] { 8, 32, 64 } )
			{
				while ( handles.Count < count ) handles.Add( Play( loop, mixer, handles.Count ) );
				Console.WriteLine( $"{count,3} looping voices: {Measure( 400, null ):F0} us per buffer" );
			}

			foreach ( var h in handles ) h.Dispose();
			handles.Clear();

			// Distant voices, past where the HRTF switches to nearest neighbour.
			while ( handles.Count < 32 ) handles.Add( Play( loop, mixer, handles.Count, 2500 ) );
			Console.WriteLine( $" 32 distant voices: {Measure( 400, null ):F0} us per buffer" );

			foreach ( var h in handles ) h.Dispose();
			handles.Clear();

			// Rapid one shots, a new 0.25 s shot every 4 buffers (~22 a second), paced in real time so reverb tails last as long
			// as they would in game.
			int buffers = 0;
			double us = Measure( 600, () =>
			{
				if ( buffers++ % 4 == 0 ) handles.Add( Play( shot, mixer, buffers ) );
				handles.RemoveAll( h => !h.IsValid() );
			}, paced: true );
			Console.WriteLine( $"one shots, ~22/s: {us:F0} us per buffer, {handles.Count} voices alive at the end" );
		}
		finally
		{
			foreach ( var h in handles ) h.Dispose();
			scene.Destroy();
			mixer.Destroy();
		}
	}

	// Time the whole path from lookup to the first non-silent block. Unlike ReverbVoices
	// this includes the manifest, file read, sample conversion and voice setup.
	[TestMethod, TestCategory( "Slow" )]
	public void CompiledSoundWorkingSet()
	{
		using var scope = SyncContext.Scope( SyncContext.MainThread );
		var folder = $"audio_bench_{Guid.NewGuid():N}";
		var root = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", folder );
		Directory.CreateDirectory( root );
		var mixer = Mixer.Master.AddChild();
		try
		{
			const int size = 4 * 1024 * 1024;
			var bytes = ResourceTests.AdpcmSoundTests.Compile( 1, [], format: (byte)SoundFormat.PCM8, size: size );
			bytes.AsSpan( bytes.Length - size ).Fill( 192 );
			var paths = new string[36];
			for ( int i = 0; i < paths.Length; ++i )
			{
				paths[i] = $"{folder}/{i}.vsnd";
				File.WriteAllBytes( Path.Combine( root, $"{i}.vsnd_c" ), bytes );
			}

			var clips = new List<WeakReference<PcmSource>>();
			var held = SoundFile.Load( paths[0] );
			Assert.IsNotNull( held );
			MeasureStarts( "cold", paths.AsSpan( 0, 4 ), mixer, clips );
			MeasureStarts( "warm", paths.AsSpan( 0, 4 ), mixer, null );
			MeasureStarts( "churn", paths.AsSpan( 4 ), mixer, clips );
			// Rotate the mix snapshots so they don't retain disposed handles.
			for ( int i = 0; i < 4; ++i ) MixBlock();
			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
			int alive = clips.FindAll( x => x.TryGetTarget( out _ ) ).Count;
			Console.WriteLine( $"After collection, {alive} of {paths.Length} clips retained ({alive * 8} MiB)" );
			Assert.AreSame( held, SoundFile.Load( paths[0] ) );
			Assert.IsTrue( held.IsLoaded );
			Assert.IsTrue( alive <= 2, $"Unused compiled samples survived collection ({alive} clips)" );
			MeasureStarts( "held replay", paths.AsSpan( 0, 1 ), mixer, null );
			MeasureStarts( "released replay", paths.AsSpan( 1, 3 ), mixer, null );
			GC.KeepAlive( held );
		}
		finally
		{
			mixer.Destroy();
			Directory.Delete( root, true );
		}
	}

	static void MixBlock()
	{
		MixingThread.UpdateGlobals();
		MixingThread.MixOneBuffer();
	}

	static void MeasureStarts( string label, ReadOnlySpan<string> paths, Mixer mixer, List<WeakReference<PcmSource>> clips )
	{
		double total = 0, worst = 0;
		int pending = 0;
		foreach ( var path in paths )
		{
			long start = Stopwatch.GetTimestamp();
			var file = SoundFile.Load( path );
			using var handle = Sound.PlayFile( file );
			handle.ListenLocal = true;
			handle.TargetMixer = mixer;
			if ( handle.sampler is null ) pending++;
			do
			{
				Assert.IsTrue( Stopwatch.GetElapsedTime( start ).TotalSeconds < 5, path );
				g_pResourceSystem.UpdateSimple();
				SyncContext.MainThread.ProcessQueue();
				MixBlock();
			} while ( handle.sampler is null || handle.sampler.SamplePosition == 0 );

			double ms = Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
			total += ms;
			worst = Math.Max( worst, ms );
			Assert.IsTrue( handle.sampler.GetLastReadSamples().Get( 0 ).Buffer[100] > 0.4f, path );
			clips?.Add( new( file.CreateVoice() ) );
		}
		Console.WriteLine( $"{label} ({paths.Length}) {total / paths.Length:F2} ms average, {worst:F2} ms worst, {pending} pending at play" );
	}

	static double Measure( int buffers, Action perBuffer, bool paced = false )
	{
		double bufferSeconds = AudioEngine.MixBufferSize / (double)AudioEngine.SamplingRate;
		for ( int i = 0; i < 50; i++ )
		{
			perBuffer?.Invoke();
			MixingThread.UpdateGlobals();
			MixingThread.MixOneBuffer();
		}

		var clock = Stopwatch.StartNew();
		double mixing = 0;
		for ( int i = 0; i < buffers; i++ )
		{
			perBuffer?.Invoke();
			MixingThread.UpdateGlobals();
			long start = Stopwatch.GetTimestamp();
			MixingThread.MixOneBuffer();
			mixing += Stopwatch.GetElapsedTime( start ).TotalMicroseconds;

			if ( paced )
			{
				while ( clock.Elapsed.TotalSeconds < (i + 1) * bufferSeconds ) Thread.Yield();
			}
		}

		return mixing / buffers;
	}
}
