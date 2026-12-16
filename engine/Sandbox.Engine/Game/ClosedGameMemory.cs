namespace Sandbox;

/// <summary>
/// Gives back the memory a game left free once it has closed to the menu. A map's load raises the managed heap to a few
/// GB live (Construct's models, materials and scene); once the game has gone that's free, but the collector keeps it:
/// free space between what's still live, and regions it hands back only so fast after each collection. Background
/// collections first free the game's objects and unloading assemblies. Once what's live settles, one blocking compaction
/// in a quiet menu gives the remaining unused memory back to the OS.
/// </summary>
internal static class ClosedGameMemory
{
	/// <summary>
	/// Seconds from the close to the first background collection: the engine keeps resources the close touched for up to 10
	/// seconds (<see cref="NativeResourceCache"/>).
	/// </summary>
	internal const float Seconds = 10;

	/// <summary>
	/// Seconds between background collections until what's live stops shrinking: the game's objects with finalizers, and
	/// its unloading assemblies, take a few collections to go, and compacting with them still in it takes twice as long.
	/// </summary>
	internal const float StepSeconds = 2;

	/// <summary>Background collections at most.</summary>
	internal const int Steps = 30;

	/// <summary>Bytes; a quarter of this less live than the last collection counts as still shrinking.</summary>
	internal const long Threshold = 256L << 20;

	/// <summary>Seconds without menu input before a blocking collection.</summary>
	internal const double MenuIdleSeconds = 2;

	static int closeVersion;

	/// <summary>Cancel a pending cleanup as soon as a new load starts, even if that load later fails.</summary>
	internal static void GameLoading() => closeVersion++;

	/// <summary>Not on a dedicated server, in a terminal, a test, a benchmark or the editor.</summary>
	static bool Enabled => !Application.IsDedicatedServer && !Application.IsHeadless && !Application.IsUnitTest && !Application.IsBenchmark && !Application.IsEditor;

	/// <summary>Mounts register their types over several frames after the splash. Reclaim their startup
	/// allocations once, when the menu is quiet. A game load supersedes this cleanup.</summary>
	internal static async Task MenuReady()
	{
		if ( !Enabled || Application.IsStandalone || LoadingScreen.IsVisible || Game.InGame ) return;

		var version = closeVersion;
		await Mounting.Directory.WhenSourcesReady;
		if ( version != closeVersion || Application.IsShuttingDown ) return;

		// Release the streaming pool's idle slabs before collecting. Let finalizers
		// and weak reflection caches settle before measuring the space left unused.
		Borealis.Content.ContentBuffers.Clear();
		NativeHeap.TrimLater( trimWindows: true );
		ManagedHeap.RequestFullCollection();

		await Task.Delay( TimeSpan.FromSeconds( StepSeconds ) );
		await CompactWhenIdle( version, "loading the menu", Threshold / 2 );
	}

	static bool StillInMenu( int version ) => version == closeVersion && !Application.IsShuttingDown
		&& Game.IsMainMenuVisible && !LoadingScreen.IsVisible;

	// Once the heap settles, wait only for input to stop. Don't keep trimming GPU pools
	// or requesting more collections while the player uses the menu.
	static async Task CompactWhenIdle( int version, string cause, long threshold )
	{
		for ( int step = 0; step < Steps && StillInMenu( version ); step++ )
		{
			if ( Engine.SdlEvents.SecondsSinceInput >= MenuIdleSeconds )
			{
				Return( cause, threshold );
				return;
			}

			await Task.Delay( TimeSpan.FromSeconds( StepSeconds ) );
		}
	}

	/// <summary>A game has closed to the menu: give its memory back in a few seconds if the menu's still up then.</summary>
	internal static void GameClosed()
	{
		closeVersion++;
		BorealisVulkanRenderBackend.Breadcrumb( "game closed to the menu, version:", closeVersion );
		BorealisVulkanWindow.RemakeAfterClose();
		if ( !Enabled ) return;
		Graphics.MarkGameShaders();
		_ = ReturnLater( closeVersion );
	}

