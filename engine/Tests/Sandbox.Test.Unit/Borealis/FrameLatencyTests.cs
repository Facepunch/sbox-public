using System;
using System.Collections.Generic;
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
		Assert.AreEqual( 0, sleep, $"slept {sleep:F1} ms" );
	}

	[TestMethod]
	public void GpuLoadDropDoesNotOscillateOrStarveGpu()
	{
		// Realistic 2-slot pipelined simulation:
		// - Main thread: 1.5 ms pre-join tick + join (waits for render thread draw & GPU frame f-2) + 1.5 ms extract + 0.5 ms frame end
		// - Render thread: 2.0 ms draw
		// - GPU: 12.0 ms for frames 1..20, then drops to 8.0 ms for frames 21..50
		// - GpuBusyMs readback: sampled every 8 frames, 3 frames behind (matching BusyReadFrames = 8, PassTimer.Slots = 4)
		double mainAt = 0;
		double gpuFreeAt = 0;
		ulong lastReported = 0;
		double? publishedBusy = null;
		var renderDone = new Dictionary<ulong, double>();
		var gpuEnds = new Dictionary<ulong, double>();
		var gpuCosts = new Dictionary<ulong, double>();

		double settledSleepSum = 0;
		for ( ulong f = 1; f <= 50; f++ )
		{
			double gpuCost = f <= 20 ? 12.0 : 8.0;
			gpuCosts[f] = gpuCost;

			double inputAt = mainAt;
			BorealisVulkanFrameLatency.InputSampled( f, At( inputAt ) );

			double joinStart = inputAt + 1.5;
			double prevRenderDone = f > 1 ? renderDone[f - 1] : 0;
			double slotReady = f > 2 ? gpuEnds[f - 2] : 0;
			double joinEnd = Math.Max( joinStart, Math.Max( prevRenderDone, slotReady ) );
			if ( joinEnd > joinStart ) BorealisVulkanFrameLatency.Joined( f, joinEnd - joinStart );

			double handOverAt = joinEnd + 1.5;
			BorealisVulkanFrameLatency.HandedOver( f, At( handOverAt ) );

			double drawEnd = handOverAt + 2.0;
			renderDone[f] = drawEnd;
			BorealisVulkanFrameLatency.Drawn( f, 2.0 );

			double gpuStart = Math.Max( gpuFreeAt, drawEnd );
			double gpuEnd = gpuStart + gpuCost;
			gpuEnds[f] = gpuEnd;
			gpuFreeAt = gpuEnd;

			double now = handOverAt + 0.5;

			// Publish only completions that have causally happened by now.
			while ( lastReported + 1 < f && gpuEnds[lastReported + 1] <= now )
			{
				lastReported++;
				BorealisVulkanFrameLatency.GpuFinished( lastReported, At( gpuEnds[lastReported] ) );
			}

			// Delayed GpuBusyMs readback every 8 frames (3 frames behind).
			if ( f >= 4 && (f - 4) % 8 == 0 ) publishedBusy = gpuCosts[f - 3];

			var sleep = BorealisVulkanFrameLatency.PlannedSleep( f, At( now ), loading: false, gpuBusyMs: publishedBusy, maxInFlight: 2 );
			if ( f >= 34 ) settledSleepSum += sleep;
			mainAt = now + sleep;
		}

		// After the delayed GpuBusyMs readback observes the 8 ms load, every GPU interval must stay at 8 ms (no oscillation)
		// while still actively sleeping to keep input latency low.
		for ( ulong f = 34; f <= 50; f++ )
		{
			var interval = gpuEnds[f] - gpuEnds[f - 1];
			Assert.IsTrue( interval <= 8.5, $"frame {f} GPU interval was {interval:F2} ms" );
		}

		Assert.IsTrue( settledSleepSum > 10.0, $"expected active deadline sleep after settling, total was {settledSleepSum:F2} ms" );
	}

	[TestMethod]
	public void NoteLoadingExcludesCappedLoadingFrames()
	{
		// Simulate capped loading frames where PlannedSleep was skipped by FramePacer, but NoteLoading ran each frame.
		for ( ulong f = 1; f <= 20; f++ )
		{
			BorealisVulkanFrameLatency.InputSampled( f, At( f * 100 ) );
			BorealisVulkanFrameLatency.HandedOver( f, At( f * 100 + 5 ) );
			BorealisVulkanFrameLatency.Drawn( f, 5 );
			BorealisVulkanFrameLatency.GpuFinished( f, At( f * 100 + 95 ) );
			BorealisVulkanFrameLatency.NoteLoading( f );
		}

		// First steady frame after loading ends must not sleep using loading-era history.
		BorealisVulkanFrameLatency.InputSampled( 21, At( 2100 ) );
		BorealisVulkanFrameLatency.HandedOver( 21, At( 2105 ) );
		var sleep = BorealisVulkanFrameLatency.PlannedSleep( 21, At( 2106 ), loading: false, gpuBusyMs: 95 );
		Assert.AreEqual( 0, sleep, $"slept {sleep:F1} ms using capped loading history" );
	}

	[TestMethod]
	public void ZeroGpuBusyTimeSuppressesSleep()
	{
		for ( ulong f = 1; f <= 16; f++ )
		{
			BorealisVulkanFrameLatency.InputSampled( f, At( f * 10 ) );
			BorealisVulkanFrameLatency.HandedOver( f, At( f * 10 + 2 ) );
			BorealisVulkanFrameLatency.Drawn( f, 2 );
			if ( f > 1 ) BorealisVulkanFrameLatency.GpuFinished( f - 1, At( (f - 1) * 10 + 12 ) );
		}

		var sleep = BorealisVulkanFrameLatency.PlannedSleep( 16, At( 16 * 10 + 4 ), loading: false, gpuBusyMs: 0 );
		Assert.AreEqual( 0, sleep, $"slept {sleep:F2} ms despite measured 0 ms GPU busy time" );
	}

	[TestMethod]
	public void GpuBoundUnderHigherFrameCapKeepsSteadyCadence()
	{
		// VSync off, fps_max 144 (6.94 ms cap), 4 ms CPU, 2 ms draw, GPU-bound at 10 ms.
		// Selecting max(capWait, latencyWait) and advancing the pacer grid keeps input intervals steady at 10 ms
		// instead of alternating 6.9 / 7.7 / 10 ms when FramePacer sleeps and suppresses LatencyWait.
		var pacer = new Sandbox.Engine.FramePacer();
		double mainAt = 0;
		double gpuFreeAt = 0;
		ulong lastReported = 0;
		var renderDone = new Dictionary<ulong, double>();
		var gpuEnds = new Dictionary<ulong, double>();
		var inputTimes = new Dictionary<ulong, double>();

		for ( ulong f = 1; f <= 40; f++ )
		{
			inputTimes[f] = mainAt;
			BorealisVulkanFrameLatency.InputSampled( f, At( mainAt ) );

			double joinStart = mainAt + 2.0;
			double prevRenderDone = f > 1 ? renderDone[f - 1] : 0;
			double slotReady = f > 2 ? gpuEnds[f - 2] : 0;
			double joinEnd = Math.Max( joinStart, Math.Max( prevRenderDone, slotReady ) );
			if ( joinEnd > joinStart ) BorealisVulkanFrameLatency.Joined( f, joinEnd - joinStart );

			double handOverAt = joinEnd + 2.0;
			BorealisVulkanFrameLatency.HandedOver( f, At( handOverAt ) );

			double drawEnd = handOverAt + 2.0;
			renderDone[f] = drawEnd;
			BorealisVulkanFrameLatency.Drawn( f, 2.0 );

			double gpuStart = Math.Max( gpuFreeAt, drawEnd );
			double gpuEnd = gpuStart + 10.0;
			gpuEnds[f] = gpuEnd;
			gpuFreeAt = gpuEnd;

			double now = handOverAt + 0.5;
			while ( lastReported + 1 < f && gpuEnds[lastReported + 1] <= now )
			{
				lastReported++;
				BorealisVulkanFrameLatency.GpuFinished( lastReported, At( gpuEnds[lastReported] ) );
			}

			double capDeadline = pacer.GetNextDeadline( now, 144 );
			double capWait = Math.Max( capDeadline - now, 0 );
			double latencyWait = BorealisVulkanFrameLatency.PlannedSleep( f, At( now ), loading: false, gpuBusyMs: 10.0, maxInFlight: 2 );

			if ( latencyWait > capWait )
			{
				mainAt = now + latencyWait;
				pacer.AdvanceTo( mainAt );
			}
			else
			{
				mainAt = now + capWait;
			}
		}

		// Once settled, input intervals must stay steady at ~10 ms (not jittering down to 6.94 ms).
		for ( ulong f = 25; f <= 40; f++ )
		{
			var dt = inputTimes[f] - inputTimes[f - 1];
			Assert.IsTrue( dt >= 9.5 && dt <= 10.5, $"frame {f} input interval was {dt:F2} ms" );
		}
	}

	[TestMethod]
	public void StaleWatcherBehindFramesInFlightDoesNotSleep()
	{
		for ( ulong f = 1; f <= 20; f++ )
		{
			HandOver( f, 3 );
			if ( f > 2 ) BorealisVulkanFrameLatency.GpuFinished( f - 2, At( (f - 2) * 10 + 20 ) );
		}

		// Watcher is 3 frames behind while FramesInFlight is 2 -> refuse to project from stale timestamp.
		HandOver( 21, 3 );
		var sleep = BorealisVulkanFrameLatency.PlannedSleep( 21, At( 21 * 10 ), loading: false, gpuBusyMs: 10, maxInFlight: 2 );
		Assert.AreEqual( 0, sleep, $"slept {sleep:F1} ms with stale watcher" );
	}

	[TestMethod]
	public void HighPercentileCpuWorkProtectsAgainstJitter()
	{
		// 12 frames with 2 ms draw, 4 frames with 5 ms draw -> median is 2 ms, p80 is 5 ms.
		for ( ulong f = 1; f <= 16; f++ )
		{
			HandOver( f, f % 4 == 0 ? 5.0 : 2.0 );
			if ( f > 2 ) BorealisVulkanFrameLatency.GpuFinished( f - 2, At( (f - 2) * 12 + 20 ) );
		}

		// lastFrame = 14 at t = 14*12 + 20 = 188; projected end of frame 16 = 188 + 2*12 = 212.
		// With p80 draw (5 ms) + Margin (1 ms) + minimal handOver, deadline <= 206 -> at now = 205, sleep <= 1 ms
		// (median draw of 2 ms would have slept ~4 ms and starved the GPU on 5 ms draw frames).
		var sleep = BorealisVulkanFrameLatency.PlannedSleep( 16, At( 205 ), loading: false, gpuBusyMs: 12 );
		Assert.IsTrue( sleep <= 1.2, $"slept {sleep:F2} ms instead of budgeting for p80 draw jitter" );
	}

	[TestMethod]
	public void PreInputRenderWaitsAreExcludedFromPreInputBudget()
	{
		// Every frame spends 0.5 ms of real work + 6 ms waiting for the render thread before InputSampled,
		// then 1 ms main work and 2 ms draw on a 12 ms GPU-bound loop.
		// Without subtracting the pre-input join wait, cpuPre would be 6.5 ms and collapse sleep to ~1.5 ms.
		for ( ulong f = 1; f <= 16; f++ )
		{
			double t = f * 12;
			BorealisVulkanFrameLatency.FrameStarted( At( t ) );
			BorealisVulkanFrameLatency.Joined( f, 6.0 );
			BorealisVulkanFrameLatency.InputSampled( f, At( t + 6.5 ) );
			BorealisVulkanFrameLatency.HandedOver( f, At( t + 7.5 ) );
			BorealisVulkanFrameLatency.Drawn( f, 2.0 );
			if ( f > 2 ) BorealisVulkanFrameLatency.GpuFinished( f - 2, At( (f - 2) * 12 + 20 ) );
		}

		// lastFrame = 14 at 188 -> projected end of frame 16 = 212; budget = 0.5 (pre) + 1 (handOver) + 2 (draw) + 1 (margin) = 4.5 -> deadline = 207.5.
		// At now = 200, expected sleep ~7.5 ms (would be ~1.5 ms if the 6 ms pre-input join leaked into preInputMs).
		var sleep = BorealisVulkanFrameLatency.PlannedSleep( 16, At( 200 ), loading: false, gpuBusyMs: 12 );
		Assert.IsTrue( sleep >= 7.0 && sleep <= 8.0, $"expected ~7.5 ms sleep after excluding pre-input join wait, got {sleep:F2} ms" );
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
