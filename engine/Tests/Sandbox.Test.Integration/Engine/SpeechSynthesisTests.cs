using Sandbox.Speech;
using System.Threading.Tasks;

namespace EngineTests;

/// <summary>
/// Speech is made on a worker, not in <see cref="Synthesizer.Play"/>: a game that reads chat aloud held the frame for each
/// message (30-60 ms). Lip sync contexts are reset and used again, not made for each sound (7-8 ms each).
/// </summary>
[TestClass]
public class SpeechSynthesisTests
{
	static Synthesizer NewSynthesizer()
	{
		var synthesizer = new Synthesizer();
		if ( synthesizer.InstalledVoices.Count == 0 )
		{
			synthesizer.Dispose();
			Assert.Inconclusive( "No speech voices are installed on this machine" );
		}

		return synthesizer;
	}

	static async Task<bool> StopsWithin( SoundHandle handle, double seconds )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < seconds )
		{
			if ( !handle.IsValid || handle.IsStopped ) return true;
			await Task.Delay( 50 );
		}

		return false;
	}

	/// <summary>
	/// A synthesizer disposed straight after <see cref="Synthesizer.Play"/>, as games do, still speaks: its stream gets the
	/// speech and closes, so the sound ends.
	/// </summary>
	[TestMethod]
	public async Task DisposedAfterPlayStillSpeaks()
	{
		var synthesizer = NewSynthesizer();
		synthesizer.TrySetVoice( synthesizer.InstalledVoices[0].Name ).WithText( "hi" );
		var handle = synthesizer.Play();
		if ( handle is null || !handle.IsValid )
		{
			synthesizer.Dispose();
			Assert.Inconclusive( "The sound system can't play streams here (no audio device?)" );
		}

		handle.Volume = 0;
		synthesizer.Dispose();

		Assert.IsFalse( handle.IsStopped, "the sound plays while its speech is made" );
		Assert.IsTrue( await StopsWithin( handle, 10 ), "the speech was written and the stream closed" );
	}

	/// <summary>
	/// Synthesizers left to the collector, disposed or not, are disposed off the main thread without throwing (their wait
	/// handles were once finalized before them, and disposing one then threw in the finalizer).
	/// </summary>
	[TestMethod]
	public async Task CollectedSynthesizersAreDisposed()
	{
		NewSynthesizer().Dispose();

		for ( int i = 0; i < 8; i++ )
		{
			// Half are left to the collector on purpose
#pragma warning disable CA2000
			var synthesizer = new Synthesizer();
#pragma warning restore CA2000
			synthesizer.WithText( "hi" );
			var handle = synthesizer.Play();
			if ( handle is not null ) handle.Volume = 0;
			if ( i % 2 == 0 ) synthesizer.Dispose();
		}

		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( Synthesizer.AliveCount > 0 && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < 15 )
		{
			System.GC.Collect();
			System.GC.WaitForPendingFinalizers();
			await Task.Delay( 100 );
		}

		Assert.AreEqual( 0, Synthesizer.AliveCount );
	}

	/// <summary>A released lip sync context is reset at the next mix and given to the next one made.</summary>
	[TestMethod]
	public void ReleasedLipSyncContextsAreUsedAgain()
	{
		var context = new LipSyncContext();
		context.Release();
		LipSyncContext.DrainDestructionQueue();
		var spares = LipSyncContext.SpareCount;
		Assert.IsTrue( spares > 0, "a released context is kept" );

		var next = new LipSyncContext();
		Assert.AreEqual( spares - 1, LipSyncContext.SpareCount, "the next one made takes it" );
		next.Release();
		LipSyncContext.DrainDestructionQueue();
	}
}
