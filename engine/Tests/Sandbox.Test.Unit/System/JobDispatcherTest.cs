using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SystemTests;

[TestClass]
public class JobDispatcherTest
{
	// Workers only take part when there are some and parallelism isn't capped at 1 (SBOX_MAX_PARALLELISM)
	static bool Parallel => JobDispatcher.Workers.Count > 0 && JobDispatcher.MaxDegreeOfParallelism > 1;

	/// <summary>
	/// A caller whose synchronization context hears of its waits (the main thread's) joins without it: the context hears of no
	/// wait (it would run queued work mid-batch) and nothing is allocated (the runtime allocates a handle array for each wait
	/// it forwards to a context).
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	[DoNotParallelize]
	public void JoiningUnderAWaitNotifiedContextAllocatesNothing()
	{
		if ( !Parallel ) Assert.Inconclusive( "No workers to wait for." );

		var previous = SynchronizationContext.Current;
		var context = new WaitNotifiedContext();
		SynchronizationContext.SetSynchronizationContext( context );
		try
		{
			// Items a worker takes are slow and the caller's are quick, so the caller always runs out of its own and waits for a
			// worker's, however late the workers wake (there are enough items for the caller to still be busy when they do)
			callerThread = Environment.CurrentManagedThreadId;
			var items = JobDispatcher.Workers.Count * 4 + 1;
			Allocations.AssertSettles( "a join that waits", () => JobDispatcher.For( items, 0, static ( _, _ ) => Thread.Sleep( Environment.CurrentManagedThreadId == callerThread ? 1 : 20 ), itemsPerBatch: 1 ) );
			Assert.AreEqual( 0, context.Waits, "the caller's context heard of a wait while joining" );
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext( previous );
		}
	}

	static int callerThread;

	sealed class WaitNotifiedContext : SynchronizationContext
	{
		public int Waits;

		public WaitNotifiedContext() => SetWaitNotificationRequired();

		public override int Wait( IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout )
		{
			Waits++;
			return base.Wait( waitHandles, waitAll, millisecondsTimeout );
		}
	}

	[TestMethod]
	public void RunsEveryItemOnce()
	{
		foreach ( var count in new[] { 1, 2, 7, 64, 1000, 4097 } )
		{
			foreach ( var perBatch in new[] { 0, 1, 13 } )
			{
				var hits = new int[count];
				for ( int run = 0; run < 5; run++ )
					JobDispatcher.For( count, hits, static ( h, i ) => Interlocked.Increment( ref h[i] ), itemsPerBatch: perBatch );

				Assert.IsTrue( hits.All( x => x == 5 ), $"{count} items, {perBatch} a batch" );
			}
		}
	}

	[TestMethod]
	public void BatchesCoverTheRangeWithoutOverlap()
	{
		var hits = new int[10_000];
		var ranges = 0;
		JobDispatcher.ForBatched( hits.Length, hits, ( h, start, end ) =>
		{
			Interlocked.Increment( ref ranges );
			for ( int i = start; i < end; i++ ) Interlocked.Increment( ref h[i] );
		} );

		Assert.IsTrue( hits.All( x => x == 1 ) );
		Assert.IsTrue( ranges < hits.Length, $"{ranges} ranges: claimed in ranges, not one by one" );
		if ( Parallel ) Assert.IsTrue( ranges > 1, "split between threads" );
	}

	[TestMethod]
	public void HugeBatchesDoNotWrap()
	{
		// Claims stop at the end rather than adding past it, so a late claim can't overflow into a range below zero
		for ( int run = 0; run < 200; run++ )
		{
			var hits = new int[2];
			var bad = 0;
			JobDispatcher.ForBatched( hits.Length, hits, ( h, start, end ) =>
			{
				if ( start < 0 || end > h.Length || start >= end ) Interlocked.Increment( ref bad );
				else for ( int i = start; i < end; i++ ) Interlocked.Increment( ref h[i] );
			}, itemsPerBatch: int.MaxValue );

			Assert.AreEqual( 0, bad );
			Assert.IsTrue( hits.All( x => x == 1 ) );
		}
	}

