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
	internal const int MaxGpuScopes = 4096;
	// Frames to keep reading GPU results after a capture stops, and how long at most
	const int GpuDrainFrames = 6;
	const double GpuDrainSeconds = 0.5;
	// Read by the finishing worker, which mustn't call native
	static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, Site> GpuSites = new();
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
	/// Whether captures want the scene system's GPU timestamps on: while one records, and while a stopped one waits for its last frames.
	/// </summary>
	internal static bool WantsGpuTimings => _builder is not null || _gpuDraining is not null;

	static Builder _gpuDraining;

	/// <summary>
	/// Whether captures get GPU passes. They came from the scene system's timestamps, which Borealis doesn't have: its pass
	/// timings (<see cref="GpuProfilerStats"/>) carry no host submit time to place them on the capture's clock, so captures
	/// have no GPU lanes or GPU frame times yet.
	/// </summary>
	static bool GpuPasses => false;

	/// <summary>
	/// Read the latest completed GPU frame's passes into the capture, once there's a source for them (<see cref="GpuPasses"/>).
	/// </summary>
	static void SampleGpu( Builder builder )
	{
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
