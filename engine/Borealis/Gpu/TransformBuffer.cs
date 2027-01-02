using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Transforms and per-view instance IDs (<c>sbox/transform.slangh</c>). Views reference entries through <c>ids[first + i]</c>.
/// Rigid meshes keep one versioned slot and aggregates keep a run of slots. Per-frame entries start at <see cref="FrameBase"/>.
/// </summary>
internal sealed class TransformBuffer : IDisposable
{
	/// <summary>
	/// One instance: row-major 3x4 transform and instance data.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Entry
	{
		public Vector4 Row0;
		public Vector4 Row1;
		public Vector4 Row2;
		public float Alpha;
		public uint TintRgb888;

		/// <summary>A skinned base entry's first vertex in the vertex cache; a kept rigid entry's frame it got its owner (<see cref="Previous"/>).</summary>
		public uint VertexCacheOffset;

		/// <summary>
		/// Nonzero enables skinning with this many weights; bone matrices start two entries later.
		/// </summary>
		public uint BlendWeightCount;
	}

	const int FramesInFlight = 3;
	static readonly int EntrySize = Marshal.SizeOf<Entry>();

	readonly GpuBuffer<Entry>[] buffers = new GpuBuffer<Entry>[FramesInFlight];

	/// <summary>
	/// The frame each of <see cref="buffers"/> was last current for.
	/// </summary>
	readonly int[] bufferFrames = new int[FramesInFlight];
	readonly int[] oversized = new int[FramesInFlight];
	int ring;

	const int LargeView = 16384;

	// A nested view can read its parent's immutable kept slots. Frame entries (including skinning and
	// view-specific tints) occupy disjoint tails after the parent's own entries.
	TransformBuffer parent;
	int borrowedBase, nextChild, childEntries;

	internal bool Borrowing => parent is not null;
	// A child's cached instance IDs survive new allocations, but not a different lender or any
	// reuse of its slots. Generations are unique across views and assigned before the sweep.
	int slotLayout;
	internal int BorrowedLayout => parent?.slotLayout ?? 0;
	internal int SharedUploads { get; private set; }

	internal bool CanLendTo( TransformBuffer child ) => !Borrowing && !TracksSkins && !child.TracksSkins
		&& World is not null && ReferenceEquals( World, child.World ) && keptCapacity >= LargeView
		&& Current is not null;

	readonly UploadRing<uint> idRing = new( "Borealis instance ids", GpuBuffer.UsageFlags.Vertex );
	Entry[] entries = new Entry[256];
	uint[] ids = new uint[256];

	/// <summary>
	/// First instance ID of each aggregate's fragment run, by world index and stamped with the frame that wrote it.
	/// Shared by the passes using this buffer, never by another render system drawing the same world.
	/// </summary>
	(int Generation, int FirstInstancePlusOne)[] aggregateInstances = [];

	/// <summary>
	/// Uploaded instance IDs. Owned here to avoid the scenesystem's fixed capacity.
	/// </summary>
	public GpuBuffer<uint> InstanceIds => idRing.Current;

	/// <summary>
	/// Frame entries written this frame.
	/// </summary>
	public int Count { get; private set; }

	/// <summary>
	/// Instance ids written this frame.
	/// </summary>
	public int InstanceCount { get; private set; }

	/// <summary>
	/// The buffer this frame's entries went into, after <see cref="Upload"/>.
	/// </summary>
	public GpuBuffer<Entry> Current { get; private set; }

	/// <summary>
	/// Last frame's buffer, or null: kept slots hold the same object in both while their owner stamps agree
	/// (<see cref="Entry.VertexCacheOffset"/>), and skinned base entries name theirs (<see cref="AddSkinned"/>).
	/// </summary>
	public GpuBuffer<Entry> Previous { get; private set; }

	/// <summary>
	/// Globally unique frame generation, preventing slot reuse across cameras' buffers.
	/// </summary>
	public int Generation { get; private set; }

	static int lastGeneration;

	/// <summary>
	/// The first frame entry's slot: the kept entries come first, and their number only changes between frames.
	/// </summary>
	public int FrameBase => Borrowing ? borrowedBase : keptCapacity;

	/// <summary>
	/// The world the frame draws, whose indices key its objects' frame entries: an object another world holds as a
	/// sub-world's has another index there (<see cref="RenderObject.IndexIn"/>).
	/// </summary>
	public RenderWorld World { get; set; }

