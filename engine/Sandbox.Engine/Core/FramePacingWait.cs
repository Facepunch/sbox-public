using System.Diagnostics;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Time the main thread spent held back by presentation and frame pacing rather than working: waits for a swap-chain image
/// (vsync, a slow display), the frame cap and the latency deadline. Something that judges how the game's own work is going
/// (the startup screen) takes the counter's growth out of the wall time between its samples. Waits for the render thread's
/// drawing or the device-frame fence are not counted. GPU back-pressure and swap-chain recreation inside an acquire, and
/// GPU time hidden by the latency sleep, are counted with those waits.
/// </summary>
internal static class FramePacingWait
{
	static long mainTicks;

	// Counted waits the thread is in, so a wait inside one isn't counted twice
	[ThreadStatic] static int mainDepth;

	[ThreadStatic] static SwapChainWaitClock threadClock;

	/// <summary>
	/// Every wait counted on the main thread so far, in <see cref="Stopwatch"/> ticks. It only grows, across restarts too:
	/// take the difference between two samples.
	/// </summary>
	internal static long MainThreadTicks => Interlocked.Read( ref mainTicks );

	/// <summary>Whether this is the main thread, not the render thread (which counts as the main thread for rendering code).</summary>
	static bool OnMainThread => ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread;

	/// <summary>Count a wait the main thread made, unless it's inside a wait already counted.</summary>
	internal static void CreditMainThread( long ticks )
	{
		if ( ticks > 0 && mainDepth == 0 ) Interlocked.Add( ref mainTicks, ticks );
	}

	/// <inheritdoc cref="CreditMainThread(long)"/>
	internal static void CreditMainThreadMs( double ms )
	{
		if ( ms > 0 ) CreditMainThread( (long)(ms * Stopwatch.Frequency / 1000.0) );
	}

	/// <summary>
	/// Swap-chain waits on this thread go to <paramref name="clock"/>: a thread the main thread joins (the frame thread)
	/// measures them for the join to count the part it overlapped.
	/// </summary>
	internal static void UseClockOnThisThread( SwapChainWaitClock clock ) => threadClock = clock;

	/// <summary>
	/// Times a wait for a swap-chain image on this thread: counted directly on the main thread, or kept by this thread's clock
	/// (<see cref="UseClockOnThisThread"/>) for a join to count. Anywhere else it's not counted.
	/// </summary>
	internal static Scope SwapChainWait()
	{
		var now = Stopwatch.GetTimestamp();
		if ( threadClock is { } clock ) return clock.Begin( now ) ? new Scope( clock, 0 ) : default;
		if ( OnMainThread && mainDepth == 0 ) return new Scope( null, now );
		return default;
	}

	/// <summary>
	/// The main thread waits for a thread whose swap-chain waits <paramref name="clock"/> measures: counts only the time both
	/// were waiting at once, not the thread's other work and not its waits before or after this one.
	/// </summary>
	internal static Joining Join( SwapChainWaitClock clock )
	{
		if ( clock is null ) return default;
		var credit = OnMainThread && mainDepth == 0;
		if ( credit ) mainDepth++;
		return new Joining( clock, clock.Sample( Stopwatch.GetTimestamp() ), credit );
	}

	internal readonly struct Scope : IDisposable
	{
		readonly SwapChainWaitClock clock;
		readonly long mainStart;

		internal Scope( SwapChainWaitClock clock, long mainStart )
		{
			this.clock = clock;
			this.mainStart = mainStart;
			if ( clock is null && mainStart != 0 ) mainDepth++;
		}

		public void Dispose()
		{
			var now = Stopwatch.GetTimestamp();
			if ( clock is not null )
			{
				clock.End( now );
			}
			else if ( mainStart != 0 )
			{
				mainDepth--;
				CreditMainThread( now - mainStart );
			}
		}
	}

	internal readonly struct Joining
	{
		readonly SwapChainWaitClock clock;
		readonly long sampled;
		readonly bool credit;

		internal Joining( SwapChainWaitClock clock, long sampled, bool credit )
		{
			this.clock = clock;
			this.sampled = sampled;
			this.credit = credit;
		}

		/// <summary>How much of the join the thread spent waiting for a swap chain up to <paramref name="now"/>, in <see cref="Stopwatch"/> ticks.</summary>
		internal long Overlap( long now ) => clock is null ? 0 : Math.Max( clock.Sample( now ) - sampled, 0 );

		/// <summary>Ends the join, counting the overlap on the main thread, and returns it.</summary>
		internal long End()
		{
			var overlap = Overlap( Stopwatch.GetTimestamp() );
			if ( credit )
			{
				mainDepth--;
				CreditMainThread( overlap );
			}

			return overlap;
		}

	}
}

/// <summary>
/// The time one thread has spent waiting for swap-chain images, including a wait in progress, in <see cref="Stopwatch"/>
/// ticks. Another thread samples it before and after joining the thread: the difference is exactly the time the thread was
/// waiting during the join, however its waits fell. One wait at a time is timed; a nested or concurrent one is left out.
/// </summary>
internal sealed class SwapChainWaitClock
{
	readonly Lock gate = new();
	long total;
	long since;

	/// <summary>Starts timing a wait at <paramref name="now"/>. False if one is already being timed, which this one is part of.</summary>
	internal bool Begin( long now )
	{
		lock ( gate )
		{
			if ( since != 0 ) return false;
			since = Math.Max( now, 1 );
			return true;
		}
	}

	/// <summary>The wait begun last ended at <paramref name="now"/>.</summary>
	internal void End( long now )
	{
		lock ( gate )
		{
			if ( since == 0 ) return;
			total += Math.Max( now - since, 0 );
			since = 0;
		}
	}

	/// <summary>All the waiting up to <paramref name="now"/>, with the part of a wait still going on.</summary>
	internal long Sample( long now )
	{
		lock ( gate ) return total + (since != 0 ? Math.Max( now - since, 0 ) : 0);
	}
}
