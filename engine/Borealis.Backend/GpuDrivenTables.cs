using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using Borealis.Source2.Models;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Geometry records use byte offsets. <see cref="FirstIndex"/> is in indices, and a zero <see cref="PositionsRecord"/>
/// means no positions-only copy. Draws that share vertices (<see cref="SharedVertices"/>) have a record each in
/// <see cref="Shared"/>, the first of them <see cref="GeometryRecord"/>.
/// </summary>
internal readonly record struct PooledGeometry( uint GeometryRecord, BufferHandle IndexPage, int IndexPageSlot, uint FirstIndex, IndexFormat IndexFormat, uint PositionsRecord = 0, int VertexCount = 0, int PositionPage = -1, long PositionOffset = 0, SharedGeometry Shared = null )
{
	/// <summary>A range of its indices (<paramref name="firstIndex"/> from its first) over its vertices, as the meshlet and LOD stores key it.</summary>
	public Meshlets.MeshletStore.Range Range( uint firstIndex, uint indexCount, int baseVertex )
	{
		var (first, offset) = Shared?.Positions( baseVertex ) ?? (0, PositionOffset);
		return new( IndexPageSlot, FirstIndex + firstIndex, indexCount, baseVertex - first, PositionPage, offset );
	}

	/// <summary>The geometry record of a draw at a base vertex.</summary>
	public uint RecordAt( int baseVertex ) => Shared is null ? GeometryRecord : Shared.Record( baseVertex );
}

/// <summary>
/// Draws that share vertices in the pages (<see cref="SharedVertices"/>), numbered apart: each copy's geometry record, whose
/// streams start its first vertex's bytes before the copy's own, and where the positions it shares are.
/// </summary>
internal sealed class SharedGeometry( SharedVertices vertices, uint[] records, long[] positions )
{
	/// <summary>The geometry record of the copy a draw at <paramref name="baseVertex"/> draws.</summary>
	public uint Record( int baseVertex ) => records[vertices.CopyOf( baseVertex )];

	/// <summary>The first vertex of the copy a draw at <paramref name="baseVertex"/> draws, and the byte its page has that vertex's position at: the same for every copy of a prop.</summary>
	public (int First, long Offset) Positions( int baseVertex )
	{
		var copy = vertices.CopyOf( baseVertex );
		return (vertices.Copies[copy].First, positions[copy]);
	}
}

/// <summary>
/// Recording threads acquire locks in order from owner draws to draw records, then the table and device.
/// The callbacks passed to Material and FragmentsOf run outside those locks.
/// </summary>
internal sealed class GpuDrivenTables : IDisposable
{
	/// <summary>Vertex pages: within every device's storage buffer range; larger buffers get one of their own.</summary>
	public const int VertexPageSize = 8 << 20;

	/// <summary>Index pages: one multi-draw per page per bucket, so few pages means few draws.</summary>
	public const int IndexPageSize = 32 << 20;

	public const int InstanceStride = InstanceRecord.Size;
	public const int DrawStride = DrawRecord.Size;
	public const int CommandStride = 20;

	/// <summary>Keep replaced buffers alive until command lists that reference them have been submitted.</summary>
	public const ulong RetiredFrames = 4;

	/// <summary>Bytes of a geometry record before its attributes: one bit per semantic.</summary>
	const int MaskBytes = GeometryRecord.Size;

	readonly Device gpu;
	readonly object pagesLock = new();
	readonly List<BufferHandle> owned = new();

	sealed class Page
	{
		public BufferHandle Buffer;
		public int Slot;
		public long Size;
		public long Used;

		/// <summary>
		/// Where meshes' own data must stop: the page's end, less an index page's generated levels, which fill it from the end
		/// down (<see cref="TryAddLevelIndices"/>).
		/// </summary>
		public long Limit;

		/// <summary>Bytes an index page keeps free for the levels its meshes may get (<see cref="AddIndices"/>), less levels placed since.</summary>
		public long Reserved;

		/// <summary>Bytes of meshes' data still held (<see cref="ReleaseRange"/>): an empty page that's no longer filled goes.</summary>
		public long Live;
	}

	/// <summary>
	/// Per-load pages for vertices or a single index format. Smaller meshes can still use space left in older pages.
	/// </summary>
	sealed class Filling
	{
		public Page Current;
		public readonly List<Page> Spare = new();

		/// <summary>The size of the next page of this kind (0 before the load's first): each is twice the last, up to a full page.</summary>
		public long Next;
	}

	/// <summary>Most part-filled pages a kind keeps filling; past it the fullest is dropped.</summary>
	const int MaxSparePages = 8;

	/// <summary>Bytes a part-filled page must have free to be filled later.</summary>
	const long MinSpareBytes = 64 << 10;

	/// <summary>
	/// Start index pages proportionally larger because each page adds a multi-draw per bucket. Vertex pages are bound
	/// together.
	/// </summary>
	const int FirstVertexPageDivisor = 32, FirstIndexPageDivisor = 8;

	readonly Filling vertexFilling = new();
	readonly Dictionary<IndexFormat, Filling> indexFilling = new();
	readonly Dictionary<int, Page> indexPagesBySlot = new();
	readonly Dictionary<int, Page> vertexPagesBySlot = new();

	// Pages whose meshes have all gone, freed once the meshlet and LOD stores have nothing in flight for them (FreeEmptyPages)
	readonly List<Page> emptyPages = new();
	long pageBytes, levelBytes;

	/// <summary>
	/// Live records keep their offsets as the table grows. Earlier command lists may still reference the old buffer and
	/// its bindless slot.
	/// </summary>
	sealed class Table( GpuDrivenTables owner, Device gpu, string name, int initial )
	{
		readonly GrowingTable table = new( gpu, name, initial );
		public long Used;

		public BufferHandle Buffer => table.Buffer;
		public int Slot => table.Slot;

		public uint Append( ReadOnlySpan<byte> record, Stack<uint> free = null )
		{
			lock ( this )
			{
				if ( free is not null && free.TryPop( out var reused ) )
				{
					table.Write( reused, record );
					return reused;
				}

				var aligned = (record.Length + 15) & ~15;
				if ( table.Buffer.IsValid == false || Used + aligned > table.Size ) Grow( Used + aligned );
				var offset = Used;
				table.Write( offset, record );
				Used += aligned;
				return (uint)offset;
			}
		}

		/// <summary>Read back records appended earlier, at <paramref name="offset"/>.</summary>
		public void Read( uint offset, Span<byte> record )
		{
			lock ( this ) table.Read( offset, record );
		}

		/// <summary>Write over records appended earlier, at <paramref name="offset"/> (a released run, reused).</summary>
		public void Write( uint offset, ReadOnlySpan<byte> record )
		{
			lock ( this ) table.Write( offset, record );
		}

		void Grow( long needed )
		{
			table.Grow( needed, Used, (long)gpu.FrameNumber );
			Interlocked.Increment( ref owner.generation );
		}

		/// <summary>Free the buffers it grew out of <see cref="RetiredFrames"/> frames or more ago: what was recorded with them has been submitted.</summary>
		public void FreeRetired()
		{
			if ( table.Retired == 0 ) return;
			lock ( this ) table.FreeRetired( (long)gpu.FrameNumber, (long)RetiredFrames );
		}

		public void Dispose() => table.Dispose();
	}

	readonly Table geometry, draws, materials, fragments, lighting;
	readonly Dictionary<(int Page, long Offset, VertexLayout Layout, int Count), uint> geometryRecords = new();
	// Recording threads look up records without locking. Inserts lock the material records or the draw key's shard.
	readonly DrawRecordIndex drawRecords = new();
	readonly System.Collections.Concurrent.ConcurrentDictionary<MaterialRecordKey, uint> materialRecords = new();

	/// <summary>A material record: per material and its version, stage, and the attribute values its constants read.</summary>
	internal readonly record struct MaterialRecordKey( GpuMaterial Material, int Version, ShaderStage Stage, bool UncompressedTangentFrame, int Attributes );

	public GpuDrivenTables( Device gpu )
	{
		this.gpu = gpu;
		FrameSlots = Math.Max( 3, gpu.FramesInFlight + 1 );
		uploads = new( FrameSlots );
		cullRegions = new( 1 );
		geometry = new Table( this, gpu, "Borealis GPU-driven geometry", 1 << 20 );
		draws = new Table( this, gpu, "Borealis GPU-driven draws", 1 << 20 );
		materials = new Table( this, gpu, "Borealis GPU-driven materials", 1 << 20 );
		fragments = new Table( this, gpu, "Borealis GPU-driven fragments", 1 << 20 );
		lighting = new Table( this, gpu, "Borealis GPU-driven lighting", 1 << 16 );

		// Made now, so their slots exist before any frame reads them; lighting record 0 is no lighting
		geometry.Append( new byte[16] );
		draws.Append( new byte[DrawStride] );
		materials.Append( new byte[16] );
		fragments.Append( new byte[FragmentStride] );
		lighting.Append( new byte[LightingStride] );
	}

	/// <summary>The lighting table's buffer now, for tests.</summary>
	internal BufferHandle LightingBuffer => lighting.Buffer;

	/// <summary>The tables' slots in the raw buffer array, as <c>BorealisGpuDriven_t</c> wants them after the instances'.</summary>
	public (int Geometry, int Draws, int Materials, int Lighting) Slots => (geometry.Slot, draws.Slot, materials.Slot, lighting.Slot);

	int generation;

	/// <summary>
	/// A new buffer can contain offsets beyond its predecessor. Refresh the bindless slots before drawing if the
	/// generation changes.
	/// </summary>
	public int Generation => Volatile.Read( ref generation );

	/// <summary>Draw records appended so far: what the meshlet run table has to cover (<see cref="Meshlets.MeshletStore.RunSlotCovering"/>).</summary>
	public long DrawRecords
	{
		get
		{
			lock ( draws ) return draws.Used / DrawStride;
		}
	}

	/// <summary>
	/// GPU-driven draws read the baked lighting block (48 bytes) followed by the light probe volume block (112 bytes).
	/// </summary>
	public const int LightingStride = LightingRecord.Size;

	// Found without a lock, as draw records are; added to under lightingLock
	readonly System.Collections.Concurrent.ConcurrentDictionary<byte[], uint> lightingRecords = new( LightingComparer.Instance );
	readonly object lightingLock = new();

	// By contents, also looked up by a span (a record built on the stack), so finding a known record allocates nothing
	sealed class LightingComparer : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
	{
		public static readonly LightingComparer Instance = new();
		public bool Equals( byte[] a, byte[] b ) => a.AsSpan().SequenceEqual( b );
		public int GetHashCode( byte[] bytes ) => GetHashCode( bytes.AsSpan() );
		public bool Equals( ReadOnlySpan<byte> a, byte[] b ) => a.SequenceEqual( b );
		public byte[] Create( ReadOnlySpan<byte> bytes ) => bytes.ToArray();

		public int GetHashCode( ReadOnlySpan<byte> bytes )
		{
			var hash = new HashCode();
			hash.AddBytes( bytes );
			return hash.ToHashCode();
		}
	}

	/// <summary>
	/// Deduplicate lighting by constant-buffer contents, treating missing buffers as zero. The draw flags store the
	/// offset in 16-byte units, with zero reserved for the all-zero record.
	/// </summary>
	public uint Lighting( byte[] baked, byte[] probe )
	{
		if ( baked is null && probe is null ) return 0;
		Span<byte> record = stackalloc byte[LightingStride];
		record.Clear();
		baked?.AsSpan( 0, Math.Min( baked.Length, LightingRecord.ProbeVolumeWorldToLocalOffset ) ).CopyTo( record );
		probe?.AsSpan( 0, Math.Min( probe.Length, LightingRecord.Size - LightingRecord.ProbeVolumeWorldToLocalOffset ) ).CopyTo( record[LightingRecord.ProbeVolumeWorldToLocalOffset..] );
		var known = lightingRecords.GetAlternateLookup<ReadOnlySpan<byte>>();
		if ( known.TryGetValue( record, out var found ) ) return found;
		lock ( lightingLock )
		{
			if ( !known.TryGetValue( record, out var index ) ) known[record] = index = lighting.Append( record ) / 16;
			return index;
		}
	}
	/// <summary>Bytes of the tables, for reports.</summary>
	public (long Geometry, long Draws, long Materials, long Pages) Bytes
	{
		get
		{
			lock ( pagesLock ) return (geometry.Used, draws.Used, materials.Used, pageBytes);
		}
	}

