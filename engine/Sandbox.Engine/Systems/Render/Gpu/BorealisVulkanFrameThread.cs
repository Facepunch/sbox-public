using Sandbox.Utility;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Runs device frame startup and window acquisition while the main thread advances the game.
/// In render-thread mode it also draws and presents the frame before starting the next one.
/// </summary>
internal sealed class BorealisVulkanFrameThread : IDisposable
{
	/// <summary>Whether frame handover is enabled.</summary>
	internal static readonly bool Enabled = !CommandLine.HasSwitch( "-norenderthread" ) && !CommandLine.HasSwitch( "-serialrecording" )
		&& System.Environment.GetEnvironmentVariable( "BOREALIS_RENDERTHREAD" ) != "0";

	/// <summary>Whether the frame thread also records and presents the game window.</summary>
	internal static readonly bool Draws = Enabled && !CommandLine.HasSwitch( "-framethread" ) && System.Environment.GetEnvironmentVariable( "BOREALIS_RENDERTHREAD" ) != "frame";

	/// <summary>The longest <see cref="Dispose"/> waits for the thread; one still busy is left to the process's exit.</summary>
	internal static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds( 2 );

	readonly Action work;
	readonly Func<TimeSpan> idle;
	readonly Thread thread;
	readonly bool timed, markRenderThread;

	// Disable spinning because the thread typically waits most of a frame between handovers.
	readonly ManualResetEventSlim go = new( false, 0 );
	readonly ManualResetEventSlim done = new( true, 0 );
	volatile bool stopping;
	ExceptionDispatchInfo error;

	/// <summary>Whether the work handed over has finished (it may not have been joined yet).</summary>
	public bool Done => done.IsSet;

	/// <summary>Handed over and not joined yet (the main thread's view).</summary>
	public bool Pending { get; private set; }

	/// <summary>The thread's waits for swap-chain images (its acquires), which a join counts as presentation waiting where they overlap it.</summary>
	public SwapChainWaitClock SwapChainWait { get; } = new();

	/// <summary>How long the last join spent waiting while the thread waited for a swap-chain image, in <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
	public long LastJoinSwapChainWait { get; private set; }

	/// <summary>Hand-overs so far, and those whose join had to wait for the thread, for the tests.</summary>
	public long HandOvers { get; private set; }

	/// <inheritdoc cref="HandOvers"/>
	public long JoinsWaited { get; private set; }

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings JoinTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan frame join" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings AheadTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan frame ahead" );

	/// <summary>
	/// Runs <paramref name="work"/> at each handover. Between frames <paramref name="idle"/> returns the delay until its
	/// next call,
	/// or a negative duration to wait for the next handover.
	/// </summary>
	public BorealisVulkanFrameThread( Action work, string name = "Borealis.Vulkan frame", bool timed = true, bool renderThread = false, Func<TimeSpan> idle = null )
	{
		this.work = work;
		this.idle = idle;
		this.timed = timed;
		markRenderThread = renderThread;
		thread = new Thread( Loop ) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
		thread.Start();
	}

	/// <summary>Run the work on the thread. The last hand-over must have been joined.</summary>
	public void HandOver()
	{
		if ( Pending ) throw new InvalidOperationException( "The frame thread's last frame wasn't joined" );
		if ( stopping ) return;
		Pending = true;
		HandOvers++;
		done.Reset();
		go.Set();
	}

	/// <summary>Waits for pending work and rethrows its exception on the caller.</summary>
	public void Join()
	{
		if ( !Pending ) return;
		Pending = false;
		LastJoinSwapChainWait = 0;
		if ( !done.IsSet )
		{
			JoinsWaited++;

			// Only the part of the wait the thread spent acquiring counts as presentation waiting, not its drawing or frame start
			var joining = FramePacingWait.Join( SwapChainWait );
			try
			{
				using ( timed ? JoinTiming.Scope() : default )
					WaitWithoutSyncContext( done, LongJoin, thread.Name, ref warnedLongJoin );
			}
			finally
			{
				LastJoinSwapChainWait = joining.End();
			}
		}

		if ( error is { } e )
		{
			error = null;
			e.Throw();
		}
	}

	static readonly TimeSpan LongJoin = TimeSpan.FromSeconds( 5 );
	bool warnedLongJoin;

	/// <summary>
	/// Wait without pumping game continuations, which could re-enter the device or join this thread again.
	/// Forwarding the wait through the main synchronization context also allocates a handle array.
	/// </summary>
	internal static void WaitWithoutSyncContext( ManualResetEventSlim signal, TimeSpan longWait, string name, ref bool warned )
	{
		var syncContext = SynchronizationContext.Current;
		try
		{
			SynchronizationContext.SetSynchronizationContext( null );
			if ( signal.Wait( longWait ) ) return;

			if ( !warned )
			{
				warned = true;
				Log.Warning( $"The main thread has waited {longWait.TotalSeconds:F0} s for the {name} thread, which is at '{Doing}'; the main thread at {new System.Diagnostics.StackTrace( 1, false )}" );
			}

			signal.Wait();
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext( syncContext );
		}
	}

	/// <summary>What the thread's work says it's doing (a step's static name), for a join that waits too long.</summary>
	internal static string Doing { get; set; } = "idle";

	void Loop()
	{
		if ( markRenderThread ) ThreadSafe.MarkRenderThread();
		FramePacingWait.UseClockOnThisThread( SwapChainWait );

		while ( true )
		{
			go.Wait();
			go.Reset();
			if ( stopping )
			{
				// A stop may wait for work handed over that won't run now
				done.Set();
				return;
			}

			try
			{
				using ( timed ? AheadTiming.Scope() : default ) work();
				Doing = "idle";
			}
			catch ( Exception e )
			{
				error = ExceptionDispatchInfo.Capture( e );
			}
			finally
			{
				done.Set();
			}

			if ( idle is not null ) Idle();
		}
	}

	// An idle callback failure ends idle work for this handover. Keep the thread alive for the next join.
	void Idle()
	{
		try
		{
			var wait = idle();
			while ( wait >= TimeSpan.Zero && !stopping && !go.Wait( wait ) ) wait = idle();
		}
		catch ( Exception e )
		{
			IdleFailures++;
			if ( !warnedIdle )
			{
				warnedIdle = true;
				Log.Warning( e, $"The {thread.Name} thread's idle work threw: {e.Message}" );
			}
		}
	}

	bool warnedIdle;

	/// <summary>Times the idle work threw, for the tests.</summary>
	public long IdleFailures { get; private set; }

	/// <summary>
	/// Stop the thread, waiting at most <see cref="StopTimeout"/> in all for the work it's doing, without the caller's synchronization
	/// context (as <see cref="WaitWithoutSyncContext"/>).
	/// </summary>
	public void Dispose()
	{
		stopping = true;
		var syncContext = SynchronizationContext.Current;
		try
		{
			SynchronizationContext.SetSynchronizationContext( null );

			// Signal before waiting so the thread can stop even if the caller times out.
			go.Set();
			var clock = System.Diagnostics.Stopwatch.StartNew();
			if ( Pending )
			{
				Pending = false;
				if ( !done.Wait( StopTimeout ) ) return;
			}

			var left = StopTimeout - clock.Elapsed;
			if ( left > TimeSpan.Zero ) thread.Join( left );
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext( syncContext );
		}
	}
}
