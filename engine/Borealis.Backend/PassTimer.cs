using Borealis.Gpu;
using Borealis.Vulkan;
using System.Threading;

namespace Borealis.Backend;

/// <summary>Records timestamps for command lists, passes and caller-defined scopes. Read results with <see cref="TryRead"/> after GPU completion and before the frame slot is reused.</summary>
/// <remarks>
/// A timestamp written while rendering can land where the rendering ends (it does on Nvidia). With <see cref="SplitRendering"/>,
/// passes close rendering at both ends (BackendContext.BeginGpuScope), so theirs stand; the caller's own scopes don't, and take no time
/// they can't bound: one beginning inside rendering starts where it ends, one ending inside rendering it didn't begin in
/// ends where it began. What they can't bound stays in their pass.
/// </remarks>
internal sealed class PassTimer : IDisposable
{
	/// <summary>Frames kept at once.</summary>
	public const int Slots = 4;
	const int PerSlot = 1024;

	/// <summary>Timestamp and statistics query indices with recording counters at the start and across the scope. A query of -1 disables statistics.</summary>
	public record struct Scope( string Name, ScopeKind Kind, int Begin, int End, int Query, Recorded Before, Recorded Recorded )
	{
		/// <summary>Whether it's a GPU counter sample too (<see cref="Device.Counters"/>).</summary>
		public bool Sampled { get; init; }

		/// <summary>Whether it began inside another scope of its list that isn't the list's own (light binning inside setup).</summary>
		public bool Nested { get; init; }

		/// <summary>Whether its list runs on the compute queue.</summary>
		public bool Compute { get; init; }

		/// <summary>Whether it began while its list was rendering.</summary>
		public bool InRendering { get; init; }

		/// <summary>Whether it's the caller's own and ended inside rendering it didn't begin in, so its end is taken as its start.</summary>
		public bool EndUnknown { get; init; }
	}

	/// <summary>Draw calls, pipeline binds, descriptor set binds, rendering scopes and barrier calls recorded.</summary>
	public readonly record struct Recorded( int Draws, int Pipelines, int Sets, int Scopes, int Barriers )
	{
		public static Recorded Of( CommandList list )
		{
			var c = list.Counts;
			return new( c.Draws, c.Pipelines, c.Sets, c.Scopes, c.Barriers );
		}

		public Recorded Since( Recorded before ) => new( Draws - before.Draws, Pipelines - before.Pipelines, Sets - before.Sets, Scopes - before.Scopes, Barriers - before.Barriers );
	}

	/// <summary>What a scope times.</summary>
	public enum ScopeKind { Pass, List, Own }

	/// <summary>A scope's result: its name and kind, when it started and ended (ms from the frame's first timestamp), what the GPU counted and what was recorded.</summary>
	public readonly record struct Timing( string Name, ScopeKind Kind, double Start, double End, PipelineCounts Counts, Recorded Recorded )
	{
		public double Ms => End - Start;

		/// <summary>Whether it ran inside another of its list's scopes (<see cref="Scope.Nested"/>), whose time holds its own.</summary>
		public bool Nested { get; init; }

		/// <summary>Whether its list ran on the compute queue.</summary>
		public bool Compute { get; init; }
	}

	// Track nesting per list because async compute can overlap graphics timestamps.
	readonly Dictionary<CommandList, int> openScopes = new();

	/// <summary>A scope in the GPU's absolute timestamp domain, for joining an external trace.</summary>
	public readonly record struct TickTiming( string Name, ScopeKind Kind, ulong Start, ulong End, int Draws )
	{
		/// <summary>Whether its list ran on the compute queue.</summary>
		public bool Compute { get; init; }
	}

	readonly Device gpu;
	readonly GpuCounters counters;
	readonly TimestampQueries timestamps;
	readonly PipelineStatistics statistics;
	readonly List<Scope>[] scopes = new List<Scope>[Slots];
	readonly int[] usedTimestamps = new int[Slots];
	readonly int[] usedQueries = new int[Slots];
	readonly long[] frames = new long[Slots];
	readonly ulong[] deviceFrames = new ulong[Slots];
	readonly long[] began = new long[Slots];
	int slot = -1;
	int resetPending;

	public PassTimer( Device gpu, bool statistics = false )
	{
		this.gpu = gpu;
		counters = gpu.Counters;
		timestamps = gpu.CreateTimestamps( Slots * PerSlot );
		if ( statistics && gpu.Capabilities.PipelineStatistics ) this.statistics = gpu.CreatePipelineStatistics( Slots * PerSlot / 2 );
		for ( int i = 0; i < Slots; i++ )
		{
			scopes[i] = new();
			frames[i] = -1;
		}
	}

	/// <summary>Whether scopes count pipeline statistics too.</summary>
	public bool Statistics => statistics is not null;