	/// <summary>Released bytes count as holes until the page is freed, including bytes on empty pages awaiting release.</summary>
	public PageCensus Census()
	{
		lock ( pagesLock )
		{
			var census = new PageCensus();
			Count( ref census, vertexPagesBySlot, vertices: true, emptyPages );
			Count( ref census, indexPagesBySlot, vertices: false, emptyPages );
			return census;
		}

		static void Count( ref PageCensus census, Dictionary<int, Page> pages, bool vertices, List<Page> waiting )
		{
			foreach ( var page in pages.Values )
			{
				var holes = Math.Max( page.Used - Math.Max( page.Live, 0 ), 0 );
				census.Pages++;
				census.PageBytes += page.Size;
				census.UsedBytes += page.Used;
				census.LiveBytes += Math.Max( page.Live, 0 );
				census.LevelBytes += page.Size - page.Limit;
				if ( vertices ) census.VertexHoleBytes += holes;
				else census.IndexHoleBytes += holes;
				// Waiting to be freed only once it's queued: a page filled with nothing yet (an empty first mesh) is held
				if ( page.Live <= 0 && waiting.Contains( page ) )
				{
					census.EmptyPages++;
					census.EmptyHoleBytes += holes;
				}
				else if ( holes > 0 )
				{
					census.PagesWithHoles++;
					var dead = (double)holes / page.Used;
					if ( dead > census.WorstHoleFraction ) (census.WorstHoleFraction, census.WorstHolePageBytes) = (dead, page.Size);
				}
			}
		}
	}

	/// <summary>What the geometry pages hold (<see cref="Census"/>).</summary>
	public struct PageCensus
	{
		/// <summary>Vertex and index pages, and their bytes.</summary>
		public int Pages;

		/// <inheritdoc cref="Pages"/>
		public long PageBytes;

		/// <summary>Bytes filled so far (up to each page's fill point), and of those, bytes of meshes still held.</summary>
		public long UsedBytes;

		/// <inheritdoc cref="UsedBytes"/>
		public long LiveBytes;

		/// <summary>Bytes index pages give generated levels, from their ends down.</summary>
		public long LevelBytes;

		/// <summary>Bytes of released ranges in vertex and in index pages: dead until the page empties, including pages already empty and waiting to go.</summary>
		public long VertexHoleBytes;

		/// <inheritdoc cref="VertexHoleBytes"/>
		public long IndexHoleBytes;

		/// <summary>Pages no mesh holds any more, queued to be freed (<see cref="FreeEmptyPages"/>).</summary>
		public int EmptyPages;

		/// <summary>Pages still held with released ranges in them, the largest dead share of one's filled bytes, and that page's size.</summary>
		public int PagesWithHoles;

		/// <inheritdoc cref="PagesWithHoles"/>
		public double WorstHoleFraction;

		/// <inheritdoc cref="PagesWithHoles"/>
		public long WorstHolePageBytes;

		/// <summary>Holes in pages waiting to be freed (all their filled bytes).</summary>
		public long EmptyHoleBytes;

		/// <summary>Holes in pages still held: what reusing interior ranges could get back.</summary>
		public readonly long HeldHoleBytes => VertexHoleBytes + IndexHoleBytes - EmptyHoleBytes;

		/// <inheritdoc/>
		public override readonly string ToString() => $"{Pages} pages {PageBytes >> 20} MiB, filled {UsedBytes >> 20} MiB, live {LiveBytes >> 20} MiB, levels {LevelBytes >> 20} MiB; holes {(VertexHoleBytes + IndexHoleBytes) >> 20} MiB (vertices {VertexHoleBytes >> 20}, indices {IndexHoleBytes >> 20}), {HeldHoleBytes >> 20} MiB in {PagesWithHoles} pages still held (worst {WorstHoleFraction:P0} of a {WorstHolePageBytes >> 20} MiB page), {EmptyPages} empty pages waiting";
	}

	/// <summary>
	/// Reserve this fraction of the eligible index bytes for generated LODs on the same index page.
	/// </summary>
	public float LevelRoom { get; set; }

	/// <summary>Start each load with small pages and double subsequent allocations up to the normal page size.</summary>
	public bool SmallFirstPages { get; set; } = true;

	/// <summary>Bytes index pages still keep free for levels, and bytes of levels placed, for reports.</summary>
	public (long Room, long Used) LevelBytes
	{
		get
		{
			lock ( pagesLock )
			{
				long room = 0;
				foreach ( var page in indexPagesBySlot.Values ) room += page.Reserved;
				return (room, levelBytes);
			}
		}
	}

	/// <summary>
	/// The index pages, for reports: their bytes in all, of which meshes' indices and generated levels, and each page's
	/// meshes, levels and size in MB.
	/// </summary>
	public string DescribeIndexPages()
	{
		lock ( pagesLock )
		{
			long size = 0, meshes = 0, levels = 0;
			var pages = new List<string>();
			foreach ( var page in indexPagesBySlot.Values )
			{
				size += page.Size;
				meshes += page.Used;
				levels += page.Size - page.Limit;
				pages.Add( $"{page.Used / 1048576.0:0.0}+{(page.Size - page.Limit) / 1048576.0:0.0}/{page.Size / 1048576.0:0.0}" );
			}

			return $"index pages {size / 1048576.0:0.0} MB (meshes {meshes / 1048576.0:0.0}, levels {levels / 1048576.0:0.0}): {string.Join( ", ", pages )}";
		}
	}

	/// <summary>
	/// Allocate generated indices from the end of their mesh's index page. The caller must write them before submitting
	/// draws that use them.
	/// </summary>
	public bool TryAddLevelIndices( int slot, IndexFormat format, int bytes, out BufferHandle page, out uint firstIndex )
	{
		lock ( pagesLock )
		{
			page = default;
			firstIndex = 0;
			if ( !indexPagesBySlot.TryGetValue( slot, out var found ) ) return false;
			var aligned = (bytes + 15) & ~15;
			if ( found.Limit - aligned < found.Used ) return false;
			found.Limit -= aligned;
			found.Reserved = Math.Max( found.Reserved - aligned, 0 );
			levelBytes += aligned;
			page = found.Buffer;
			firstIndex = (uint)(found.Limit / (format == IndexFormat.UInt32 ? 4 : 2));
			return true;
		}
	}

	//
	// Geometry, at load
	//

	/// <summary>Put a mesh's vertex buffer in a page: its page's slot and its byte offset there.</summary>
	public (int Slot, long Offset) AddVertices( ReadOnlySpan<byte> data )
	{
		var stream = AddVertexStream( data );
		return (stream.Slot, stream.Offset);
	}

	/// <summary>Upload a vertex stream usable by both CPU-driven bindings and GPU-driven vertex pulling.</summary>
	public (BufferHandle Buffer, long Offset, int Slot) AddVertexStream( ReadOnlySpan<byte> data )
	{
		lock ( pagesLock )
		{
			var page = Place( vertexFilling, data.Length, VertexPageSize, BufferUsage.Storage | BufferUsage.Vertex, "Borealis vertex page" );
			var offset = page.Used;
			if ( data.Length > 0 ) gpu.WriteBuffer( page.Buffer, data, offset );
			page.Used = (offset + data.Length + 15) & ~15;
			page.Live += (data.Length + 15) & ~15;
			vertexPagesBySlot[page.Slot] = page;
			return (page.Buffer, offset, page.Slot);
		}
	}

	/// <summary>Upload indices and reserve space in the same page for generated levels.</summary>
	public (BufferHandle Page, int Slot, uint FirstIndex) AddIndices( ReadOnlySpan<byte> data, IndexFormat format, int rangeBytes = 0 )
	{
		lock ( pagesLock )
		{
			var room = LevelRoom > 0 ? ((long)(rangeBytes * (double)LevelRoom) + 15) & ~15L : 0;
			if ( !indexFilling.TryGetValue( format, out var filling ) ) indexFilling[format] = filling = new Filling();
			var page = Place( filling, data.Length, IndexPageSize, BufferUsage.Index | BufferUsage.Storage, $"Borealis index page {format}", room );
			page.Reserved += room;
			indexPagesBySlot[page.Slot] = page;
			var offset = page.Used;
			if ( data.Length > 0 ) gpu.WriteBuffer( page.Buffer, data, offset );
			page.Used = (offset + data.Length + 15) & ~15;
			page.Live += (data.Length + 15) & ~15;
			return (page.Buffer, page.Slot, (uint)(offset / (format == IndexFormat.UInt32 ? 4 : 2)));
		}
	}

	/// <summary>
	/// Release a mesh's range. Space becomes reusable only after the whole page is empty and its users have finished.
	/// </summary>
	public void ReleaseRange( int slot, int bytes )
	{
		lock ( pagesLock )
		{
			if ( !vertexPagesBySlot.TryGetValue( slot, out var page ) && !indexPagesBySlot.TryGetValue( slot, out page ) ) return;
			page.Live -= (bytes + 15) & ~15;
			if ( page.Live <= 0 && !emptyPages.Contains( page ) ) emptyPages.Add( page );
		}
	}

	/// <summary>
	/// Start the new map on separate pages so longer-lived meshes cannot keep its geometry or draw records alive.
	/// </summary>
	public void StartNewPages()
	{
		lock ( pagesLock )
		{
			vertexFilling.Current = null;
			vertexFilling.Spare.Clear();
			vertexFilling.Next = 0;
			indexFilling.Clear();
			NewPagesStarted++;
		}
	}

	/// <summary>Times <see cref="StartNewPages"/> ran, for tests.</summary>
	public int NewPagesStarted { get; private set; }

	/// <summary>Stop filling <paramref name="page"/> if it's the one being filled: the next mesh of its kind starts a new page. Under the pages' lock.</summary>
	void StopFilling( Page page )
	{
		if ( vertexFilling.Current == page ) vertexFilling.Current = null;
		vertexFilling.Spare.Remove( page );
		foreach ( var filling in indexFilling.Values )
		{
			if ( filling.Current == page ) filling.Current = null;
			filling.Spare.Remove( page );
		}
	}

	/// <summary>Pages freed since the tables were made (<see cref="ReleaseRange"/>), for soaks and tests.</summary>
	public int PagesFreed { get; private set; }

	/// <summary>
	/// Retire empty pages and their slot-keyed records at frame start, after pending meshlet and LOD work has finished.
	/// </summary>
	public void FreeEmptyPages()
	{
		geometry.FreeRetired();
		draws.FreeRetired();
		materials.FreeRetired();
		fragments.FreeRetired();
		lighting.FreeRetired();
		FreeDraws();
		if ( emptyPages.Count == 0 ) return;
		lock ( pagesLock )
		{
			for ( int i = emptyPages.Count - 1; i >= 0; i-- )
			{
				var page = emptyPages[i];
				if ( page.Live > 0 )
				{
					emptyPages.RemoveAt( i );
					continue;
				}

				StopFilling( page );
				if ( Meshlets is { } meshlets && !meshlets.TryForgetPage( page.Slot ) ) continue;
				if ( Lods is { } lods && !lods.TryForgetPage( page.Slot ) ) continue;
				emptyPages.RemoveAt( i );

				var slot = page.Slot;
				lock ( geometryRecords )
				{
					// Removing while enumerating is allowed for a dictionary's own enumerator
					foreach ( var (key, _) in geometryRecords )
					{
						if ( key.Page != slot ) continue;
						positionStreams.TryRemove( geometryRecords[key], out _ );
						geometryRecords.Remove( key );
					}

					if ( sharedRecords.Remove( slot, out var copies ) )
					{
						foreach ( var (record, _) in copies ) positionStreams.TryRemove( record, out _ );
						goneShared.Enqueue( (copies, gpu.FrameNumber) );
					}
				}
				lock ( cacheGeometryRecords )
				{
					foreach ( var (key, _) in cacheGeometryRecords )
					{
						if ( key.Page != slot ) continue;
						positionStreams.TryRemove( cacheGeometryRecords[key], out _ );
						cacheGeometryRecords.Remove( key );
					}
				}

				// Nothing makes a draw over a freed page's slot meanwhile: its meshes have gone. The meshlet and LOD stores have
				// forgotten its ranges (above), so nothing of theirs names its draw records any more
				drawRecords.RemovePage( slot, removedDraws );
				if ( removedDraws.Count > 0 )
				{
					ForgetOwnerRecords( slot, static ( page, key ) => key.IndexPage == page );
					Interlocked.Increment( ref recordEpoch );
				}
				ForgetDraws( removedDraws );

				if ( vertexPagesBySlot.Remove( slot ) is false && indexPagesBySlot.Remove( slot, out var index ) ) levelBytes -= index.Size - index.Limit;
				owned.Remove( page.Buffer );
				pageBytes -= page.Size;
				gpu.Destroy( page.Buffer );
				PagesFreed++;
			}
		}
	}

