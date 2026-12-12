using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EngineTests;

/// <summary>
/// What a load's end does with the managed heap (<see cref="Sandbox.ClosedGameMemory.CompactAfterLoad"/>).
/// </summary>
[TestClass]
public class ClosedGameMemoryTests
{
	[TestMethod]
	public void DestroyedSceneCanBeCollectedWhileCleanupIsPending()
	{
		var (scene, cleanup) = ScheduleCleanupAndDestroyScene();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		Assert.IsFalse( cleanup.IsCompleted );
		Assert.IsFalse( scene.TryGetTarget( out _ ), "The pending post-load cleanup still owns the destroyed scene." );
	}

	[MethodImpl( MethodImplOptions.NoInlining )]
	static (WeakReference<Scene> Scene, Task Cleanup) ScheduleCleanupAndDestroyScene()
	{
		var scene = new Scene();
		var reference = new WeakReference<Scene>( scene );
		var cleanup = Sandbox.ClosedGameMemory.SettleAfterLoad( 0, reference );
		scene.Destroy();
		return (reference, cleanup);
	}

	/// <summary>
	/// A game's load doesn't end with a compaction behind its loading screen: that stopped every thread for a second of
	/// Construct's load to give memory back. The editor's still compacts.
	/// </summary>
	[TestMethod]
	public void OnlyTheEditorCompactsAfterALoad()
	{
		Assert.IsFalse( Sandbox.ClosedGameMemory.CompactsAfterLoad( editor: false ), "a game's load doesn't compact" );
		Assert.IsTrue( Sandbox.ClosedGameMemory.CompactsAfterLoad( editor: true ), "the editor's does" );
	}

	/// <summary>
	/// The editor compacts while nobody uses it only once it's been idle long enough, nothing plays or compiles, no
	/// compaction ran lately, and none ran yet in this idle stretch.
	/// </summary>
	[TestMethod]
	public void TheEditorCompactsOnlyWhenIdleAndNotRightAfterAnother()
	{
		var idle = Sandbox.ClosedGameMemory.IdleSeconds;
		var gap = Sandbox.ClosedGameMemory.IdleGapSeconds;
		Assert.IsTrue( Sandbox.ClosedGameMemory.IdleCompacts( idle, busy: false, double.PositiveInfinity, ranThisStretch: false ), "idle long enough, never compacted" );
		Assert.IsFalse( Sandbox.ClosedGameMemory.IdleCompacts( idle - 1, busy: false, double.PositiveInfinity, ranThisStretch: false ), "not idle long enough" );
		Assert.IsFalse( Sandbox.ClosedGameMemory.IdleCompacts( idle, busy: true, double.PositiveInfinity, ranThisStretch: false ), "playing or compiling" );
		Assert.IsFalse( Sandbox.ClosedGameMemory.IdleCompacts( idle, busy: false, gap - 1, ranThisStretch: false ), "right after another compaction" );
		Assert.IsFalse( Sandbox.ClosedGameMemory.IdleCompacts( idle, busy: false, gap, ranThisStretch: true ), "once per idle stretch" );
	}

	/// <summary>
	/// After a close, the steps stop once what's live no longer shrinks by a quarter of the threshold.
	/// </summary>
	[TestMethod]
	public void ClosedGameStepsStopWhenLiveStopsShrinking()
	{
		var quarter = Sandbox.ClosedGameMemory.Threshold / 4;
		Assert.IsFalse( Sandbox.ClosedGameMemory.StoppedShrinking( long.MaxValue, 1L << 30 ), "the first step has nothing to compare" );
		Assert.IsFalse( Sandbox.ClosedGameMemory.StoppedShrinking( 2L << 30, (2L << 30) - quarter - 1 ), "still shrinking" );
		Assert.IsTrue( Sandbox.ClosedGameMemory.StoppedShrinking( 2L << 30, (2L << 30) - quarter + 1 ), "shrank too little" );
		Assert.IsTrue( Sandbox.ClosedGameMemory.StoppedShrinking( 2L << 30, 3L << 30 ), "grew" );
	}

	/// <summary>
	/// What the heap reads as live drops once a full collection has freed a game's worth of objects, with no other collection
	/// after it: the closed game's steps compare these readings. Satori used to report the occupancy from before that
	/// collection until another one ran.
	/// </summary>
	[TestMethod]
	public void LiveHeapReadsWhatAFullCollectionLeft()
	{
		var before = AllocateAndDrop( 256 );
		var fullBefore = LastFullCollection();

		// As a closed game's steps do: a request while another collection runs can come to nothing, so ask again until a full
		// collection after it has finished (the stock collector may run it in the background or blocking)
		var timer = System.Diagnostics.Stopwatch.StartNew();
		while ( LastFullCollection() == fullBefore && timer.ElapsedMilliseconds < 20_000 )
		{
			GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: false );
			Thread.Sleep( 100 );
		}
		Assert.AreNotEqual( fullBefore, LastFullCollection(), "no full collection finished" );
		// Sweeping may go on after the collection
		Thread.Sleep( 500 );

		var after = Sandbox.ClosedGameMemory.Live( GC.GetGCMemoryInfo() );
		Assert.IsTrue( after < before - (128L << 20), $"live {before >> 20} MiB with the objects, {after >> 20} MiB after a full collection freed them" );
	}

	/// <summary>
	/// The index of the last full collection that finished: the stock collector's last background or blocking one, Satori's
	/// last gen2 (its background kind is the last collection of any kind).
	/// </summary>
	static long LastFullCollection() => Sandbox.ManagedHeap.IsSatori
		? GC.GetGCMemoryInfo( GCKind.FullBlocking ).Index
		: Math.Max( GC.GetGCMemoryInfo( GCKind.FullBlocking ).Index, GC.GetGCMemoryInfo( GCKind.Background ).Index );

	/// <summary>Allocates <paramref name="mib"/> MiB of small objects, lets a full blocking collection count them, and drops them.</summary>
	[MethodImpl( MethodImplOptions.NoInlining )]
	static long AllocateAndDrop( int mib )
	{
		var objects = new List<byte[]>();
		for ( long bytes = 0; bytes < (long)mib << 20; bytes += 1024 ) objects.Add( new byte[1000] );
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: true );
		Thread.Sleep( 500 );
		var live = Sandbox.ClosedGameMemory.Live( GC.GetGCMemoryInfo() );
		GC.KeepAlive( objects );
		return live;
	}
}
