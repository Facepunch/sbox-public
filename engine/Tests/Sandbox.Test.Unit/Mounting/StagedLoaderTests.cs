using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Mounting;

namespace Mounting;

/// <summary>
/// <see cref="StagedLoader{TInput, TPrepared}"/>, which loads the shipped mount DLLs in the background at startup:
/// prepared on workers, committed in order on the main thread.
/// </summary>
[TestClass]
public class StagedLoaderTests
{
	sealed class Gates
	{
		readonly ConcurrentDictionary<int, ManualResetEventSlim> gates = new();
		public ManualResetEventSlim this[int i] => gates.GetOrAdd( i, _ => new ManualResetEventSlim() );
	}

	static StagedLoader<int, string> Create( Gates gates, List<string> committed, ConcurrentBag<int> preparedOn = null,
		Func<int, string> prepare = null, Action<int> onCommit = null, List<int> errors = null, int maxParallel = 4 )
	{
		return new StagedLoader<int, string>(
			Enumerable.Range( 0, 4 ),
			( i, token ) =>
			{
				preparedOn?.Add( Environment.CurrentManagedThreadId );
				Assert.IsTrue( gates[i].Wait( 5000, token ) );
				return prepare is null ? $"item{i}" : prepare( i );
			},
			( i, result ) =>
			{
				onCommit?.Invoke( i );
				committed.Add( result );
			},
			( i, e ) =>
			{
				if ( errors is null ) return;
				lock ( errors ) errors.Add( i );
			},
			maxParallel );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task CommitsInInputOrderWhateverOrderPreparationsFinish()
	{
		var gates = new Gates();
		var committed = new List<string>();
		var loader = Create( gates, committed );

		// The last ones finish first: nothing can commit until the first is prepared
		gates[3].Set();
		gates[2].Set();
		await Task.Delay( 50 );
		Assert.IsFalse( loader.CommitNext() );
		Assert.AreEqual( 0, committed.Count );

		gates[0].Set();
		await loader.NextPrepared;
		Assert.IsTrue( loader.CommitNext() );
		Assert.IsFalse( loader.CommitNext(), "item1 isn't prepared, though item2 and item3 are" );

		gates[1].Set();
		await loader.WhenPrepared;
		while ( loader.CommitNext() ) { }

		Assert.IsTrue( loader.IsReady );
		CollectionAssert.AreEqual( new[] { "item0", "item1", "item2", "item3" }, committed );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public void PreparesOnWorkersAndCommitsOnTheCallingThread()
	{
		var gates = new Gates();
		for ( int i = 0; i < 4; i++ ) gates[i].Set();

		var committed = new List<string>();
		var preparedOn = new ConcurrentBag<int>();
		var committedOn = new List<int>();
		var loader = Create( gates, committed, preparedOn, onCommit: _ => committedOn.Add( Environment.CurrentManagedThreadId ) );

		loader.CommitAll();

		var caller = Environment.CurrentManagedThreadId;
		Assert.IsTrue( loader.IsReady );
		Assert.AreEqual( 4, committed.Count );
		Assert.IsTrue( committedOn.All( x => x == caller ) );
		Assert.IsFalse( preparedOn.Contains( caller ), "Preparation never runs on the committing thread" );
	}

	/// <summary>
	/// The main thread has a synchronization context that only runs between frames. Blocking on the preparations there
	/// mustn't deadlock on a continuation posted to it.
	/// </summary>
	[TestMethod]
	[Timeout( 10000 )]
	public void CommitAllDoesNotNeedTheCallersSynchronizationContext()
	{
		var previous = SynchronizationContext.Current;
		SynchronizationContext.SetSynchronizationContext( new NeverRunsContext() );

		try
		{
			var gates = new Gates();
			for ( int i = 0; i < 4; i++ ) gates[i].Set();

			var committed = new List<string>();
			var loader = Create( gates, committed, maxParallel: 1 );
			loader.CommitAll();

			Assert.AreEqual( 4, committed.Count );
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext( previous );
		}
	}

	sealed class NeverRunsContext : SynchronizationContext
	{
		public override void Post( SendOrPostCallback d, object state ) { }
		public override void Send( SendOrPostCallback d, object state ) { }
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task FailuresAreReportedAndSkippedWithoutFaultingReadiness()
	{
		var gates = new Gates();
		for ( int i = 0; i < 4; i++ ) gates[i].Set();

		var committed = new List<string>();
		var errors = new List<int>();
		var loader = Create( gates, committed,
			prepare: i => i == 1 ? throw new InvalidOperationException( "bad dll" ) : i == 2 ? null : $"item{i}",
			onCommit: i => { if ( i == 3 ) throw new InvalidOperationException( "bad registration" ); },
			errors: errors );

		loader.CommitAll();
		await loader.WhenReady;

		Assert.IsTrue( loader.WhenReady.IsCompletedSuccessfully );
		CollectionAssert.AreEqual( new[] { "item0" }, committed, "A failed or empty preparation is skipped, a failed commit is not kept" );
		CollectionAssert.AreEquivalent( new[] { 1, 3 }, errors );
		Assert.AreEqual( 4, loader.Committed );
	}

	/// <summary>
	/// A commit that ends up asking for every mount, such as a static constructor loading a mount resource, mustn't recurse
	/// into the next commit.
	/// </summary>
	[TestMethod]
	[Timeout( 10000 )]
	public void CommitsDoNotReenter()
	{
		var gates = new Gates();
		for ( int i = 0; i < 4; i++ ) gates[i].Set();

		var committed = new List<string>();
		StagedLoader<int, string> loader = null;
		loader = Create( gates, committed, onCommit: i =>
		{
			Assert.IsTrue( loader.IsCommitting );
			Assert.IsFalse( loader.CommitNext() );
			Assert.IsNotNull( loader.NextPrepared, "Safe to ask during the last commit too" );
			loader.CommitAll();
			Assert.AreEqual( i, committed.Count, "Nothing else committed from inside a commit" );
		} );

		loader.CommitAll();

		Assert.IsFalse( loader.IsCommitting );
		CollectionAssert.AreEqual( new[] { "item0", "item1", "item2", "item3" }, committed );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task CancelStopsCommitsReleasesWaitersAndDiscardsWhatWasNeverCommitted()
	{
		var gates = new Gates();
		var committed = new List<string>();
		var discarded = new ConcurrentBag<string>();
		var errors = new ConcurrentBag<Exception>();
		var cancelled = 0;
		using var waiting = new CountdownEvent( 2 );

		var loader = new StagedLoader<int, string>(
			Enumerable.Range( 0, 4 ),
			( i, token ) =>
			{
				// item0 and item1 prepare at once, item2 and item3 wait until cancelled
				if ( i < 2 ) return $"item{i}";
				try
				{
					waiting.Signal();
					gates[i].Wait( token );
				}
				catch ( OperationCanceledException )
				{
					Interlocked.Increment( ref cancelled );
					throw;
				}
				return $"item{i}";
			},
			( _, result ) => committed.Add( result ),
			( _, e ) => errors.Add( e ),
			maxParallel: 4,
			discard: discarded.Add );

		await loader.NextPrepared;
		Assert.IsTrue( loader.CommitNext() );
		Assert.IsTrue( waiting.Wait( 5000 ) );
		await Task.Run( () => SpinWait.SpinUntil( () => loader.NextPrepared.IsCompleted, 5000 ) );

		var waiter = loader.WhenReady;
		Assert.IsFalse( waiter.IsCompleted );

		Assert.IsTrue( loader.Cancel( TimeSpan.FromSeconds( 5 ) ), "Running preparations see the token and return" );

		Assert.IsTrue( waiter.IsCompletedSuccessfully );
		Assert.IsTrue( loader.IsReady );
		Assert.IsTrue( loader.IsCancelled );
		Assert.AreEqual( 2, cancelled );
		Assert.IsTrue( errors.IsEmpty, "Cancellation isn't an error" );
		Assert.IsFalse( loader.CommitNext() );
		loader.CommitAll();
		Assert.IsTrue( loader.NextPrepared.IsCompleted );

		CollectionAssert.AreEqual( new[] { "item0" }, committed );
		CollectionAssert.AreEquivalent( new[] { "item1" }, discarded.ToArray(), "Prepared but never committed" );
		Assert.IsTrue( loader.Cancel( TimeSpan.Zero ), "Cancelling twice is harmless" );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public void CancelAfterEverythingCommittedDiscardsNothing()
	{
		var gates = new Gates();
		for ( int i = 0; i < 4; i++ ) gates[i].Set();

		var discarded = new ConcurrentBag<string>();
		var committed = new List<string>();
		var loader = new StagedLoader<int, string>( Enumerable.Range( 0, 4 ), ( i, _ ) => $"item{i}", ( _, r ) => committed.Add( r ),
			( _, e ) => Assert.Fail( e.ToString() ), 2, discarded.Add );

		loader.CommitAll();

		Assert.IsTrue( loader.Cancel( TimeSpan.Zero ) );
		Assert.IsFalse( loader.IsCancelled );
		Assert.AreEqual( 4, committed.Count );
		Assert.IsTrue( discarded.IsEmpty );
	}

	[TestMethod]
	public void NothingToLoadIsReadyAtOnce()
	{
		var loader = new StagedLoader<int, string>( [], ( _, _ ) => "", ( _, _ ) => Assert.Fail(), ( _, _ ) => Assert.Fail(), 2 );

		Assert.IsTrue( loader.IsReady );
		Assert.IsTrue( loader.NextPrepared.IsCompleted );
		Assert.IsFalse( loader.CommitNext() );
	}

	[TestMethod]
	public async Task FrameBudgetIsSharedAndPendingWorkDoesNotSpendIt()
	{
		var gates = new Gates();
		var committed = new List<string>();
		var loader = Create( gates, committed );
		Assert.IsFalse( loader.CommitNext( 10 ) );
		for ( int i = 0; i < 4; i++ ) gates[i].Set();
		await loader.WhenPrepared;

		Assert.IsTrue( loader.CommitNext( 10 ) );
		Assert.IsFalse( loader.CommitNext( 10 ), "Another waiter must share the frame's budget" );
		Assert.IsTrue( loader.ContainsPrepared( value => value == "item3" ) );
		Assert.IsFalse( loader.ContainsPrepared( value => value == "missing" ) );
		Assert.AreEqual( 1, committed.Count, "Looking for a missing source must not commit more work" );
		for ( ulong frame = 11; frame < 14; frame++ ) Assert.IsTrue( loader.CommitNext( frame ) );
		Assert.IsTrue( loader.IsReady );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task CancellationDrainsUnpublishedDisposalBeforeReturning()
	{
		using var disposing = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var loader = new StagedLoader<int, string>( [1], ( _, _ ) => "prepared", ( _, _ ) => Assert.Fail(),
			( _, _ ) => Assert.Fail(), 1, _ =>
			{
				disposing.Set();
				Assert.IsTrue( release.Wait( 5000 ) );
			} );
		await loader.WhenPrepared;
		var shutdown = Task.Run( () => loader.Cancel( Timeout.InfiniteTimeSpan ) );
		try
		{
			Assert.IsTrue( disposing.Wait( 5000 ) );
			Assert.IsFalse( shutdown.IsCompleted, "Services must remain alive until disposal finishes" );
		}
		finally { release.Set(); }
		Assert.IsTrue( await shutdown );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task PreparationIsBounded()
	{
		var running = 0;
		var peak = 0;
		var loader = new StagedLoader<int, string>(
			Enumerable.Range( 0, 8 ),
			( i, _ ) =>
			{
				var now = Interlocked.Increment( ref running );
				InterlockedMax( ref peak, now );
				Thread.Sleep( 20 );
				Interlocked.Decrement( ref running );
				return $"item{i}";
			},
			( _, _ ) => { },
			( _, e ) => Assert.Fail( e.ToString() ),
			maxParallel: 2 );

		await loader.WhenPrepared;
		Assert.IsTrue( peak <= 2, $"Ran {peak} at once" );

		static void InterlockedMax( ref int target, int value )
		{
			int current;
			while ( (current = Volatile.Read( ref target )) < value && Interlocked.CompareExchange( ref target, value, current ) != current ) { }
		}
	}
}

/// <summary>
/// Mounts are constructed and initialized on workers, then published on the main thread.
/// </summary>
[TestClass]
public class MountHostStagingTests
{
	sealed class StagedMount : BaseGameMount
	{
		public override string Ident => "staged";
		public override string Title => "Staged";
		protected override void Initialize( InitializeContext context ) => IsInstalled = true;
		protected override Task Mount( MountContext context ) => Task.CompletedTask;
	}

	[TestMethod]
	public async Task CreatedMountsAreInvisibleUntilPublished()
	{
		using var host = new MountHost( new Configuration() );
		host.Settings["staged"] = new MountSettings { Enabled = false };

		var mount = await Task.Run( () => host.Create( typeof( StagedMount ), null ) );

		Assert.IsNotNull( mount );
		Assert.IsTrue( mount.IsInstalled, "Initialize ran" );
		Assert.AreSame( host.Settings["staged"], mount.Config, "Its settings are read before Initialize" );
		Assert.IsNull( host.GetSource( "staged" ) );
		Assert.AreEqual( 0, host.All.Count );

		Assert.IsTrue( host.Publish( mount ) );
		Assert.AreSame( mount, host.GetSource( "staged" ) );
		Assert.AreEqual( 1, host.All.Count );
	}

	[TestMethod]
	public void PublishingADuplicateIdentKeepsTheFirst()
	{
		using var host = new MountHost( new Configuration() );

		var first = host.Create( typeof( StagedMount ), null );
		var second = host.Create( typeof( StagedMount ), null );

		Assert.IsTrue( host.Publish( first ) );
		Assert.IsFalse( host.Publish( second ) );
		Assert.AreSame( first, host.GetSource( "staged" ) );
	}

	[TestMethod]
	[Timeout( 10000 )]
	public async Task SourcesCanBeReadWhilePublishing()
	{
		using var host = new MountHost( new Configuration() );
		using var stop = new CancellationTokenSource();

		var reader = Task.Run( () =>
		{
			while ( !stop.IsCancellationRequested )
			{
				_ = host.All.Count;
				_ = host.GetSource( "staged" );
				_ = host.GetSettingsSnapshot();
			}
		} );

		for ( int i = 0; i < 200; i++ )
		{
			var mount = host.Create( typeof( StagedMount ), null );
			host.Publish( mount );
			host.UnregisterTypes( typeof( StagedMount ).Assembly );
		}

		stop.Cancel();
		await reader;
	}
}