	public void Clear( TransformBuffer borrow = null )
	{
		parent = borrow;
		borrowedBase = borrow?.nextChild ?? 0;
		Count = 0;
		InstanceCount = 0;
		Generation = Interlocked.Increment( ref lastGeneration );
		if ( slotLayout == 0 ) slotLayout = Generation;

		frame++;
		dirty[frame % FramesInFlight].Clear();
		if ( wanted > 0 ) MakeSlots( wanted );
		wanted = 0;
		if ( wantedRuns.Count > 0 ) MakeRuns();
		if ( frame % SweepInterval == 0 ) Sweep();
	}

	// Persistent entries, owners and last-used frames share the same slot index.
	Entry[] kept = [];
	RenderObject[] owners = [];
	int[] used = [];
	int keptCapacity;

	/// <summary>
	/// By slot: the length of the run that starts there (<see cref="KeptRunFor"/>), -1 for a run's later slots, 0 for a
	/// slot of its own. A run's first slot says when it was last drawn for all of it.
	/// </summary>
	int[] runs = [];

	/// <summary>
	/// Objects drawn this frame that wanted a run of kept slots: made before the next frame.
	/// </summary>
	readonly List<(RenderObject Owner, int Index, int Count)> wantedRuns = new();

	/// <summary>
	/// Kept slots runs can take, as ranges in slot order, neighbours merged: runs given back and the slots made for runs. A run
	/// takes the smallest range it fits in, and what's left of that stays free.
	/// </summary>
	readonly List<(int Start, int Length)> freeRanges = new();

	// Slots no one has, as a stack
	int[] free = [];
	int freeCount;

	/// <summary>
	/// Each object's kept slot and the entry version it holds, by world index. The slot is the object's while
	/// <see cref="owners"/> says so.
	/// </summary>
	(int Slot, int Version)[] keptByIndex = [];

	/// <summary>
	/// Objects drawn this frame that wanted a kept slot when none was free: the slots made before the next frame.
	/// </summary>
	int wanted;

	/// <summary>
	/// This buffer's frames, and the kept slots written in each of the last <see cref="FramesInFlight"/>: a GPU buffer last
	/// current three frames ago needs those.
	/// </summary>
	int frame;
	readonly List<int>[] dirty = [new(), new(), new()];

	/// <summary>
	/// Frames a kept slot can go undrawn before it's given back, and how often to look for those.
	/// </summary>
	internal const int SlotLifetime = 256;
	const int SweepInterval = 64;

	/// <summary>
	/// Kept slots made so far and kept entries written, for the tests.
	/// </summary>
	internal int KeptCapacity => keptCapacity;
	internal int KeptWrites { get; private set; }

	/// <summary>
	/// A rigid object's kept entry, by its world index: its slot, rewritten only when <paramref name="version"/> isn't the one it
	/// holds. An object without one takes a free slot, or this frame a frame entry when there's none, and a slot is made for it
	/// before the next frame. Reads nothing of the object while its entry is current.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public int KeptSlotFor( int index, MeshObject obj, in Matrix m, int version )
	{
		if ( parent is not null )
		{
			var shared = parent.MatchingSlot( index, obj, version, 0 );
			return shared >= 0 ? shared : SlotFor( obj, m, obj.Tint );
		}

		if ( (uint)index >= (uint)keptByIndex.Length ) Array.Resize( ref keptByIndex, Math.Max( index + 1, keptByIndex.Length * 2 ) );

		ref var keep = ref keptByIndex[index];
		var slot = keep.Slot;
		if ( (uint)slot < (uint)keptCapacity && owners[slot] == obj )
		{
			if ( keep.Version != version )
			{
				WriteKept( slot, m, obj.Tint );
				keep.Version = version;
			}

			used[slot] = frame;
			return slot;
		}

		if ( freeCount == 0 )
		{
			if ( ObjectSlot( obj ).Generation != Generation ) wanted++;
			return SlotFor( obj, m, obj.Tint );
		}

		slot = free[--freeCount];
		owners[slot] = obj;
		used[slot] = frame;
		kept[slot].VertexCacheOffset = (uint)frame;
		keep = (slot, version);
		WriteKept( slot, m, obj.Tint );
		return slot;
	}

	/// <summary>
	/// Return the first slot of a persistent run, or -1 while a new run awaits allocation between frames.
	/// <paramref name="write"/> indicates that the caller must populate the run for this version.
	/// </summary>
	public int KeptRunFor( int index, RenderObject obj, int count, int version, out bool write )
	{
		if ( parent is not null )
		{
			write = false;
			return parent.MatchingSlot( index, obj, version, count );
		}

		if ( (uint)index >= (uint)keptByIndex.Length ) Array.Resize( ref keptByIndex, Math.Max( index + 1, keptByIndex.Length * 2 ) );

		ref var keep = ref keptByIndex[index];
		var slot = keep.Slot;
		if ( (uint)slot < (uint)keptCapacity && owners[slot] == obj && runs[slot] > 0 )
		{
			if ( runs[slot] == count )
			{
				write = keep.Version != version;
				keep.Version = version;
				used[slot] = frame;
				return slot;
			}

			// Release resized runs immediately. GPU updates are ordered after earlier reads.
			ReleaseRun( slot );
		}

		write = false;
		if ( count > 0 ) wantedRuns.Add( (obj, index, count) );
		return -1;
	}