	/// <summary>Reuse the frame's query slot after GPU completion. Devices without host query reset use the first recording list to reset it.</summary>
	public void BeginFrame( long frame )
	{
		counters?.BeginFrame();
		slot = (int)(frame % Slots);
		WaitForSlot( slot );
		lock ( scopes[slot] ) scopes[slot].Clear();
		usedTimestamps[slot] = 0;
		usedQueries[slot] = 0;
		frames[slot] = frame;
		deviceFrames[slot] = gpu.FrameNumber;
		began[slot] = System.Diagnostics.Stopwatch.GetTimestamp();
		if ( gpu.Capabilities.HostQueryReset )
		{
			timestamps.ResetOnHost( slot * PerSlot, PerSlot );
			statistics?.ResetOnHost( slot * PerSlot / 2, PerSlot / 2 );
			return;
		}

		Volatile.Write( ref resetPending, 1 );
	}

	/// <summary>Skip timestamps for this frame. Resolving timestamps can interrupt GPU work on some drivers.</summary>
	public void SkipFrame() => slot = -1;

	/// <summary>Time whole lists only, for GPU busy time without per-pass timestamp overhead.</summary>
	public bool ListsOnly { get; set; }

	/// <summary>
	/// Whether timed passes close rendering at both ends, so each holds only its own work, at the cost of rendering split
	/// at every pass. Off, a pass sharing rendering with the next can take its draws.
	/// </summary>
	public bool SplitRendering { get; set; }

	/// <summary>Number of waits for the GPU before reusing a query slot.</summary>
	public int SlotWaits { get; private set; }

	/// <summary>Caller frames can advance without a GPU submission. Use device frames to decide whether the slot's queries still need a wait.</summary>
	void WaitForSlot( int s )
	{
		if ( frames[s] < 0 || deviceFrames[s] + 1 + (ulong)gpu.FramesInFlight <= gpu.FrameNumber ) return;

		SlotWaits++;
		gpu.Wait( gpu.LastSubmitted( QueueType.Graphics ) );
		gpu.Wait( gpu.LastSubmitted( QueueType.Compute ) );
	}

	/// <summary>Reset the queries once outside rendering on devices without host query reset.</summary>
	internal void ResetIn( CommandList list )
	{
		if ( slot < 0 || Interlocked.Exchange( ref resetPending, 0 ) == 0 ) return;
		list.ResetTimestamps( timestamps, slot * PerSlot, PerSlot );
		if ( statistics is not null ) list.ResetQueries( statistics, slot * PerSlot / 2, PerSlot / 2 );
	}

	/// <summary>
	/// Start a scope in <paramref name="list"/>; -1 when the frame's run out. With <paramref name="count"/>, statistics
	/// too, which need the list outside rendering or in the scope it ends in, and no other counting scope open in it.
	/// The scope belongs to the frame it began in, even if the next frame begins before it ends.
	/// </summary>
	public int Begin( CommandList list, string name, ScopeKind kind, bool count = true )
	{
		if ( slot < 0 || ListsOnly && kind != ScopeKind.List ) return -1;
		ref var used = ref usedTimestamps[slot];
		int begin;
		do
		{
			begin = Volatile.Read( ref used );
			if ( begin >= PerSlot - 1 ) return -1;
		}
		while ( Interlocked.CompareExchange( ref used, begin + 1, begin ) != begin );

		var query = -1;
		// A compute-only queue cannot begin a query for graphics stages.
		if ( statistics is not null && count && kind != ScopeKind.List && list.Queue == QueueType.Graphics )
		{
			query = Interlocked.Increment( ref usedQueries[slot] ) - 1;
			if ( query >= PerSlot / 2 ) query = -1;
		}

		list.WriteTimestamp( timestamps, slot * PerSlot + begin, PipelineStage.AllCommands );
		if ( query >= 0 ) list.BeginQuery( statistics, slot * PerSlot / 2 + query );

		// GPU counters sample passes and the caller's own scopes, not whole lists, outermost first
		var sampled = counters is not null && kind != ScopeKind.List && counters.BeginScope( list, name );

		var nested = false;
		if ( kind != ScopeKind.List )
		{
			lock ( openScopes )
			{
				var open = openScopes.GetValueOrDefault( list );
				nested = open > 0;
				openScopes[list] = open + 1;
			}
		}

		lock ( scopes[slot] )
		{
			scopes[slot].Add( new Scope( name, kind, begin, -1, query, Recorded.Of( list ), default ) { Sampled = sampled, Nested = nested, Compute = list.Queue == QueueType.Compute, InRendering = list.IsRendering } );
			return slot * PerSlot + scopes[slot].Count - 1;
		}
	}

