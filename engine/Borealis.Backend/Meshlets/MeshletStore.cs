using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Models;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using V3 = System.Numerics.Vector3;

namespace Borealis.Backend.Meshlets;

/// <summary>
/// Workers build meshlets for GPU-driven index ranges. At frame start the store uploads meshlet records and rewrites the indices in meshlet order.
/// Draws use the whole range until frames that could read the old order have finished and the store publishes the run.
/// </summary>
internal sealed class MeshletStore : IDisposable
{
	/// <summary>
	/// An index range in a GPU-driven index page, as draw records name it, and the position stream its vertices are read from
	/// (<see cref="GpuDrivenTables.PositionStream"/>: vertex page and byte offset of element 0, -1 for none known): two draws of
	/// the same indices over other vertices are other ranges, so one never takes the other's bounds. Overlapping index ranges
	/// still claim once (<see cref="Request"/>): the second draws whole.
	/// </summary>
	public readonly record struct Range( int PageSlot, uint FirstIndex, uint IndexCount, int BaseVertex, int PositionPage, long PositionOffset );

	/// <summary>
	/// Where a range's indices and vertices are on the CPU, to build from; or its meshlets already made (<paramref name="Prebuilt"/>:
	/// a cluster LOD level's, <see cref="ClusterLevel.Set"/>), taken as they are.
	/// </summary>
	public sealed record Source( BufferHandle IndexPage, IndexFormat Format, MeshIndexBuffer Indices, int IndexBase, MeshVertexBuffer Vertices, Borealis.Source2.Models.VertexField Position, int VertexBase, MeshletSet Prebuilt = null );

	/// <summary>Records each meshlet page holds.</summary>
	public const int PageRecords = 1 << 17;

	/// <summary>Meshlets a run can name: a group of the meshlet pass keeps a bit per meshlet.</summary>
	public const int MaxRunMeshlets = 4096;

	/// <summary>Bytes of a run in the run table: page slot, first, count, first's index among every meshlet.</summary>
	public const int RunBytes = MeshletRun.Size;

	/// <summary>
	/// Bytes of a meshlet's local record, after a page's <see cref="PageRecords"/> records when <see cref="LocalData"/> is on:
	/// its data page's bindless slot, where its triangles and its vertices start there (bytes), and its vertex count.
	/// </summary>
	public const int LocalRecordBytes = MeshletLocalRecord.Size;

	/// <summary>Bytes of a data page, which holds ranges' local triangles and vertices and their corner tables (a range's in one page).</summary>
	public const int DataPageBytes = 32 << 20;

	/// <summary>
	/// Corner run layout in words: data page slot plus one (zero for none), table byte offset, lowest first corner and span.
	/// Compaction uses the last two words even when corner tables are disabled.
	/// </summary>
	public const int CornerRunBytes = 16;

	/// <summary>Frames a rewrite waits before its runs are written: frames in flight may read the range's old order.</summary>
	const int PublishDelay = 4;

	readonly Device gpu;

	public MeshletConfig Config { get; }

	/// <summary>Store per-meshlet vertex lists and local triangles for mesh shaders. Set before the first request.</summary>
	public bool LocalData { get; init; }

	/// <summary>Store triangles by first corner for visibility-ID normals. Set before the first request.</summary>
	public bool CornerData { get; init; }

	/// <summary>Build staging buffers on workers. When disabled, the recording thread writes the upload data.</summary>
	public bool StageOnWorkers { get; init; } = true;

	/// <summary>Use cooked meshlets when their configuration and range match the request.</summary>
	public bool UseCooked { get; init; } = true;

	/// <summary>Scratch pools for worker builds.</summary>
	public ScratchPools Scratch { get; init; } = ScratchPools.Shared;

	// A built range that didn't fit a frame's bytes, uploaded first in the next
	Entry waiting;

	/// <summary>The device's upload budget, which counts the staging its workers hold (<see cref="UploadBudget.Hold"/>); none in tests.</summary>
	public UploadBudget Uploads { get; init; }

	void FreeStaging( Entry entry )
	{
		if ( entry.Staging.IsValid ) gpu.Destroy( entry.Staging );
		Uploads?.Release( entry.StagingBytes, 0 );
		entry.StagingBytes = 0;
		entry.Staging = default;
	}

	/// <summary>Bytes a frame uploads at most (indices and records); the rest waits for the next frame.</summary>
	public long FrameUploadBytes { get; set; } = 16 << 20;

	/// <summary>Whether a loading screen hides the frames (<see cref="BackendDevice.Loading"/>): a frame uploads <see cref="LoadingUploadBytes"/>.</summary>
	public bool Loading { get; set; }

	/// <summary>Bytes a frame behind a loading screen uploads at most.</summary>
	public long LoadingUploadBytes { get; set; } = 128 << 20;

	/// <summary>Bytes this frame may upload, by itself: its share of a device's <see cref="Backend.UploadBudget"/>.</summary>
	internal long UploadBudget => Loading ? Math.Max( LoadingUploadBytes, FrameUploadBytes ) : FrameUploadBytes;

	enum State { Building, Built, Uploaded, Published, None }

	sealed class Entry
	{
		public Range Range;
		public Source Source;
		public State State;

		/// <summary>A draw over part of its range registered before its indices were rewritten: they stay as they are.</summary>
		public bool Overlapped;
		public MeshletSet Set;
		public MeshletLocal Local;
		public MeshletCorners Corners;
		public long CornersAt;
		public uint CornerSlot, CornerAt, CornerLow, CornerSpan;

		/// <summary>
		/// What its upload copies, written on the build worker (<see cref="Stage"/>) in the range's index size: its indices, its
		/// records, then its local triangles and vertices; null when the upload writes them itself.
		/// </summary>
		public BufferHandle Staging;
		public long StagingBytes;
		public long IndexBytes, LocalTrianglesAt, LocalVerticesAt, LocalVertexBytes;
		public long UploadedFrame;
		public uint PageSlot, First, Count, Global;