	// A child never changes the parent's slot assignments. Missing or changed objects use ordinary frame entries.
	int MatchingSlot( int index, RenderObject obj, int version, int length )
	{
		if ( (uint)index >= (uint)keptByIndex.Length ) return -1;
		var (slot, stored) = keptByIndex[index];
		return stored == version && (uint)slot < (uint)keptCapacity && owners[slot] == obj && runs[slot] == length ? slot : -1;
	}

	/// <summary>Write a kept entry of a run from a world transform and a tint.</summary>
	public void WriteKept( int slot, in Matrix m, Color tint )
	{
		kept[slot] = MakeEntry( m, tint ) with { VertexCacheOffset = kept[slot].VertexCacheOffset };
		dirty[frame % FramesInFlight].Add( slot );
		KeptWrites++;
	}

	/// <summary>Write a kept entry of a run from a transform in native's row layout and a tint.</summary>
	public void WriteKept( int slot, in Matrix3x4 m, Color tint )
	{
		kept[slot] = new Entry { Row0 = m.Row0, Row1 = m.Row1, Row2 = m.Row2, Alpha = tint.a, TintRgb888 = PackRgb888( tint ), VertexCacheOffset = kept[slot].VertexCacheOffset };
		dirty[frame % FramesInFlight].Add( slot );
		KeptWrites++;
	}

	/// <summary>
	/// The runs asked for last frame, between frames, each in one piece with no entry written yet: the smallest free range
	/// it fits in, else slots made for runs. An object's run asked for twice is made once.
	/// </summary>
	void MakeRuns()
	{
		foreach ( var (owner, index, count) in wantedRuns )
		{
			// Asked for twice in a frame (the resident refresh and a view that draws it itself): made once
			if ( (uint)index < (uint)keptByIndex.Length && keptByIndex[index] is { Version: int.MinValue, Slot: var made } && (uint)made < (uint)keptCapacity && owners[made] == owner && runs[made] == count ) continue;

			var start = TakeRange( count );
			if ( start < 0 )
			{
				// The free range at the end, if any, grows to fit it
				var tail = freeRanges.Count > 0 && freeRanges[^1] is var last && last.Start + last.Length == keptCapacity ? last.Length : 0;
				var from = keptCapacity;
				GrowKept( count - tail );
				GiveRange( from, keptCapacity - from );
				start = TakeRange( count );
			}

			if ( (uint)index >= (uint)keptByIndex.Length ) Array.Resize( ref keptByIndex, Math.Max( index + 1, keptByIndex.Length * 2 ) );
			for ( int i = 0; i < count; i++ )
			{
				owners[start + i] = owner;
				runs[start + i] = i == 0 ? count : -1;
				kept[start + i].VertexCacheOffset = (uint)frame;
			}

			used[start] = frame;
			keptByIndex[index] = (start, int.MinValue);
		}

		wantedRuns.Clear();
	}

	/// <summary>The first slot of the smallest free range <paramref name="count"/> slots fit in, taken from it; -1 when none does.</summary>
	int TakeRange( int count )
	{
		var best = -1;
		for ( int i = 0; i < freeRanges.Count; i++ )
		{
			var length = freeRanges[i].Length;
			if ( length >= count && (best < 0 || length < freeRanges[best].Length) )
			{
				best = i;
				if ( length == count ) break;
			}
		}

		if ( best < 0 ) return -1;
		var (start, have) = freeRanges[best];
		if ( have == count ) freeRanges.RemoveAt( best );
		else freeRanges[best] = (start + count, have - count);
		return start;
	}

	/// <summary>Make slots [<paramref name="start"/>, +<paramref name="length"/>) free for runs, merged with free neighbours.</summary>
	void GiveRange( int start, int length )
	{
		if ( length <= 0 ) return;

		// The first range after it
		int lo = 0, hi = freeRanges.Count;
		while ( lo < hi )
		{
			var mid = (lo + hi) >> 1;
			if ( freeRanges[mid].Start < start ) lo = mid + 1;
			else hi = mid;
		}

		var end = start + length;
		if ( lo < freeRanges.Count && freeRanges[lo].Start == end )
		{
			end += freeRanges[lo].Length;
			freeRanges.RemoveAt( lo );
		}

		if ( lo > 0 && freeRanges[lo - 1] is var before && before.Start + before.Length == start )
		{
			freeRanges[lo - 1] = (before.Start, end - before.Start);
			return;
		}

		freeRanges.Insert( lo, (start, end - start) );
	}

