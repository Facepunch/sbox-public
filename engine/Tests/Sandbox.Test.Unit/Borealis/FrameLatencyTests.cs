using System.Diagnostics;
using Sandbox;

namespace BorealisTests;

/// <summary>
/// The deadline latency mode's sleep (<see cref="BorealisVulkanFrameLatency.PlannedSleep"/>): predicted from the frames the
/// GPU finished, but not from the slow frames behind a loading screen, which once made the first frames shown after a load
/// sleep for 60-150 ms each.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FrameLatencyTests
{
	static readonly long Start = Stopwatch.GetTimestamp();
	static long At( double ms ) => Start + (long)(ms * Stopwatch.Frequency / 1000);

	[TestInitialize]
	public void Reset() => BorealisVulkanFrameLatency.ResetForTests();

	/// <summary>A frame handed over at <paramref name="ms"/> that the render thread drew in <paramref name="drawMs"/>.</summary>
	static void HandOver( ulong frame, double drawMs )
	{
		BorealisVulkanFrameLatency.InputSampled( frame );
		BorealisVulkanFrameLatency.HandedOver( frame );
		BorealisVulkanFrameLatency.Drawn( frame, drawMs );
	}

	[TestMethod]
	public void SteadyFramesSleepToTheDeadline()
	{
		// 10 ms frames, each finished by the GPU 25 ms after it was handed over
		double sleep = 0;
		for ( ulong f = 1; f <= 40; f++ )
		{
			HandOver( f, 5 );
			if ( f > 2 ) BorealisVulkanFrameLatency.GpuFinished( f - 2, At( (f - 2) * 10 + 25 ) );
			sleep = BorealisVulkanFrameLatency.PlannedSleep( f, At( f * 10 ), loading: false );
		}

		Assert.IsTrue( sleep > 0 && sleep <= 10, $"slept {sleep:F1} ms" );
	}

	[TestMethod]
	public void SlowFramesDontSleepPastTheGpusWork()
	{
		// 140 ms frames (slow ones after a load, or sleeps feeding the next period), the GPU busy 12 ms in each and done
		// 15 ms after each was handed over
		for ( ulong f = 1; f <= 20; f++ )
		{
			HandOver( f, 5 );
			BorealisVulkanFrameLatency.GpuFinished( f, At( f * 140 + 15 ) );
		}

		// Then a quick frame: the GPU finishes it 12 ms after it's handed over, whatever the last periods were
		HandOver( 21, 5 );
		var sleep = BorealisVulkanFrameLatency.PlannedSleep( 21, At( 20 * 140 + 25 ), loading: false, gpuBusyMs: 12 );
		Assert.IsTrue( sleep <= 12, $"slept {sleep:F1} ms" );
	}

	[TestMethod]
	public void FramesBehindALoadingScreenDontCount()
	{
		// 20 frames behind the screen, 200 ms each
		for ( ulong f = 1; f <= 20; f++ )
		{
			HandOver( f, 150 );
			if ( f > 1 ) BorealisVulkanFrameLatency.GpuFinished( f - 1, At( (f - 1) * 200 + 150 ) );
			Assert.AreEqual( 0, BorealisVulkanFrameLatency.PlannedSleep( f, At( f * 200 ), loading: true ), "slept behind the screen" );
		}

		// Then it goes: 10 ms frames, finished 8 ms after each was handed over
		BorealisVulkanFrameLatency.GpuFinished( 20, At( 20 * 200 + 150 ) );
		for ( ulong f = 21; f <= 60; f++ )
		{
			HandOver( f, 5 );
			var now = 4000 + (f - 20) * 10.0;
			var sleep = BorealisVulkanFrameLatency.PlannedSleep( f, At( now ), loading: false );
			Assert.IsTrue( sleep <= 10, $"frame {f} after the screen slept {sleep:F1} ms" );
			BorealisVulkanFrameLatency.GpuFinished( f, At( now + 8 ) );
		}
	}

	/// <summary>
	/// The watcher's count wakes it once per frame presented, however the presents and its waits interleave, and its wait
	/// sleeps until a present comes.
	/// </summary>
	[TestMethod]
	public void WatcherCountWakesOncePerPresent()
	{
		var count = new BorealisVulkanFrameLatency.WakeCount();
		count.Release();
		count.Release();
		count.Wait();
		count.Wait();

		var woken = 0;
		var waiter = new System.Threading.Thread( () => { count.Wait(); System.Threading.Interlocked.Increment( ref woken ); } );
		waiter.Start();
		System.Threading.Thread.Sleep( 50 );
		Assert.AreEqual( 0, System.Threading.Volatile.Read( ref woken ), "woke without a present" );
		count.Release();
		Assert.IsTrue( waiter.Join( 5000 ), "the present woke it" );
		Assert.AreEqual( 1, woken );
	}
}