		/// <summary>Records it holds in its page: <see cref="Count"/> meshlets, and a cluster LOD level's LOD records after them.</summary>
		public uint Records;
		public readonly List<uint> Draws = new();
	}

	readonly object gate = new();
	readonly Dictionary<Range, Entry> entries = new();

	// Draw records over ranges not asked for yet: a range's prepass and forward records can come before its request
	readonly Dictionary<Range, List<uint>> waitingDraws = new();

	// A draw covers part of a claim exactly when one of its boundaries lies strictly inside the claim.
	// Claims never overlap, so each boundary can affect at most one claim.
	sealed class PageRanges
	{
		public readonly HashSet<Range> Draws = new();
		public readonly SortedSet<uint> DrawBoundaries = new();
		public readonly SortedList<uint, Entry> Claims = new();

		public int AtOrBefore( uint index )
		{
			var keys = Claims.Keys;
			int lo = 0, hi = keys.Count;
			while ( lo < hi )
			{
				var mid = (lo + hi) / 2;
				if ( keys[mid] <= index ) lo = mid + 1;
				else hi = mid;
			}

			return lo - 1;
		}
	}

	readonly Dictionary<int, PageRanges> pageRanges = new();

	PageRanges RangesFor( int slot )
	{
		if ( !pageRanges.TryGetValue( slot, out var page ) ) pageRanges[slot] = page = new();
		return page;
	}

	readonly ConcurrentQueue<Entry> built = new();
	readonly List<Entry> uploaded = new();

	// Limit concurrent builds without tying up thread-pool threads waiting for a slot.
	readonly TaskScheduler workers;
	readonly Action<object> build;

	// Running builds hold the device until they finish, even if the shutdown wait expires.
	readonly WorkerLifetime lifetime;

	// Set under the gate when Dispose drains the queue. Later workers free their own staging.
	bool drained;
	readonly List<BufferHandle> pages = new();

	// Free ranges are sorted and coalesced within each page.
	readonly List<(int Page, int First, int Count)> freeRecords = new();

	// Indexed alongside pages. Empty pages release their buffers and their slots can be reused.
	readonly List<int> pageLive = new();

	/// <summary>Number of empty meshlet pages released.</summary>
	public long PagesReleased { get; private set; }

	/// <summary>Number of live meshlet pages.</summary>
	public int PageCount
	{
		get
		{
			lock ( gate ) return pages.Count( p => p.IsValid );
		}
	}

	/// <summary>Number of reclaimed meshlet records reused.</summary>
	public long ReusedRecords { get; private set; }
	BufferHandle page;
	int pageIndex = -1, pageSlot = -1, pageUsed = PageRecords;
	readonly List<BufferHandle> dataPages = new();
	BufferHandle dataPage;
	int dataSlot = -1;
	long dataUsed = DataPageBytes;
	long frame;

	// Earlier submissions may still read a table after it grows. Culls read even unassigned runs, which must contain zeros.
	readonly GrowingTable runs, corners;

	/// <summary>Ranges asked for, built, published and refused; meshlets and triangles published; build time on the workers.</summary>
	public long Requested, Built, Published, Refused, Meshlets, Triangles, Triangles16, BuildTicks;

	/// <summary>
	/// Ranges left as they are because a draw registered over part of them (<see cref="Overlaps"/>), and draws that registered
	/// over part of a range already rewritten (they draw another subset of its triangles: counted, not mended).
	/// </summary>
	public long OverlapsKept, OverlapsLate;

	/// <summary>
	/// Whether a draw over <paramref name="draw"/> sees a different subset of <paramref name="range"/>'s triangles once the
	/// range's indices are put in meshlet order in place: it covers part of the range, not all of it (a draw over all of it, or
	/// none, draws the same triangles in any order).
	/// </summary>
	internal static bool Overlaps( in Range draw, in Range range ) => draw.PageSlot == range.PageSlot
		&& draw.FirstIndex < range.FirstIndex + range.IndexCount && range.FirstIndex < draw.FirstIndex + draw.IndexCount
		&& (draw.FirstIndex > range.FirstIndex || draw.FirstIndex + draw.IndexCount < range.FirstIndex + range.IndexCount);

	/// <summary>Bytes of first-corner tables uploaded (<see cref="CornerData"/>).</summary>
	public long CornerTableBytes;

	/// <summary>Ranges loaded from cooked meshlets and worker ticks spent loading them.</summary>
	public long CookedHits, CookedTicks;

	/// <summary>Ranges rebuilt because cooked meshlets did not match the requested config or range.</summary>
	public long CookedMisses;

	public MeshletStore( Device gpu, MeshletConfig config, int threads, string cacheFolder = null )
	{
		CacheFolder = cacheFolder;
		this.gpu = gpu;
		runs = new GrowingTable( gpu, "Borealis meshlet runs", 1 << 16, zeroed: true );
		corners = new GrowingTable( gpu, "Borealis meshlet corner runs", 1 << 16, zeroed: true );
		Config = config;
		workers = new ConcurrentExclusiveSchedulerPair( TaskScheduler.Default, Math.Max( threads, 1 ) ).ConcurrentScheduler;
		lifetime = new WorkerLifetime( gpu, "meshlet build" );
		build = entry =>
		{
			var started = lifetime.Start();
			try
			{
				if ( started ) BuildOn( (Entry)entry );
			}
			finally
			{
				lifetime.End( started );
			}
		};
		GrowRuns( 1 << 16 );
	}

	/// <summary>The builds' shutdown lifetime, for tests.</summary>
	internal WorkerLifetime Workers => lifetime;

	/// <summary>The run table's bindless slot, for the culls.</summary>
	public int RunSlot
	{
		get
		{
			lock ( gate ) return runs.Slot;
		}
	}

	/// <summary>Bytes of the run table, for tests.</summary>
	internal long RunBytesHeld
	{
		get
		{
			lock ( gate ) return runs.Size;
		}
	}

	/// <summary>Grow the run table to cover every draw record. Culls read even unassigned runs, which must contain zeros.</summary>
	public int RunSlotCovering( long drawRecords )
	{
		lock ( gate )
		{
			if ( drawRecords * RunBytes > runs.Size ) GrowRuns( drawRecords * RunBytes );
			return runs.Slot;
		}
	}

