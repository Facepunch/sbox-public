using System.Runtime;

namespace Sandbox;

/// <summary>
/// Which collector the managed heap runs on, and what its counts mean. A runtime has one collector, chosen when the runtime is
/// built: the stock .NET collector, or Satori. They count and report differently:
/// <list type="bullet">
/// <item>Satori collects generation 0 per thread: a thread that allocates collects its own young objects without stopping the
/// others. <see cref="GC.CollectionCount"/>(0) counts these too. Every collection that stops every thread is a gen1 or a gen2.</item>
/// <item><see cref="GC.GetTotalPauseDuration"/> is the time every thread was stopped. On Satori that's its gen1 and gen2 pauses,
/// concurrent marking's included; a thread-local collection's time is on the thread that ran it, not in it.</item>
/// <item><see cref="GC.GetGCMemoryInfo()"/> on Satori: HeapSizeBytes is what was live after the last collection; fragmentation,
/// promoted bytes and pinned objects aren't tracked and read 0; generations 0-2 report what they held after the last
/// collection, large and pinned objects included in their generation.</item>
/// </list>
/// Engine code asks here rather than probing the runtime itself.
/// </summary>
internal static class ManagedHeap
{
	/// <summary>
	/// Whether the runtime collects with Satori. Satori adds SatoriGC to the collector's settings
	/// (<see cref="GC.GetConfigurationVariables"/>); the stock collector doesn't have it.
	/// </summary>
	internal static bool IsSatori => isSatori;

	static readonly bool isSatori = ReadsAsSatori();

	static bool ReadsAsSatori() => GC.GetConfigurationVariables().TryGetValue( "SatoriGC", out var satori ) && satori is true;

	/// <summary>
	/// The collector, for logs: Satori, or the stock collector as workstation or server, concurrent or not. Satori reports
	/// itself as a server collector (<see cref="GCSettings.IsServerGC"/>), so it's asked first.
	/// </summary>
	internal static string Collector
	{
		get
		{
			if ( IsSatori ) return "Satori";
			var concurrent = GC.GetConfigurationVariables().TryGetValue( "ConcurrentGC", out var value ) && value is true;
			return $"{(GCSettings.IsServerGC ? "server" : "workstation")}{(concurrent ? ", concurrent" : "")}";
		}
	}

	/// <summary>
	/// Collections of <paramref name="generation"/> or an older one that stopped every thread, as <see cref="GC.CollectionCount"/>
	/// counts them on the stock collector. On Satori generation 0 counts the same as generation 1: its collections that stop
	/// every thread are all gen1 or gen2, and its thread-local ones are <see cref="LocalCollectionCount"/>. On both, a collection
	/// that may clear a weak reference changes the generation 0 count: an object Satori stores in a handle (a weak reference, a
	/// <see cref="System.Runtime.CompilerServices.ConditionalWeakTable{TKey, TValue}"/> entry) escapes its thread, and a
	/// thread-local collection collects only what hasn't escaped.
	/// </summary>
	internal static int CollectionCount( int generation ) => IsSatori && generation == 0 ? GC.CollectionCount( 1 ) : GC.CollectionCount( generation );

	/// <summary>
	/// Satori's thread-local collections so far: each collected one thread's young objects, on that thread, without stopping the
	/// others or touching what other threads or handles can reach. 0 on the stock collector.
	/// </summary>
	internal static int LocalCollectionCount => IsSatori ? Math.Max( 0, GC.CollectionCount( 0 ) - GC.CollectionCount( 1 ) ) : 0;

	/// <summary>
	/// A mark that changes when a full collection finishes. Satori counts a gen2 when it ends (<see cref="GC.CollectionCount"/>);
	/// the stock collector counts one when it starts, so there it's the index of the last background or blocking full
	/// collection, which <see cref="GC.GetGCMemoryInfo(GCKind)"/> records as that collection ends.
	/// </summary>
	internal static long FullCollectionMark => IsSatori
		? GC.CollectionCount( GC.MaxGeneration )
		: Math.Max( GC.GetGCMemoryInfo( GCKind.Background ).Index, GC.GetGCMemoryInfo( GCKind.FullBlocking ).Index );

	/// <summary>Whether a full collection finished since <see cref="FullCollectionMark"/> was <paramref name="before"/>.</summary>
	internal static bool FullCollectionRan( long before ) => FullCollectionMark != before;

