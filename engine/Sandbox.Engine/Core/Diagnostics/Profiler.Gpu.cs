using System.Diagnostics;
using System.IO;
using System.Text;
using Native = NativeEngine.Profiler;

namespace Sandbox.Diagnostics;

/// <summary>
/// GPU passes in a capture: one lane per queue beside the CPU threads, on the
/// capture's clock. A GPU frame's results arrive a few frames late, so a stopped capture waits for them before it finishes.
/// </summary>
internal static partial class Profiler
{
	// Below the GC lane's key, far above native thread keys
	internal const ulong GpuGraphicsKey = uint.MaxValue - 1, GpuComputeKey = uint.MaxValue - 2;
	internal static bool IsGpuLane( ulong key ) => key is GpuGraphicsKey or GpuComputeKey;
	const string GpuScopePrefix = "GPU.";
	// GPU pass scopes are managed only, numbered above every native scope id; past the cap, passes share GPU.Other
	const uint GpuScopeBase = 0x10000;
	internal const int MaxGpuScopes = 4096;
	// Raw passes a streamed recording keeps for its file
	const int MaxStreamedGpuSpans = 1 << 21;
	const int MaxGpuNameLength = 128;
	// Frames to keep reading GPU results after a capture stops, and how long at most
	const int GpuDrainFrames = 6;
	const double GpuDrainSeconds = 0.5;
	static readonly Dictionary<string, uint> GpuScopes = new( StringComparer.Ordinal );
	// Read by the finishing worker, which mustn't call native
	static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Site> GpuSites = new();
	static readonly List<BorealisVulkanRenderBackend.GpuCaptureFrame> _gpuFrames = new();
	static readonly List<Borealis.Backend.PassTimer.TickTiming> _gpuTicks = new();
	static readonly List<GpuScopeTime> _gpuScopes = new();
	static readonly List<int> _gpuOpen = new();
	static bool _shuttingDown;

	internal readonly record struct RawGpuSpan( ulong Start, ulong End, uint Scope, int Parent, bool Compute );

	/// <summary>
	/// A GPU pass placed on its lane: clipped to its parent and the capture, after its earlier siblings.
	/// </summary>
	internal readonly record struct PlacedGpuSpan( ulong Start, ulong End, uint Scope, int Parent, int Depth, bool Incomplete );

	/// <summary>
	/// A streamed recording's GPU passes as recorded, to build lanes for any window of it.
	/// </summary>
	internal sealed record GpuTrack( Site[] Sites, RawGpuSpan[] Spans );

	/// <summary>
	/// Whether captures want every frame's GPU passes timed: while one records, and while a stopped one waits for its last frames.
	/// </summary>
	internal static bool WantsGpuTimings => _builder is not null || _gpuDraining is not null;

	static Builder _gpuDraining;

	/// <summary>
	/// Whether captures get GPU passes: from Borealis.Vulkan's pass timer, while it draws.
	/// </summary>
	static bool GpuPasses => RenderBackend.Default is BorealisVulkanRenderBackend;

	/// <summary>A GPU scope of a frame on the capture clock.</summary>
	readonly record struct GpuScopeTime( ulong Start, ulong End, string Name, bool List, bool Compute );

	/// <summary>
	/// Read the GPU frames completed since the last sample, mapping their passes to the capture clock through a device tick
	/// sampled with the host's clock. Each frame's GPU busy time goes to the frame its device frame began in.
	/// </summary>
	static void SampleGpu( Builder builder )
	{
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend borealis ) return;
		_gpuFrames.Clear();
		_gpuTicks.Clear();
		builder.GpuLost += borealis.TakeCaptureFrames( _gpuFrames, _gpuTicks );
		if ( _gpuFrames.Count == 0 ) return;

		// Stopwatch's ticks to the capture's (Plat_RelativeTicks): the same clock where their frequencies match (QPC,
		// CLOCK_MONOTONIC), else related through a pair sampled together
		var sameClock = Native.Frequency() == (ulong)Stopwatch.Frequency;
		var nativeNow = sameClock ? 0 : Native.Now();
		var stopwatchNow = sameClock ? 0 : Stopwatch.GetTimestamp();
		var stopwatchToNative = (double)Native.Frequency() / Stopwatch.Frequency;
		ulong ToCapture( double stopwatchTicks ) => (ulong)Math.Max( 0, nativeNow + (stopwatchTicks - stopwatchNow) * stopwatchToNative );
		var device = borealis.Device;
		var tickToStopwatch = device.Capabilities.TimestampPeriod * Stopwatch.Frequency / 1e9;