	/// <summary>
	/// The corner table's bindless slot, grown first to hold a corner run for every one of <paramref name="drawRecords"/>
	/// draw records, as <see cref="RunSlotCovering"/> grows the run table.
	/// </summary>
	public int CornerSlotCovering( long drawRecords )
	{
		lock ( gate )
		{
			if ( drawRecords * CornerRunBytes > corners.Size || !corners.Buffer.IsValid ) GrowCorners( drawRecords * CornerRunBytes );
			return corners.Slot;
		}
	}

	/// <summary>Ranges still being built or waiting to be published, for reports and waiting on them.</summary>
	public int Pending
	{
		get
		{
			lock ( gate ) return entries.Values.Count( e => e.State is State.Building or State.Built or State.Uploaded );
		}
	}

	/// <summary>Queues a range once. If it overlaps an earlier claim, the new range draws whole and the first keeps its claim.</summary>
	public void Request( in Range range, Source source )
	{
		if ( range.IndexCount < 3 ) return;
		lock ( gate )
		{
			if ( entries.ContainsKey( range ) ) return;
			var entry = new Entry { Range = range, Source = source, State = State.Building };
			entries[range] = entry;
			if ( waitingDraws.Remove( range, out var draws ) ) entry.Draws.AddRange( draws );
			var page = RangesFor( range.PageSlot );
			var end = range.FirstIndex + range.IndexCount;
			if ( page.DrawBoundaries.Count != 0 && page.DrawBoundaries.GetViewBetween( 0, end - 1 ).Max > range.FirstIndex )
			{
				// A draw over part of it reads these indices: rewritten, it would draw another subset of the triangles
				entry.State = State.None;
				Refused++;
				OverlapsKept++;
				return;
			}

			if ( !Claim( page, entry ) )
			{
				entry.State = State.None;
				Refused++;
				return;
			}

			Requested++;
			Task.Factory.StartNew( build, entry, lifetime.Cancellation, TaskCreationOptions.DenyChildAttach, workers );
		}
	}

	/// <summary>
	/// On the build worker: the bytes a built range's upload copies (<see cref="Entry.Staging"/>), its indices and local
	/// vertices narrowed to the range's index size.
	/// </summary>
	bool Stage( Entry entry )
	{
		var set = entry.Set;
		var wide = entry.Source.Format == IndexFormat.UInt32;

		// A cooked range's indices are in the page in this order already
		var indexBytes = set.InPlace ? 0 : (set.IndexCount * (wide ? 4L : 2L) + 3) & ~3L;
		var recordBytes = set.Records * (long)MeshletSet.RecordBytes;
		var local = entry.Local;
		var triangleBytes = local is null ? 0 : local.Triangles.Length * 4L;
		var vertexBytes = local is null ? 0 : (local.Vertices.Length * (wide ? 4L : 2L) + 3) & ~3L;
		var tableBytes = entry.Corners is { } firstCorners ? firstCorners.Words.Length * 4L : 0;
		var stagingBytes = Math.Max( indexBytes + recordBytes + triangleBytes + vertexBytes + tableBytes, 4 );
		if ( Uploads is not null && !Uploads.TryHold( stagingBytes, 0 ) ) return false;
		BufferHandle staging;
		try
		{
			staging = gpu.CreateBuffer( new BufferInfo { Size = stagingBytes, Usage = BufferUsage.CopySource, Memory = MemoryLocation.Upload, Name = "Borealis meshlet staging" } );
		}
		catch
		{
			Uploads?.Release( stagingBytes, 0 );
			throw;
		}

		entry.StagingBytes = stagingBytes;
		var mapped = gpu.Map( staging );
		if ( !set.InPlace ) Write( mapped, set.IndexSpan, wide );
		MemoryMarshal.AsBytes( set.Meshlets.AsSpan() ).CopyTo( mapped[(int)indexBytes..] );
		if ( set.Lod is { } lod ) MemoryMarshal.AsBytes( lod.AsSpan() ).CopyTo( mapped[(int)(indexBytes + set.Meshlets.Length * (long)MeshletSet.RecordBytes)..] );
		if ( local is not null )
		{
			MemoryMarshal.AsBytes( local.Triangles.AsSpan() ).CopyTo( mapped[(int)(indexBytes + recordBytes)..] );
			Write( mapped[(int)(indexBytes + recordBytes + triangleBytes)..], local.Vertices, wide );
		}

		if ( entry.Corners is { } table ) MemoryMarshal.AsBytes( table.Words.AsSpan() ).CopyTo( mapped[(int)(indexBytes + recordBytes + triangleBytes + vertexBytes)..] );
		entry.CornersAt = indexBytes + recordBytes + triangleBytes + vertexBytes;

		entry.Staging = staging;
		entry.IndexBytes = set.InPlace ? 0 : set.IndexCount * (wide ? 4L : 2L);
		entry.LocalTrianglesAt = indexBytes + recordBytes;
		entry.LocalVerticesAt = indexBytes + recordBytes + triangleBytes;
		entry.LocalVertexBytes = vertexBytes;
		return true;

		static void Write( Span<byte> into, ReadOnlySpan<uint> values, bool wide )
		{
			if ( wide )
			{
				MemoryMarshal.AsBytes( values ).CopyTo( into );
				return;
			}

			var narrow = MemoryMarshal.Cast<byte, ushort>( into[..(values.Length * 2)] );
			for ( int k = 0; k < values.Length; k++ ) narrow[k] = (ushort)values[k];
		}
	}

	static bool Claim( PageRanges page, Entry entry )
	{
		var start = entry.Range.FirstIndex;
		var end = start + entry.Range.IndexCount;

		// The nearest at or before the start, and the next after it
		var list = page.Claims;
		var before = page.AtOrBefore( start );
		if ( before >= 0 )
		{
			var previous = list.Values[before].Range;
			if ( previous.FirstIndex + previous.IndexCount > start ) return false;
		}
		if ( before + 1 < list.Count && list.Keys[before + 1] < end ) return false;
		list.Add( start, entry );
		return true;
	}