	static async Task ReturnLater( int close )
	{
		await Task.Delay( TimeSpan.FromSeconds( Seconds ) );
		var lastLive = long.MaxValue;
		long fullBefore = -1;
		bool releasedThumbnails = false;
		for ( int step = 0; step < Steps; step++ )
		{
			if ( !StillInMenu( close ) ) return;

			// Drop unused texture file and decoded mip buffers before the first collection.
			// Waiting for the streaming pool's idle timeout can miss every collection after a close.
			if ( step == 0 )
			{
				Borealis.Content.ContentBuffers.Clear();
				Graphics.ReleaseGameShaders();
			}

			// A single spawn icon opens the entire baked ZIP directory. Let a worker
			// finish its read rather than stalling a frame waiting for the archive.
			if ( !releasedThumbnails ) releasedThumbnails = BakeCache.TryCloseIdle();

			// Models, their textures and upload pages become unused over several frames after a close.
			Graphics.BorealisVulkanDevice?.TrimAfterGameClose();

			// On Satori what's live is judged only after the last step's collection ran: a request made while another collection is
			// under way comes to nothing there, and then it's made again
			if ( !ManagedHeap.IsSatori || fullBefore < 0 || ManagedHeap.FullCollectionRan( fullBefore ) )
			{
				var live = Live( GC.GetGCMemoryInfo( GCKind.Background ) );
				if ( StoppedShrinking( lastLive, live ) )
				{
					await CompactWhenIdle( close, "closing a game", Threshold );
					return;
				}
				lastLive = live;
				BorealisVulkanRenderBackend.Breadcrumb( "background collection after a close, live MiB:", live >> 20 );
			}

			fullBefore = ManagedHeap.RequestFullCollection();
			NativeHeap.TrimLater( trimWindows: true );
			await Task.Delay( TimeSpan.FromSeconds( StepSeconds ) );
		}
	}

	/// <summary>
	/// Whether what's live (<paramref name="live"/>) is no longer a quarter of <see cref="Threshold"/> under what it was at the
	/// last step (<paramref name="lastLive"/>, <see cref="long.MaxValue"/> before the first).
	/// </summary>
	internal static bool StoppedShrinking( long lastLive, long live ) => lastLive != long.MaxValue && live > lastLive - Threshold / 4;

	/// <summary>
	/// Bytes live after the last collection. The stock collector's heap size includes the free space between objects; Satori's
	/// is what's live and reads no fragmentation. <see cref="GCKind.Background"/> is the stock collector's last background
	/// collection, the kind <see cref="ReturnLater"/> starts; Satori's heap size doesn't depend on the kind.
	/// </summary>
	internal static long Live( GCMemoryInfo info ) => info.HeapSizeBytes - info.FragmentedBytes;

	/// <summary>
	/// Committed bytes not live, as of the last collection: free regions and the free space between objects. On Satori that
	/// includes the free memory its trimmer keeps for the collections to come.
	/// </summary>
	internal static long Unused( GCMemoryInfo info ) => info.TotalCommittedBytes - Live( info );