	/// <summary>
	/// Allow smaller meshes to fill older pages. Index page selection must leave space for existing LOD reservations
	/// and the new range.
	/// </summary>
	Page Place( Filling filling, int bytes, int pageSize, BufferUsage usage, string name, long room = 0 )
	{
		var current = filling.Current;
		if ( current is not null && Fits( current, bytes, room ) ) return current;

		var spare = filling.Spare;
		for ( int i = 0; i < spare.Count; i++ )
		{
			if ( !Fits( spare[i], bytes, room ) ) continue;
			var found = spare[i];
			if ( Free( found ) - ((bytes + 15) & ~15L) - room < MinSpareBytes ) spare.RemoveAt( i );
			return found;
		}

		var aligned = (bytes + 15) & ~15L;
		var size = SmallFirstPages ? Math.Max( filling.Next, pageSize / (pageSize == IndexPageSize ? FirstIndexPageDivisor : FirstVertexPageDivisor) ) : pageSize;
		while ( size < aligned + room && size < pageSize ) size *= 2;
		size = Math.Max( size, aligned + room );
		var buffer = gpu.CreateBuffer( new BufferInfo { Size = size, Usage = usage | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = name, Content = true } );
		owned.Add( buffer );
		pageBytes += size;
		var page = new Page { Buffer = buffer, Slot = gpu.BindlessIndex( buffer ), Size = size, Limit = size };

		// A buffer bigger than a page stands alone; the page being filled stays current, and the one it was goes once empty
		// or is filled later while it has room
		if ( size > pageSize ) return page;
		filling.Next = Math.Min( size * 2, pageSize );
		if ( current is { Live: <= 0 } )
		{
			if ( !emptyPages.Contains( current ) ) emptyPages.Add( current );
		}
		else if ( current is not null && Free( current ) >= MinSpareBytes )
		{
			if ( spare.Count >= MaxSparePages )
			{
				var fullest = 0;
				for ( int i = 1; i < spare.Count; i++ ) if ( Free( spare[i] ) < Free( spare[fullest] ) ) fullest = i;
				spare.RemoveAt( fullest );
			}

			spare.Add( current );
		}

		filling.Current = page;
		return page;
	}

	static bool Fits( Page page, int bytes, long room ) => page.Used + bytes + page.Reserved + room <= page.Limit;

	/// <summary>Bytes a page has for more meshes: less what it keeps for levels.</summary>
	static long Free( Page page ) => page.Limit - page.Used - page.Reserved;

	/// <summary>
	/// The geometry record for vertices laid out as <paramref name="layout"/> at <paramref name="offset"/> in a page: one bit
	/// per semantic the layout has, then per semantic in order its page, element 0's offset, format and stride, and count.
	/// </summary>
	public uint Geometry( int slot, long offset, VertexLayout layout, int count )
	{
		lock ( geometryRecords )
		{
			if ( geometryRecords.TryGetValue( (slot, offset, layout, count), out var found ) ) return found;

			var fields = layout.Fields.Where( f => Semantic( f ) is >= 0 and < 256 && Encode( f.Format ) != 0 ).OrderBy( Semantic ).ToArray();
			var record = new byte[MaskBytes + fields.Length * GeometryStream.Size];
			var semantics = MemoryMarshal.AsRef<GeometryRecord>( record.AsSpan( 0, MaskBytes ) ).Semantics;
			var streams = MemoryMarshal.Cast<byte, GeometryStream>( record.AsSpan( MaskBytes ) );
			for ( int i = 0; i < fields.Length; i++ )
			{
				var semantic = Semantic( fields[i] );
				semantics[semantic / 32] |= 1u << (semantic % 32);
				streams[i] = new GeometryStream { Page = (uint)slot + 1, Offset = (uint)(offset + fields[i].Offset), Format = Encode( fields[i].Format ) | (uint)layout.Stride << 16, Count = (uint)count << 1 };
			}

			var made = geometryRecords[(slot, offset, layout, count)] = geometry.Append( record );
			KeepPositionStream( made, slot, offset, layout );
			return made;
		}
	}

	// Records of draws that share vertices, by the vertex page they go with; those whose page has gone, with the frame it went
	// in, until the frames that may have read them are done; and those free for new ones to take, by their bytes
	readonly Dictionary<int, List<(uint Record, int Bytes)>> sharedRecords = new();
	readonly Queue<(List<(uint Record, int Bytes)> Records, ulong Frame)> goneShared = new();
	readonly Dictionary<int, Stack<uint>> freeShared = new();

	/// <summary>
	/// A geometry record per copy of <paramref name="vertices"/>, its shared buffers in pages (<paramref name="streams"/>, laid
	/// out as <paramref name="layouts"/>). A copy's vertices are numbered on from the ones before, so its streams start that
	/// many vertices early: the shader's 32-bit sum of the two comes back to the shared bytes.
	/// </summary>
	public SharedGeometry Shared( SharedVertices vertices, (int Slot, long Offset)[] streams, VertexLayout[] layouts )
	{
		var fields = new List<(int Semantic, int Stream, VertexLayout.Field Field)>();
		for ( int s = 0; s < layouts.Length; s++ )
		{
			foreach ( var field in layouts[s].Fields )
			{
				var semantic = Semantic( field );
				if ( semantic is >= 0 and < 256 && Encode( field.Format ) != 0 && !fields.Exists( x => x.Semantic == semantic ) ) fields.Add( (semantic, s, field) );
			}
		}

		fields.Sort( static ( a, b ) => a.Semantic.CompareTo( b.Semantic ) );
		var position = layouts[0].Find( VertexSemantic.Position, 0 );
		var bytes = new byte[MaskBytes + fields.Count * GeometryStream.Size];
		var semantics = MemoryMarshal.AsRef<GeometryRecord>( bytes.AsSpan( 0, MaskBytes ) ).Semantics;
		foreach ( var (semantic, _, _) in fields ) semantics[semantic / 32] |= 1u << (semantic % 32);
		var attributes = MemoryMarshal.Cast<byte, GeometryStream>( bytes.AsSpan( MaskBytes ) );

		var records = new uint[vertices.Copies.Length];
		var positions = new long[records.Length];
		lock ( geometryRecords )
		{
			var frame = gpu.FrameNumber;
			while ( goneShared.TryPeek( out var gone ) && frame - gone.Frame >= (ulong)gpu.FramesInFlight + 2 )
			{
				goneShared.Dequeue();
				foreach ( var (record, size) in gone.Records )
				{
					if ( !freeShared.TryGetValue( size, out var stack ) ) freeShared[size] = stack = new();
					stack.Push( record );
				}
			}

			ref var kept = ref CollectionsMarshal.GetValueRefOrAddDefault( sharedRecords, streams[0].Slot, out _ );
			kept ??= new();
			var free = freeShared.GetValueOrDefault( bytes.Length );
			for ( int i = 0; i < records.Length; i++ )
			{
				var copy = vertices.Copies[i];
				for ( int f = 0; f < fields.Count; f++ )
				{
					var (_, s, field) = fields[f];
					var stride = layouts[s].Stride;
					attributes[f] = new GeometryStream
					{
						Page = (uint)streams[s].Slot + 1,
						Offset = unchecked((uint)(streams[s].Offset + copy.Offsets[s] + field.Offset - (long)copy.First * stride)),
						Format = Encode( field.Format ) | (uint)stride << 16,
						Count = (uint)(copy.First + copy.Count) << 1,
					};
				}

				records[i] = geometry.Append( bytes, free );
				kept.Add( (records[i], bytes.Length) );
				if ( position is not { } p ) continue;
				positions[i] = streams[0].Offset + copy.Offsets[0] + p.Offset;
				positionStreams[records[i]] = (streams[0].Slot, positions[i], copy.First);
			}
		}

		return new SharedGeometry( vertices, records, positions );
	}

	// Each geometry record's position stream: what the meshlet and LOD stores key a range's vertices by. First is the vertex
	// at the offset, 0 but for a copy of shared vertices
	readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (int Page, long Offset, int First)> positionStreams = new();

	void KeepPositionStream( uint record, int slot, long offset, VertexLayout layout )
	{
		foreach ( var field in layout.Fields )
		{
			if ( field.Semantic != VertexSemantic.Position || field.Index != 0 ) continue;
			positionStreams[record] = (slot, offset + field.Offset, 0);
			return;
		}
	}

	/// <summary>
	/// Where a geometry record's positions are (vertex page and byte offset of element 0), (-1, 0) for none: the meshlet and
	/// LOD stores' ranges are keyed by it (<see cref="Meshlets.MeshletStore.Range"/>).
	/// </summary>
	public (int Page, long Offset) PositionStream( uint geometryRecord ) => positionStreams.TryGetValue( geometryRecord, out var stream ) ? (stream.Page, stream.Offset) : (-1, 0);

	/// <summary>Geometry records with a position stream kept (tests: they go with their pages).</summary>
	internal int PositionStreamCount => positionStreams.Count;

	/// <summary>A positions-only copy's record keyed as the record whose positions it copies, so its draws take the same ranges.</summary>
	public void SamePositions( uint copy, uint of )
	{
		if ( positionStreams.TryGetValue( of, out var stream ) ) positionStreams[copy] = stream;
	}

	/// <summary>A field's semantic as shaders number them (<c>usage * 16 + index</c>, the attribute map's numbering).</summary>
	static int Semantic( VertexLayout.Field field ) => field.Index < 16 ? (int)field.Semantic * 16 + field.Index : -1;

	/// <summary>The vertex id semantics a vertex-cache draw reads (<c>TEXCOORD14</c>, <c>TEXCOORD15</c>), as shaders number them.</summary>
	const int VertexIdSemantic = (int)VertexSemantic.TexCoord * 16 + 14, CacheVertexSemantic = (int)VertexSemantic.TexCoord * 16 + 15;

	readonly Dictionary<(int Page, long Offset, VertexLayout Layout, int Count, int FirstVertexId, int FirstCacheVertex), uint> cacheGeometryRecords = new();
	(int Slot, long Offset, int Count) vertexIds = (-1, 0, 0);

	/// <summary>How many vertex ids the widest stream made so far numbers (<see cref="VertexIds"/>); 0 before the first.</summary>
	internal int VertexIdCount
	{
		get
		{
			lock ( pagesLock ) return vertexIds.Count;
		}
	}

	/// <summary>A geometry record's bytes at <paramref name="offset"/>, as the GPU reads them (for tests).</summary>
	internal void ReadGeometry( uint offset, Span<byte> record ) => geometry.Read( offset, record );