	void BuildOn( Entry entry )
	{
		try
		{
			using var zone = Zones.MeshletBuild.Start();
			var started = Stopwatch.GetTimestamp();
			var s = entry.Source;
			var count = (int)entry.Range.IndexCount;

			var set = s.Prebuilt ?? Cooked( s, count );
			var cooked = set is not null && s.Prebuilt is null;
			if ( cooked ) Interlocked.Increment( ref CookedHits );
			else if ( set is null )
			{
				// The disk cache key hashes the config, indices and every vertex position from the lowest index through the highest.
				var indexArray = Scratch.Rent<uint>( count );
				V3[] positionArray = null;
				try
				{
					var indices = indexArray.AsSpan( 0, count );
					uint min = uint.MaxValue, max = 0;
					for ( int k = 0; k < count; k++ )
					{
						var index = s.Indices[s.IndexBase + k];
						indices[k] = index;
						min = Math.Min( min, index );
						max = Math.Max( max, index );
					}

					var vertexCount = count == 0 ? 0 : (int)(max - min + 1);
					positionArray = Scratch.Rent<V3>( vertexCount );
					for ( int v = 0; v < vertexCount; v++ ) positionArray[v] = Position( s, s.VertexBase + (int)min + v );
					var key = CacheFolder is null ? null : Key( indices, positionArray.AsSpan( 0, vertexCount ) );
					set = key is null ? null : ReadCached( key );
					if ( set is not null ) Interlocked.Increment( ref CacheHits );
					else
					{
						var positions = positionArray;
						set = MeshletBuilder.Build( indices, v => positions[v - s.VertexBase - (int)min], s.VertexBase, Config, pooled: true, Scratch );
						if ( key is not null && set is not null ) WriteCached( key, set );
					}
				}
				finally
				{
					Scratch.Return( indexArray );
					if ( positionArray is not null ) Scratch.Return( positionArray );
				}
			}

			Interlocked.Add( ref cooked ? ref CookedTicks : ref BuildTicks, Stopwatch.GetTimestamp() - started );
			entry.Set = set is not null && set.Meshlets.Length <= MaxRunMeshlets ? set : null;
			if ( entry.Set is null ) set?.DropIndices();
			if ( LocalData && entry.Set is not null ) entry.Local = entry.Set.Local();
			if ( CornerData && entry.Set is not null && entry.Set.Corners() is { } table && table.Words.Length * 4L <= DataPageBytes ) entry.Corners = table;
			if ( entry.Set is not null ) (entry.CornerLow, entry.CornerSpan) = entry.Set.FirstCorners();
			// Without staging space the upload still needs the CPU indices.
			if ( StageOnWorkers && entry.Set is not null && Stage( entry ) ) entry.Set.DropIndices();

			Finish( entry );
		}
		catch ( Exception e )
		{
			Console.Error.WriteLine( $"Meshlets: building a range failed: {e.Message}" );
			entry.Set = null;
			Finish( entry );
		}
	}

	/// <summary>Queue a completed build, or release its staging under the worker's device lease if shutdown has drained the queue.</summary>
	void Finish( Entry entry )
	{
		lock ( gate )
		{
			if ( !drained )
			{
				built.Enqueue( entry );
				return;
			}
		}

		if ( entry.Staging.IsValid ) Interlocked.Increment( ref StagingFreedLate );
		FreeStaging( entry );
		entry.Set?.DropIndices();
	}

	/// <summary>Staging buffers builds that ended after <see cref="Dispose"/> freed themselves, for tests.</summary>
	internal int StagingFreedLate;

	/// <summary>Returns cooked meshlets if they match the store config and cover the requested range.</summary>
	MeshletSet Cooked( Source s, int count )
	{
		if ( !UseCooked || s.Indices.Meshlets is not { } cooked ) return null;
		var records = cooked.MaxVertices == Config.MaxVertices && cooked.MaxTriangles == Config.MaxTriangles ? cooked.Find( s.IndexBase, count, s.Vertices, s.VertexBase ) : default;
		MeshletSet set = null;
		if ( !records.IsEmpty )
		{
			var indices = new uint[count];
			for ( int k = 0; k < count; k++ ) indices[k] = s.Indices[s.IndexBase + k];
			set = MeshletSet.FromCooked( indices, records.Span, Config );
		}

		if ( set is null ) Interlocked.Increment( ref CookedMisses );
		return set;
	}

	/// <summary>Locate CPU geometry for a draw. Range offsets are relative to the draw's index and vertex bases.</summary>
	public static Source SourceOf( BackendModel model, int mesh, int call, BufferHandle indexPage, IndexFormat format )
	{
		var m = model.File.Meshes[mesh];
		var c = m.DrawCalls[call];
		if ( c.VertexBuffers.Count == 0 ) return null;
		var (vbIndex, vbOffset) = c.VertexBuffers[0];
		var vb = m.VertexBuffers[vbIndex];
		if ( vb.Find( "POSITION" ) is not { } position || vb.Stride == 0 ) return null;
		var (ibIndex, ibOffset) = c.IndexBuffer;
		var ib = m.IndexBuffers[ibIndex];
		return new Source( indexPage, format, ib, ibOffset / ib.Size, vb, position, vbOffset / vb.Stride );
	}

	/// <summary>
	/// Where built ranges are kept between runs (<c>game/.source2/borealismeshlets</c>), by a hash of the config, the range's
	/// indices and its vertices' positions; null to build every time.
	/// </summary>
	public string CacheFolder { get; init; }

	/// <summary>Ranges read from the cache.</summary>
	public long CacheHits;

	const uint CacheMagic = 0x4C48534D, CacheVersion = 1;