	/// <summary>Whether a scope <see cref="Begin"/> started counts statistics.</summary>
	public bool Counts( int scope )
	{
		if ( scope < 0 ) return false;
		var (at, index) = (scope / PerSlot, scope % PerSlot);
		lock ( scopes[at] ) return index < scopes[at].Count && scopes[at][index].Query >= 0;
	}

	/// <summary>End a scope <see cref="Begin"/> started, in the same list.</summary>
	public void End( CommandList list, int scope )
	{
		if ( scope < 0 ) return;

		var (at, index) = (scope / PerSlot, scope % PerSlot);
		Scope s;
		lock ( scopes[at] )
		{
			if ( index >= scopes[at].Count ) return;
			s = scopes[at][index];
		}

		if ( s.Sampled ) counters.EndScope( list );
		if ( s.Kind != ScopeKind.List )
		{
			lock ( openScopes )
			{
				var open = openScopes.GetValueOrDefault( list ) - 1;
				if ( open > 0 ) openScopes[list] = open;
				else openScopes.Remove( list );
			}
		}

		// A statistics query must end even when the timestamp pool is full.
		var end = Interlocked.Increment( ref usedTimestamps[at] ) - 1;
		if ( end >= PerSlot )
		{
			if ( s.Query >= 0 ) list.EndQuery( statistics, at * PerSlot / 2 + s.Query );
			return;
		}

		if ( s.Query >= 0 ) list.EndQuery( statistics, at * PerSlot / 2 + s.Query );
		list.WriteTimestamp( timestamps, at * PerSlot + end, PipelineStage.AllCommands );
		var recorded = Recorded.Of( list ).Since( s.Before );
		var endUnknown = s.Kind == ScopeKind.Own && list.IsRendering && (!s.InRendering || recorded.Scopes > 0);
		lock ( scopes[at] ) scopes[at][index] = s with { End = end, Recorded = recorded, EndUnknown = endUnknown };
	}

	readonly ulong[] readTicks = new ulong[PerSlot];
	readonly List<Scope> readScopes = new( 64 );
	PipelineCounts[] readCounts = [];

	/// <summary>
	/// Read results in GPU start order, or return false if the frame is unfinished or the slot has been reused.
	/// One reader at a time. Optional absolute ticks are returned in recording order.
	/// </summary>
	public bool TryRead( long frame, List<Timing> into, List<TickTiming> absolute = null )
	{
		into.Clear();
		absolute?.Clear();
		var s = (int)(frame % Slots);
		if ( frames[s] != frame ) return false;

		readScopes.Clear();
		lock ( scopes[s] ) readScopes.AddRange( scopes[s] );
		var used = Math.Min( usedTimestamps[s], PerSlot );
		if ( used == 0 ) return true;

		var ticks = readTicks.AsSpan( 0, used );
		if ( !timestamps.TryRead( s * PerSlot, ticks ) ) return false;

		var queries = Math.Min( usedQueries[s], PerSlot / 2 );
		if ( readCounts.Length < queries ) readCounts = new PipelineCounts[PerSlot / 2];
		var counts = readCounts.AsSpan( 0, queries );
		if ( statistics is not null && !statistics.TryRead( s * PerSlot / 2, counts ) ) return false;

		// The earliest begin, compared across a wrap of the timestamp's valid bits
		ulong? origin = null;
		foreach ( var scope in readScopes )
		{
			if ( scope.End >= 0 && scope.Begin < used && (origin is not { } o || gpu.TicksBetween( o, ticks[scope.Begin] ) < 0) ) origin = ticks[scope.Begin];
		}

		var period = gpu.Capabilities.TimestampPeriod / 1e6;
		foreach ( var scope in readScopes )
		{
			if ( scope.End < 0 || scope.End >= used ) continue;
			var c = scope.Query >= 0 && scope.Query < counts.Length ? counts[scope.Query] : default;
			var end = ticks[scope.EndUnknown ? scope.Begin : scope.End];
			into.Add( new Timing( scope.Name, scope.Kind, gpu.TicksBetween( origin.Value, ticks[scope.Begin] ) * period, gpu.TicksBetween( origin.Value, end ) * period, c, scope.Recorded ) { Nested = scope.Nested, Compute = scope.Compute } );
			absolute?.Add( new TickTiming( scope.Name, scope.Kind, ticks[scope.Begin], end, scope.Recorded.Draws ) { Compute = scope.Compute } );
		}

		into.Sort( ( a, b ) => a.Start.CompareTo( b.Start ) );
		return true;
	}

	/// <summary>When <see cref="BeginFrame"/> began <paramref name="frame"/>, in <see cref="System.Diagnostics.Stopwatch"/> ticks; 0 if its slot has been reused.</summary>
	public long BeganTicks( long frame )
	{
		var s = (int)(frame % Slots);
		return frames[s] == frame ? began[s] : 0;
	}

	public void Dispose()
	{
		timestamps.Dispose();
		statistics?.Dispose();
	}
}