	/// <summary>Give back the run starting at <paramref name="slot"/>: its slots are no one's, free for another run.</summary>
	void ReleaseRun( int slot )
	{
		slotLayout = Generation;
		var length = runs[slot];
		for ( int i = 0; i < length; i++ )
		{
			owners[slot + i] = null;
			runs[slot + i] = 0;
		}

		GiveRange( slot, length );
	}

	/// <summary>
	/// Reuse available space between runs before extending the frame base for individual objects.
	/// </summary>
	void MakeSlots( int count )
	{
		count = Math.Max( 64, count );
		var first = TakeRange( count );
		if ( first < 0 )
		{
			first = keptCapacity;
			GrowKept( count );
		}

		for ( int slot = first + count - 1; slot >= first; slot-- )
			free[freeCount++] = slot;
	}

	/// <summary>
	/// Keep geometric growth for the CPU arrays. Only slots assigned to the allocator belong in each GPU buffer.
	/// </summary>
	void GrowKept( int count )
	{
		keptCapacity += count;
		if ( keptCapacity <= kept.Length ) return;

		var capacity = Math.Max( keptCapacity, kept.Length + Math.Max( kept.Length / 2, 64 ) );
		Array.Resize( ref kept, capacity );
		Array.Resize( ref owners, capacity );
		Array.Resize( ref used, capacity );
		Array.Resize( ref runs, capacity );
		Array.Resize( ref free, capacity );
	}

	/// <summary>
	/// Give back the kept slots of objects not drawn for <see cref="SlotLifetime"/> frames: removed, or out of view.
	/// </summary>
	void Sweep()
	{
		for ( int slot = 0; slot < keptCapacity; slot++ )
		{
			// A run's later slots go with its first, and it's kept whole for another run as long
			if ( runs[slot] < 0 || owners[slot] is null || frame - used[slot] < SlotLifetime ) continue;

			if ( runs[slot] > 0 )
			{
				var length = runs[slot];
				ReleaseRun( slot );
				slot += length - 1;
				continue;
			}

			slotLayout = Generation;
			owners[slot] = null;
			free[freeCount++] = slot;
		}

		for ( int i = 0; i < skins.Length; i++ )
			if ( skins[i].Owner is not null && frame - skins[i].Frame >= SlotLifetime ) skins[i] = default;
	}

	/// <summary>
	/// Each object's frame entry this frame, by its world index, and the <see cref="Generation"/> it was written in. Kept
	/// here rather than on the objects: writing an object while workers read it to cull shadow views makes the cores fight
	/// over its memory.
	/// </summary>
	(int Generation, int Slot)[] objectSlots = [];

	/// <summary>
	/// An object's index in <see cref="World"/>, or its own world's when there's none or that doesn't hold it.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	int IndexOf( RenderObject obj )
	{
		if ( World is null || ReferenceEquals( obj.World, World ) ) return obj.Index;
		var index = obj.IndexIn( World );
		return index >= 0 ? index : obj.Index;
	}