	[TestMethod]
	public void HugeCountsKeepToTheirDegreeOfParallelism()
	{
		// Counting the caller in mustn't overflow at the top of the range and let a serial call run on workers
		var caller = Environment.CurrentManagedThreadId;
		var elsewhere = 0;
		JobDispatcher.Begin( int.MaxValue, new RangeCheck { Caller = caller, Elsewhere = () => Interlocked.Increment( ref elsewhere ) }, itemsPerBatch: int.MaxValue / 4, maxDegreeOfParallelism: 1 ).Join();
		Assert.AreEqual( 0, elsewhere );
	}

	struct RangeCheck : JobDispatcher.IBatchJob
	{
		public int Caller;
		public Action Elsewhere;

		public void Process( int start, int endExclusive )
		{
			if ( Environment.CurrentManagedThreadId != Caller ) Elsewhere();
		}
	}

	[TestMethod]
	public void EmptyAndSingleRunOnCaller()
	{
		var caller = Environment.CurrentManagedThreadId;
		var calls = 0;
		var thread = -1;

		JobDispatcher.For( 0, 0, ( _, i ) => calls++ );
		Assert.AreEqual( 0, calls );

		JobDispatcher.For( 1, 0, ( _, i ) => { calls++; thread = Environment.CurrentManagedThreadId; } );
		Assert.AreEqual( 1, calls );
		Assert.AreEqual( caller, thread );

		// One thread at most: everything on the caller
		var threads = new HashSet<int>();
		JobDispatcher.For( 256, 0, ( _, i ) => threads.Add( Environment.CurrentManagedThreadId ), maxDegreeOfParallelism: 1 );
		Assert.IsTrue( threads.SetEquals( [caller] ) );
	}

	[TestMethod]
	public void KeepsToItsDegreeOfParallelism()
	{
		var threads = new int[512];
		JobDispatcher.For( threads.Length, threads, static ( t, i ) =>
		{
			Thread.SpinWait( 2000 );
			t[i] = Environment.CurrentManagedThreadId;
		}, itemsPerBatch: 1, maxDegreeOfParallelism: 2 );

		Assert.IsTrue( threads.Distinct().Count() <= 2 );
	}

	[TestMethod]
	public void WorkersSeeTheCallersAsyncLocals()
	{
		// GlobalContext.Current is an async local: menu scene work on workers has to see the menu's context
		var local = new AsyncLocal<int>();
		var seen = new int[256];
		var threads = new int[256];
		var ran = 0;

		for ( int value = 1; value <= 3; value++ )
		{
			local.Value = value;
			ran = 0;
			var handle = JobDispatcher.Begin( seen.Length, 0, ( _, i ) =>
			{
				seen[i] = local.Value;
				threads[i] = Environment.CurrentManagedThreadId;
				Interlocked.Increment( ref ran );
			}, itemsPerBatch: 1 );

			// Workers start before the caller joins: give them the chance to run some
			if ( Parallel ) SpinWait.SpinUntil( () => Volatile.Read( ref ran ) > 0, 5000 );
			handle.Join();
			Assert.IsTrue( seen.All( x => x == value ), $"run {value}" );
		}

		if ( Parallel ) Assert.IsTrue( threads.Any( x => x != Environment.CurrentManagedThreadId ), "Workers took part" );
	}

	static float tiny = 1.5e-38f;
	static float half = 0.75f;