	string Key( ReadOnlySpan<uint> indices, ReadOnlySpan<V3> positions )
	{
		using var hash = System.Security.Cryptography.IncrementalHash.CreateHash( System.Security.Cryptography.HashAlgorithmName.SHA256 );
		Span<int> head = [(int)CacheVersion, Config.MaxVertices, Config.MaxTriangles, indices.Length, positions.Length];
		hash.AppendData( MemoryMarshal.AsBytes( head ) );
		hash.AppendData( MemoryMarshal.AsBytes( indices ) );
		hash.AppendData( MemoryMarshal.AsBytes( positions ) );
		return Convert.ToHexString( hash.GetHashAndReset() );
	}

	string CachePath( string key ) => PooledFile.CachePath( CacheFolder, key );

	MeshletSet ReadCached( string key )
	{
		try
		{
			var path = CachePath( key );
			if ( !System.IO.File.Exists( path ) ) return null;
			var buffer = PooledFile.Read( path, out var length, Scratch );
			try
			{
				if ( length < 16 ) return null;
				var bytes = buffer.AsSpan( 0, length );
				var head = MemoryMarshal.Cast<byte, uint>( bytes[..16] );
				if ( head[0] != CacheMagic || head[1] != CacheVersion ) return null;
				var (indexCount, meshletCount) = ((int)head[2], (int)head[3]);
				if ( length != 16 + indexCount * 4 + meshletCount * MeshletSet.RecordBytes ) return null;
				var indices = Scratch.Rent<uint>( indexCount );
				MemoryMarshal.Cast<byte, uint>( bytes.Slice( 16, indexCount * 4 ) ).CopyTo( indices );
				return MeshletSet.Pooled( indices, indexCount, MemoryMarshal.Cast<byte, MeshletRecord>( bytes[(16 + indexCount * 4)..] ).ToArray(), Scratch );
			}
			finally
			{
				PooledFile.Return( buffer, Scratch );
			}
		}
		catch ( System.IO.IOException )
		{
			return null;
		}
	}

	void WriteCached( string key, MeshletSet set )
	{
		try
		{
			var path = CachePath( key );
			System.IO.Directory.CreateDirectory( System.IO.Path.GetDirectoryName( path ) );
			var temp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
			using ( var file = System.IO.File.Create( temp ) )
			{
				Span<uint> head = [CacheMagic, CacheVersion, (uint)set.IndexCount, (uint)set.Meshlets.Length];
				file.Write( MemoryMarshal.AsBytes( head ) );
				file.Write( MemoryMarshal.AsBytes( set.IndexSpan ) );
				file.Write( MemoryMarshal.AsBytes( set.Meshlets.AsSpan() ) );
			}

			System.IO.File.Move( temp, path, overwrite: true );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
			// A cache that can't be written builds again next time
		}
	}

	static V3 Position( Source s, int vertex )
	{
		var p = s.Vertices.Read( s.Position, vertex );
		return new V3( p.X, p.Y, p.Z );
	}

	/// <summary>The meshlet run a draw record has now, from the CPU's copy of the run table (for tests); none past the table.</summary>
	internal MeshletRun RunOf( uint draw )
	{
		lock ( gate )
		{
			var at = draw * (long)RunBytes;
			return runs.Buffer.IsValid && at + RunBytes <= runs.Size ? MemoryMarshal.AsRef<MeshletRun>( runs.Own( at, RunBytes ) ) : default;
		}
	}

	/// <summary>Attach the draw to the range so it receives the run on publication. An already published run is written immediately.</summary>
	public void RegisterDraw( uint draw, in Range range )
	{
		lock ( gate )
		{
			NoteDrawRange( range );
			if ( !entries.TryGetValue( range, out var entry ) )
			{
				if ( !waitingDraws.TryGetValue( range, out var waiting ) ) waitingDraws[range] = waiting = new();
				waiting.Add( draw );
				return;
			}

			if ( entry.State == State.None ) return;
			entry.Draws.Add( draw );
			if ( entry.State == State.Published ) WriteRun( draw, entry );
		}
	}

	// A draw's range, once a range: a claimed range it covers part of keeps its indices as they are, if not yet rewritten
	void NoteDrawRange( in Range range )
	{
		var page = RangesFor( range.PageSlot );
		if ( !page.Draws.Add( range ) ) return;
		var end = range.FirstIndex + range.IndexCount;
		page.DrawBoundaries.Add( range.FirstIndex );
		page.DrawBoundaries.Add( end );

		var first = page.AtOrBefore( range.FirstIndex );
		var last = page.AtOrBefore( end );
		if ( first >= 0 ) Check( page.Claims.Values[first], range );
		if ( last >= 0 && last != first ) Check( page.Claims.Values[last], range );

		void Check( Entry entry, in Range draw )
		{
			if ( entry.Overlapped || !Overlaps( draw, entry.Range ) ) return;
			if ( entry.State is State.Building or State.Built )
			{
				entry.Overlapped = true;
				OverlapsKept++;
			}
			else if ( entry.State is State.Uploaded or State.Published ) OverlapsLate++;
		}
	}

	/// <summary>Stop publishing runs for retired draw records, without changing the runs in-flight frames can read.</summary>
	internal void ForgetDraws( HashSet<uint> draws )
	{
		lock ( gate )
		{
			Predicate<uint> retired = draws.Contains;
			foreach ( var entry in entries.Values ) entry.Draws.RemoveAll( retired );
			foreach ( var waiting in waitingDraws.Values ) waiting.RemoveAll( retired );
		}
	}

	/// <summary>Clear the old mappings before a retired draw record's slot is reused for a different range.</summary>
	internal void ClearDraws( List<uint> draws )
	{
		lock ( gate )
		{
			foreach ( var draw in draws )
			{
				if ( draw < runs.Size / RunBytes ) runs.Clear( draw * (long)RunBytes, RunBytes );
				if ( draw < corners.Size / CornerRunBytes ) corners.Clear( draw * (long)CornerRunBytes, CornerRunBytes );
			}
		}
	}