	/// <summary>
	/// An object's frame entry this frame: written the first time a view asks for it, the same slot after that.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public int SlotFor( RenderObject obj, in Matrix m, Color tint )
	{
		ref var entry = ref ObjectSlot( obj );
		if ( entry.Generation == Generation ) return entry.Slot;

		entry = (Generation, Add( m, tint ));
		return entry.Slot;
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	ref (int Generation, int Slot) ObjectSlot( RenderObject obj )
	{
		var index = IndexOf( obj );
		if ( (uint)index >= (uint)objectSlots.Length ) Array.Resize( ref objectSlots, Math.Max( index + 1, objectSlots.Length * 2 ) );
		return ref objectSlots[index];
	}

	/// <summary>
	/// The entry an object was given this frame, kept or not, or -1 - for the tests.
	/// </summary>
	internal int SlotOf( RenderObject obj )
	{
		var index = IndexOf( obj );
		if ( (uint)index < (uint)keptByIndex.Length && keptByIndex[index].Slot is var slot && (uint)slot < (uint)keptCapacity && owners[slot] == obj && used[slot] == frame )
			return slot;

		return (uint)index < (uint)objectSlots.Length && objectSlots[index].Generation == Generation ? objectSlots[index].Slot : -1;
	}

	/// <summary>
	/// Write or reuse rigid per-draw entries across all LODs, combining object and draw tints
	/// (<c>CBaseSceneObjectDesc</c>). Returns the first slot.
	/// </summary>
	public int TintedSlotsFor( RenderObject obj, in Matrix m, Color tint, RenderMesh mesh )
	{
		ref var slot = ref ObjectSlot( obj );
		if ( slot.Generation == Generation ) return slot.Slot;

		slot = (Generation, FrameBase + Count);
		for ( int lod = 0; lod < mesh.LodCount; lod++ )
		{
			foreach ( var draw in mesh.DrawsForLod( lod ) )
			{
				var drawTint = draw.Tint ?? Vector3.One;
				Add( m, new Color( tint.r * drawTint.x, tint.g * drawTint.y, tint.b * drawTint.z, tint.a ) );
			}
		}

		return slot.Slot;
	}

	/// <summary>Where the aggregate's fragment instance IDs start this frame, or -1 when none were written.</summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal int AggregateFirstInstance( int index )
	{
		if ( (uint)index >= (uint)aggregateInstances.Length ) return -1;
		ref readonly var run = ref aggregateInstances[index];
		return run.Generation == Generation ? run.FirstInstancePlusOne - 1 : -1;
	}

	internal void SetAggregateFirstInstance( int index, int firstInstance )
	{
		if ( index >= aggregateInstances.Length ) Array.Resize( ref aggregateInstances, Math.Max( index + 1, aggregateInstances.Length * 2 ) );
		aggregateInstances[index] = (Generation, firstInstance + 1);
	}

	/// <summary>
	/// Append a transform slot to the instance-ID stream and return its index.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public int AddInstance( int slot )
	{
		if ( InstanceCount == ids.Length ) Array.Resize( ref ids, ids.Length * 2 );

		ids[InstanceCount] = (uint)slot;
		return InstanceCount++;
	}

	/// <summary>
	/// This buffer's frames so far: one more each <see cref="Clear"/>.
	/// </summary>
	public int Frame => frame;

	/// <summary>
	/// Append instance ids, returning the first one's index.
	/// </summary>
	public int AddInstances( ReadOnlySpan<uint> slots )
	{
		if ( InstanceCount + slots.Length > ids.Length ) Array.Resize( ref ids, Math.Max( InstanceCount + slots.Length, ids.Length * 2 ) );

		var first = InstanceCount;
		slots.CopyTo( ids.AsSpan( first ) );
		InstanceCount += slots.Length;
		return first;
	}

	/// <summary>
	/// The instance ids written this frame from <paramref name="first"/> on.
	/// </summary>
	public ReadOnlySpan<uint> InstancesFrom( int first ) => ids.AsSpan( first, InstanceCount - first );

	/// <summary>
	/// Count a kept slot, or a run by its first slot, as drawn this frame, as <see cref="KeptSlotFor"/> does for a current one.
	/// </summary>
	public void KeepUsed( int slot )
	{
		if ( (uint)slot < (uint)keptCapacity ) used[slot] = frame;
	}

	/// <summary>
	/// Write a frame entry: a transform and tint, returning its slot.
	/// </summary>
	public int Add( in Matrix m, Color tint )
	{
		if ( Count == entries.Length ) Array.Resize( ref entries, entries.Length * 2 );

		// Most objects share a tint: pack it once
		if ( tint.r != packedTint.r || tint.g != packedTint.g || tint.b != packedTint.b )
		{
			packedTint = tint;
			packedRgb = PackRgb888( tint );
		}

		ref var entry = ref entries[Count];
		entry = MakeEntry( m, packedRgb );
		entry.Alpha = tint.a;
		return FrameBase + Count++;
	}

	Color packedTint = Color.White;
	uint packedRgb = PackRgb888( Color.White );

	/// <summary>
	/// Write a frame entry from a transform already in native's row layout (<c>matrix3x4_t</c>) and a tint, returning its slot.
	/// </summary>
	public int Add( in Matrix3x4 m, Color tint )
	{
		if ( Count == entries.Length ) Array.Resize( ref entries, entries.Length * 2 );

		entries[Count] = new Entry { Row0 = m.Row0, Row1 = m.Row1, Row2 = m.Row2, Alpha = tint.a, TintRgb888 = PackRgb888( tint ) };
		return FrameBase + Count++;
	}

	/// <summary>
	/// A rigid object's entry: its matrix and tint, with no skinning.
	/// </summary>
	internal static Entry MakeEntry( in Matrix m, Color tint )
	{
		var entry = MakeEntry( m, PackRgb888( tint ) );
		entry.Alpha = tint.a;
		return entry;
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static Entry MakeEntry( in Matrix m, uint tintRgb888 )
	{
		// Transpose into native column-vector layout.
		return new Entry
		{
			Row0 = new( m.M11, m.M21, m.M31, m.M41 ),
			Row1 = new( m.M12, m.M22, m.M32, m.M42 ),
			Row2 = new( m.M13, m.M23, m.M33, m.M43 ),
			TintRgb888 = tintRgb888,
		};
	}

	/// <summary>A skinned object's base slots plus 1 by model mesh, each with the frame it was written, and the last of those.</summary>
	record struct Skin( MeshObject Owner, RenderMesh Mesh, int Frame, (int Frame, int Slot)[] Meshes );

	/// <summary>Skinned objects' base slots, by world index.</summary>
	Skin[] skins = [];

	/// <summary>
	/// Whether skinned base entries name their mesh's base slot last frame, for object motion (<see cref="RenderView.ObjectMotion"/>):
	/// off, they name none and nothing is tracked, so a frame that starts reading motion gets its skinned meshes' from the next.
	/// </summary>
	public bool TracksSkins { get; set; }

	/// <summary>
	/// Each object's skinning slots by model mesh, by world index. Kept here rather than on the objects: a child view (water
	/// refraction) skins an object again while its parent still draws it.
	/// </summary>
	(int Generation, int[] Slots)[] skinSlots = [];

	/// <summary>An object's skinning slots to fill in this frame: -1 for a mesh no view has skinned yet.</summary>
	public int[] SkinSlotsFor( MeshObject obj )
	{
		var index = IndexOf( obj );
		if ( (uint)index >= (uint)skinSlots.Length ) Array.Resize( ref skinSlots, Math.Max( index + 1, skinSlots.Length * 2 ) );

		ref var entry = ref skinSlots[index];
		if ( entry.Generation == Generation ) return entry.Slots;

		var count = obj.Mesh.ModelMeshCount;
		entry = (Generation, entry.Slots?.Length == count ? entry.Slots : new int[count]);
		entry.Slots.AsSpan().Fill( -1 );
		return entry.Slots;
	}

	/// <summary>An object's skinning slots this frame, or null when no view skinned it or <see cref="World"/> doesn't hold it.</summary>
	public int[] SkinSlotsOf( MeshObject obj )
	{
		var index = World is null ? obj.Index : obj.IndexIn( World );
		return (uint)index < (uint)skinSlots.Length && skinSlots[index].Generation == Generation ? skinSlots[index].Slots : null;
	}

	/// <summary>
	/// Append base, morph and bone frame entries for <paramref name="owner"/>'s model mesh <paramref name="mesh"/>; return the
	/// base slot (<c>CAnimatableSceneObjectDesc::AllocateTransforms</c>, <c>SetupBones</c>). Vertex-cache offset is assigned later.
	/// </summary>
	public int AddSkinned( MeshObject owner, int mesh, Color tint, int blendWeights, ReadOnlySpan<Matrix3x4> bones )
	{
		var count = 2 + bones.Length;
		while ( Count + count > entries.Length ) Array.Resize( ref entries, entries.Length * 2 );

		var local = Count;
		ref var first = ref entries[local];
		first = default;

		// Match native's base-entry animation fields; Row2.w, which no shader reads, is the mesh's base slot last frame plus 1
		first.Row0 = new( 0, 0, 1, 1 );
		first.Row2.w = TracksSkins ? LastSkinSlot( owner, mesh, FrameBase + local ) : 0;
		first.Alpha = tint.a;
		first.TintRgb888 = PackRgb888( tint );
		first.VertexCacheOffset = uint.MaxValue;
		first.BlendWeightCount = (uint)blendWeights;

		entries[local + 1] = default;

		for ( int i = 0; i < bones.Length; i++ )
		{
			ref var bone = ref entries[local + 2 + i];
			bone = default;
			bone.Row0 = bones[i].Row0;
			bone.Row1 = bones[i].Row1;
			bone.Row2 = bones[i].Row2;
		}

		// SetupBones copies the extra data into the first bone too
		if ( bones.Length > 0 )
		{
			ref var bone = ref entries[local + 2];
			bone.Alpha = first.Alpha;
			bone.TintRgb888 = first.TintRgb888;
			bone.VertexCacheOffset = first.VertexCacheOffset;
			bone.BlendWeightCount = first.BlendWeightCount;
		}

		Count += count;
		return FrameBase + local;
	}

	/// <summary>
	/// A rigid mesh that can morph (no skeleton): its object's entry, as <see cref="Add(in Matrix, Color)"/> writes it and as
	/// skinning with no weights reads it, then its morph entry (<see cref="SetMorphSubrect"/>), as native keeps a rigid
	/// object's after its transform. Returns the object's slot.
	/// </summary>
	public int AddMorphable( in Matrix m, Color tint )
	{
		var slot = Add( m, tint );
		if ( Count == entries.Length ) Array.Resize( ref entries, entries.Length * 2 );
		entries[Count++] = default;
		return slot;
	}

	/// <summary>Note <paramref name="slot"/> as the owner's mesh's base slot this frame; its base slot last frame plus 1, or 0.</summary>
	int LastSkinSlot( MeshObject owner, int mesh, int slot )
	{
		var index = IndexOf( owner );
		if ( (uint)index >= (uint)skins.Length ) Array.Resize( ref skins, Math.Max( index + 1, skins.Length * 2 ) );

		ref var skin = ref skins[index];
		if ( skin.Owner != owner || skin.Mesh != owner.Mesh ) skin = new( owner, owner.Mesh, frame, new (int, int)[owner.Mesh.ModelMeshCount] );
		ref var last = ref skin.Meshes[mesh];
		var previous = last.Frame == frame - 1 ? last.Slot : 0;
		(last, skin.Frame) = ((frame, slot + 1), frame);
		return previous;
	}

	/// <summary>
	/// Store atlas U/V offsets and ranges in the morph entry (<c>CalculateMorphSubrectData</c>).
	/// </summary>
	public void SetMorphSubrect( int baseSlot, Vector4 subrect )
	{
		ref var entry = ref entries[baseSlot - FrameBase + 1];
		entry.Row0.z = subrect.x;
		entry.Row0.w = subrect.y;
		entry.Row1.w = subrect.z;
		entry.Row2.w = subrect.w;
	}

	/// <summary>
	/// Assign a skinned entry's vertex-cache block before upload.
	/// </summary>
	public void SetVertexCacheOffset( int slot, int offset ) => entries[slot - FrameBase].VertexCacheOffset = (uint)offset;

	/// <summary>
	/// An entry as written - for the tests.
	/// </summary>
	internal Entry this[int slot] => slot < FrameBase ? (parent ?? this).kept[slot] : entries[slot - FrameBase];

	/// <summary>
	/// The entry an instance reads - for the tests.
	/// </summary>
	internal int InstanceSlot( int instance ) => (int)ids[instance];

	int[] dirtyScratch = [];

	/// <summary>
	/// Number of persistent slots uploaded to the current GPU buffer by the last <see cref="Upload"/>.
	/// </summary>
	internal int KeptUploaded { get; private set; }

	/// <summary>
	/// Upload changed persistent slots, then per-frame entries and instance IDs. A view without motion
	/// needs only one transform buffer: UploadBuffer orders its transfers after the prior graphics reads,
	/// and FrameRecorder joins compute back onto graphics before the next frame's setup.
	/// </summary>
	public void Upload( GpuContext context )
	{
		var needed = FrameBase + Count;
		nextChild = needed;
		// Include the last frame's child tails in both growth and shrink decisions. Count even a
		// tail that fell back so the next frame can share without copying the entire kept prefix.
		if ( parent is not null ) parent.childEntries += Count;
		else if ( !TracksSkins && keptCapacity >= LargeView ) needed += childEntries;
		childEntries = 0;

		if ( parent is not null && needed <= parent.Current.ElementCount )
		{
			parent.nextChild = needed;
			SharedUploads++;
			ReleaseBuffers();
			Current = parent.Current;
			Previous = null;
			KeptUploaded = 0;
			UploadFrame( context );
			return;
		}

		var single = !TracksSkins && FrameBase >= LargeView;
		Previous = !single && bufferFrames[ring] == frame - 1 ? Current : null;
		if ( !single ) ring = (ring + 1) % FramesInFlight;
		else
		{
			// Let infrequently toggled motion use its previous buffers without retaining them indefinitely.
			for ( int i = 0; i < FramesInFlight; i++ )
				if ( i != ring && buffers[i] is not null && frame - bufferFrames[i] >= 32 ) ReleaseBuffer( i );
		}
		ref var buffer = ref buffers[ring];

		var full = false;
		// A transient burst of frame entries should not set the size of a large view forever. Wait for
		// 32 uses of this ring member with at least a third unused before paying for a full upload.
		var capacity = buffer?.ElementCount ?? 0;
		oversized[ring] = capacity > 16384 && needed < capacity - capacity / 3 ? oversized[ring] + 1 : 0;
		if ( buffer is null || capacity < needed || oversized[ring] >= 32 )
		{
			oversized[ring] = 0;
			// Round large buffers in sixteenths of a power of two. Keep some room for the next frame's entries.
			var step = 1 << Math.Max( 8, System.Numerics.BitOperations.Log2( (uint)needed ) - 4 );
			var size = needed < 16384 ? Math.Max( Math.Max( needed, 256 ), Math.Min( capacity * 2, 16384 ) )
				: (needed + step + step / 2 - 1) & -step;
			buffer?.Dispose();
			buffer = new GpuBuffer<Entry>( size, GpuBuffer.UsageFlags.Structured, "Borealis transforms" );
			full = true;
		}

		// A buffer older than the dirty-slot history needs a full upload.
		var missed = frame - bufferFrames[ring];
		full |= missed > FramesInFlight;
		// If a child's tail didn't fit, keep the prepared slot numbers and copy the prefix to its own
		// buffer. Its contents don't belong to this view's dirty history.
		bufferFrames[ring] = Borrowing ? frame - FramesInFlight - 1 : frame;

		KeptUploaded = 0;
		if ( parent is not null )
		{
			context.UploadBuffer( buffer, parent.kept.AsSpan( 0, parent.keptCapacity ) );
			KeptUploaded = parent.keptCapacity;
		}
		else if ( keptCapacity > 0 )
		{
			if ( full ) UploadKept( context, buffer, 0, keptCapacity );
			else UploadDirty( context, buffer, missed );
		}

		Current = buffer;
		UploadFrame( context );
	}

	void UploadFrame( GpuContext context )
	{
		if ( Count > 0 ) context.UploadBuffer( Current, entries.AsSpan( 0, Count ), FrameBase * EntrySize );
		idRing.Upload( context, ids.AsSpan( 0, InstanceCount ), ids.Length );
	}

	/// <summary>Recorded updates may have been discarded. Refresh the entire affected buffer on reuse.</summary>
	internal void Abandon()
	{
		bufferFrames[ring] = frame - FramesInFlight - 1;
		Previous = Current = null;
		parent = null;
	}

	void UploadKept( GpuContext context, GpuBuffer<Entry> buffer, int start, int count )
	{
		context.UploadBuffer( buffer, kept.AsSpan( start, count ), start * EntrySize );
		KeptUploaded += count;
	}

	/// <summary>
	/// The kept slots written in the frames a buffer missed, sorted, in runs: slots a few apart go up as one copy.
	/// </summary>
	void UploadDirty( GpuContext context, GpuBuffer<Entry> buffer, int missed )
	{
		var total = 0;
		for ( int i = 0; i < missed; i++ ) total += dirty[(frame - i) % FramesInFlight].Count;
		if ( total == 0 ) return;

		if ( total > keptCapacity / 4 )
		{
			UploadKept( context, buffer, 0, keptCapacity );
			return;
		}

		if ( dirtyScratch.Length < total ) dirtyScratch = new int[Math.Max( total, dirtyScratch.Length * 2 )];
		var slots = dirtyScratch.AsSpan( 0, total );
		var at = 0;
		for ( int i = 0; i < missed; i++ )
		{
			var list = dirty[(frame - i) % FramesInFlight];
			CollectionsMarshal.AsSpan( list ).CopyTo( slots[at..] );
			at += list.Count;
		}

		slots.Sort();

		const int Gap = 8;
		var first = slots[0];
		var last = first;
		for ( int i = 1; i < slots.Length; i++ )
		{
			if ( slots[i] - last <= Gap )
			{
				last = slots[i];
				continue;
			}

			UploadKept( context, buffer, first, last - first + 1 );
			first = last = slots[i];
		}

		UploadKept( context, buffer, first, last - first + 1 );
	}

	/// <summary>
	/// Pack RGB with red in bits 16–23; clamp and round ties to even (<c>CreateExtraShaderData_TintRGBA32</c>, <c>RoundFloatToByte</c>).
	/// </summary>
	internal static uint PackRgb888( Color color ) => Channel( color.r ) << 16 | Channel( color.g ) << 8 | Channel( color.b );

	static uint Channel( float value ) => (uint)MathF.Round( Math.Clamp( value, 0, 1 ) * 255.0f );

	void ReleaseBuffer( int i )
	{
		buffers[i]?.Dispose();
		buffers[i] = null;
		bufferFrames[i] = 0;
		oversized[i] = 0;
	}

	void ReleaseBuffers()
	{
		for ( int i = 0; i < buffers.Length; i++ ) ReleaseBuffer( i );
	}

	public void Dispose()
	{
		ReleaseBuffers();
		parent = null;
		Current = Previous = null;
		idRing.Dispose();
	}
}