	/// <summary>
	/// A product that comes out denormal is flushed to zero by a caller in the engine's floating-point mode (the main
	/// thread's) and by every worker running its jobs, and kept by all of them in the runtime's default mode.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void WorkersUseTheCallersFloatingPointMode()
	{
		var linuxX64 = OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
		if ( !OperatingSystem.IsWindows() && !linuxX64 ) Assert.Inconclusive( "The mode is only carried over on Windows and Linux x64." );

		var previous = FloatingPointMode.Current;
		var results = new int[512];
		var threads = new int[512];
		try
		{
			foreach ( var mode in new[] { FloatingPointMode.FlushDenormals, 0u, FloatingPointMode.FlushDenormals } )
			{
				FloatingPointMode.Set( mode );
				var expected = BitConverter.SingleToInt32Bits( tiny * half );
				Assert.AreEqual( mode == 0, expected != 0, "the caller's own product" );

				JobDispatcher.For( results.Length, 0, ( _, i ) =>
				{
					Thread.SpinWait( 200 );
					results[i] = BitConverter.SingleToInt32Bits( tiny * half );
					threads[i] = Environment.CurrentManagedThreadId;
				}, itemsPerBatch: 1 );

				Assert.IsTrue( results.All( x => x == expected ), $"mode {mode:X8}: {results.Count( x => x != expected )} jobs differ" );
			}
		}
		finally
		{
			FloatingPointMode.Set( previous );
		}

		// Workers wake one after another, so 512 short jobs can all finish on the caller before the first is up (CI's runner,
		// 2026-11-25): when none took part, give them jobs long enough to join in before asking again
		if ( Parallel && threads.All( x => x == Environment.CurrentManagedThreadId ) )
		{
			FloatingPointMode.Set( FloatingPointMode.FlushDenormals );
			try
			{
				JobDispatcher.For( 64, 0, ( _, i ) =>
				{
					Thread.SpinWait( 200_000 );
					results[i] = BitConverter.SingleToInt32Bits( tiny * half );
					threads[i] = Environment.CurrentManagedThreadId;
				}, itemsPerBatch: 1 );
			}
			finally
			{
				FloatingPointMode.Set( previous );
			}

			Assert.IsTrue( results.Take( 64 ).All( x => x == 0 ), "long jobs flush the denormal too" );
		}

		if ( Parallel ) Assert.IsTrue( threads.Any( x => x != Environment.CurrentManagedThreadId ), "Workers took part" );
	}