	/// <summary>Reclaim records and clear draw mappings before the index page slot is reused. Returns false while a build or upload still needs the page.</summary>
	public bool TryForgetPage( int slot )
	{
		lock ( gate )
		{
			foreach ( var (range, entry) in entries )
			{
				if ( range.PageSlot == slot && entry.State is State.Building or State.Built or State.Uploaded ) return false;
			}

			foreach ( var range in entries.Keys.Where( r => r.PageSlot == slot ).ToList() )
			{
				if ( !entries.Remove( range, out var entry ) || entry.State != State.Published ) continue;
				foreach ( var draw in entry.Draws ) ClearRun( draw );
				if ( entry.Records > 0 ) FreeRecords( (int)(entry.Global / PageRecords), (int)entry.First, (int)entry.Records );
			}

			foreach ( var range in waitingDraws.Keys.Where( r => r.PageSlot == slot ).ToList() ) waitingDraws.Remove( range );
			pageRanges.Remove( slot );
			return true;
		}
	}

	/// <summary>A forgotten range's records go back for reuse, merged with free ones beside them. Under the gate.</summary>
	void FreeRecords( int page, int first, int count )
	{
		// The page being filled goes at the next frame's start instead (BeginFrame), on the thread that fills it
		pageLive[page] -= count;
		if ( pageLive[page] == 0 && page != pageIndex )
		{
			ReleasePage( page );
			return;
		}

		var i = 0;
		while ( i < freeRecords.Count && (freeRecords[i].Page, freeRecords[i].First).CompareTo( (page, first) ) < 0 ) i++;
		freeRecords.Insert( i, (page, first, count) );
		if ( i + 1 < freeRecords.Count && freeRecords[i + 1].Page == page && first + count == freeRecords[i + 1].First )
		{
			freeRecords[i] = (page, first, count + freeRecords[i + 1].Count);
			freeRecords.RemoveAt( i + 1 );
		}

		if ( i > 0 && freeRecords[i - 1].Page == page && freeRecords[i - 1].First + freeRecords[i - 1].Count == first )
		{
			freeRecords[i - 1] = (page, freeRecords[i - 1].First, freeRecords[i - 1].Count + freeRecords[i].Count);
			freeRecords.RemoveAt( i );
		}
	}

	/// <summary>Release an empty page under the gate. Trim trailing slots so per-view meshlet bitsets can shrink.</summary>
	void ReleasePage( int index )
	{
		gpu.Destroy( pages[index] );
		pages[index] = default;
		freeRecords.RemoveAll( r => r.Page == index );
		while ( pages.Count > 0 && !pages[^1].IsValid )
		{
			pages.RemoveAt( pages.Count - 1 );
			pageLive.RemoveAt( pageLive.Count - 1 );
		}

		PagesReleased++;
	}

	/// <summary>Take the first free range that fits under the gate, or return (-1, 0). The upload is submitted after any earlier reads.</summary>
	(int Page, int First) TakeRecords( int count )
	{
		for ( int i = 0; i < freeRecords.Count; i++ )
		{
			var (page, first, free) = freeRecords[i];
			if ( free < count ) continue;
			if ( free == count ) freeRecords.RemoveAt( i );
			else freeRecords[i] = (page, first + count, free - count);
			ReusedRecords += count;
			return (page, first);
		}

		return (-1, 0);
	}