	/// <summary>
	/// Asks for a full collection in the background, <c>GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: false )</c>,
	/// without waiting, and returns <see cref="FullCollectionMark"/> from before asking (<see cref="FullCollectionRan"/>). Either
	/// collector can let the request come to nothing: the stock one while a background collection runs, Satori while any
	/// collection does.
	/// </summary>
	internal static long RequestFullCollection()
	{
		var before = FullCollectionMark;
		GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: false );
		return before;
	}

	/// <summary>Milliseconds between <see cref="CollectFullAsync"/>'s looks and requests on Satori.</summary>
	const int RetryMilliseconds = 250;

	/// <summary>
	/// Milliseconds <see cref="CollectFullAsync"/> waits on Satori after a full collection finished, for the heap's size to be what
	/// it left: Satori publishes it once its sweeping is done, 10-15 ms after a gen2 of 1.7 GB ends.
	/// </summary>
	const int SettleMilliseconds = 250;

	/// <summary>
	/// A full collection in the background. On the stock collector it's <see cref="RequestFullCollection"/> once, and this is true
	/// at once: callers go on as they always have. On Satori, which drops a request made while any collection is under way, it's
	/// asked for again every <see cref="RetryMilliseconds"/> until one has finished, and the heap's size given
	/// <see cref="SettleMilliseconds"/> to show what it left; false when none finished within <paramref name="timeout"/> (30
	/// seconds when null: a background collection of a heap of a few GB takes seconds).
	/// </summary>
	internal static async Task<bool> CollectFullAsync( TimeSpan? timeout = null )
	{
		var before = RequestFullCollection();
		if ( !IsSatori ) return true;

		var limit = timeout ?? TimeSpan.FromSeconds( 30 );
		var waited = System.Diagnostics.Stopwatch.StartNew();

		while ( !FullCollectionRan( before ) )
		{
			if ( waited.Elapsed >= limit ) return false;
			await Task.Delay( RetryMilliseconds );
			if ( !FullCollectionRan( before ) ) GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, blocking: false );
		}

		await Task.Delay( SettleMilliseconds );
		return true;
	}

	/// <summary>
	/// Whether <see cref="GCMemoryInfo"/> measures fragmentation, promoted bytes and pinned objects, and reports large and pinned
	/// objects apart from their generations. Satori doesn't: those read 0.
	/// </summary>
	internal static bool ReportsHeapDetail => !IsSatori;

	/// <summary>
	/// Satori's settings, as <see cref="GC.GetConfigurationVariables"/> names them, with the value each has when nothing sets it.
	/// The runtime config sets them as System.GC.Satori.&lt;name&gt; (engine/Launcher/Shared/LaunchShared.projitems), the
	/// environment as DOTNET_gc&lt;name&gt;; the names here are the collector's own.
	/// </summary>
	static readonly (string Name, object Unset)[] SatoriSettingDefaults =
	[
		("Gen1Target", -1L), ("Gen2Target", -1L), ("GCRate", -1L), ("ParallelGC", -1L), ("ReusableTarget", -1L),
		("TrimPeakHold", -1L), ("TrackBackoff", -1L), ("DecommitCards", -1L), ("GCSpin", -1L), ("BlockingSpin", 1000L),
		("IncrRelocBudget", -1L), ("IncrRelocRefs", -1L), ("IncrRelocBacklog", -1L),
		("Gen0GC", true), ("Gen1GC", true), ("PacingGC", true), ("TrimmigGC", true), ("RelocatingInGen1", true),
		("RelocatingInGen2", true), ("IncrReloc", true), ("UseTHP", true),
	];

	/// <summary>
	/// The Satori settings something set, as the collector read them ("Gen1Target 200, Gen2Target 150"), or "" when none is set
	/// or the collector isn't Satori.
	/// </summary>
	internal static string SatoriSettings()
	{
		if ( !IsSatori ) return "";
		var settings = GC.GetConfigurationVariables();
		return string.Join( ", ", SatoriSettingDefaults
			.Where( x => settings.TryGetValue( x.Name, out var value ) && !Equals( value, x.Unset ) )
			.Select( x => $"{x.Name} {settings[x.Name]}" ) );
	}
}