	/// <summary>
	/// Precompiling the floating-point mode's methods, as PreJIT does for every engine assembly at start, binds no native
	/// library: on Linux there's no ucrtbase.dll, and nothing calls it there.
	/// </summary>
	[TestMethod]
	public void FloatingPointModePrecompilesWithoutItsNativeLibrary()
	{
		const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

		foreach ( var method in typeof( FloatingPointMode ).GetMethods( flags ) )
		{
			if ( (method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0 ) continue;

			System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod( method.MethodHandle );
		}

		// Off Windows a test thread is the runtime's: denormals kept, rounding to nearest (Linux reads it, elsewhere it's 0)
		if ( !OperatingSystem.IsWindows() ) Assert.AreEqual( 0u, FloatingPointMode.Current );
	}

	/// <summary>
	/// On Linux the mode is the SSE control register's: <c>_DN_FLUSH</c> is flush-to-zero with denormals-are-zero, as the
	/// engine's native threads set it (0x8040), and the rounding bits move between the two layouts unchanged.
	/// </summary>
	[TestMethod]
	public void FloatingPointModeMapsToTheSseControlRegister()
	{
		const uint Default = 0x1F80, EngineThread = 0x1F80 | 0x8040;
		Assert.AreEqual( 0u, FloatingPointMode.FromMxcsr( Default ) );
		Assert.AreEqual( FloatingPointMode.FlushDenormals, FloatingPointMode.FromMxcsr( EngineThread ) );
		Assert.AreEqual( EngineThread, FloatingPointMode.ToMxcsr( Default, FloatingPointMode.FlushDenormals, 0x03000300 ) );
		Assert.AreEqual( Default, FloatingPointMode.ToMxcsr( EngineThread, 0, 0x03000300 ) );

		// Every denormal and rounding setting goes there and back; exception masks and flags are left alone
		foreach ( var denormals in new uint[] { 0, 0x01000000, 0x02000000, 0x03000000 } )
		{
			foreach ( var rounding in new uint[] { 0, 0x100, 0x200, 0x300 } )
			{
				var mxcsr = FloatingPointMode.ToMxcsr( Default | 0x3F, denormals | rounding, 0x03000300 );
				Assert.AreEqual( denormals | rounding, FloatingPointMode.FromMxcsr( mxcsr ) );
				Assert.AreEqual( Default | 0x3Fu, mxcsr & 0x1FBF );
			}
		}
	}

	/// <summary>
	/// Workers bound to the runtime's LIFO semaphore sleep without spinning first: its default of 70 had them yield the
	/// core some 60 times between every two batches.
	/// </summary>
	[TestMethod]
	public void WorkersSleepWithoutSpinning()
	{
		var type = typeof( object ).Assembly.GetType( "System.Threading.LowLevelLifoSemaphore" );
		var semaphore = type is null ? null : JobDispatcher.Semaphore.Bind( type );
		if ( semaphore?.Binding != "net10" ) Assert.Inconclusive( "the runtime's semaphore isn't the .NET 10 shape" );

		var lifo = semaphore.GetType().GetField( "lifoWait", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic ).GetValue( semaphore ) as Delegate;
		var target = lifo.Target.GetType().GetFields( System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic )
			.Select( f => f.GetValue( lifo.Target ) ).OfType<Delegate>().Select( d => d.Target ).First( t => t?.GetType() == type );
		var spinCount = type.GetField( "_spinCount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic ).GetValue( target );
		Assert.AreEqual( JobDispatcher.Semaphore.SpinCount, Convert.ToInt32( spinCount ) );
		Assert.AreEqual( 0, JobDispatcher.Semaphore.SpinCount );
	}

	/// <summary>
	/// A worker passes wakes on only for ranges the threads already on the batch, and itself, won't claim: a woken worker
	/// that found nothing left cost a wake and a sleep (about a third of the wakes on Construct).
	/// </summary>
	[TestMethod]
	public void WorkersWakeOthersOnlyForRangesLeftOver()
	{
		Assert.AreEqual( 0, JobDispatcher.Batch.Spare( 0, 1, 0 ), "nothing left" );
		Assert.AreEqual( 0, JobDispatcher.Batch.Spare( 1, 1, 0 ), "one range, the asking worker's" );
		Assert.AreEqual( 3, JobDispatcher.Batch.Spare( 10, 3, 0 ), "four ranges, one the asking worker's" );
		Assert.AreEqual( 1, JobDispatcher.Batch.Spare( 10, 3, 2 ), "two threads already on it" );
		Assert.AreEqual( 0, JobDispatcher.Batch.Spare( 5, 1, 8 ), "more threads on it than ranges" );

		// Every item still runs, however few are woken
		var ran = 0;
		JobDispatcher.For( 1000, 0, ( _, i ) => Interlocked.Increment( ref ran ), itemsPerBatch: 7 );
		Assert.AreEqual( 1000, ran );
	}

	[TestMethod]
	public void JobsDoNotChangeTheCallersContext()
	{
		// A job run on the caller, such as a user callback setting an async local, mustn't leave it changed there
		var local = new AsyncLocal<int>();
		local.Value = 1;

		JobDispatcher.For( 1, local, static ( l, i ) => l.Value = 2 );
		Assert.AreEqual( 1, local.Value, "one item, run on the caller alone" );

		// Workers hold on to their first item until the caller has run one, so the caller always takes part
		var caller = Environment.CurrentManagedThreadId;
		using var callerRan = new ManualResetEventSlim();
		JobDispatcher.For( 64, local, ( l, i ) =>
		{
			l.Value = 2;
			if ( Environment.CurrentManagedThreadId == caller ) callerRan.Set();
			else callerRan.Wait( 5000 );
		}, itemsPerBatch: 1, maxDegreeOfParallelism: 4 );

		Assert.IsTrue( callerRan.IsSet );
		Assert.AreEqual( 1, local.Value, "the caller's share of a parallel run" );
	}

	[TestMethod]
	public void ExceptionFiltersSeeTheCallersContext()
	{
		// The job's context is undone before the exception reaches the caller's handlers, filters included
		var local = new AsyncLocal<int>();
		local.Value = 1;
		var caught = false;

		try
		{
			JobDispatcher.For( 1, local, static ( l, i ) =>
			{
				l.Value = 2;
				throw new InvalidOperationException();
			} );
		}
		catch ( InvalidOperationException ) when ( local.Value == 1 )
		{
			caught = true;
		}

		Assert.IsTrue( caught );
	}

	[TestMethod]
	public void RunsWithFlowSuppressed()
	{
		// With flow suppressed jobs run in an empty context: nothing of the caller's, and nothing a job sets reaches a later
		// call's jobs, on the caller or a worker. (Jobs one thread runs in the same call share its context, as a loop would.)
		var local = new AsyncLocal<int>();
		local.Value = 1;
		var seen = new int[256];

		using ( ExecutionContext.SuppressFlow() )
		{
			for ( int run = 0; run < 3; run++ )
			{
				var marker = 100 + run;
				JobDispatcher.For( seen.Length, local, ( l, i ) =>
				{
					seen[i] = l.Value;
					l.Value = marker;
				}, itemsPerBatch: 1 );

				Assert.IsTrue( seen.All( x => x == 0 || x == marker ), $"run {run}: {string.Join( ",", seen.Distinct() )}" );
				Assert.AreEqual( 1, local.Value );
			}
		}

		// Started with flow, joined with it suppressed: joining leaves the suppression as it was
		var handle = JobDispatcher.Begin( 64, 0, static ( _, i ) => { } );
		using ( ExecutionContext.SuppressFlow() ) handle.Join();
	}

	[TestMethod]
	public void StructJobsAreCopiedForEachThread()
	{
		// A struct job's fields are each thread's own: a count kept in one only sees that thread's ranges
		var calls = new ConcurrentQueue<(int Thread, int Calls)>();
		JobDispatcher.ForBatched( 4096, new CountingJob { Log = calls }, itemsPerBatch: 1 );

		Assert.AreEqual( 4096, calls.Count );
		foreach ( var thread in calls.GroupBy( x => x.Thread ) )
		{
			var counts = thread.Select( x => x.Calls ).ToArray();
			CollectionAssert.AreEqual( Enumerable.Range( 1, counts.Length ).ToArray(), counts, $"thread {thread.Key}" );
		}
	}

	struct CountingJob : JobDispatcher.IBatchJob
	{
		public int Calls;
		public ConcurrentQueue<(int Thread, int Calls)> Log;

		public void Process( int start, int endExclusive )
		{
			Calls++;
			Log.Enqueue( (Environment.CurrentManagedThreadId, Calls) );
		}
	}

	[TestMethod]
	public void RethrowsAfterJoiningAndCarriesOn()
	{
		var running = 0;
		var e = Assert.ThrowsException<InvalidOperationException>( () => JobDispatcher.For( 64, 0, ( _, i ) =>
		{
			Interlocked.Increment( ref running );
			try
			{
				if ( i == 3 ) throw new InvalidOperationException( "item 3" );
				Thread.SpinWait( 1000 );
			}
			finally
			{
				Interlocked.Decrement( ref running );
			}
		}, itemsPerBatch: 1 ) );

		Assert.AreEqual( "item 3", e.Message );
		Assert.IsTrue( e.StackTrace.Contains( nameof( RethrowsAfterJoiningAndCarriesOn ) ), "thrown with the job's own stack" );
		Assert.AreEqual( 0, Volatile.Read( ref running ), "Every running job is joined before the throw" );

		var hits = new int[64];
		JobDispatcher.For( hits.Length, hits, static ( h, i ) => Interlocked.Increment( ref h[i] ) );
		Assert.IsTrue( hits.All( x => x == 1 ) );
	}

	[TestMethod]
	public void BeginThenJoin()
	{
		var hits = new int[1000];
		var handle = JobDispatcher.Begin( hits.Length, hits, static ( h, i ) => Interlocked.Increment( ref h[i] ), itemsPerBatch: 1 );

		// The caller's own work, while workers start on the batch
		Thread.SpinWait( 1000 );

		handle.Join();
		Assert.IsTrue( hits.All( x => x == 1 ) );
		Assert.ThrowsException<InvalidOperationException>( () => handle.Join() );

		// A stale handle can't join a later use of the same pooled state
		var next = JobDispatcher.Begin( hits.Length, hits, static ( h, i ) => Interlocked.Increment( ref h[i] ), itemsPerBatch: 1 );
		Assert.ThrowsException<InvalidOperationException>( () => handle.Join() );
		next.Join();
		Assert.IsTrue( hits.All( x => x == 2 ) );

		// Nothing to do: a default handle, which joins as nothing
		JobDispatcher.Begin( 0, hits, static ( h, i ) => { } ).Join();
	}

	sealed class WaitCountingContext : SynchronizationContext
	{
		public int Waits;

		public WaitCountingContext() => SetWaitNotificationRequired();

		public override int Wait( IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout )
		{
			Interlocked.Increment( ref Waits );
			return base.Wait( waitHandles, waitAll, millisecondsTimeout );
		}
	}

	[TestMethod]
	public void JoinRunsWithoutTheCallersSyncContext()
	{
		var previous = SynchronizationContext.Current;
		var context = new WaitCountingContext();
		SynchronizationContext.SetSynchronizationContext( context );

		try
		{
			// Items that outlast the caller's share, so the join blocks on the workers
			var seen = new ConcurrentBag<bool>();
			var handle = JobDispatcher.Begin( 8, seen, static ( s, i ) =>
			{
				s.Add( SynchronizationContext.Current is null );
				Thread.Sleep( 10 );
			}, itemsPerBatch: 1 );

			// Starting can wait on the dispatcher's locks or its first-use setup, only the join is checked
			context.Waits = 0;
			handle.Join();

			Assert.AreEqual( 8, seen.Count );
			Assert.IsTrue( seen.All( x => x ), "jobs ran with a sync context" );
			Assert.AreEqual( 0, context.Waits, "join waited through the sync context" );
			Assert.AreSame( context, SynchronizationContext.Current );

			// Put back after a throwing job too
			Assert.ThrowsException<InvalidOperationException>( () =>
				JobDispatcher.For( 8, 0, static ( _, i ) => { Thread.Sleep( 5 ); if ( i == 3 ) throw new InvalidOperationException(); }, itemsPerBatch: 1 ) );
			Assert.AreSame( context, SynchronizationContext.Current );
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext( previous );
		}
	}

	/// <summary>
	/// The caller wakes only a couple of workers itself and those wake the rest, so every worker still joins in: items that
	/// each wait for all of the threads to be in at once only finish if they are.
	/// </summary>
	[TestMethod]
	public void WokenWorkersWakeTheRest()
	{
		// Enough workers to exercise the wake chain, without requiring every core of a CI host at once.
		var threads = Math.Min( 8, Math.Min( JobDispatcher.Workers.Count + 1, JobDispatcher.MaxDegreeOfParallelism ) );
		if ( threads <= JobDispatcher.Workers.CallerWakes + 1 ) Assert.Inconclusive( "Too few workers to need waking in turn." );

		for ( int run = 0; run < 3; run++ )
		{
			using var barrier = new Barrier( threads );
			var met = 0;
			JobDispatcher.For( threads, barrier, ( b, i ) =>
			{
				if ( b.SignalAndWait( 10_000 ) ) Interlocked.Increment( ref met );
			}, itemsPerBatch: 1, maxDegreeOfParallelism: threads );

			Assert.AreEqual( threads, met, $"run {run}: {threads} threads didn't all take part" );
		}
	}

	[TestMethod]
	public void BeginStartsEvenOneItemOnAWorker()
	{
		// The caller is busy with its own work until it joins, so a single item mustn't wait for it
		if ( !Parallel ) return;

		var thread = 0;
		var handle = JobDispatcher.Begin( 1, 0, ( _, i ) => Volatile.Write( ref thread, Environment.CurrentManagedThreadId ) );
		Assert.IsTrue( SpinWait.SpinUntil( () => Volatile.Read( ref thread ) != 0, 5000 ), "ran before the join" );
		handle.Join();
		Assert.AreNotEqual( Environment.CurrentManagedThreadId, thread );
	}

	[TestMethod]
	public void NestedDispatchDoesNotDeadlock()
	{
		// More outer items than workers, each dispatching its own inner work: callers claim their own work, so nothing
		// waits on a worker that's busy waiting itself
		var inner = 0;
		var outerCount = Environment.ProcessorCount * 4;

		var watch = System.Diagnostics.Stopwatch.StartNew();
		for ( int run = 0; run < 50; run++ )
		{
			JobDispatcher.For( outerCount, 0, ( _, i ) =>
				JobDispatcher.For( 16, 0, ( _, j ) => { Interlocked.Increment( ref inner ); Thread.SpinWait( 100 ); }, itemsPerBatch: 1 ), itemsPerBatch: 1 );
		}

		Assert.AreEqual( 50 * outerCount * 16, inner );
		Assert.IsTrue( watch.Elapsed.TotalSeconds < 10, $"took {watch.Elapsed.TotalSeconds:F1}s" );
	}

	/// <summary>
	/// A warm call allocates nothing: its state comes from the pool, and the pool and the workers' queue only grow
	/// when more calls are in flight than ever before.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void DoesNotAllocateAfterWarmup()
	{
		var sum = new long[1];
		var dispatches = 0;

		using var caughtUp = Parallel ? new AutoResetEvent( false ) : null;
		Allocations.AssertSettles( "10 dispatches of 256 items", () =>
		{
			for ( int run = 0; run < 10; run++ )
				JobDispatcher.For( 256, sum, static ( s, i ) => Interlocked.Add( ref s[0], i ) );

			dispatches += 10;
		}, beforePass: () =>
		{
			if ( caughtUp is null ) return;

			var marker = JobDispatcher.Begin( 1, caughtUp, static ( signal, _ ) => signal.Set() );
			var reached = caughtUp.WaitOne( 10_000 );
			marker.Join();
			Assert.IsTrue( reached, "No worker reached the end of the queue." );
		} );

		Assert.AreEqual( (long)dispatches * (255 * 256 / 2), Interlocked.Read( ref sum[0] ) );
	}

	[TestMethod]
	public void WorkersSleepOnTheRuntimesLifoSemaphore()
	{
		// Bound by reflection: tells us when a runtime update moves it, rather than quietly falling back
		if ( JobDispatcher.Workers.Count == 0 ) return;

		JobDispatcher.For( 64, 0, static ( _, i ) => { } );
		Assert.IsTrue( JobDispatcher.Workers.UsesLifoSemaphore );
	}

	/// <summary>
	/// On Linux the workers park on futexes: a release with nobody asleep is kept for the next wait, the most recent
	/// sleeper wakes first, and no wake is lost when releases and waits race.
	/// </summary>
	[TestMethod]
	public void FutexParkingWakesTheLatestSleeperAndLosesNoWakes()
	{
		var parking = JobDispatcher.FutexParking.Create( 16 );
		if ( parking is null ) Assert.Inconclusive( "futex parking is Linux only" );

		// Kept for later waits, which don't sleep
		parking.Release( 2 );
		parking.Wait();
		parking.Wait();
		Assert.AreEqual( 0, parking.Sleeping );

		// Four sleepers, each asleep before the next starts
		var woke = new System.Collections.Concurrent.ConcurrentQueue<int>();
		var sleepers = new Thread[4];
		for ( int i = 0; i < sleepers.Length; i++ )
		{
			var id = i;
			sleepers[i] = new Thread( () => { parking.Wait(); woke.Enqueue( id ); } ) { IsBackground = true };
			sleepers[i].Start();
			var deadline = Environment.TickCount64 + 10_000;
			while ( parking.Sleeping < i + 1 && Environment.TickCount64 < deadline ) Thread.Sleep( 1 );
			Assert.AreEqual( i + 1, parking.Sleeping );
		}

		parking.Release( 1 );
		Assert.IsTrue( sleepers[3].Join( 10_000 ) );
		CollectionAssert.AreEqual( new[] { 3 }, woke.ToArray(), "the latest sleeper wakes first" );

		parking.Release( 3 );
		foreach ( var t in sleepers ) Assert.IsTrue( t.Join( 10_000 ) );
		Assert.AreEqual( 4, woke.Count );

		// Racing: every release is one wait done, whichever way round they meet
		const int Threads = 6, Rounds = 20_000;
		var racers = Enumerable.Range( 0, Threads ).Select( _ => new Thread( () => { for ( int r = 0; r < Rounds; r++ ) parking.Wait(); } ) { IsBackground = true } ).ToArray();
		foreach ( var t in racers ) t.Start();
		var random = new Random( 7 );
		for ( int left = Threads * Rounds; left > 0; )
		{
			var n = Math.Min( left, random.Next( 1, 5 ) );
			parking.Release( n );
			left -= n;
			if ( random.Next( 4 ) == 0 ) Thread.Yield();
		}

		foreach ( var t in racers ) Assert.IsTrue( t.Join( 30_000 ), "a wait never woke" );
		Assert.AreEqual( 0, parking.Sleeping );
	}

	/// <summary>
	/// The runtime's LIFO semaphore changed shape in .NET 11; both shapes bind, checked with stand-ins of each since only
	/// one runtime runs the tests.
	/// </summary>
	[TestMethod]
	public void BindsEitherShapeOfTheLifoSemaphore()
	{
		var net10 = JobDispatcher.Semaphore.Bind( typeof( Net10Shape ) );
		Assert.AreEqual( "net10", net10?.Binding );
		net10.Release( 3 );
		net10.Wait();
		Assert.AreEqual( 2, Net10Shape.Last.Count );

		var net11 = JobDispatcher.Semaphore.Bind( typeof( Net11Shape ) );
		Assert.AreEqual( "net11", net11?.Binding );
		net11.Release( 3 );
		net11.Wait();
		Assert.AreEqual( 2, Net11Shape.Last.Count, "a release of 3 is 3 signals" );

		Assert.IsNull( JobDispatcher.Semaphore.Bind( typeof( object ) ), "neither shape: the fallback" );
	}

	sealed class Net10Shape
	{
		[ThreadStatic] public static Net10Shape Last;
		public int Count;

		public Net10Shape( int initialSignalCount, int maximumSignalCount, int spinCount, Action onWait ) => Last = this;

		public bool Wait( int timeoutMs, bool spinWait )
		{
			Count--;
			return true;
		}

		public void Release( int count ) => Count += count;
	}

	sealed class Net11Shape
	{
		[ThreadStatic] public static Net11Shape Last;
		public int Count;

		public Net11Shape( Action onWait ) => Last = this;

		public bool Wait( int timeoutMs )
		{
			Count--;
			return true;
		}

		public void Signal() => Count++;
	}
}