	/// <summary>
	/// At a frame's start, on the thread that records it: publish rewrites old enough to be safe, then upload built ranges
	/// within the frame's budget (what <paramref name="uploads"/> leaves the meshlets, if given), in a list of its own
	/// submitted ahead of the frame's.
	/// </summary>
	public void BeginFrame( UploadBudget uploads = null )
	{
		frame++;
		lock ( gate )
		{
			if ( pageIndex >= 0 && pageLive[pageIndex] == 0 )
			{
				ReleasePage( pageIndex );
				(page, pageIndex, pageSlot, pageUsed) = (default, -1, -1, PageRecords);
			}

			runs.FreeRetired( (long)gpu.FrameNumber, (long)GpuDrivenTables.RetiredFrames );
			corners.FreeRetired( (long)gpu.FrameNumber, (long)GpuDrivenTables.RetiredFrames );

			for ( int i = uploaded.Count - 1; i >= 0; i-- )
			{
				var entry = uploaded[i];
				if ( frame - entry.UploadedFrame < PublishDelay ) continue;
				entry.State = State.Published;
				foreach ( var draw in entry.Draws ) WriteRun( draw, entry );
				Published++;
				Meshlets += entry.Set.Meshlets.Length;
				Triangles += entry.Set.Triangles;
				if ( entry.Source.Format == IndexFormat.UInt16 ) Triangles16 += entry.Set.Triangles;
				entry.Set.DropIndices();
				entry.Set = null;
				entry.Local = null;
				entry.Corners = null;
				entry.Source = null;
				uploaded.RemoveAt( i );
			}
		}

		if ( built.IsEmpty && waiting is null ) return;
		using var zone = Zones.MeshletUpload.Start();
		CommandList list = null;
		long bytes = 0;
		var most = uploads?.Room( UploadUse.Meshlets ) ?? UploadBudget;
		while ( bytes < most )
		{
			var entry = waiting;
			waiting = null;
			if ( entry is null )
			{
				if ( !built.TryDequeue( out entry ) ) break;
				lock ( gate ) Built++;
			}

			// Not built, or a draw over part of its range registered meanwhile: its indices stay as they are, drawn whole
			bool overlapped;
			lock ( gate ) overlapped = entry.Overlapped;
			if ( entry.Set is not { } set || overlapped )
			{
				lock ( gate ) entry.State = State.None;
				if ( overlapped ) FreeStaging( entry );
				continue;
			}

			// Keep ranges whole. An oversized range may upload first so it cannot block the queue.
			var estimate = (entry.StagingBytes > 0 ? entry.StagingBytes : (set.InPlace ? 0 : set.IndexCount * 4L) + set.Meshlets.Length * (long)MeshletSet.RecordBytes)
				+ (entry.Local is not null ? set.Meshlets.Length * (long)LocalRecordBytes : 0);
			if ( uploads is not null ? !uploads.Admits( UploadUse.Meshlets, bytes, estimate ) : bytes > 0 && bytes + estimate > most )
			{
				waiting = entry;
				break;
			}

			if ( list is null )
			{
				list = gpu.BeginCommandList( QueueType.Graphics, "Meshlet uploads" );

				// After every earlier submission's reads of the pages
				list.Barrier( PipelineStage.AllCommands, MemoryAccess.IndexRead | MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			}

			var s = entry.Source;
			var range = entry.Range;
			var staging = entry.Staging;
			if ( !set.InPlace )
			{
				if ( staging.IsValid )
				{
					list.CopyBuffer( staging, 0, s.IndexPage, range.FirstIndex * (s.Format == IndexFormat.UInt32 ? 4L : 2L), entry.IndexBytes );
					bytes += entry.IndexBytes;
				}
				else if ( s.Format == IndexFormat.UInt32 )
				{
					list.UpdateBuffer<uint>( s.IndexPage, set.IndexSpan, range.FirstIndex * 4L );
					bytes += set.IndexCount * 4L;
				}
				else
				{
					var narrow = new ushort[set.IndexCount];
					var indices = set.IndexSpan;
					for ( int k = 0; k < narrow.Length; k++ ) narrow[k] = (ushort)indices[k];
					list.UpdateBuffer<ushort>( s.IndexPage, narrow, range.FirstIndex * 2L );
					bytes += narrow.Length * 2L;
				}
			}

			int target, first;
			lock ( gate ) (target, first) = LocalData ? (-1, 0) : TakeRecords( set.Records );
			if ( target < 0 && pageUsed + set.Records > PageRecords )
			{
				var size = PageRecords * (long)(MeshletSet.RecordBytes + (LocalData ? LocalRecordBytes : 0));
				page = gpu.CreateBuffer( new BufferInfo { Size = size, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Borealis meshlet page" } );
				lock ( gate )
				{
					pageIndex = pages.FindIndex( p => !p.IsValid );
					if ( pageIndex < 0 )
					{
						pageIndex = pages.Count;
						pages.Add( page );
						pageLive.Add( 0 );
					}
					else pages[pageIndex] = page;
				}

				pageSlot = gpu.BindlessIndex( page );
				pageUsed = 0;
			}

			var appended = target < 0;
			if ( appended ) (target, first) = (pageIndex, pageUsed);
			BufferHandle into;
			lock ( gate ) into = pages[target];
			var recordBytes = set.Records * (long)MeshletSet.RecordBytes;
			if ( staging.IsValid ) list.CopyBuffer( staging, (entry.IndexBytes + 3) & ~3L, into, first * (long)MeshletSet.RecordBytes, recordBytes );
			else
			{
				list.UpdateBuffer<MeshletRecord>( into, set.Meshlets, first * (long)MeshletSet.RecordBytes );
				if ( set.Lod is { } lod ) list.UpdateBuffer<MeshletLodRecord>( into, lod, (first + set.Meshlets.Length) * (long)MeshletSet.RecordBytes );
			}
			bytes += recordBytes;
			if ( entry.Local is { } local ) bytes += UploadLocal( list, set, local, s.Format == IndexFormat.UInt32, entry );
			if ( entry.Corners is { } table ) bytes += UploadCorners( list, table, entry );

			FreeStaging( entry );

			lock ( gate )
			{
				entry.PageSlot = (uint)(appended ? pageSlot : gpu.BindlessIndex( into ));
				entry.First = (uint)first;
				entry.Count = (uint)set.Meshlets.Length;
				entry.Records = (uint)set.Records;
				entry.Global = (uint)(target * PageRecords + first);
				pageLive[target] += set.Records;
				entry.State = State.Uploaded;
				entry.UploadedFrame = frame;
				uploaded.Add( entry );
			}

			if ( appended ) pageUsed += set.Records;
		}

		uploads?.Charge( UploadUse.Meshlets, bytes );
		if ( list is null ) return;
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.IndexRead | MemoryAccess.ShaderRead );
		gpu.Submit( list );
	}

	/// <summary>
	/// A range's local triangles and vertices into a data page with room for them (vertices in the range's index size), and
	/// each meshlet's local record after its page's records. Bytes uploaded.
	/// </summary>
	long UploadLocal( CommandList list, MeshletSet set, MeshletLocal local, bool wide, Entry entry )
	{
		var triangleBytes = local.Triangles.Length * 4L;
		var vertexBytes = (local.Vertices.Length * (wide ? 4L : 2L) + 3) & ~3L;
		if ( dataUsed + triangleBytes + vertexBytes > DataPageBytes ) CreateDataPage();

		var trianglesAt = dataUsed;
		var verticesAt = dataUsed + triangleBytes;
		if ( entry.Staging.IsValid )
		{
			if ( triangleBytes > 0 ) list.CopyBuffer( entry.Staging, entry.LocalTrianglesAt, dataPage, trianglesAt, triangleBytes );
			if ( entry.LocalVertexBytes > 0 ) list.CopyBuffer( entry.Staging, entry.LocalVerticesAt, dataPage, verticesAt, entry.LocalVertexBytes );
		}
		else if ( wide )
		{
			list.UpdateBuffer<uint>( dataPage, local.Triangles, trianglesAt );
			list.UpdateBuffer<uint>( dataPage, local.Vertices, verticesAt );
		}
		else
		{
			list.UpdateBuffer<uint>( dataPage, local.Triangles, trianglesAt );
			var narrow = new ushort[(int)(vertexBytes / 2)];
			for ( int k = 0; k < local.Vertices.Length; k++ ) narrow[k] = (ushort)local.Vertices[k];
			list.UpdateBuffer<ushort>( dataPage, narrow, verticesAt );
		}

		dataUsed += triangleBytes + vertexBytes;

		var records = new MeshletLocalRecord[set.Meshlets.Length];
		for ( int m = 0; m < set.Meshlets.Length; m++ )
		{
			records[m] = new MeshletLocalRecord
			{
				Data = (uint)dataSlot,
				Triangles = (uint)(trianglesAt + set.Meshlets[m].FirstTriangle * 4L),
				Vertices = (uint)(verticesAt + local.FirstVertex[m] * (wide ? 4L : 2L)),
				VertexCount = (uint)local.VertexCount[m],
			};
		}

		list.UpdateBuffer<MeshletLocalRecord>( page, records, PageRecords * (long)MeshletSet.RecordBytes + pageUsed * (long)LocalRecordBytes );
		return triangleBytes + vertexBytes + records.Length * (long)LocalRecordBytes;
	}

	/// <summary>
	/// A range's first-corner table into a data page with room for it, and where it went in the entry for its corner runs.
	/// Bytes uploaded.
	/// </summary>
	long UploadCorners( CommandList list, MeshletCorners table, Entry entry )
	{
		var bytes = table.Words.Length * 4L;
		if ( dataUsed + bytes > DataPageBytes ) CreateDataPage();

		if ( entry.Staging.IsValid ) list.CopyBuffer( entry.Staging, entry.CornersAt, dataPage, dataUsed, bytes );
		else list.UpdateBuffer<uint>( dataPage, table.Words, dataUsed );
		lock ( gate )
		{
			entry.CornerSlot = (uint)dataSlot + 1;
			entry.CornerAt = (uint)dataUsed;
			(entry.CornerLow, entry.CornerSpan) = (table.Low, table.Span);
			CornerTableBytes += bytes;
		}

		dataUsed += bytes;
		return bytes;
	}

	void CreateDataPage()
	{
		dataPage = gpu.CreateBuffer( new BufferInfo { Size = DataPageBytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Borealis meshlet data page" } );
		dataPages.Add( dataPage );
		dataSlot = gpu.BindlessIndex( dataPage );
		dataUsed = 0;
	}

	void WriteRun( uint draw, Entry entry )
	{
		// Each table's own copy first, then the GPU's in an order a frame in flight can read between.
		// The corner run first, its slot last: a resolve finds no table until it's whole. The lowest first corner and the
		// span in one write: compaction, which reads them together, sees both or neither
		if ( entry.CornerSpan != 0 )
		{
			var cornerAt = draw * (long)CornerRunBytes;
			if ( cornerAt + CornerRunBytes > corners.Size || !corners.Buffer.IsValid ) GrowCorners( cornerAt + CornerRunBytes );
			var own = MemoryMarshal.Cast<byte, uint>( corners.Own( cornerAt, CornerRunBytes ) );
			own[0] = entry.CornerSlot;
			own[1] = entry.CornerAt;
			own[2] = entry.CornerLow;
			own[3] = entry.CornerSpan;

			var corner = MemoryMarshal.Cast<byte, uint>( corners.Mapped( cornerAt, CornerRunBytes ) );
			corner[1] = own[1];
			Volatile.Write( ref MemoryMarshal.Cast<uint, ulong>( corner )[1], MemoryMarshal.Cast<uint, ulong>( own )[1] );
			Thread.MemoryBarrier();
			Volatile.Write( ref corner[0], own[0] );
		}

		var at = draw * (long)RunBytes;
		if ( at + RunBytes > runs.Size ) GrowRuns( at + RunBytes );
		MemoryMarshal.AsRef<MeshletRun>( runs.Own( at, RunBytes ) ) = new MeshletRun { Page = entry.PageSlot, First = entry.First, Global = entry.Global, Count = entry.Count };
		ref var run = ref MemoryMarshal.AsRef<MeshletRun>( runs.Mapped( at, RunBytes ) );

		// The count last: a cull reading in between sees no meshlets rather than a wrong page
		run.Page = entry.PageSlot;
		run.First = entry.First;
		run.Global = entry.Global;
		Thread.MemoryBarrier();
		Volatile.Write( ref run.Count, entry.Count );
	}

	/// <summary>Clear the run under the gate before reusing its draw record slot. The next draw must see no meshlets until its own run is published.</summary>
	void ClearRun( uint draw )
	{
		var at = draw * (long)RunBytes;
		if ( runs.Buffer.IsValid && at + RunBytes <= runs.Size )
		{
			runs.Own( at, RunBytes ).Clear();

			// The count first: a cull reading in between sees no meshlets
			ref var run = ref MemoryMarshal.AsRef<MeshletRun>( runs.Mapped( at, RunBytes ) );
			Volatile.Write( ref run.Count, 0 );
			Thread.MemoryBarrier();
			run = default;
		}

		var cornerAt = draw * (long)CornerRunBytes;
		if ( corners.Buffer.IsValid && cornerAt + CornerRunBytes <= corners.Size )
		{
			corners.Own( cornerAt, CornerRunBytes ).Clear();

			// Its slot first: a resolve finds no table without one
			var corner = MemoryMarshal.Cast<byte, uint>( corners.Mapped( cornerAt, CornerRunBytes ) );
			Volatile.Write( ref corner[0], 0 );
			Thread.MemoryBarrier();
			corner.Clear();
		}
	}

	/// <summary>Every meshlet's index is below this: what a view's meshlet bits must hold.</summary>
	public int MeshletCapacity
	{
		get
		{
			lock ( gate ) return pages.Count * PageRecords;
		}
	}

	void GrowRuns( long needed ) => runs.Grow( needed, runs.Size, (long)gpu.FrameNumber );

	void GrowCorners( long needed ) => corners.Grow( needed, corners.Size, (long)gpu.FrameNumber );

	public void Dispose()
	{
		// Queued builds are cancelled. Workers that outlive the bounded wait hold the device and free their own staging.
		lifetime.Close();
		lock ( gate )
		{
			drained = true;
			if ( waiting is not null ) FreeStaging( waiting );
			waiting = null;
			while ( built.TryDequeue( out var entry ) )
			{
				FreeStaging( entry );
			}
		}

		foreach ( var p in pages )
		{
			if ( p.IsValid ) gpu.Destroy( p );
		}

		pages.Clear();
		pageLive.Clear();
		foreach ( var p in dataPages ) gpu.Destroy( p );
		dataPages.Clear();
		runs.Dispose();
		corners.Dispose();
	}
}
