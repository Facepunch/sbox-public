using System;
using System.Runtime.CompilerServices;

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
}