		var first = 0;
		foreach ( var frame in _gpuFrames )
		{
			// Read for an earlier capture, before this one began
			if ( frame.Began > 0 && ToCapture( frame.Began ) < builder.Start )
			{
				first += frame.Count;
				continue;
			}

			builder.GpuFrames++;
			if ( frame.Began > 0 && builder.GpuFrameTimes.Count < MaxCounterSamples ) builder.GpuFrameTimes.Add( (ToCapture( frame.Began ), (float)frame.BusyMs) );

			_gpuScopes.Clear();
			for ( int i = first; frame.Clock is { } c && i < first + frame.Count; i++ )
			{
				var t = _gpuTicks[i];
				var start = ToCapture( c.Host + device.TicksBetween( c.Device, t.Start ) * tickToStopwatch );
				var end = ToCapture( c.Host + device.TicksBetween( c.Device, t.End ) * tickToStopwatch );
				_gpuScopes.Add( new( start, end, t.Name, t.Kind == Borealis.Backend.PassTimer.ScopeKind.List, t.Compute ) );
			}
			first += frame.Count;
			AddGpuSpans( builder );
		}
	}

	/// <summary>
	/// A frame's scopes as GPU spans: each queue's in the order they began, each under the innermost open scope of its queue
	/// that holds all of it.
	/// </summary>
	static void AddGpuSpans( Builder builder )
	{
		var count = _gpuScopes.Count;
		if ( count == 0 ) return;

		// A corrupt or discontinuous clock makes the whole frame unusable
		var maxTicks = 10 * Native.Frequency();
		foreach ( var x in _gpuScopes )
			if ( x.End < x.Start || x.End - x.Start > maxTicks ) return;

		var streamed = builder.Archive is not null;
		var room = streamed ? MaxStreamedGpuSpans - builder.GpuSpans.Count : builder.EventLimit / 2 - builder.SpanCount - builder.GpuReserved;
		if ( count > room ) { builder.GpuLost += count; return; }

		_gpuScopes.Sort( GpuOrder );
		_gpuOpen.Clear();
		var first = builder.GpuSpans.Count;
		for ( int i = 0; i < count; i++ )
		{
			var x = _gpuScopes[i];
			if ( i > 0 && _gpuScopes[i - 1].Compute != x.Compute ) _gpuOpen.Clear();
			while ( _gpuOpen.Count > 0 && _gpuScopes[_gpuOpen[^1]].End <= x.Start ) _gpuOpen.RemoveAt( _gpuOpen.Count - 1 );
			var parent = -1;
			for ( int j = _gpuOpen.Count - 1; j >= 0 && parent < 0; j-- )
				if ( _gpuScopes[_gpuOpen[j]].End >= x.End ) parent = first + _gpuOpen[j];

			builder.GpuSpans.Add( new( x.Start, x.End, GpuScope( x.Name ), parent, x.Compute ) );
			_gpuOpen.Add( i );
		}
		if ( !streamed ) builder.GpuReserved += count;
	}

	// Graphics before compute, then by start: a list before what starts with it, and the longer first
	static readonly Comparison<GpuScopeTime> GpuOrder = static ( a, b ) =>
	{
		if ( a.Compute != b.Compute ) return a.Compute ? 1 : -1;
		if ( a.Start != b.Start ) return a.Start.CompareTo( b.Start );
		if ( a.List != b.List ) return a.List ? -1 : 1;
		return b.End.CompareTo( a.End );
	};

	static uint GpuScope( string name )
	{
		if ( GpuScopes.TryGetValue( name, out var id ) ) return id;
		if ( GpuScopes.Count >= MaxGpuScopes ) return GpuOverflowScope();
		id = GpuScopeBase + 1 + (uint)GpuScopes.Count;
		GpuScopes[name] = id;
		GpuSites[id] = new Site( id, GpuScopePrefix + (name.Length > MaxGpuNameLength ? name[..MaxGpuNameLength] : name), "", 0 );
		return id;
	}

	static uint GpuOverflowScope()
	{
		GpuSites.TryAdd( GpuScopeBase, new Site( GpuScopeBase, GpuScopePrefix + "Other", "", 0 ) );
		return GpuScopeBase;
	}

	/// <summary>
	/// Keep reading GPU frames for a stopped capture until its last frames are in, then finish it. Main thread.
	/// </summary>
	static bool DrainGpu()
	{
		if ( _gpuDraining is not { } builder ) return false;
		SampleGpu( builder );
		if ( builder.GpuFrames < builder.GpuFramesAtStop + GpuDrainFrames && Native.Now() - builder.GpuStopTicks < GpuDrainSeconds * Native.Frequency() ) return true;
		_gpuDraining = null;
		builder.FinishAfterGpu?.Invoke();
		return true;
	}

	/// <summary>
	/// The GPU passes as lanes, one per queue: in start order, nested by their passes, siblings clipped so they don't
	/// overlap. A pass whose parent wasn't placed goes under its nearest placed ancestor. At most <paramref name="limit"/>
	/// are placed, the rest counted in <paramref name="lost"/>.
	/// </summary>
	internal static (List<PlacedGpuSpan> Graphics, List<PlacedGpuSpan> Compute) GpuLanes( IReadOnlyList<RawGpuSpan> raw, ulong start, ulong end, int limit, out int lost )
	{
		lost = 0;
		var lanes = (Graphics: new List<PlacedGpuSpan>(), Compute: new List<PlacedGpuSpan>());
		// Each raw span's index in its lane, or -1
		var placed = new int[raw.Count];
		Array.Fill( placed, -1 );
		foreach ( var compute in new[] { false, true } )
		{
			var lane = compute ? lanes.Compute : lanes.Graphics;
			var stack = new List<int>();
			// Where the last span at each depth ended, so siblings don't overlap
			var lastEnd = new List<ulong>();
			var order = Enumerable.Range( 0, raw.Count ).Where( i => raw[i].Compute == compute ).OrderBy( i => raw[i].Start ).ThenByDescending( i => raw[i].End );
			foreach ( var i in order )
			{
				var r = raw[i];
				if ( r.End <= start || r.Start >= end ) continue;
				var parent = -1;
				var hops = 0;
				for ( var a = r.Parent; a >= 0 && a < raw.Count && hops++ < 64; a = raw[a].Parent )
				{
					if ( raw[a].Compute == compute && placed[a] >= 0 && stack.Contains( placed[a] ) ) { parent = placed[a]; break; }
				}
				var depth = parent < 0 ? 0 : stack.IndexOf( parent ) + 1;
				var from = Math.Max( r.Start, Math.Max( start, lastEnd.Count > depth ? lastEnd[depth] : 0 ) );
				var to = Math.Min( r.End, end );
				if ( parent >= 0 )
				{
					from = Math.Max( from, lane[parent].Start );
					to = Math.Min( to, lane[parent].End );
				}
				if ( to <= from ) continue;
				if ( lanes.Graphics.Count + lanes.Compute.Count >= limit ) { lost++; continue; }
				stack.RemoveRange( depth, stack.Count - depth );
				placed[i] = lane.Count;
				lane.Add( new( from, to, r.Scope, parent, depth, r.Start < start || r.End > end ) );
				stack.Add( placed[i] );
				// A new span's children start fresh
				if ( lastEnd.Count > depth ) lastEnd[depth] = to; else lastEnd.Add( to );
				if ( lastEnd.Count > depth + 1 ) lastEnd.RemoveRange( depth + 1, lastEnd.Count - depth - 1 );
			}
		}
		return lanes;
	}

	static void AddGpuLanes( Builder builder, ulong end, ref Site[] sites, ref ThreadInfo[] threads, IReadOnlyDictionary<uint, Site> gpuSites = null )
	{
		gpuSites ??= GpuSites;
		if ( builder.GpuSpans.Count == 0 ) return;
		var (graphics, compute) = GpuLanes( builder.GpuSpans, builder.Start, end, Math.Max( 0, builder.EventLimit / 2 - builder.SpanCount ), out var lost );
		builder.GpuLost += lost;
		var used = new HashSet<uint>();
		foreach ( var (key, name, lane) in new[] { (GpuGraphicsKey, "GPU graphics", graphics), (GpuComputeKey, "GPU async compute", compute) } )
		{
			if ( lane.Count == 0 ) continue;
			var state = new ThreadState { Info = new NativeThread { Id = 0, Key = key } };
			foreach ( var x in lane )
			{
				used.Add( x.Scope );
				state.Spans.Add( new PendingSpan { Scope = x.Scope, Start = x.Start, End = x.End, Parent = x.Parent, Depth = x.Depth, Incomplete = x.Incomplete } );
				builder.SpanCount++;
			}
			builder.Threads[key] = state;
			threads = [.. threads, new ThreadInfo( key, 0, name )];
		}

		var known = sites.Select( x => x.Id ).ToHashSet();
		sites = [.. sites, .. used.Where( known.Add ).Select( x => gpuSites[x] )];
	}

	/// <summary>
	/// How long the graphics queue was busy during one frame's wall time, from its top-level passes.
	/// </summary>
	internal static double? FrameGpuBusyMs( Capture capture, int frame )
	{
		if ( !capture.ThreadSpans.TryGetValue( GpuGraphicsKey, out var lane ) || frame < 0 || frame >= capture.Frames.Length ) return null;
		var start = capture.Frames[frame].StartMs;
		var end = capture.Frames[frame].EndMs;
		double total = 0;
		foreach ( var span in lane )
			if ( span.Depth == 0 && span.EndMs > start && span.StartMs < end ) total += Math.Min( end, span.EndMs ) - Math.Max( start, span.StartMs );
		return total;
	}

	static GpuTrack RecordedGpu( Builder builder ) => builder.GpuSpans.Count == 0 ? null
		: new( builder.GpuSpans.Select( x => x.Scope ).Distinct().Select( x => GpuSites[x] ).ToArray(), builder.GpuSpans.ToArray() );

	internal static void WriteGpuTrack( BinaryWriter writer, GpuTrack track )
	{
		writer.Write( track.Sites.Length );
		foreach ( var site in track.Sites ) { writer.Write( site.Id ); WriteText( writer, site.Name ); }
		writer.Write( track.Spans.Length );
		foreach ( var span in track.Spans )
		{
			writer.Write( span.Start ); writer.Write( span.End ); writer.Write( span.Scope ); writer.Write( span.Parent ); writer.Write( span.Compute );
		}
	}

	/// <summary>
	/// The passes overlapping a window, at most <paramref name="limit"/> of them (the rest counted in <paramref name="lost"/>),
	/// with their parent links renumbered. Only those are kept in memory.
	/// </summary>
	internal static GpuTrack ReadGpuTrack( Stream stream, ulong start, ulong end, int limit, out int lost )
	{
		lost = 0;
		using var reader = new BinaryReader( stream, Encoding.UTF8, leaveOpen: true );
		var siteCount = reader.ReadInt32();
		if ( siteCount is < 0 or > MaxGpuScopes + 1 ) throw new InvalidDataException( "Invalid profiler capture GPU passes." );
		var sites = new Site[siteCount];
		for ( int i = 0; i < siteCount; i++ ) sites[i] = new Site( reader.ReadUInt32(), ReadText( reader ), "", 0 );
		var ids = sites.Select( x => x.Id ).ToHashSet();
		var count = reader.ReadInt32();
		if ( count < 0 || (long)count * 25 != stream.Length - stream.Position ) throw new InvalidDataException( "Invalid profiler capture GPU passes." );
		var kept = new List<RawGpuSpan>();
		// Each kept span's index in the file, ascending, to renumber parents
		var keptIndex = new List<int>();
		for ( int i = 0; i < count; i++ )
		{
			var span = new RawGpuSpan( reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt32(), reader.ReadInt32(), reader.ReadBoolean() );
			if ( !ids.Contains( span.Scope ) || span.Parent >= count || span.Parent < -1 || span.End < span.Start ) throw new InvalidDataException( "Invalid profiler capture GPU pass." );
			if ( span.End <= start || span.Start >= end ) continue;
			if ( kept.Count >= limit ) { lost++; continue; }
			kept.Add( span );
			keptIndex.Add( i );
		}
		for ( int i = 0; i < kept.Count; i++ )
		{
			var parent = kept[i].Parent < 0 ? -1 : keptIndex.BinarySearch( kept[i].Parent );
			kept[i] = kept[i] with { Parent = parent < 0 ? -1 : parent };
		}
		return new( sites, kept.ToArray() );
	}
}
