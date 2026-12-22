using Sandbox;
using Sandbox.Internal;
using System;
using System.Collections.Generic;

namespace SystemTests;

/// <summary>
/// <see cref="ManagedHeap"/> on whichever collector the test host runs: the stock one or Satori.
/// </summary>
[TestClass]
public class ManagedHeapTests
{
	/// <summary>
	/// The collector is told by Satori's own SatoriGC setting, and counts collections that stop every thread: on Satori,
	/// whose collections that do are all gen1 or gen2, generation 0 counts as generation 1.
	/// </summary>
	[TestMethod]
	public void CountsCollectionsThatStopEveryThread()
	{
		var satori = GC.GetConfigurationVariables().TryGetValue( "SatoriGC", out var value ) && value is true;
		Assert.AreEqual( satori, ManagedHeap.IsSatori );
		var collector = ManagedHeap.Collector;
		Console.WriteLine( $"Collector: {collector}" );
		if ( satori ) Assert.AreEqual( "Satori", collector );
		else Assert.IsTrue( collector.StartsWith( "workstation" ) || collector.StartsWith( "server" ), collector );

		GC.Collect( 0, GCCollectionMode.Forced, blocking: true );

		// Other tests collect meanwhile, so each count is bounded by the runtime's count read just before and just after it
		static void AssertCounts( int generation, int countedAs )
		{
			var low = GC.CollectionCount( countedAs );
			var count = ManagedHeap.CollectionCount( generation );
			var high = GC.CollectionCount( countedAs );
			Assert.IsTrue( low <= count && count <= high, $"generation {generation}: {count}, the runtime's generation {countedAs} {low} before and {high} after" );
		}

		AssertCounts( 0, satori ? 1 : 0 );
		AssertCounts( 1, 1 );
		AssertCounts( 2, 2 );
		Assert.IsTrue( ManagedHeap.LocalCollectionCount >= 0 );
		if ( !satori ) Assert.AreEqual( 0, ManagedHeap.LocalCollectionCount );
		Assert.AreEqual( !satori, ManagedHeap.ReportsHeapDetail );
	}

	/// <summary>
	/// A full collection asked for while a gen1 is under way finishes: Satori drops that request (19 of 20 times right after a
	/// gen1 was asked for), so <see cref="ManagedHeap.CollectFullAsync"/> asks again. Without that it waits out its timeout. Not
	/// run beside the other tests, whose collections could finish it.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public async Task FullCollectionAskedForDuringAnotherFinishes()
	{
		// The stock collector is asked once and its callers don't wait
		if ( !ManagedHeap.IsSatori )
		{
			Assert.IsTrue( await ManagedHeap.CollectFullAsync( TimeSpan.Zero ) );
			return;
		}

		for ( int round = 0; round < 3; round++ )
		{
			// Young objects for the gen1 to mark
			var young = new List<object>();
			for ( int i = 0; i < 200_000; i++ ) young.Add( new byte[32] );

			var before = ManagedHeap.FullCollectionMark;
			GC.Collect( 1, GCCollectionMode.Forced, blocking: false );
			Assert.IsTrue( await ManagedHeap.CollectFullAsync( TimeSpan.FromSeconds( 10 ) ), $"round {round}: no full collection finished in 10 s" );
			Assert.IsTrue( ManagedHeap.FullCollectionRan( before ) );
			GC.KeepAlive( young );
		}
	}

	/// <summary>
	/// A full collection counts as run only once it has finished: an old object that was unreachable when it was asked for is
	/// gone by then. The stock collector counts a background collection in <see cref="GC.CollectionCount"/> when it starts,
	/// tens of milliseconds before it has collected anything, so a mark taken from that count fails here. Slow: it keeps three
	/// million objects alive through blocking full collections.
	/// </summary>
	[TestMethod, DoNotParallelize]
	[TestCategory( "Slow" )]
	public void FullCollectionRan_OnlyOnceOneFinished()
	{
		// An old generation big enough that a background collection takes a while
		var keep = new List<object[]>();
		for ( int i = 0; i < 300; i++ )
		{
			var block = new object[10_000];
			for ( int j = 0; j < block.Length; j++ ) block[j] = new byte[48];
			keep.Add( block );
		}

		for ( int round = 0; round < 3; round++ )
		{
			var garbage = OldGarbage();
			var before = ManagedHeap.RequestFullCollection();
			var waited = System.Diagnostics.Stopwatch.StartNew();
			while ( !ManagedHeap.FullCollectionRan( before ) && waited.Elapsed < TimeSpan.FromSeconds( 10 ) )
			{
				// Satori drops a request made while another collection runs
				if ( ManagedHeap.IsSatori && waited.ElapsedMilliseconds % 100 == 0 ) GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: false );
				System.Threading.Thread.Yield();
			}

			Assert.IsTrue( ManagedHeap.FullCollectionRan( before ), $"round {round}: no full collection finished in 10 s" );
			Assert.IsFalse( garbage.IsAlive, $"round {round}: a full collection counted as run before it collected what was unreachable when it was asked for" );
		}

		GC.KeepAlive( keep );
	}

	/// <summary>A weak reference to an object in the old generation that nothing else refers to.</summary>
	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static WeakReference OldGarbage()
	{
		var target = new object();
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: true );
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: true );
		var weak = new WeakReference( target );
		GC.KeepAlive( target );
		return weak;
	}

	/// <summary>
	/// The live items of a <see cref="WeakHashSet{T}"/> stay cached while a thread allocates, until a collection that may have
	/// cleared a weak reference. On Satori that thread collects its own young objects many times meanwhile, without one, when the
	/// host makes such collections: in a test host that earlier tests left with a big heap it may make none, so the count is
	/// printed, not asserted. Not run beside the other tests: a collection one of them forces
	/// (<see cref="CountsCollectionsThatStopEveryThread"/>'s) rebuilds the cache too.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public void WeakSetCacheOutlivesAllocationBetweenCollections()
	{
		var set = new WeakHashSet<object>();
		var items = new List<object>();
		for ( int i = 0; i < 16; i++ ) { var item = new object(); items.Add( item ); set.Add( item ); }

		// A round in which a collection that stops every thread lands proves nothing about the cache, so rounds go on until
		// one has none (each takes a few milliseconds)
		for ( int round = 0; round < 20; round++ )
		{
			// Counted before the first GetLiveItems reads the count, so a collection between that read and this one isn't missed
			var collections = ManagedHeap.CollectionCount( 0 );
			var local = ManagedHeap.LocalCollectionCount;
			var first = set.GetLiveItems();

			// Short-lived garbage on this thread: thread-local collections on Satori, maybe a gen0 GC on the stock collector
			var keep = new object[64];
			for ( int i = 0; i < 300_000; i++ ) keep[i & 63] = new byte[32];
			GC.KeepAlive( keep );

			var second = set.GetLiveItems();
			CollectionAssert.AreEquivalent( items, second );
			if ( ManagedHeap.CollectionCount( 0 ) != collections )
				continue;

			Console.WriteLine( $"round {round}: thread-local collections: {ManagedHeap.LocalCollectionCount - local}" );
			Assert.AreSame( first, second, "rebuilt without a collection that could clear a weak reference" );
			GC.KeepAlive( items );
			return;
		}

		Assert.Fail( "Every round had a collection that stops every thread" );
	}
}
