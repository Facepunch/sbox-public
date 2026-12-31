using System;
using System.Diagnostics;
using System.Threading;
using Sandbox;
using Sandbox.Engine;

namespace BorealisTests;

/// <summary>
/// The main thread's presentation waiting (<see cref="FramePacingWait"/>), which the startup screen takes out of its frame
/// times: a join counts only the time the joined thread spent acquiring while the main thread waited, never its drawing or
/// an acquire that finished before the join, and nothing counted before a startup screen began carries into it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FramePacingWaitTests
{
	static long Ticks( double ms ) => (long)(ms * Stopwatch.Frequency / 1000);
	static double Ms( long ticks ) => ticks * 1000.0 / Stopwatch.Frequency;

	// What a join from `from` to `to` counts of the clock's waiting
	static long Overlap( SwapChainWaitClock clock, long from, long to ) => clock.Sample( to ) - clock.Sample( from );

	[TestMethod]
	public void AnAcquireThatFinishedBeforeTheJoinCountsNothing()
	{
		// The frame thread acquired for 80 ms, then the main thread waited 100 ms on its other work: min(join, acquire)
		// would have counted 80 ms
		var clock = new SwapChainWaitClock();
		Assert.IsTrue( clock.Begin( Ticks( 100 ) ) );
		clock.End( Ticks( 180 ) );
		Assert.AreEqual( 0L, Overlap( clock, Ticks( 200 ), Ticks( 300 ) ) );
	}

	[TestMethod]
	public void OnlyThePartOfAnAcquireInsideTheJoinCounts()
	{
		var clock = new SwapChainWaitClock();
		clock.Begin( Ticks( 100 ) );
		var joinStart = Ticks( 150 );
		var before = clock.Sample( joinStart );

		// Started before the join, ended inside it
		clock.End( Ticks( 250 ) );
		Assert.AreEqual( Ticks( 100 ), clock.Sample( Ticks( 300 ) ) - before );
	}

	[TestMethod]
	public void DrawingInsideTheJoinIsNotCounted()
	{
		// The join waits 0-100 ms: drawing until 70 ms, then an acquire to 95 ms, then the frame start
		var clock = new SwapChainWaitClock();
		var before = clock.Sample( Ticks( 0 ) );
		clock.Begin( Ticks( 70 ) );
		clock.End( Ticks( 95 ) );
		Assert.AreEqual( Ticks( 25 ), clock.Sample( Ticks( 100 ) ) - before );

		// A join on drawing alone counts nothing
		Assert.AreEqual( 0L, Overlap( clock, Ticks( 200 ), Ticks( 300 ) ) );
	}

	[TestMethod]
	public void AWaitInProgressCountsUpToTheSample()
	{
		var clock = new SwapChainWaitClock();
		clock.Begin( Ticks( 10 ) );
		Assert.AreEqual( Ticks( 15 ), Overlap( clock, Ticks( 5 ), Ticks( 25 ) ) );
		Assert.AreEqual( Ticks( 30 ), clock.Sample( Ticks( 40 ) ) );
	}

	[TestMethod]
	public void ANestedWaitIsntCountedTwice()
	{
		var clock = new SwapChainWaitClock();
		Assert.IsTrue( clock.Begin( Ticks( 10 ) ) );
		Assert.IsFalse( clock.Begin( Ticks( 15 ) ), "already timing a wait" );
		clock.End( Ticks( 30 ) );
		clock.End( Ticks( 50 ) );
		Assert.AreEqual( Ticks( 20 ), clock.Sample( Ticks( 100 ) ) );
	}

	/// <summary>
	/// The frame thread draws, then acquires (as <c>StartAhead</c>): the join counts the acquire's time inside it, not the
	/// drawing's.
	/// </summary>
	[TestMethod]
	public void AJoinCountsTheFrameThreadsAcquireButNotItsDrawing()
	{
		// Taken either side of the acquire's own start and end, so a thread held up between them can't fail the test
		long beforeAcquire = 0, acquireStart = 0, acquireEnd = 0, afterAcquire = 0;
		var caller = Thread.CurrentThread;
		var joining = false;
		var thread = new BorealisVulkanFrameThread( () =>
		{
			// Draws from when the caller is waiting in the join, so all of the drawing and the acquire are inside it
			joining = SpinWait.SpinUntil( () => (caller.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000 );
			Thread.Sleep( 40 );
			beforeAcquire = Stopwatch.GetTimestamp();
			using ( FramePacingWait.SwapChainWait() )
			{
				acquireStart = Stopwatch.GetTimestamp();
				Thread.Sleep( 40 );
				acquireEnd = Stopwatch.GetTimestamp();
			}
			afterAcquire = Stopwatch.GetTimestamp();
		}, timed: false );

		try
		{
			thread.HandOver();
			thread.Join();

			Assert.IsTrue( joining, "the caller never waited in the join" );
			Assert.AreEqual( 1, thread.JoinsWaited );
			var counted = thread.LastJoinSwapChainWait;
			Assert.IsTrue( counted >= acquireEnd - acquireStart, $"counted {Ms( counted ):F1} ms of a {Ms( acquireEnd - acquireStart ):F1} ms acquire" );
			Assert.IsTrue( counted <= afterAcquire - beforeAcquire, $"counted {Ms( counted ):F1} ms, more than the {Ms( afterAcquire - beforeAcquire ):F1} ms around the acquire: the drawing isn't counted" );
		}
		finally
		{
			thread.Dispose();
		}
	}

	/// <summary>
	/// The join waits on the frame thread's other work after its acquire finished: real work, nothing counted.
	/// </summary>
	[TestMethod]
	public void AJoinAfterTheAcquireFinishedCountsNothing()
	{
		using var acquired = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var thread = new BorealisVulkanFrameThread( () =>
		{
			using ( FramePacingWait.SwapChainWait() ) Thread.Sleep( 30 );
			acquired.Set();
			release.Wait();
		}, timed: false );

		try
		{
			thread.HandOver();
			acquired.Wait();
			ThreadPool.QueueUserWorkItem( _ =>
			{
				Thread.Sleep( 30 );
				release.Set();
			} );
			thread.Join();
			Assert.AreEqual( 0L, thread.LastJoinSwapChainWait );

			// A join with nothing to wait for counts nothing either
			thread.HandOver();
			while ( !thread.Done ) Thread.Sleep( 1 );
			thread.Join();
			Assert.AreEqual( 0L, thread.LastJoinSwapChainWait );
		}
		finally
		{
			release.Set();
			thread.Dispose();
		}
	}

	/// <summary>
	/// On the main thread: its own acquire counts, an acquire inside a join is counted once (by the join), and a thread that
	/// isn't the main thread counts nothing.
	/// </summary>
	[TestMethod]
	public void TheMainThreadCountsItsOwnWaitsOnce()
	{
		Exception failed = null;
		var main = new Thread( () =>
		{
			try
			{
				ThreadSafe.MarkMainThread();
				var start = FramePacingWait.MainThreadTicks;
				using ( FramePacingWait.SwapChainWait() ) Thread.Sleep( 20 );
				var own = FramePacingWait.MainThreadTicks - start;
				Assert.IsTrue( Ms( own ) >= 19, $"its own acquire counts ({Ms( own ):F1} ms)" );

				// Inside a join on an idle clock nothing counts, the acquire included
				start = FramePacingWait.MainThreadTicks;
				var joining = FramePacingWait.Join( new SwapChainWaitClock() );
				using ( FramePacingWait.SwapChainWait() ) Thread.Sleep( 10 );
				Assert.AreEqual( 0L, joining.End() );
				Assert.AreEqual( start, FramePacingWait.MainThreadTicks );

				// Nested acquires: once
				start = FramePacingWait.MainThreadTicks;
				var outerStart = Stopwatch.GetTimestamp();
				using ( FramePacingWait.SwapChainWait() )
				{
					using ( FramePacingWait.SwapChainWait() ) Thread.Sleep( 10 );
					Thread.Sleep( 10 );
				}
				var outer = Stopwatch.GetTimestamp() - outerStart;
				Assert.IsTrue( FramePacingWait.MainThreadTicks - start <= outer, "counted once" );
			}
			catch ( Exception e )
			{
				failed = e;
			}
		} );
		main.Start();
		main.Join();
		if ( failed is not null ) throw failed;

		// A fresh thread has no main-thread marker left by another test on the test runner's thread.
		var before = FramePacingWait.MainThreadTicks;
		var worker = new Thread( () =>
		{
			using ( FramePacingWait.SwapChainWait() ) Thread.Sleep( 5 );
		} );
		worker.Start();
		worker.Join();
		Assert.AreEqual( before, FramePacingWait.MainThreadTicks );
	}

	[TestMethod]
	public void PresentationWaitingIsLeftOutOfTheStartupScreensFrameTime()
	{
		// A 92 ms tick, 82 ms of it waiting for the display: 10 ms of work, a smooth frame
		var clock = StartupFrameClock.At( Ticks( 1000 ), Ticks( 500 ) );
		Assert.AreEqual( 0.010, clock.Next( Ticks( 1092 ), Ticks( 582 ) ), 0.0001 );

		// 92 ms of work, or a 92 ms join on the render thread's drawing (no acquire in it): not smooth
		Assert.AreEqual( 0.092, clock.Next( Ticks( 1184 ), Ticks( 582 ) ), 0.0001 );
	}

	[TestMethod]
	public void TheStartupScreensClockStartsFromTheCounterAsItIs()
	{
		// An earlier startup's waits (a restart) are behind its start, and never more than the wall time is taken out
		var clock = StartupFrameClock.At( Ticks( 5000 ), Ticks( 4000 ) );
		Assert.AreEqual( 0.030, clock.Next( Ticks( 5030 ), Ticks( 4000 ) ), 0.0001 );
		Assert.AreEqual( 0.0, clock.Next( Ticks( 5040 ), Ticks( 4100 ) ), 0.0001 );

		// The next tick starts from what the last one took in, rather than taking the excess out again
		Assert.AreEqual( 0.020, clock.Next( Ticks( 5060 ), Ticks( 4100 ) ), 0.0001 );
	}
}