	/// <summary>
	/// Vertex-cache draws read sequential float IDs from a pooled vertex stream. Preserve the old stream when a wider
	/// one is needed because existing geometry records reference it.
	/// </summary>
	(int Slot, long Offset, int Count) VertexIds( int count )
	{
		lock ( pagesLock )
		{
			if ( vertexIds.Slot >= 0 && count <= vertexIds.Count ) return vertexIds;
			var size = (int)Math.Min( Math.Max( System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)Math.Max( count, 1 ) ), BackendDevice.MaxVertexIds ), BackendDevice.VertexIdLimit );
			var ids = new float[size];
			for ( int i = 0; i < ids.Length; i++ ) ids[i] = i;
			var (_, offset, slot) = AddVertexStream( MemoryMarshal.AsBytes( ids.AsSpan() ) );
			return vertexIds = (slot, offset, size);
		}
	}

	/// <summary>
	/// Match the CPU-driven vertex-cache streams: TEXCOORD14 indexes from the first vertex of the draw and TEXCOORD15 from
	/// the vertex buffer's offset in the mesh cache block.
	/// </summary>
	public uint VertexCacheGeometry( int slot, long offset, VertexLayout layout, int count, int firstVertexId, int firstCacheVertex )
	{
		// Both streams' every vertex: each starts at its own place and is read at the draw's vertices (index plus base vertex)
		var reach = (long)Math.Max( firstVertexId, firstCacheVertex ) + count;
		if ( firstVertexId < 0 || firstCacheVertex < 0 || count < 0 || reach > BackendDevice.VertexIdLimit ) return 0;
		var ids = VertexIds( (int)reach );
		var max = ids.Count;
		lock ( cacheGeometryRecords )
		{
			var key = (slot, offset, layout, count, firstVertexId, firstCacheVertex);
			if ( cacheGeometryRecords.TryGetValue( key, out var found ) ) return found;

			// The vertices' own fields but for any of the ids' semantics, then the two id streams: in semantic order, as the
			// fetch counts attributes by the mask's bits
			var fields = layout.Fields.Where( f => Semantic( f ) is >= 0 and < 256 and not VertexIdSemantic and not CacheVertexSemantic && Encode( f.Format ) != 0 ).ToArray();
			var attributes = fields.Select( f => (Semantic: Semantic( f ), Slot: slot, Offset: offset + f.Offset, Format: Encode( f.Format ) | (uint)layout.Stride << 16, Count: count) )
				.Append( (Semantic: VertexIdSemantic, Slot: ids.Slot, Offset: ids.Offset + firstVertexId * 4L, Format: Encode( VertexFormat.Float ) | 4u << 16, Count: Math.Min( count, max - firstVertexId )) )
				.Append( (Semantic: CacheVertexSemantic, Slot: ids.Slot, Offset: ids.Offset + firstCacheVertex * 4L, Format: Encode( VertexFormat.Float ) | 4u << 16, Count: count) )
				.OrderBy( a => a.Semantic ).ToArray();

			var record = new byte[MaskBytes + attributes.Length * GeometryStream.Size];
			var semantics = MemoryMarshal.AsRef<GeometryRecord>( record.AsSpan( 0, MaskBytes ) ).Semantics;
			var streams = MemoryMarshal.Cast<byte, GeometryStream>( record.AsSpan( MaskBytes ) );
			for ( int i = 0; i < attributes.Length; i++ )
			{
				var semantic = attributes[i].Semantic;
				semantics[semantic / 32] |= 1u << (semantic % 32);
				streams[i] = new GeometryStream { Page = (uint)attributes[i].Slot + 1, Offset = (uint)attributes[i].Offset, Format = attributes[i].Format, Count = (uint)attributes[i].Count << 1 };
			}

			// Its positions are the skinned ones in the cache, not the bind pose its layout names: keyed by its cache vertex stream
			var made = cacheGeometryRecords[key] = geometry.Append( record );
			positionStreams[made] = (ids.Slot, ids.Offset + firstCacheVertex * 4L, 0);
			return made;
		}
	}

	/// <summary>
	/// A vertex format as the decoder reads it: bits 0-5 component width, 6-8 count, 9-11 conversion (0 float, 1 unorm,
	/// 2 snorm, 3 uint, 4 sint), 12 BGRA; 0 for one it can't read.
	/// </summary>
	static uint Encode( VertexFormat format )
	{
		static uint Make( uint bits, uint count, uint conversion ) => bits | count << 6 | conversion << 9;
		return format switch
		{
			VertexFormat.Float => Make( 32, 1, 0 ),
			VertexFormat.Float2 => Make( 32, 2, 0 ),
			VertexFormat.Float3 => Make( 32, 3, 0 ),
			VertexFormat.Float4 => Make( 32, 4, 0 ),
			VertexFormat.Half2 => Make( 16, 2, 0 ),
			VertexFormat.Half4 => Make( 16, 4, 0 ),
			VertexFormat.UByte4Norm => Make( 8, 4, 1 ),
			VertexFormat.Byte4Norm => Make( 8, 4, 2 ),
			VertexFormat.UByte4 => Make( 8, 4, 3 ),
			VertexFormat.UInt => Make( 32, 1, 3 ),
			VertexFormat.UInt2 => Make( 32, 2, 3 ),
			VertexFormat.UInt3 => Make( 32, 3, 3 ),
			VertexFormat.UInt4 => Make( 32, 4, 3 ),
			VertexFormat.UInt1010102Norm => Make( 10, 4, 1 ),
			VertexFormat.Short2Norm => Make( 16, 2, 2 ),
			VertexFormat.UShort2Norm => Make( 16, 2, 1 ),
			_ => 0,
		};
	}

	//
	// Draws and materials, as they're first drawn
	//

	/// <summary>
	/// The draw record for a fragment: its geometry and material records, flags, its index range and base vertex, and its
	/// index page; made once.
	/// </summary>
	public uint Draw( uint geometryRecord, uint vertexMaterial, uint pixelMaterial, uint flags, uint firstIndex, uint indexCount, int baseVertex, int indexPage )
	{
		var key = new DrawRecordKey( geometryRecord, vertexMaterial, pixelMaterial, flags, firstIndex, indexCount, baseVertex, indexPage );
		var index = drawRecords.FindOrAdd( key, (this, key), static s =>
		{
			var k = s.key;
			var record = new DrawRecord { Geometry = k.Geometry, VertexMaterial = k.Vertex, PixelMaterial = k.Pixel, Flags = k.Flags, FirstIndex = k.FirstIndex, IndexCount = k.IndexCount, BaseVertex = k.BaseVertex, IndexPage = k.IndexPage };
			return s.Item1.NewDraw( MemoryMarshal.AsBytes( new Span<DrawRecord>( ref record ) ) );
		}, out var made );
		if ( !made ) return index;

		// Registered by the thread that made it, outside its shard's lock: a level's record made while registering may take
		// the same shard's
		var (positionPage, positionOffset, firstVertex) = positionStreams.TryGetValue( geometryRecord, out var stream ) ? stream : (-1, 0, 0);
		var range = new Borealis.Backend.Meshlets.MeshletStore.Range( indexPage, firstIndex, indexCount, baseVertex - firstVertex, positionPage, positionOffset );
		Meshlets?.RegisterDraw( index, range );
		Lods?.RegisterDraw( index, range );
		return index;
	}

	/// <summary>
	/// A new draw record's index: the lowest free one (a freed page's, <see cref="FreeDraws"/>) written over, else one
	/// appended. Under its key's shard lock.
	/// </summary>
	uint NewDraw( ReadOnlySpan<byte> record )
	{
		lock ( freeDraws )
		{
			if ( freeDraws.TryDequeue( out var reused, out _ ) )
			{
				draws.Write( reused * (uint)DrawStride, record );
				DrawRecordsReused++;
				return reused;
			}
		}

		return draws.Append( record ) / DrawStride;
	}

	// Draw records over freed pages, lowest first, for new ones to take; and those freed too recently, with the frame they
	// went in, until the frames that may have drawn them are done
	readonly PriorityQueue<uint, uint> freeDraws = new();
	readonly Queue<(uint Draw, ulong Frame)> goneDraws = new();
	readonly List<uint> removedDraws = new();

	/// <summary>Draw records made over the slot of one that went with its page, so far: for tests and reports.</summary>
	public long DrawRecordsReused { get; private set; }

	/// <summary>Draw records free for new ones to take, and those waiting for the frames that drew them.</summary>
	public (int Free, int Waiting) FreeDrawRecords
	{
		get
		{
			lock ( freeDraws ) return (freeDraws.Count, goneDraws.Count);
		}
	}

	/// <summary>Queue slots from released draw records under the pages lock. In-flight frames may still read them.</summary>
	void ForgetDraws( List<uint> removed )
	{
		if ( removed.Count == 0 ) return;
		var frame = gpu.FrameNumber;
		lock ( freeDraws )
		{
			foreach ( var draw in removed ) goneDraws.Enqueue( (draw, frame) );
		}

		removed.Clear();
	}

	/// <summary>
	/// Clear each retired slot's meshlet and LOD records before reusing it. Material changes can retire draw records
	/// while their index page remains live.
	/// </summary>
	void FreeDraws()
	{
		lock ( freeDraws )
		{
			if ( goneDraws.Count == 0 ) return;
			var frame = gpu.FrameNumber;
			var after = (ulong)gpu.FramesInFlight + 2;
			while ( goneDraws.TryPeek( out var gone ) && frame - gone.Frame >= after )
			{
				goneDraws.Dequeue();
				freedDraws.Add( gone.Draw );
			}
		}

		if ( freedDraws.Count == 0 ) return;
		Meshlets?.ClearDraws( freedDraws );
		if ( Lods is not null ) Lods.ClearDraws( [.. freedDraws] );
		lock ( freeDraws )
		{
			foreach ( var draw in freedDraws ) freeDraws.Enqueue( draw, draw );
		}

		freedDraws.Clear();
	}

	// The draw records FreeDraws frees this frame, and those ForgetMaterialUsers forgets (under its own lock)
	readonly List<uint> freedDraws = new();
	readonly List<uint> materialDraws = new();

	/// <summary>Where draw records find their ranges' generated levels (<see cref="BackendDevice.GeneratedLods"/>), or null.</summary>
	public Lods.LodStore Lods { get; set; }

	/// <summary>A draw record's geometry and material records, flags and base vertex, as <see cref="Draw"/> made it.</summary>
	public (uint Geometry, uint Vertex, uint Pixel, uint Flags, int BaseVertex) DrawFields( uint index )
	{
		var record = default( DrawRecord );
		draws.Read( index * (uint)DrawStride, MemoryMarshal.AsBytes( new Span<DrawRecord>( ref record ) ) );
		return (record.Geometry, record.VertexMaterial, record.PixelMaterial, record.Flags, record.BaseVertex);
	}

	/// <summary>Where draw records find their ranges' meshlets (<see cref="BackendDevice.Meshlets"/>), or null.</summary>
	public Borealis.Backend.Meshlets.MeshletStore Meshlets { get; set; }

	/// <summary>A fragment's draw record, remembered with the arguments it was made for.</summary>
	public record struct OwnerDraw( uint FirstIndex, uint IndexCount, int BaseVertex, uint Draw );

	/// <summary>An owner's draw records for one geometry and pair of material records, by fragment instance.</summary>
	public sealed class OwnerDraws
	{
		public OwnerDraw[] Draws = [];
	}

	readonly record struct OwnerRecordKey( uint Geometry, uint Vertex, uint Pixel, uint Flags, int IndexPage );
	readonly ConditionalWeakTable<object, Dictionary<OwnerRecordKey, OwnerDraws>> ownerDraws = new();

	/// <summary>
	/// Where an owner (an aggregate, whose fragments don't change) remembers its fragments' draw records, so a frame finds
	/// them by index rather than by record key. Lock it while reading or writing.
	/// </summary>
	public OwnerDraws DrawsOf( object owner, uint geometry, uint vertexMaterial, uint pixelMaterial, uint flags, int indexPage )
	{
		var byKey = ownerDraws.GetValue( owner, static _ => new() );
		lock ( byKey )
		{
			var key = new OwnerRecordKey( geometry, vertexMaterial, pixelMaterial, flags, indexPage );
			if ( !byKey.TryGetValue( key, out var draws ) ) byKey[key] = draws = new();
			return draws;
		}
	}

	public const int FragmentStride = FragmentRecord.Size;

	readonly record struct FragmentEntry( uint First, bool ColorLodsRequested );
	readonly ConditionalWeakTable<object, System.Collections.Concurrent.ConcurrentDictionary<OwnerRecordKey, FragmentEntry>> ownerFragments = new();

	/// <summary>
	/// Cache each owner's fragment range by geometry and material records. Releasable runs round up to reusable sizes, and
	/// the first colour request must request LODs even when depth created the records.
	/// </summary>
	public uint FragmentsOf<T>( object owner, uint geometry, uint vertexMaterial, uint pixelMaterial, uint flags, int count, T state, Action<T, Span<byte>> write, bool releasable = false, int indexPage = -1, Action<T> requestColorLods = null )
	{
		// Reads are lock-free across views. Owners have few keys and infrequent writes, so one writer lock suffices.
		var key = new OwnerRecordKey( geometry, vertexMaterial, pixelMaterial, flags, indexPage );
		var byKey = ownerFragments.GetValue( owner, static _ => new( concurrencyLevel: 1, capacity: 4 ) );
		if ( !byKey.TryGetValue( key, out var entry ) )
		{
			// Written outside the lock: writing makes draw records, under the draw table's lock. Into a pooled buffer, cleared as
			// a new one is, which the table copies: owners streamed in and out (clutter) write theirs each time the lists are made
			var sizeClass = releasable ? SizeClass( count ) : -1;
			var length = (releasable ? sizeClass : count) * FragmentStride;
			var rented = System.Buffers.ArrayPool<byte>.Shared.Rent( length );
			var records = rented.AsSpan( 0, length );
			records.Clear();
			write( state, records[..(count * FragmentStride)] );
			lock ( byKey )
			{
				if ( !byKey.TryGetValue( key, out entry ) )
				{
					var first = releasable ? AppendReleasable( records, sizeClass, key, byKey ) : fragments.Append( records ) / FragmentStride;
					byKey[key] = entry = new( first, false );
				}
			}
			System.Buffers.ArrayPool<byte>.Shared.Return( rented );
		}

		if ( requestColorLods is not null && !entry.ColorLodsRequested && byKey.TryUpdate( key, entry with { ColorLodsRequested = true }, entry ) ) requestColorLods( state );
		return entry.First;
	}

	/// <summary>Capacity in records. Keep small runs interchangeable and use four sizes per doubling above 16.</summary>
	static int SizeClass( int count )
	{
		if ( count <= 16 ) return (int)BitOperations.RoundUpToPowerOf2( (uint)Math.Max( count, 1 ) );
		var step = 1 << (BitOperations.Log2( (uint)(count - 1) ) - 2);
		return (count + step - 1) & -step;
	}

	/// <summary>Released runs that no frame can read any more, by size class; and live releasable runs, by first record.</summary>
	readonly Dictionary<int, Stack<uint>> freeFragments = new();
	readonly record struct FragmentRun( int SizeClass, OwnerRecordKey Key, System.Collections.Concurrent.ConcurrentDictionary<OwnerRecordKey, FragmentEntry> Cache );
	readonly Dictionary<uint, FragmentRun> releasableFragments = new();

	/// <summary>Runs released, by the frame they were released in: reused once the frames that could read them are done.</summary>
	readonly List<(long Frame, uint First, int Class)> releasedFragments = new();
	long frameNumber;

	/// <summary>Releasable runs reused and released, for the tests.</summary>
	internal int FragmentRunsReused { get; private set; }
	internal int FragmentRunsReleased { get; private set; }

	uint AppendReleasable( ReadOnlySpan<byte> records, int sizeClass, OwnerRecordKey key, System.Collections.Concurrent.ConcurrentDictionary<OwnerRecordKey, FragmentEntry> cache )
	{
		lock ( releasableFragments )
		{
			if ( freeFragments.TryGetValue( sizeClass, out var free ) && free.TryPop( out var reused ) )
			{
				fragments.Write( reused * FragmentStride, records );
				releasableFragments[reused] = new( sizeClass, key, cache );
				FragmentRunsReused++;
				return reused;
			}

			var first = fragments.Append( records ) / FragmentStride;
			releasableFragments[first] = new( sizeClass, key, cache );
			return first;
		}
	}

	/// <summary>
	/// Remove the owner's cached fragments and retire its runs immediately.
	/// Their storage can be reused after in-flight frames finish.
	/// </summary>
	public void ReleaseFragments( object owner )
	{
		ReleaseVisibility( owner );
		if ( !ownerFragments.TryGetValue( owner, out var byKey ) ) return;
		ownerFragments.Remove( owner );
		lock ( releasableFragments )
		{
			foreach ( var (_, entry) in byKey )
			{
				if ( releasableFragments.TryGetValue( entry.First, out var run ) ) RetireFragmentRun( entry.First, run.SizeClass );
			}
		}
	}

	void RetireFragmentRun( uint first, int sizeClass )
	{
		releasableFragments.Remove( first );
		releasedFragments.Add( (frameNumber, first, sizeClass) );
		FragmentRunsReleased++;
	}

	/// <summary>No visibility fragment, or no vertex bits for an aggregate.</summary>
	public const uint NoVisibility = uint.MaxValue;

	/// <summary>Visibility fragments there can be: a stamp each.</summary>
	public const int MaxVisibilityFragments = 1 << 20;

	/// <summary>
	/// Owner visibility runs lie below <see cref="FrameBitBase"/> and per-frame mesh draws above it. Owners reserve
	/// bits even for fragments outside the view.
	/// </summary>
	public const long MaxVisibilityBits = FrameVisibilityBitBase + FrameMeshVisibilityBits;

	/// <summary>Vertex bits this frame's mesh draws may take, above <see cref="FrameBitBase"/>.</summary>
	public const long FrameMeshVisibilityBits = 1L << 25;

	/// <summary>
	/// Start owner masks small because each view allocates the full capacity. Grow on demand up to
	/// <see cref="FrameVisibilityBitBase"/>.
	/// </summary>
	public const long FirstOwnerVisibilityBits = 1L << 25;

	/// <summary>
	/// An owner's visibility: its stamps and its vertex bits (in 32-bit words). One that found no room has
	/// <see cref="NoVisibility"/> and the free generation it looked in; <see cref="Final"/> when it's made or never can be.
	/// </summary>
	sealed class VisibilityRun
	{
		public uint First = NoVisibility, VertexBase = NoVisibility;
		public int Fragments;
		public long Words;
		public bool Final;
		public int Generation;

		/// <summary>The frame a call last named it, and whether it was let go for that (<see cref="AgeVisibility"/>).</summary>
		public long Named;
		public bool Aged;
	}

	readonly ConditionalWeakTable<object, VisibilityRun> visibilityOwners = new();

	// The same placement can have different transform slots in a reflection or refraction view.
	// Only share the addresses. Each view still has its own stamps, vertex mask and LOD history.
	sealed class PlacementVisibility( GpuContext.ResidentMeshes meshes )
	{
		public readonly object[][] Keys = meshes.VisibilityKeys.Select( draws => Array.ConvertAll( draws, _ => new object() ) ).ToArray();
		public MaskSlot[] Masks;
		public int Users;
	}

	readonly ConditionalWeakTable<InstancedMeshObject.Placement, PlacementVisibility> placementVisibility = new();
	readonly ConditionalWeakTable<GpuContext.ResidentMeshes, PlacementVisibility> visibilityGroups = new();

	internal object VisibilityKey( GpuContext.ResidentMeshes meshes, int lod, int draw ) =>
		meshes.Placement is null ? meshes.VisibilityKeys[lod][draw] : PlacementFor( meshes ).Keys[lod][draw];

	PlacementVisibility PlacementFor( GpuContext.ResidentMeshes meshes )
	{
		if ( visibilityGroups.TryGetValue( meshes, out var group ) ) return group;
		var placement = meshes.Placement;

		lock ( visibilityOwners )
		{
			if ( !visibilityGroups.TryGetValue( meshes, out group ) )
			{
				if ( !placementVisibility.TryGetValue( placement, out group ) )
				{
					group = new PlacementVisibility( meshes );
					placementVisibility.Add( placement, group );
				}
				group.Users++;
				visibilityGroups.Add( meshes, group );
			}
			return group;
		}
	}

	// Moving instances have no stamps or Hi-Z history. Give each draw slot the largest range it
	// needs at any LOD, keeping different instances and simultaneous draws within a LOD disjoint.
	// During a cross-fade the two levels OR into the same mask: as with triangles sharing a first
	// corner, this can keep extra triangles, never discard an owner. Wide IDs still name the exact draw.
	sealed class MaskSlot
	{
		public uint Stride;
	}

	static MaskSlot[] MaskSlots( RenderMesh mesh, IBackendGeometry geometry )
	{
		int count = 0;
		for ( int lod = 0; lod < mesh.LodCount; lod++ ) count = Math.Max( count, mesh.DrawsForLod( lod ).Length );
		var slots = new MaskSlot[count];
		for ( int lod = 0; lod < mesh.LodCount; lod++ )
		{
			var draws = mesh.DrawsForLod( lod );
			for ( int d = 0; d < draws.Length; d++ )
			{
				ref readonly var draw = ref draws[d];
				var range = geometry.For( draw.Mesh, draw.DrawCall ).VisibilityRange;
				var slot = slots[d] ??= new MaskSlot();
				slot.Stride = Math.Max( slot.Stride, range.Stride );
			}
		}
		return slots;
	}

	internal (uint First, uint VertexBase, uint Stride) ResidentVisibility( GpuContext.ResidentMeshes meshes, RenderMesh mesh, int lod, int draw, in DrawGeometry geometry, bool maskOnly )
	{
		var (origin, stride) = geometry.VisibilityRange;
		object owner;
		if ( maskOnly && mesh.LodCount > 1 && stride != 0 )
		{
			var group = PlacementFor( meshes );
			var slots = Volatile.Read( ref group.Masks );
			if ( slots is null )
			{
				lock ( group ) slots = group.Masks ??= MaskSlots( mesh, (IBackendGeometry)mesh.Geometry );
			}
			owner = slots[draw];
			stride = slots[draw].Stride;
		}
		else
		{
			owner = VisibilityKey( meshes, lod, draw );
			if ( stride == 0 ) stride = (uint)geometry.Pooled.Value.VertexCount;
		}

		var bits = (long)stride * meshes.Count;
		if ( stride >= BackendContext.MaxBatchStride || bits > FrameVisibilityBitBase ) return (NoVisibility, NoVisibility, 0);
		var (first, start) = Visibility( owner, meshes.Count, (int)bits, maskOnly );
		return (first, start == NoVisibility ? NoVisibility : unchecked(start - origin), stride);
	}

	internal void ReleasePlacementVisibility( GpuContext.ResidentMeshes meshes )
	{
		if ( meshes.Placement is null ) return;
		lock ( visibilityOwners )
		{
			if ( !visibilityGroups.TryGetValue( meshes, out var group ) ) return;
			visibilityGroups.Remove( meshes );
			if ( --group.Users != 0 ) return;
			placementVisibility.Remove( meshes.Placement );
			if ( group.Masks is { } masks )
			{
				foreach ( var mask in masks ) ReleaseVisibility( mask );
			}
			foreach ( var draws in group.Keys )
			{
				foreach ( var key in draws ) ReleaseVisibility( key );
			}
		}
	}

	/// <summary>Stamps below <see cref="FrameVisibilityFragmentBase"/> and words of vertex bits below <see cref="FrameVisibilityBitBase"/>, which owners' runs take.</summary>
	readonly RangeAllocator visibilityStamps = new( FrameVisibilityFragmentBase ), visibilityWords = new( FrameVisibilityBitBase / 32 );

	/// <summary>Made runs whose owners haven't released them; runs released, by the frame they were released in.</summary>
	readonly HashSet<VisibilityRun> visibilityRuns = new( ReferenceEqualityComparer.Instance );
	readonly List<(long Frame, VisibilityRun Run)> releasedVisibility = new();
	long visibilityFrame;

	/// <summary>Moves when released runs are free again: an owner that found no room looks again in the next.</summary>
	int visibilityGeneration;

	// Under the owners' lock. Requests that fit the stamp table individually may not fit together.
	long ownerVisibilityBits = FirstOwnerVisibilityBits;
	readonly List<(int Fragments, long Words)> visibilityShort = new();
	readonly RangeAllocator projectedStamps = new( FrameVisibilityFragmentBase );

	/// <summary>Disabling growth gives owners the full visibility range from the first frame.</summary>
	internal bool GrowVisibility
	{
		get
		{
			lock ( visibilityOwners ) return growVisibility;
		}
		set
		{
			lock ( visibilityOwners )
			{
				growVisibility = value;
				ownerVisibilityBits = value ? Math.Max( FirstOwnerVisibilityBits, (visibilityWords.Top * 32 + 31) & ~31L ) : FrameVisibilityBitBase;
				lock ( frameVisibility ) SetFrameBitBase( ownerVisibilityBits );
			}
		}
	}

	bool growVisibility = true;

	/// <summary>The vertex bits owners may take now: where this frame's mesh draws' bits start, from the next frame on.</summary>
	internal long OwnerVisibilityBits
	{
		get
		{
			lock ( visibilityOwners ) return ownerVisibilityBits;
		}
	}

	/// <summary>Times owners' room grew, for reports and the tests.</summary>
	internal int VisibilityGrowths { get; private set; }
	int visibilitySwept = -1;

	/// <summary>Visibility runs released, for the tests.</summary>
	internal int VisibilityRunsReleased { get; private set; }

	/// <summary>
	/// Frames a run may go unnamed once room runs out before it's let go (<see cref="AgeVisibility"/>), and the most to
	/// wait between rounds that let nothing go.
	/// </summary>
	public const int StaleVisibilityFrames = 60, MaxVisibilityAgeWait = 64 * StaleVisibilityFrames;

	/// <summary>Whether runs no call names are let go once room runs out (<see cref="AgeVisibility"/>; <c>-no-visibility-aging</c> turns it off).</summary>
	public bool AgesVisibility { get; set; } = !BackendDevice.HasSwitch( "-no-visibility-aging" );

	/// <summary>Moves when every call must name its owners' runs again: kept records and plans made before it are stale.</summary>
	public int VisibilityEpoch => Volatile.Read( ref visibilityEpoch );
	int visibilityEpoch;

	/// <summary>Whether an owner found no room since the last round; the round's first frame, or -1; when the last ended; the frames until the next may start.</summary>
	bool visibilityRanOut;
	long visibilityAgingSince = -1, visibilityAgedAt = -MaxVisibilityAgeWait;
	long visibilityAgeWait = StaleVisibilityFrames;

	/// <summary>Owners' runs let go for going unnamed, and requests that found no room (once an owner per generation), for reports and the tests.</summary>
	internal int VisibilityRunsAged { get; private set; }
	internal int VisibilityNoRoom { get; private set; }

	/// <summary>
	/// Stable vertex-bit offsets let prepass and forward identify the same fragments across buckets.
	/// A mask-only owner keeps its vertex bits and has no stamp range. Failed allocations retry after space is freed.
	/// </summary>
	public (uint First, uint VertexBase) Visibility( object owner, int fragments, int vertices, bool maskOnly = false )
	{
		if ( visibilityOwners.TryGetValue( owner, out var known ) && (known.Final || known.Generation == Volatile.Read( ref visibilityGeneration )) )
		{
			Volatile.Write( ref known.Named, Volatile.Read( ref visibilityFrame ) );
			return (known.First, known.VertexBase);
		}

		lock ( visibilityOwners )
		{
			if ( visibilityOwners.TryGetValue( owner, out known ) && (known.Final || known.Generation == visibilityGeneration) )
			{
				known.Named = visibilityFrame;
				return (known.First, known.VertexBase);
			}

			var run = new VisibilityRun { Fragments = maskOnly ? 0 : fragments, Words = (vertices + 31L) / 32, Generation = visibilityGeneration, Named = visibilityFrame };
			if ( fragments <= 0 || vertices <= 0 || run.Fragments > visibilityStamps.Capacity || run.Words > visibilityWords.Capacity ) run.Final = true;
			else if ( !TryPlace( run, out var grows ) && !grows )
			{
				// Owners collected without a release hold runs no frame can draw any more: they're free in a few frames.
				// Those no call has named for a while go in the next round (AgeVisibility)
				SweepVisibility();
				visibilityRanOut = true;
				VisibilityNoRoom++;
			}

			visibilityOwners.AddOrUpdate( owner, run );
			return (run.First, run.VertexBase);
		}
	}

	bool TryPlace( VisibilityRun run, out bool grows )
	{
		grows = false;
		long first = NoVisibility;
		if ( run.Fragments > 0 && !visibilityStamps.TryAllocate( run.Fragments, out first ) ) return false;
		if ( !visibilityWords.TryAllocate( run.Words, out var word ) )
		{
			if ( run.Fragments > 0 ) visibilityStamps.Free( first, run.Fragments );
			return false;
		}

		// Past the room masks have now: the room grows at the next frame (BeginFrame), and the owner looks again then
		if ( (word + run.Words) * 32 > ownerVisibilityBits )
		{
			visibilityWords.Free( word, run.Words );
			if ( run.Fragments > 0 ) visibilityStamps.Free( first, run.Fragments );
			visibilityShort.Add( (run.Fragments, run.Words) );
			grows = true;
			return false;
		}

		run.First = (uint)first;
		run.VertexBase = (uint)(word * 32);
		run.Final = true;
		visibilityRuns.Add( run );
		return true;
	}

	/// <summary>
	/// Grow owner capacity under the owners' lock at frame start. Advance the generation so cached allocation failures
	/// retry before views record.
	/// </summary>
	void GrowOwnerVisibility()
	{
		if ( visibilityShort.Count == 0 ) return;

		// Replay against the stamp ranges still available after this frame's successful placements.
		// Counting the same free stamps repeatedly could grow every view to the device limit.
		projectedStamps.CopyFreeRanges( visibilityStamps );
		var wanted = visibilityWords.Top * 32;
		foreach ( var (fragments, words) in visibilityShort )
		{
			if ( fragments == 0 || projectedStamps.TryAllocate( fragments, out _ ) ) wanted += words * 32;
		}
		visibilityShort.Clear();
		if ( wanted <= ownerVisibilityBits )
		{
			// A smaller request may have taken the last stamps meanwhile. Let pressure aging reclaim them.
			visibilityRanOut = true;
			return;
		}

		// Every view pays for the capacity. Grow by at least a quarter and round
		// to 4 MiB boundaries, keeping room for streaming without doubling all the masks.
		const long step = FirstOwnerVisibilityBits;
		var grown = Math.Max( wanted, ownerVisibilityBits + ownerVisibilityBits / 4 );
		grown = Math.Min( (grown + step - 1) & -step, FrameVisibilityBitBase );
		if ( grown == ownerVisibilityBits ) return;

		ownerVisibilityBits = grown;
		visibilityGeneration++;
		visibilityEpoch++;
		VisibilityGrowths++;
	}

	/// <summary>Release the runs of owners that were collected without a release, once a generation: only when room runs out.</summary>
	void SweepVisibility()
	{
		if ( visibilitySwept == visibilityGeneration ) return;
		visibilitySwept = visibilityGeneration;

		var live = new HashSet<VisibilityRun>( ReferenceEqualityComparer.Instance );
		foreach ( var (_, run) in visibilityOwners ) live.Add( run );
		foreach ( var run in visibilityRuns )
		{
			if ( !live.Contains( run ) ) releasedVisibility.Add( (visibilityFrame, run) );
		}

		visibilityRuns.RemoveWhere( run => !live.Contains( run ) );
	}

	/// <summary>
	/// Under pressure, advance the epoch so active owners mark their runs again. Release unmarked runs after the grace
	/// period and back off when all runs are active.
	/// </summary>
	void AgeVisibility()
	{
		if ( visibilityAgingSince < 0 )
		{
			if ( !AgesVisibility || !visibilityRanOut || visibilityFrame - visibilityAgedAt < visibilityAgeWait ) return;
			visibilityRanOut = false;
			visibilityAgingSince = visibilityFrame;
			visibilityEpoch++;
			return;
		}

		if ( visibilityFrame - visibilityAgingSince < StaleVisibilityFrames ) return;

		var stale = new List<object>();
		foreach ( var (owner, run) in visibilityOwners )
		{
			if ( run.Named < visibilityAgingSince && visibilityRuns.Contains( run ) ) stale.Add( owner );
		}

		foreach ( var owner in stale )
		{
			if ( !visibilityOwners.TryGetValue( owner, out var run ) ) continue;
			visibilityOwners.Remove( owner );
			visibilityRuns.Remove( run );
			run.Aged = true;
			releasedVisibility.Add( (visibilityFrame, run) );
		}

		VisibilityRunsAged += stale.Count;
		visibilityAgeWait = stale.Count > 0 ? StaleVisibilityFrames : Math.Min( visibilityAgeWait * 2, MaxVisibilityAgeWait );
		visibilityAgingSince = -1;
		visibilityAgedAt = visibilityFrame;
	}

	/// <summary>An owner's visibility run, free for another's once the frames that could still read it are done.</summary>
	void ReleaseVisibility( object owner )
	{
		if ( !visibilityOwners.TryGetValue( owner, out _ ) ) return;
		lock ( visibilityOwners )
		{
			if ( !visibilityOwners.TryGetValue( owner, out var run ) ) return;
			visibilityOwners.Remove( owner );
			if ( !visibilityRuns.Remove( run ) ) return;
			releasedVisibility.Add( (visibilityFrame, run) );
			VisibilityRunsReleased++;
		}
	}

	/// <summary>One past the highest vertex bit an owner holds: what a view's mask clears of them each frame.</summary>
	public long VisibilityBits
	{
		get
		{
			lock ( visibilityOwners ) return visibilityWords.Top * 32;
		}
	}

	/// <summary>The vertex bits and stamps owners hold, the vertex bits' gaps, and runs placed in a gap, for reports and the tests.</summary>
	internal (long Bits, long Stamps, int Gaps, int Reused) VisibilityUse
	{
		get
		{
			lock ( visibilityOwners ) return (visibilityWords.Used * 32, visibilityStamps.Used, visibilityWords.Gaps, visibilityWords.Reused);
		}
	}

	/// <summary>Where this frame's visibility starts: aggregates' runs, which last, are below it, mesh draws' above.</summary>
	public const int FrameVisibilityFragmentBase = MaxVisibilityFragments / 2;
	// The whole mask fits the 128 MiB a storage buffer binding may be on some devices (Lavapipe, Intel)
	public const long FrameVisibilityBitBase = (1L << 30) - FrameMeshVisibilityBits;

	long frameBitBase = FirstOwnerVisibilityBits, maskBits = FirstOwnerVisibilityBits + FrameMeshVisibilityBits;

	/// <summary>Where this frame's mesh draws' vertex bits start in a mask: past the room owners have (<see cref="OwnerVisibilityBits"/>).</summary>
	public long FrameBitBase
	{
		get
		{
			lock ( frameVisibility ) return frameBitBase;
		}
	}

	/// <summary>Vertex bits a view's mask holds this frame: the owners' room and this frame's mesh draws'. Only grows.</summary>
	public long MaskBits => Volatile.Read( ref maskBits );

	// Under the frame visibility lock
	void SetFrameBitBase( long bits )
	{
		frameBitBase = bits;
		Volatile.Write( ref maskBits, bits + FrameMeshVisibilityBits );
	}

	readonly Dictionary<(int FirstInstance, object Mesh, int ModelMesh, int DrawCall), (uint First, uint VertexBase)> frameVisibility = new();
	int frameVisibilityFragments;
	long frameVisibilityBits;

	/// <summary>
	/// Prepass and forward share each mesh instance's stamps and contiguous vertex bits for the frame. Return
	/// <see cref="NoVisibility"/> when allocation fails.
	/// </summary>
	public (uint First, uint VertexBase) FrameVisibility( (int FirstInstance, object Mesh, int ModelMesh, int DrawCall) key, int instances, int vertices )
	{
		lock ( frameVisibility )
		{
			if ( frameVisibility.TryGetValue( key, out var known ) ) return known;

			var made = (NoVisibility, NoVisibility);
			var bits = (long)instances * vertices;
			if ( vertices > 0 && frameVisibilityFragments + instances <= MaxVisibilityFragments - FrameVisibilityFragmentBase && frameVisibilityBits + bits <= FrameMeshVisibilityBits )
			{
				made = ((uint)(FrameVisibilityFragmentBase + frameVisibilityFragments), (uint)(frameBitBase + frameVisibilityBits));
				frameVisibilityFragments += instances;
				frameVisibilityBits += (bits + 31) & ~31L;
			}

			frameVisibility[key] = made;
			return made;
		}
	}

	/// <summary>The vertex bits the last frame's mesh draws used: what a view's mask clears of them before this frame's.</summary>
	public long LastFrameVisibilityBits { get; private set; }

	/// <summary>The vertex bits this frame's mesh draws use, from <see cref="FrameBitBase"/>.</summary>
	public long FrameVisibilityBits
	{
		get
		{
			lock ( frameVisibility ) return frameVisibilityBits;
		}
	}
	/// <summary>The fragment table's slot in the raw buffer array.</summary>
	public int FragmentSlot => fragments.Slot;

	// Materials let go of (GpuMaterial.LetGo) that a record was made for since, by a draw kept from before: the device keeps
	// the record while such draws use it, and forgets it once they stop
	readonly System.Collections.Concurrent.ConcurrentQueue<GpuMaterial> remade = new();

	/// <summary>Add the materials let go of that records were made for since (<see cref="GpuMaterial.LetGo"/>) to <paramref name="into"/>.</summary>
	public void TakeRemade( ISet<GpuMaterial> into )
	{
		while ( remade.TryDequeue( out var material ) ) into.Add( material );
	}

	/// <summary>A stage's material record when it's made, or this frame's copy of a ringing stage's (<see cref="Rings(GpuMaterial)"/>).</summary>
	public bool TryMaterial( in MaterialRecordKey key, out uint record ) => materialRecords.TryGetValue( key, out record ) || (Volatile.Read( ref ringing ) > 0 && FrameRecord( key, out record ));

	bool FrameRecord( in MaterialRecordKey key, out uint record )
	{
		lock ( frameRecords ) return frameRecords.TryGetValue( key, out record );
	}

	/// <summary>
	/// A stage's material record, made once by <paramref name="write"/> (which fills the bytes it's given); for a stage that
	/// rings (<see cref="Rings(GpuMaterial)"/>), this frame's copy of it, written again each frame it's asked for.
	/// </summary>
	public uint Material<T>( in MaterialRecordKey key, int size, T state, Action<T, Span<byte>> write )
	{
		key.Material?.Drawn();
		if ( TryMaterial( key, out var known ) ) return known;

		// Written outside the lock: writing reads the material's and attributes' values, which take their own locks. Into a
		// rented buffer, as a ringing stage writes its values again every frame
		var length = Math.Max( size, 16 );
		var rented = System.Buffers.ArrayPool<byte>.Shared.Rent( length );
		try
		{
			var record = rented.AsSpan( 0, length );
			record.Clear();
			write( state, record );
			return Made( key, record );
		}
		finally
		{
			System.Buffers.ArrayPool<byte>.Shared.Return( rented );
		}
	}

	/// <summary><see cref="Material{T}"/> once its record is written: found after all, a ringing stage's frame copy, or made.</summary>
	uint Made( in MaterialRecordKey key, ReadOnlySpan<byte> record )
	{
		lock ( materialRecords )
		{
			if ( TryMaterial( key, out var found ) ) return found;
			var stage = (key.Material, key.Stage);
			if ( key.Material is { } material && (!latestVersions.TryGetValue( material, out var latest ) || key.Version > latest) )
			{
				if ( latestVersions.ContainsKey( material ) )
				{
					superseded.Add( material );
					Volatile.Write( ref forgetPending, true );
				}
				latestVersions[material] = key.Version;
			}

			var made = recordsPerStage.GetOrAdd( stage, static ( _, slots ) => new StageRecords( slots ), FrameSlots );
			var frame = Interlocked.Read( ref frameNumber );
			if ( key.Material is { LetGo: true } drawn ) remade.Enqueue( drawn );
			if ( made.Ring && !made.CpuDriven )
			{
				if ( TryFrameCopy( made, frame, key, record, out var copy ) ) return copy;

				// A copy of another size than its others: it draws CPU-driven from now on, and this one record is kept as any other
				made.CpuDriven = true;
				Interlocked.Increment( ref churning );
			}

			made.Made++;
			if ( made.Frame != frame )
			{
				made.Frames = made.Made > 1 && frame - made.Frame <= ChurnGap ? made.Frames + 1 : 1;
				made.Frame = frame;
			}

			if ( !made.Ring && !made.CpuDriven && (made.Made >= MaxRecordsPerStage || (made.Made >= ChurnRecords && made.Frames >= ChurnFrames)) )
			{
				made.Ring = true;
				made.Changed = frame;
				made.Same = 0;
				Interlocked.Increment( ref ringing );
				ringMaterials.AddOrUpdate( key.Material, 1, static ( _, n ) => n + 1 );
				newlyRinging.Add( stage );
				ringingStages.Add( (key.Material, key.Stage, made) );
				calmCheckAt = Math.Min( calmCheckAt, frame + CalmFrames );
				Volatile.Write( ref forgetPending, true );
			}

			return materialRecords[key] = materials.Append( record );
		}
	}

	/// <summary>
	/// Allocate or rewrite a copy in this frame slot under the material records lock. Slots rotate only after the GPU
	/// finishes reading them.
	/// </summary>
	bool TryFrameCopy( StageRecords made, long frame, in MaterialRecordKey key, ReadOnlySpan<byte> record, out uint copy )
	{
		copy = 0;
		if ( made.CopiesFrame != frame )
		{
			// Count only frames that draw the stage. Being out of view must not count toward the stable period.
			if ( made.Keys != made.LastKeys )
			{
				made.Changed = made.CopiesFrame;
				made.Same = 1;
			}
			else made.Same++;

			made.LastKeys = made.Keys;
			made.Keys = 0;
			made.CopiesFrame = frame;
			made.CopiesUsed = 0;
		}

		if ( made.CopySize == 0 ) made.CopySize = record.Length;
		else if ( made.CopySize != record.Length ) return false;

		// Already-admitted batches still need records, even when other workers have used the frame's quota.
		if ( made.CopiesUsed >= MaxCopiesPerFrame - 1 && made.FullFrame != frame )
		{
			made.FullFrame = frame;
			Volatile.Write( ref lastFullFrame, frame );
		}

		var copies = made.Copies[(int)(frame % FrameSlots)] ??= new();
		if ( made.CopiesUsed < copies.Count )
		{
			copy = copies[made.CopiesUsed];
			materials.Write( copy, record );
		}
		else
		{
			copy = materials.Append( record );
			copies.Add( copy );
		}

		made.CopiesUsed++;
		// Summed, so the order a frame asks for its values in doesn't count
		made.Keys += (ulong)(uint)key.GetHashCode() * 0x9E3779B97F4A7C15ul;
		lock ( frameRecords ) frameRecords[key] = copy;
		Volatile.Write( ref framesCopied, true );
		return true;
	}

	/// <summary>
	/// Limit persistent records per material stage so changing attributes cannot grow the draw and LOD tables
	/// indefinitely.
	/// </summary>
	public const int MaxRecordsPerStage = 256;

	/// <summary>
	/// Sustained record creation can switch a stage to frame-slot copies below <see cref="MaxRecordsPerStage"/>.
	/// Reaching that limit can trigger the switch in a single frame.
	/// </summary>
	public const int ChurnRecords = 32, ChurnFrames = 16;

	/// <summary>Frames between two that made a stage's records that still count as a row (<see cref="ChurnFrames"/>): a value set at a game's tick rate changes every few frames.</summary>
	public const long ChurnGap = 8;

	/// <summary>
	/// Once a ringing stage reaches this many distinct copies in a frame, later draws use CPU-driven rendering.
	/// Already-admitted batches can still allocate copies.
	/// </summary>
	public const int MaxCopiesPerFrame = 4 * MaxRecordsPerStage;

	/// <summary>Frames with stable values before a stage can reuse persistent records and plans.</summary>
	public const long CalmFrames = 120;

	/// <summary>Tracks material record churn, per-frame copies and changes to their values.</summary>
	sealed class StageRecords
	{
		public int Made, Frames;
		public long Frame;
		public volatile bool Ring, CpuDriven;

		// The last frame that used all its copies, whose later draws of the stage go CPU-driven
		public long FullFrame = -1;
		public readonly List<uint>[] Copies;

		public StageRecords( int slots ) => Copies = new List<uint>[slots];
		public int CopySize, CopiesUsed;
		public long CopiesFrame = -1;
		public ulong Keys, LastKeys;
		public long Changed;
		public int Same;
	}

	// Records made per material and stage (null for a surface's one record), added to under materialRecords' lock
	readonly System.Collections.Concurrent.ConcurrentDictionary<(GpuMaterial Material, ShaderStage Stage), StageRecords> recordsPerStage = new();

	// Frame copies use their own dictionary lock. Insertions also hold the material records lock.
	readonly Dictionary<MaterialRecordKey, uint> frameRecords = new();

	// Materials with a ringing stage, and how many; and the stages that began ringing since the frame began, whose made
	// records and draw records go at the next (ForgetRingingDraws). Under materialRecords' lock
	readonly System.Collections.Concurrent.ConcurrentDictionary<GpuMaterial, int> ringMaterials = new();
	readonly List<(GpuMaterial Material, ShaderStage Stage)> newlyRinging = new();

	/// <summary>
	/// Use CPU-driven draws after a ringing stage fills this frame's copies, or permanently if its record size changes.
	/// </summary>
	public bool Churns( GpuMaterial material, ShaderStage stage )
	{
		// Nothing looked up unless a stage draws CPU-driven for good or one filled its copies this frame
		var full = Volatile.Read( ref lastFullFrame ) == Interlocked.Read( ref frameNumber );
		if ( Volatile.Read( ref churning ) == 0 && !full ) return false;
		return recordsPerStage.TryGetValue( (material, stage), out var made ) && (made.CpuDriven || full && Volatile.Read( ref made.FullFrame ) == Interlocked.Read( ref frameNumber ));
	}

	/// <summary>
	/// Ringing stages rewrite frame-slot copies as values change. Their plans and record memos must be revalidated
	/// across frames.
	/// </summary>
	public bool Rings( GpuMaterial material ) => Volatile.Read( ref ringing ) > 0 && material is not null && ringMaterials.ContainsKey( material );

	/// <summary>Whether any material has a ringing stage (<see cref="Rings(GpuMaterial)"/>).</summary>
	public bool AnyRings => Volatile.Read( ref ringing ) > 0;

	/// <summary>Whether this stage of a material rings (<see cref="Rings(GpuMaterial)"/>), for tests.</summary>
	internal bool Rings( GpuMaterial material, ShaderStage stage ) => recordsPerStage.TryGetValue( (material, stage), out var made ) && made.Ring && !made.CpuDriven;

	// Stages that draw CPU-driven, and stages that ring: none, mostly, and then nothing is looked up per draw
	int churning, ringing;

	// The last frame a stage used all its copies in (StageRecords.FullFrame): past it, Churns looks nothing up for it
	long lastFullFrame = -1;

	/// <summary>Draw records forgotten for naming stale material records (<see cref="ForgetStale"/>), for tests and reports.</summary>
	public long DrawRecordsForgotten { get; private set; }

	/// <summary>Frames between two walks of the tables for stale records (<see cref="ForgetStale"/>): nothing asks for them again, so they may wait.</summary>
	const long ForgetEvery = 32;

	// forgetAfter bounds the next sweep. calmCheckAt is the earliest a stage can settle and is protected by the
	// material records lock.
	bool forgetPending;
	long forgetAfter, calmCheckAt = long.MaxValue;

	// The stages that ring, which CalmRinging looks at rather than at every stage there is. Under materialRecords' lock
	readonly List<(GpuMaterial Material, ShaderStage Stage, StageRecords Made)> ringingStages = new();

	// Whether this frame's copies of ringing stages' records were made, so frameRecords has something to clear at the next frame's start
	bool framesCopied;

	/// <summary>
	/// Retire draw records that reference superseded material versions or stages entering or leaving the ring. Defer
	/// slot reuse until in-flight readers finish.
	/// </summary>
	void ForgetStale()
	{
		var frame = Interlocked.Read( ref frameNumber );
		var due = Volatile.Read( ref forgetPending ) && frame >= forgetAfter;
		if ( !due && frame < Volatile.Read( ref calmCheckAt ) ) return;

		HashSet<uint> records = null;
		lock ( materialRecords )
		{
			if ( due )
			{
				forgetAfter = frame + ForgetEvery;
				Volatile.Write( ref forgetPending, false );
				ForgetRinging( ref records );
				ForgetSuperseded( ref records );
			}

			CalmRinging( frame, ref records );
		}

		if ( records is not null ) ForgetMaterialUsers( records );
	}

	// The records the stages that began ringing made. Under materialRecords' lock
	void ForgetRinging( ref HashSet<uint> records )
	{
		if ( newlyRinging.Count == 0 ) return;
		var stages = newlyRinging.ToHashSet();
		newlyRinging.Clear();
		foreach ( var (key, record) in materialRecords )
		{
			if ( !stages.Contains( (key.Material, key.Stage) ) ) continue;
			(records ??= new()).Add( record );
			materialRecords.TryRemove( key, out _ );
		}
	}

	// Each material's newest version a record was made at, and the materials a newer one has come to since the last walk,
	// whose older records go at the next (ForgetSuperseded). Under materialRecords' lock
	readonly Dictionary<GpuMaterial, int> latestVersions = new( ReferenceEqualityComparer.Instance );
	readonly HashSet<GpuMaterial> superseded = new( ReferenceEqualityComparer.Instance );

	// Under the material records lock, retire older versions even when texture streaming advances too slowly to
	// trigger the ring.
	void ForgetSuperseded( ref HashSet<uint> records )
	{
		if ( superseded.Count == 0 ) return;
		foreach ( var (key, record) in materialRecords )
		{
			if ( key.Material is not { } material || !superseded.Contains( material ) || key.Version >= latestVersions[material] ) continue;
			(records ??= new()).Add( record );
			materialRecords.TryRemove( key, out _ );
		}

		superseded.Clear();
	}

	/// <summary>Ringing stages that stopped (<see cref="CalmRinging"/>), for tests and reports.</summary>
	public int RingingCalmed { get; private set; }

	// Stop ringing once a stage stays stable for the required number of frames. Drop draw records that refer to its
	// copies, but keep the copies for reuse. Caller holds the material records lock.
	void CalmRinging( long frame, ref HashSet<uint> records )
	{
		if ( frame < calmCheckAt ) return;

		var next = long.MaxValue;
		for ( int i = ringingStages.Count - 1; i >= 0; i-- )
		{
			var (material, _, made) = ringingStages[i];
			if ( made.CpuDriven ) continue;
			if ( frame - made.Changed < CalmFrames || made.Same < CalmFrames )
			{
				next = Math.Min( next, Math.Max( made.Changed + CalmFrames, frame + CalmFrames - made.Same ) );
				continue;
			}

			// A stable stage with too many distinct values would immediately fill its persistent records and start
			// ringing again.
			if ( made.CopiesUsed >= MaxRecordsPerStage / 2 )
			{
				next = Math.Min( next, frame + CalmFrames );
				continue;
			}

			made.Ring = false;
			made.Made = made.Frames = 0;
			made.Keys = made.LastKeys = 0;
			made.Same = 0;
			Interlocked.Decrement( ref ringing );
			if ( ringMaterials.AddOrUpdate( material, 0, static ( _, n ) => n - 1 ) == 0 ) ringMaterials.TryRemove( material, out _ );
			foreach ( var slot in made.Copies )
			{
				if ( slot is not null ) (records ??= new()).UnionWith( slot );
			}

			ringingStages.RemoveAt( i );
			RingingCalmed++;
		}

		calmCheckAt = next;
	}

	/// <summary>
	/// Remove keys that would keep released materials and their textures alive. Record bytes stay valid for draws that
	/// still reference them.
	/// </summary>
	public void ForgetMaterials( IReadOnlySet<GpuMaterial> freed )
	{
		if ( freed.Count == 0 ) return;

		HashSet<uint> records = null;
		lock ( materialRecords )
		{
			foreach ( var (key, record) in materialRecords )
			{
				if ( key.Material is not { } material || !freed.Contains( material ) ) continue;
				(records ??= new()).Add( record );
				materialRecords.TryRemove( key, out _ );
			}

			lock ( frameRecords )
			{
				foreach ( var (key, record) in frameRecords )
				{
					if ( key.Material is not { } material || !freed.Contains( material ) ) continue;
					(records ??= new()).Add( record );
					frameRecords.Remove( key );
				}
			}

			foreach ( var (stage, made) in recordsPerStage )
			{
				if ( stage.Material is null || !freed.Contains( stage.Material ) ) continue;
				recordsPerStage.TryRemove( stage, out _ );
				if ( made.CpuDriven ) Interlocked.Decrement( ref churning );
				if ( made.Ring ) Interlocked.Decrement( ref ringing );
				foreach ( var slot in made.Copies )
				{
					if ( slot is not null ) (records ??= new()).UnionWith( slot );
				}
			}

			foreach ( var material in freed )
			{
				ringMaterials.TryRemove( material, out _ );
				latestVersions.Remove( material );
				superseded.Remove( material );
			}

			newlyRinging.RemoveAll( stage => stage.Material is not null && freed.Contains( stage.Material ) );
			ringingStages.RemoveAll( stage => stage.Material is not null && freed.Contains( stage.Material ) );
		}

		if ( records is not null ) ForgetMaterialUsers( records );
	}

	/// <summary>Changes when cached fragment or draw references may have been retired.</summary>
	public int RecordEpoch => Volatile.Read( ref recordEpoch );
	int recordEpoch;

	void ForgetMaterialUsers( HashSet<uint> records )
	{
		ForgetOwnerRecords( records, static ( records, key ) => records.Contains( key.Vertex ) || records.Contains( key.Pixel ) );
		lock ( materialDraws )
		{
			DrawRecordsForgotten += drawRecords.RemoveMaterials( records, materialDraws );

			// Their pages stay, so the stores still write runs and LOD records for them: they stop now, and what they wrote is
			// cleared before the slots are reused (FreeDraws)
			if ( materialDraws.Count > 0 && (Meshlets is not null || Lods is not null) )
			{
				var gone = materialDraws.ToHashSet();
				Meshlets?.ForgetDraws( gone );
				Lods?.ForgetDraws( gone );
			}

			ForgetDraws( materialDraws );
		}

		Interlocked.Increment( ref recordEpoch );
	}

	void ForgetOwnerRecords<T>( T state, Func<T, OwnerRecordKey, bool> matches )
	{
		foreach ( var (_, cache) in ownerDraws )
		{
			lock ( cache )
			{
				foreach ( var (key, _) in cache )
				{
					if ( matches( state, key ) ) cache.Remove( key );
				}
			}
		}

		lock ( releasableFragments )
		{
			foreach ( var (first, run) in releasableFragments )
			{
				if ( !matches( state, run.Key ) ) continue;
				run.Cache.TryRemove( run.Key, out _ );
				RetireFragmentRun( first, run.SizeClass );
			}
		}
	}

	/// <summary>Records in each table, for reports.</summary>
	public (int Geometry, int Draws, int Materials) Records
	{
		get
		{
			lock ( geometryRecords ) return (geometryRecords.Count, drawRecords.Count, materialRecords.Count);
		}
	}

	//
	// Per frame: instance records and commands
	//

	sealed class Chunk
	{
		public BufferHandle Buffer;
		public int Slot;
		public long Size;
		public long Used;
		public ulong CullFrame;

		/// <summary>Turns of its frame slot in a row it wasn't taken from: past <see cref="IdleChunkTurns"/> it's freed.</summary>
		public int IdleTurns;
	}

	/// <summary>Idle turns before freeing an unused chunk, including the first when the slot stops drawing.</summary>
	internal const int IdleChunkTurns = 200;

	/// <summary>Idle turns before freeing an oversized cull chunk, so a spike doesn't hold one per frame slot for long.</summary>
	const int IdleLargeCullChunkTurns = 20;

	/// <summary>Minimum chunk size. Large upload chunks double, device culls use finer size classes.</summary>
	const long ChunkBytes = 4L << 20;

	static long ChunkSize( long bytes, bool cull )
	{
		if ( bytes <= ChunkBytes ) return ChunkBytes;
		if ( !cull ) return (long)BitOperations.RoundUpToPowerOf2( (ulong)bytes );

		// A cull can ask for hundreds of MiB at once. Leave room for counts to drift without
		// doubling the allocation as soon as a view crosses a power of two.
		var step = 1L << (BitOperations.Log2( (ulong)bytes ) - 4);
		return (bytes + step - 1) & -step;
	}

	/// <summary>Frame chunks there are, for tests.</summary>
	internal int FrameChunks
	{
		get
		{
			lock ( uploads ) lock ( cullRegions ) return uploads.Frames.Sum( f => f.Count ) + cullRegions.Frames.Sum( f => f.Count );
		}
	}

	/// <summary>
	/// Keep at least three frame slots and one more than the number of frames in flight. The GPU must finish reading a
	/// slot before the CPU reuses it.
	/// </summary>
	internal int FrameSlots { get; }

	sealed class FrameChunksByMemory
	{
		public readonly List<Chunk>[] Frames;
		public Chunk Current;

		public FrameChunksByMemory( int slots )
		{
			Frames = new List<Chunk>[slots];
			for ( int i = 0; i < slots; i++ ) Frames[i] = new();
		}
	}

	readonly FrameChunksByMemory uploads, cullRegions;
	int frame;

	/// <summary>Rotate the upload ring and reclaim completed device culls.</summary>
	public void BeginFrame()
	{
		// Released fragment runs the frames still in flight can't read any more
		lock ( releasableFragments )
		{
			frameNumber++;
			var kept = 0;
			for ( int i = 0; i < releasedFragments.Count; i++ )
			{
				var (released, first, sizeClass) = releasedFragments[i];
				if ( frameNumber - released <= FrameSlots )
				{
					releasedFragments[kept++] = (released, first, sizeClass);
					continue;
				}

				if ( !freeFragments.TryGetValue( sizeClass, out var free ) ) freeFragments[sizeClass] = free = new();
				free.Push( first );
			}

			releasedFragments.RemoveRange( kept, releasedFragments.Count - kept );
		}

		// Released visibility the same way: free once no frame in flight reads it, and owners without room look again
		lock ( visibilityOwners )
		{
			visibilityFrame++;
			if ( releasedVisibility.Count > 0 )
			{
				var kept = 0;
				var aged = false;
				for ( int i = 0; i < releasedVisibility.Count; i++ )
				{
					var (released, run) = releasedVisibility[i];
					if ( visibilityFrame - released > FrameSlots )
					{
						if ( run.Fragments > 0 ) visibilityStamps.Free( run.First, run.Fragments );
						visibilityWords.Free( run.VertexBase / 32, run.Words );
						aged |= run.Aged;
					}
					else releasedVisibility[kept++] = (released, run);
				}

				if ( kept < releasedVisibility.Count ) visibilityGeneration++;
				releasedVisibility.RemoveRange( kept, releasedVisibility.Count - kept );

				// Records and plans kept while owners found no room name none: made again, they find the room aged runs left
				if ( aged ) visibilityEpoch++;
			}

			AgeVisibility();
			GrowOwnerVisibility();
		}

		frame = (frame + 1) % FrameSlots;
		Recycle( uploads );
		Recycle( cullRegions );

		lock ( frameVisibility )
		{
			frameVisibility.Clear();
			SetFrameBitBase( Volatile.Read( ref ownerVisibilityBits ) );
			frameVisibilityFragments = 0;
			LastFrameVisibilityBits = frameVisibilityBits;
			frameVisibilityBits = 0;
		}

		// Ringing stages' copies are this frame's afresh: last frame's were handed out of another frame slot
		if ( Volatile.Read( ref framesCopied ) )
		{
			// Flag first: a copy made meanwhile sets it again, so the next frame clears that too
			Volatile.Write( ref framesCopied, false );
			lock ( frameRecords ) frameRecords.Clear();
		}

		ForgetStale();
	}

	void Recycle( FrameChunksByMemory chunksByMemory )
	{
		lock ( chunksByMemory )
		{
			var cull = chunksByMemory == cullRegions;
			var chunks = chunksByMemory.Frames[cull ? 0 : frame];
			for ( int i = chunks.Count - 1; i >= 0; i-- )
			{
				var chunk = chunks[i];
				// Only device culls share a pool across frames. They have no CPU readers. Both
				// queues must have passed the last use before another frame overwrites it.
				if ( cull && chunk.Used != 0 && !gpu.IsFrameComplete( chunk.CullFrame ) ) continue;
				chunk.IdleTurns = chunk.Used == 0 ? chunk.IdleTurns + 1 : 0;
				chunk.Used = 0;
				var idleTurns = cull && chunk.Size > ChunkBytes ? IdleLargeCullChunkTurns : IdleChunkTurns;
				if ( chunk.IdleTurns <= idleTurns ) continue;

				// The frame that last used it is done; its buffer goes once the GPU is done like anything destroyed.
				chunks.RemoveAt( i );
				lock ( pagesLock ) owned.Remove( chunk.Buffer );
				gpu.Destroy( chunk.Buffer );
			}

			// A pooled chunk is stamped with this frame under the lock before workers can append to it.
			Volatile.Write( ref chunksByMemory.Current, !cull && chunks.Count > 0 ? chunks[0] : null );
		}
	}

	/// <summary>
	/// Allocate host-visible storage for this frame's instance records and indirect commands. Workers claim space
	/// atomically and lock only when switching chunks.
	/// </summary>
	public (BufferHandle Buffer, int Slot, long Offset) Allocate( int bytes ) => Allocate( bytes, uploads, MemoryLocation.Upload );

	/// <summary>Room for GPU-written cull output; its CPU-written input must be copied from staging.</summary>
	internal (BufferHandle Buffer, int Slot, long Offset) AllocateDeviceCull( int bytes ) => Allocate( bytes, cullRegions, MemoryLocation.Device );

	(BufferHandle Buffer, int Slot, long Offset) Allocate( int bytes, FrameChunksByMemory chunksByMemory, MemoryLocation memory )
	{
		var aligned = (bytes + 15L) & ~15L;
		long offset;
		if ( Volatile.Read( ref chunksByMemory.Current ) is { } chunk && Take( chunk, aligned, out offset ) ) return (chunk.Buffer, chunk.Slot, offset);

		lock ( chunksByMemory )
		{
			// Another chunk of the frame's with room, else a new one; it becomes the current one
			Chunk found = null;
			offset = 0;
			var cull = chunksByMemory == cullRegions;
			var chunks = chunksByMemory.Frames[cull ? 0 : frame];
			foreach ( var c in chunks )
			{
				if ( cull )
				{
					if ( c.Used != 0 && c.CullFrame != gpu.FrameNumber ) continue;
					// Don't pin a spike's allocation with small views once demand subsides.
					if ( c.Used == 0 && c.Size > Math.Max( ChunkBytes, aligned * 2 ) ) continue;
				}
				if ( Take( c, aligned, out offset ) )
				{
					found = c;
					break;
				}
			}

			if ( found is null )
			{
				var size = ChunkSize( aligned, cull );
				var buffer = gpu.CreateBuffer( new BufferInfo { Size = size, Usage = BufferUsage.Storage | BufferUsage.Indirect, Memory = memory, Name = memory == MemoryLocation.Upload ? "Borealis GPU-driven frame" : "Borealis GPU-driven cull regions" } );
				lock ( pagesLock ) owned.Add( buffer );
				// The ids name a frame chunk's instance records by its slot in 10 bits (BorealisGpuDrivenIds)
				found = new Chunk { Buffer = buffer, Slot = gpu.EncodableBindlessIndex( buffer ), Size = size };
				// First fit prefers the smallest available device chunk. Keep the upload ring's order.
				var index = chunks.Count;
				if ( cull ) while ( index > 0 && chunks[index - 1].Size > size ) index--;
				chunks.Insert( index, found );
				Take( found, aligned, out offset );
			}

			if ( cull ) found.CullFrame = gpu.FrameNumber;
			Volatile.Write( ref chunksByMemory.Current, found );
			return (found.Buffer, found.Slot, offset);
		}
	}

	/// <summary>Take room in a chunk by an atomic add; false when it's full (what was added past its end is never used).</summary>
	static bool Take( Chunk chunk, long bytes, out long offset )
	{
		offset = 0;
		if ( Volatile.Read( ref chunk.Used ) + bytes > chunk.Size ) return false;

		var end = Interlocked.Add( ref chunk.Used, bytes );
		offset = end - bytes;
		return end <= chunk.Size;
	}

	public void Dispose()
	{
		geometry.Dispose();
		draws.Dispose();
		materials.Dispose();
		fragments.Dispose();
		lighting.Dispose();
		lock ( pagesLock )
		{
			foreach ( var buffer in owned ) gpu.Destroy( buffer );
			owned.Clear();
		}
	}
}