	/// <summary>
	/// Collect aggressively if the heap keeps at least <paramref name="threshold"/> bytes committed that aren't live, so the
	/// collector compacts and decommits them; the bytes it gave back (0 when it didn't run).
	/// <paramref name="cause"/> names what left the space, in the log line.
	/// </summary>
	internal static long Return( string cause, long threshold = Threshold )
	{
		var before = GC.GetGCMemoryInfo();
		if ( Unused( before ) < threshold ) return 0;

		var paused = GC.GetTotalPauseDuration();
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true );
		lastCompaction = Environment.TickCount64;
		var after = GC.GetGCMemoryInfo();
		var given = before.TotalCommittedBytes - after.TotalCommittedBytes;
		Log.Info( $"Gave back {given >> 20} MiB of the managed heap after {cause} ({after.TotalCommittedBytes >> 20} MiB committed, {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:F0} ms)" );
		return given;
	}

	/// <summary>When <see cref="Return"/> last compacted (<see cref="Environment.TickCount64"/>), 0 before the first.</summary>
	static long lastCompaction;

	/// <summary>Seconds since <see cref="Return"/> last compacted; infinite before the first.</summary>
	internal static double SecondsSinceCompaction => lastCompaction == 0 ? double.PositiveInfinity : (Environment.TickCount64 - lastCompaction) / 1000.0;

	/// <summary>Seconds without input to an unfocused or minimized editor before it compacts the heap (<see cref="IdleCompacts"/>).</summary>
	internal static double IdleSeconds { get; set; } = 5 * 60;

	/// <summary>Seconds after any compaction (a load's, or the last idle one) before an idle one may run.</summary>
	internal static double IdleGapSeconds { get; set; } = 30 * 60;

	/// <summary>
	/// Whether the editor compacts the heap now, while nobody uses it: a working session leaves free space between what's live
	/// (about 600 MB) that only an aggressive blocking compaction gives back, a pause of a second or more (1.5 s measured), so
	/// it runs only once nobody has given the editor input for <see cref="IdleSeconds"/> while it's unfocused or minimized
	/// (<paramref name="idleSeconds"/>), nothing plays or compiles (<paramref name="busy"/>), no compaction ran in the last
	/// <see cref="IdleGapSeconds"/> (a load's included), and none ran yet in this idle stretch (<paramref name="ranThisStretch"/>).
	/// </summary>
	internal static bool IdleCompacts( double idleSeconds, bool busy, double sinceCompaction, bool ranThisStretch ) =>
		idleSeconds >= IdleSeconds && !busy && sinceCompaction >= IdleGapSeconds && !ranThisStretch;

	/// <summary>Counts scene loads, so a compaction queued for one is dropped when another starts.</summary>
	static int loads;

	/// <summary>
	/// A scene has loaded: once the renderer has its models and textures, give back the free space the load left between
	/// what stays live (2.4 GB after a big editor scene) with one aggressive collection, a pause right after the load.
	/// With <paramref name="contentLoaded"/> the caller has waited for the renderer's content already (a scene's load), so it
	/// doesn't wait again: waited twice, the load's last frames took 4 more behind the loading screen (0.4-0.5 s on Construct).
	/// In a game it doesn't compact (<see cref="CompactsAfterLoad"/>): a background collection follows the first frames.
	/// </summary>
	internal static async Task CompactAfterLoad( Scene scene, bool contentLoaded = false )
	{
		if ( Application.IsDedicatedServer || Application.IsHeadless || Application.IsUnitTest || Application.IsBenchmark ) return;

		var load = ++loads;
		if ( !contentLoaded ) await BorealisVulkanRenderBackend.WaitForContent( scene );
		if ( load != loads || !scene.IsValid ) return;

		if ( CompactsAfterLoad( Application.IsEditor ) )
		{
			Borealis.Content.ContentBuffers.TrimAfterLoad();
			Return( "a scene's load" );
		}
		NativeHeap.TrimLater();
		_ = SettleAfterLoad( load, new WeakReference<Scene>( scene ) );
	}

	/// <summary>
	/// Whether a load's end compacts the heap (<see cref="Return"/>): in the editor only. In a game the compaction stopped every
	/// thread behind the loading screen, a second of the load (Construct: 780-980 MiB given back in 0.98-1.05 s on an RX 5700 XT
	/// machine), and a load isn't made longer to give memory back. A background collection frees the same objects without
	/// stopping the threads, though the space between what stays live isn't compacted.
	/// </summary>
	internal static bool CompactsAfterLoad( bool editor ) => editor;

	/// <summary>Seconds after a load's compaction before the second one: what the first frames and the editor's own work after the load leave.</summary>
	internal const float SettleSeconds = 60;

	/// <summary>
	/// The minute after a load leaves another GB or two the collector doesn't take back on its own (2 GB on a big editor
	/// scene): a background collection makes it measurable, then, in the editor, <see cref="Return"/> compacts if it's worth
	/// it. Not in a game: the compaction stops every thread while it moves what's live (1.3 s on Construct), a frozen frame a
	/// minute into play; the background collection alone doesn't stop them.
	/// </summary>
	internal static async Task SettleAfterLoad( int load, WeakReference<Scene> scene )
	{
		bool IsCurrentLoad() => load == loads && scene.TryGetTarget( out var target ) && target.IsValid;

		// The first visible frames stream the high mips. Let them reuse the loader's slabs
		// before trimming, without delaying the loading screen or keeping the scene alive.
		var delay = SettleSeconds;
		if ( !CompactsAfterLoad( Application.IsEditor ) )
		{
			await Task.Delay( TimeSpan.FromSeconds( StepSeconds ) );
			if ( !IsCurrentLoad() ) return;
			Borealis.Content.ContentBuffers.TrimAfterLoad();
			_ = ManagedHeap.CollectFullAsync();
			delay -= StepSeconds;
		}

		await Task.Delay( TimeSpan.FromSeconds( delay ) );
		if ( !IsCurrentLoad() ) return;

		var collected = ManagedHeap.CollectFullAsync();
		NativeHeap.TrimLater();
		if ( !SettleCompacts ) return;

		// Satori's committed bytes are current, but what's live is the last finished collection's: judged while the full
		// collection still runs, what was allocated since it counts as unused, and a compaction would stop every thread to give
		// back little. So it's judged once that collection has finished
		await Task.Delay( TimeSpan.FromSeconds( StepSeconds ) );
		if ( !await collected ) return;
		if ( !IsCurrentLoad() || Game.IsPlaying ) return;

		Return( "the minute after a scene's load" );
	}

	/// <summary>Whether the minute after a load ends with a compaction: in the editor only, where no game is playing.</summary>
	internal static bool SettleCompacts => Application.IsEditor;
}
