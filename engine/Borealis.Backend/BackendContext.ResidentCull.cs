using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Setup culls each entry for views with a recent call key for its plan.
/// Calls without a prepared region cull their own batches.
/// </summary>
internal sealed partial class BackendContext
{
	/// <summary>One view's cull of one plan, made in setup; the call of the plan's kind in that view draws from it, once.</summary>
	internal sealed class ResidentAssignment
	{
		public GpuDrivenPlan Plan;
		public object View;

		/// <summary>Its view's index in the setup's views, while the setup writes it.</summary>
		public int ViewIndex;
		public BackendDevice.VisibilityView Visibility;
		public BufferHandle Stamps;
		public CulledRegion Region;
		public int Fragments;
		public bool Lists;

		/// <summary>
		/// Forward's lists from its plan's records (<see cref="GpuDrivenPlan.IdsFrom"/>): the same view's prepass is culled in the
		/// same dispatch, so it lists what that prepass draws ids for instead of reading its stamps after it.
		/// </summary>
		public bool FromPrepass;

		/// <summary>
		/// A prepass whose culling stamps its fragments for its forward pass to read: not where forward lists from its plan's
		/// records (a forward pass that culls its own without stamps draws its fragments whole).
		/// </summary>
		public bool WritesStamps;
		public int Taken;

		/// <summary>A prepass culled in two phases (<see cref="BackendDevice.HiZOcclusion"/>): its region has a Hi-Z tail.</summary>
		public bool HiZ;

		/// <summary>Its cull, or its plan's expansion, was skipped: nothing wrote its region, so no call draws from it.</summary>
		public bool Skipped;

		// Only valid while Budgeted. Retain these arrays across frames, like the assignment itself.
		public bool Budgeted;
		public int Slots, Candidates;
		public int[] Counts = [];
		public uint[] Words = [];
		public int HiZSlots, HiZDeferrable;
		(int First, int Count)[] hiZRuns = [];
		public ReadOnlySpan<(int First, int Count)> SecondPhase => HiZ && Budgeted ? hiZRuns.AsSpan( 0, Plan.Runs.Length ) : default;

		// Each candidate needs at most one command in its batch's ordinary run, besides its meshlets' (FinishBudget).
		// Count even the batches of groups that span runs and can't be rejected.
		static int[] HiZCounts( GpuDrivenPlan plan )
		{
			var counts = new int[plan.Runs.Length];
			foreach ( ref readonly var record in MemoryMarshal.Cast<uint, BatchRecord>( plan.BatchRecords.AsSpan() ) )
				if ( ResidentGroup.CanDefer( record ) ) counts[record.Run] += (int)record.Count;
			return counts;
		}

		public void BeginBudget()
		{
			Budgeted = true;
			Candidates = Plan.Fragments;
			var runs = Plan.Runs;
			if ( Counts.Length < runs.Length )
			{
				Counts = new int[runs.Length];
				Words = new uint[runs.Length * 2];
			}
			for ( int i = 0; i < runs.Length; i++ ) Counts[i] = runs[i].Count;
			if ( !HiZ ) return;
			var counts = Plan.HiZCounts ??= HiZCounts( Plan );
			if ( hiZRuns.Length < runs.Length ) hiZRuns = new (int, int)[runs.Length];
			for ( int i = 0; i < runs.Length; i++ ) hiZRuns[i] = (0, counts[i]);
		}

		public void Reject( in ResidentGroup group, int count )
		{
			Candidates -= count;
			Counts[group.Run] -= count;
			if ( HiZ ) hiZRuns[group.Run].Count -= group.HiZCount;
			if ( group.CompactRun >= 0 ) Counts[group.CompactRun] -= group.CompactCount;
		}

		public void FinishBudget()
		{
			// Keep a valid sentinel offset for GPU passes that address every run. A zero CPU
			// count still tells recording to skip the pipeline bind and indirect draw.
			Slots = 0;
			HiZSlots = 0;
			HiZDeferrable = 0;
			for ( int i = 0; i < Plan.Runs.Length; i++ )
			{
				Words[i * 2] = (uint)Slots;
				Slots += Math.Max( 1, Counts[i] );
				if ( !HiZ ) continue;
				HiZDeferrable += hiZRuns[i].Count;

				// History can leave any entry's meshlets for the second phase
				if ( Plan.Compacted[i] ) hiZRuns[i].Count = Counts[i];
				hiZRuns[i].First = HiZSlots;
				HiZSlots += hiZRuns[i].Count;
			}
			if ( HiZDeferrable == 0 ) HiZ = false;
		}
	}

	readonly List<GpuDrivenPlan.CallKey> residentKeys = new();
	readonly List<(int View, GpuDrivenPlan Plan, bool Lists, BackendDevice.VisibilityView Visibility)> residentFound = new();
	readonly Dictionary<GpuDrivenPlan, GpuDrivenPlan> residentPrepasses = new();
	readonly HashSet<uint> residentIds = new();
	readonly List<ResidentAssignment> residentWork = new();
	readonly List<GpuDrivenPlan> residentItems = new();
	readonly List<ResidentAssignment> residentOrdered = new();
	readonly List<List<ResidentAssignment>> residentGroups = new();
	readonly List<GpuDrivenPlan> residentExpands = new();
	readonly HashSet<BufferHandle> residentStamps = new();
	ShaderAttributes residentAttributes;
	byte[] residentConstants;

	const int ResidentItemBytes = ResidentCullItem.Size;
	const int ResidentViewBytes = ResidentCullView.Size;
	const int ResidentHeaderBytes = ResidentMeshHeader.Size;

	/// <summary>Bytes of one group of 64 entries' bounds in a plan's records (borealis_resident_cull_cs GroupBoundsBytes).</summary>
	const int ResidentGroupBoundsBytes = 32;

	/// <summary>Bytes of a plan's survivor flags in a view's region: a word per batch, which the resident cull sets for the draw counters.</summary>
	static int SeenBytes( GpuDrivenPlan plan ) => (plan.Batches * 4 + 15) & ~15;

	/// <summary>
	/// The region follows the per-call layout. One word per batch after the view record lets statistics count each
	/// surviving batch once. The offsets hold only while Bytes is within <see cref="MaxCullRegionBytes"/>.
	/// </summary>
	internal static (long Bytes, int Runs, int Listed, int Instances, int FragmentWords, int Commands, int HiZ, int HiZFirstSlot) ResidentRegion( ResidentAssignment work )
	{
		var plan = work.Plan;
		var ids = plan.Key.Ids;
		var hiz = work.HiZ;
		var lists = Listing( work );
		long fragments = work.Budgeted ? work.Candidates : plan.Fragments;
		long slots = work.Budgeted ? work.Slots : plan.Written + plan.CompactUsed;
		var hizFirstSlot = hiz ? slots : 0;
		slots += hiz && work.Budgeted ? work.HiZSlots : hizFirstSlot;
		var runs = CullViewBytes + SeenBytes( plan );
		var listed = (runs + plan.Runs.Length * MultiDraw.Size + 15) & ~15;
		var instances = listed + (lists ? ListedArguments.Size + fragments * ListedFragment.Size : 0);
		var fragmentWords = instances + slots * GpuDrivenTables.InstanceStride;
		var commands = (fragmentWords + (ids ? slots * 4 : 0) + 15) & ~15L;
		var bytes = (commands + slots * GpuDrivenTables.CommandStride + 15) & ~15L;
		var tail = hiz ? bytes : 0;
		if ( hiz ) bytes += HiZHeadBytes( plan.Runs.Length * MultiDraw.Size ) + (work.Budgeted ? work.HiZDeferrable : fragments) * HiZCandidate.Size;
		return (bytes, runs, listed, (int)instances, (int)fragmentWords, (int)commands, (int)tail, (int)hizFirstSlot);
	}

	/// <summary>
	/// The 16-byte-aligned Hi-Z tail starts with second-phase multi-draws, dispatch arguments and counters. One candidate
	/// per fragment follows them.
	/// </summary>
	static int HiZHeadBytes( int runBytes ) => ((runBytes + 15) & ~15) + ListedArguments.Size + HiZCandidates.Size;

	/// <summary>
	/// Initialize second-phase runs after the first phase's slots, with zero counts and empty dispatch arguments.
	/// </summary>
	/// <remarks>
	/// For device-local regions, write the arguments into staging but return byte offsets relative to the destination
	/// region.
	/// </remarks>
	internal static (int Runs2, int Listed2, int Candidates) WriteHiZTail( Span<byte> region, int tail, ReadOnlySpan<MultiDraw> runs, int firstSlot, int staged = -1, ReadOnlySpan<(int First, int Count)> secondPhase = default )
	{
		var runs2 = tail;
		var runBytes = runs.Length * MultiDraw.Size;
		var listed2 = tail + ((runBytes + 15) & ~15);
		var candidates = listed2 + ListedArguments.Size;
		var second = MemoryMarshal.Cast<byte, MultiDraw>( region.Slice( runs2, runBytes ) );
		for ( int i = 0; i < runs.Length; i++ )
		{
			var first = secondPhase.IsEmpty ? runs[i].FirstSlot : (uint)secondPhase[i].First;
			second[i] = new MultiDraw { FirstSlot = first + (uint)firstSlot };
		}
		MemoryMarshal.Write( region.Slice( listed2, ListedArguments.Size ), new ListedArguments { GroupsY = 1, GroupsZ = 1 } );
		MemoryMarshal.Write( region.Slice( candidates, HiZCandidates.Size ), new HiZCandidates { GroupsY = 1, GroupsZ = 1 } );
		var shift = staged < 0 ? 0 : staged - tail;
		return (runs2 + shift, listed2 + shift, candidates + shift);
	}

	/// <summary>Whether this call's culls count what they let through into the device's <see cref="CullStats"/>.</summary>
	bool CountsOnDevice( in GpuDrivenCull cull ) => cull.StatsSlot > 0 && device.CullStats is not null;

	/// <summary>The view record's flags for the culls' counting: bit 4 counts, bit 5 a depth pass (no colour), bits 8 to 15 the slot.</summary>
	uint StatsFlags( in GpuDrivenCull cull, bool noColor ) => CountsOnDevice( cull ) ? 16u | (noColor ? 32u : 0) | (uint)cull.StatsSlot << 8 : 0;

	/// <summary>Write view, filter and LOD inputs shared by the resident and per-call cull shaders.</summary>
	void WriteCullView( in GpuDrivenCull cull, Span<byte> bytes, bool noColor, uint hizBits = uint.MaxValue, uint hizCandidates = 0, bool receivers = false )
	{
		ref var view = ref MemoryMarshal.AsRef<CullViewRecord>( bytes[..CullViewRecord.Size] );

		// A sun shadow view's receiver mask, only for a cull recorded after the mask is made (not the setup's resident cull)
		var mask = receivers ? ReceiverMaskSlot( cull ) : -1;
		view.ReceiverMask = mask >= 0 ? (uint)mask : uint.MaxValue;
		view.ReceiverMaskAt = mask >= 0 ? (uint)cull.ReceiverMaskAt : 0;
		var planes = view.Planes;
		(planes[0], planes[1], planes[2], planes[3], planes[4], planes[5]) = (cull.Left, cull.Right, cull.Bottom, cull.Top, cull.Near, cull.Far);
		view.CameraAndThreshold = cull.CameraAndThreshold;
		// Flag 64: the view that owns LOD fades (BackendDevice.OwnsLodFade), where resident meshes cross-fade their LODs
		view.Flags = (cull.Shadow ? 1u : 0u) | (uint)cull.Filter << 1 | StatsFlags( cull, noColor ) | (device.OwnsLodFade( cull.FadeView ) ? 64u : 0u);
		view.KeepsSmallMeshes = cull.KeepsSmallMeshes ? 1u : 0u;
		view.SettledStamp = cull.Filter != ResidentFilter.None ? cull.SettledStamp : 0;
		view.RestlessStamp = cull.Filter != ResidentFilter.None ? cull.RestlessStamp : 0;
		view.LodCamera = cull.LodCamera;
		view.LodWidth = cull.LodWidth;
		view.LodTexels = cull.LodTexels ? 1u : 0u;
		(view.LodMode, view.LodUnits) = LodMode( cull );

		// Two-phase Hi-Z occlusion (bit 3): last frame's visible bits' bindless slot and the candidates' byte offset in the
		// region's buffer, in the words a resident filter (never with it) uses
		if ( hizCandidates != 0 )
		{
			view.Flags |= 8;
			(view.SettledStamp, view.RestlessStamp) = (hizBits, hizCandidates);
		}
		System.Threading.Interlocked.Increment( ref device.LodModes[view.LodMode & 3] );
	}

	/// <summary>
	/// LOD mode 0 disables selection, 1 uses distance, 2 uses texels and 3 retains distance-based levels in the view's
	/// state slice (bits 8-15). Prepass and forward must use the same selection.
	/// </summary>
	(uint Mode, float Scale) LodMode( in GpuDrivenCull cull )
	{
		if ( !cull.GeneratedLods || device.LodStore is null ) return (0, 0);
		var limit = device.LodPixels;
		if ( cull.LodTexels ) return cull.LodWidth > 0 ? (2u, cull.LodWidth / limit) : (0, 0);
		if ( !(cull.LodCamera.w > 0) || !(cull.LodWidth > 0) ) return (0, 0);
		var scale = cull.LodWidth * 0.5f / (cull.LodCamera.w * limit);
		var slice = cull.View is not null && device.ExistingVisibility( cull.View ) is not null ? device.LodStore.SliceFor( cull.View ) : -1;
		return (slice >= 0 ? 3u | (uint)slice << 8 : 1u, scale);
	}

	/// <summary>The bindless slot of a view's receiver masks' buffer (<c>GpuDrivenCull.ReceiverMasks</c>), or -1 for none.</summary>
	int ReceiverMaskSlot( in GpuDrivenCull cull ) => cull.Shadow && cull.ReceiverMasks is { Resource: BackendBuffer { Live: true } buffer } ? Gpu.BindlessIndex( buffer.Handle ) : -1;

	/// <summary>Defer shadow culling until the view's receiver masks are ready.</summary>
	bool DefersResident( in GpuDrivenCull cull ) => ReceiverMaskSlot( cull ) >= 0 && device.DeferredResidentCulls;

	/// <summary>The resident culls this setup left for after the receiver masks, until taken.</summary>
	readonly DeferredResidentCulls residentDeferred = new();

	internal override object TakeDeferredResidentCulls() => residentDeferred.Count > 0 ? residentDeferred : null;

	/// <summary>
	/// Dispatch the deferred culls after their receiver masks and make their regions available to shadow draws.
	/// </summary>
	internal override void DispatchDeferredResidentCulls( object deferred )
	{
		if ( recording is null || deferred is not DeferredResidentCulls culls ) return;
		CloseScope( flushClears: false );
		var list = recording.List;
		const PipelineStage compute = PipelineStage.ComputeShader;
		const MemoryAccess shaderReadWrite = MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite;
		var levels = device.LodStore?.State ?? default;
		var stats = device.CullStats?.Buffer ?? default;
		var timer = device.PassTimer;
		var scope = timer?.Begin( list, "Resident cull (receivers)", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		residentConstants ??= new byte[Marshal.SizeOf<ResidentCullConstants>()];
		for ( int i = 0; i < culls.Count; i++ )
		{
			var cull = culls[i];
			if ( levels.IsValid ) ResidentBufferReady( list, levels, compute, shaderReadWrite );
			if ( stats.IsValid ) ResidentBufferReady( list, stats, compute, shaderReadWrite );
			cull.Constants.CopyTo( residentConstants, 0 );
			var culled = DispatchResidentShader( cull.Shader, cull.Buffer, default, cull.Entries, cull.LodFade );
			if ( culled && cull.SqueezeRuns > 0 )
			{
				ResidentBufferReady( list, cull.Buffer, compute, shaderReadWrite );
				MemoryMarshal.Write( residentConstants, new ResidentCullConstants { Squeeze = cull.SqueezeAt, SqueezeRuns = (uint)cull.SqueezeRuns, Merge = 1 } );
				culled = DispatchResidentShader( cull.Shader, cull.Buffer, default, cull.SqueezeRuns * 64, default );
			}

			if ( !culled )
			{
				foreach ( var assignment in cull.Assignments ) assignment.Skipped = true;
			}

			// What reads each region after it, as the setup's culls publish theirs (RegionReaders): the shadow views' draws, and with
			// -shadow-meshlets the meshlet pass that reads and updates it
			foreach ( var (buffer, offset, bytes, stages, access) in cull.Regions )
				ResidentBufferReady( list, buffer, stages, access, offset, bytes );
		}

		if ( levels.IsValid ) ResidentBufferReady( list, levels, compute, shaderReadWrite );
		if ( stats.IsValid ) ResidentBufferReady( list, stats, compute, shaderReadWrite );
		timer?.End( list, scope );
		culls.Clear();
	}

	/// <summary>A setup's resident culls left for after the receiver masks: each dispatch's inputs, kept between frames.</summary>
	internal sealed class DeferredResidentCulls
	{
		internal sealed class Cull
		{
			public ShaderFile Shader;
			public BufferHandle Buffer, LodFade;
			public int Entries, SqueezeRuns;
			public uint SqueezeAt;
			public readonly byte[] Constants = new byte[Marshal.SizeOf<ResidentCullConstants>()];
			public readonly List<(BufferHandle Buffer, long Offset, long Bytes, PipelineStage Stages, MemoryAccess Access)> Regions = new();

			/// <summary>What it culls for, which no call draws from if its dispatch is skipped.</summary>
			public readonly List<ResidentAssignment> Assignments = new();
		}

		readonly List<Cull> culls = new();
		public int Count { get; private set; }
		public Cull this[int i] => culls[i];

		public Cull Add()
		{
			if ( Count == culls.Count ) culls.Add( new Cull() );
			var cull = culls[Count++];
			cull.Regions.Clear();
			cull.Assignments.Clear();
			return cull;
		}

		public void Clear() => Count = 0;
	}

	internal override void CullResident( ReadOnlySpan<GpuDrivenCull> views )
	{
		residentDeferred.Clear();
		if ( !GpuDriven || recording is null || !UsesPlans || !device.GpuDrivenResidentCull || device.ResidentCullShader is not { } shader ) return;

		var frame = device.GpuDrivenFrame;
		var culls = device.ResidentCulls;
		culls.BeginFrame( frame, Gpu );

		// Each view's plans of the kinds its calls drew
		var r = recording;
		CloseScope( flushClears: false );
		residentExpands.Clear();
		residentWork.Clear();
		residentFound.Clear();
		for ( int v = 0; v < views.Length; v++ )
		{
			ref readonly var cull = ref views[v];
			if ( cull.Plan is null || cull.View is null || cull.PlanBatches <= 0 ) continue;

			residentKeys.Clear();
			culls.Keys( cull.View, cull.Plan, frame, residentKeys );
			if ( residentKeys.Count == 0 ) continue;

			var plans = device.PlansFor( cull.Plan );
			foreach ( var key in residentKeys )
			{
				if ( key.Filter != cull.Filter ) continue;
				var plan = plans.Find( key, cull.PlanVersion, cull.PlanBatches, device.GpuDrivenTables );
				if ( plan is null || plan.Fragments == 0 || plan.Runs.Length == 0 ) continue;

				// The visibility-driven pass's state, cleared now rather than before the segments: the prepass's culling stamps it
				BackendDevice.VisibilityView visibility = null;
				if ( key.Ids || key.Lists )
				{
					visibility = device.ExistingVisibility( cull.View );
					if ( visibility is null ) continue;
					BeginGpuDrivenView( cull.View );
					if ( visibility.ClearedFrame != frame || !visibility.IdsReady ) continue;
				}

				residentFound.Add( (v, plan, key.Lists, visibility) );
			}
		}

		// A forward plan has one entry map for all its views. Prefer the pairing whose map already exists.
		if ( device.GpuDrivenResidentListsFromIds )
		{
			foreach ( var (v, plan, lists, _) in residentFound )
			{
				if ( !lists || PrepassOf( v ) is not { } prepass ) continue;
				if ( ReferenceEquals( plan.IdsFrom, prepass ) ) residentPrepasses[plan] = prepass;
				else residentPrepasses.TryAdd( plan, prepass );
			}
		}

		if ( residentFound.Count > 0 ) PrepareResidentShader( shader );
		foreach ( var (v, plan, lists, visibility) in residentFound )
		{
			residentPrepasses.TryGetValue( plan, out var prepass );
			if ( !PlanRecords( plan, prepass ) ) continue;
			var assignment = culls.Add( views[v].View, plan, frame );
			if ( assignment is null ) continue;
			assignment.ViewIndex = v;
			assignment.Visibility = visibility;
			assignment.Stamps = visibility?.Stamps ?? default;
			assignment.Lists = lists;
			assignment.FromPrepass = prepass is not null && ReferenceEquals( prepass, PrepassOf( v ) );
			assignment.WritesStamps = false;
			assignment.Skipped = false;
			if ( assignment.FromPrepass ) System.Threading.Interlocked.Increment( ref device.ResidentCullListsFromIds );
			assignment.Fragments = plan.Fragments;
			residentWork.Add( assignment );
		}

		// Not kept past the cull: it names views' visibility, which a context kept with its render system would hold on to
		residentFound.Clear();
		residentPrepasses.Clear();

		foreach ( var work in residentWork )
		{
			if ( work.Lists || !work.Plan.Key.Ids || work.Visibility is null ) continue;
			work.WritesStamps = true;
			foreach ( var other in residentWork )
			{
				if ( !other.Lists || !ReferenceEquals( other.View, work.View ) ) continue;
				work.WritesStamps = !other.FromPrepass;
				if ( work.WritesStamps ) break;
			}
		}

		foreach ( var work in residentWork )
			work.HiZ = !work.Lists && work.Plan.Key.Ids && HiZFor( views[work.ViewIndex], work.Visibility, work.Plan.Fragments );

		if ( residentWork.Count == 0 ) return;

		// Dispatches: those that read no stamps, then those that do (forward lists their prepass's culling stamped); each binds
		// one view's stamps, and culls that touch none join whichever
		foreach ( var group in residentGroups ) group.Clear();
		var groups = 0;
		var deferredFrom = -1;
		for ( int phase = 0; phase < 3; phase++ )
		{
			var phaseStart = groups;
			if ( phase == 2 ) deferredFrom = groups;
			foreach ( var work in residentWork )
			{
				// Phase 2: sun shadow views culled by receiver masks, dispatched once the masks are made (DispatchDeferredResidentCulls)
				var deferred = DefersResident( views[work.ViewIndex] );
				if ( deferred != (phase == 2) ) continue;
				if ( !deferred && (work.Lists && !work.FromPrepass) != (phase == 1) ) continue;
				var found = -1;
				for ( int g = phaseStart; g < groups && found < 0; g++ )
				{
					var other = GroupVisibility( CollectionsMarshal.AsSpan( residentGroups[g] ) );
					var stamps = StampsOf( work );
					if ( stamps is null || other is null || ReferenceEquals( other, stamps ) ) found = g;
				}

				if ( found < 0 )
				{
					found = groups++;
					if ( residentGroups.Count < groups ) residentGroups.Add( new() );
				}

				residentGroups[found].Add( work );
			}
		}

		var timer = device.PassTimer;
		var scope = timer?.Begin( r.List, "Resident cull", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "Resident cull" );

		// Only the copied prefixes feed expansion; the expansion writes the remaining records for the cull.
		foreach ( var plan in residentExpands )
		{
			r.List.Barrier( new BufferBarrier
			{
				Buffer = plan.Records,
				Size = plan.EntryRecords,
				SourceStage = PipelineStage.Transfer,
				SourceAccess = MemoryAccess.TransferWrite,
				DestinationStage = PipelineStage.ComputeShader,
				DestinationAccess = MemoryAccess.ShaderRead,
			} );
		}
		var expanded = true;
		foreach ( var plan in residentExpands ) expanded &= ExpandResident( shader, plan );
		foreach ( var plan in residentExpands )
			ResidentBufferReady( r.List, plan.Records, PipelineStage.ComputeShader, MemoryAccess.ShaderRead, plan.EntryRecords );

		// The frame regions are fresh; only persistent state needs ordering against earlier culls and compactions.
		const PipelineStage compute = PipelineStage.ComputeShader;
		const MemoryAccess shaderReadWrite = MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite;
		var levels = device.LodStore?.State ?? default;
		var stats = device.CullStats?.Buffer ?? default;
		if ( levels.IsValid ) ResidentBufferReady( r.List, levels, compute, shaderReadWrite );
		if ( stats.IsValid ) ResidentBufferReady( r.List, stats, compute, shaderReadWrite );
		residentStamps.Clear();
		foreach ( var work in residentWork )
		{
			if ( StampsOf( work ) is not null && work.Stamps.IsValid && residentStamps.Add( work.Stamps ) )
				ResidentBufferReady( r.List, work.Stamps, compute, shaderReadWrite );
			if ( work.HiZ )
			{
				var bits = work.Visibility.HiZVisible[work.Visibility.HiZCurrent ^ 1];
				if ( residentStamps.Add( bits ) ) ResidentBufferReady( r.List, bits, compute, MemoryAccess.ShaderRead );
			}
		}

		for ( int g = 0; g < groups; g++ )
		{
			// A skipped expansion left records the culls read unwritten: no call draws from this setup's culls
			if ( !expanded )
			{
				foreach ( var work in residentGroups[g] ) work.Skipped = true;
				continue;
			}

			if ( g > 0 && ReadsStamps( residentGroups[g][0] ) && !ReadsStamps( residentGroups[g - 1][0] ) )
			{
				// Publish the prepass stamps to forward's culls, along with any levels they keep.
				PublishResidentStamps( r.List, MemoryAccess.ShaderRead );
				if ( levels.IsValid ) ResidentBufferReady( r.List, levels, compute, shaderReadWrite );
			}
			DispatchResident( shader, residentGroups[g], views, frame, defer: deferredFrom >= 0 && g >= deferredFrom );
		}

		// The later lists read indirect arguments and instance records, not index data, from these regions.
		foreach ( var work in residentWork )
		{
			// Nothing reads a skipped one's region (one skipped with the expansion has none)
			if ( work.Skipped ) continue;
			var key = work.Plan.Key;
			var (stages, access) = RegionReaders( key );
			var bytes = ResidentRegion( work ).Bytes;
			ResidentBufferReady( r.List, work.Region.Buffer, stages, access, work.Region.Offset, bytes );
		}
		PublishResidentStamps( r.List, shaderReadWrite );
		if ( levels.IsValid ) ResidentBufferReady( r.List, levels, compute, shaderReadWrite );
		if ( stats.IsValid ) ResidentBufferReady( r.List, stats, compute, shaderReadWrite );
		r.List.Marker( "end Resident cull" );
		timer?.End( r.List, scope );
	}

	/// <summary>
	/// What reads a resident plan's region after its cull: the draws' indirect arguments and instance records, mesh tasks, and
	/// the compute passes that read and update it (ids, lists, shadow meshlets).
	/// </summary>
	static (PipelineStage Stages, MemoryAccess Access) RegionReaders( GpuDrivenPlan.CallKey key )
	{
		var stages = PipelineStage.DrawIndirect | PipelineStage.VertexShader;
		if ( key.MeshTasks ) stages |= PipelineStage.TaskShader | PipelineStage.MeshShader;
		var access = MemoryAccess.IndirectRead | MemoryAccess.ShaderRead;
		if ( key.Ids || key.Lists || key.Meshlets )
		{
			stages |= PipelineStage.ComputeShader;
			access |= MemoryAccess.ShaderWrite;
		}

		return (stages, access);
	}

	static void ResidentBufferReady( CommandList list, BufferHandle buffer, PipelineStage stages, MemoryAccess access, long offset = 0, long size = 0 )
	{
		list.Barrier( new BufferBarrier
		{
			Buffer = buffer,
			Offset = offset,
			Size = size,
			SourceStage = PipelineStage.ComputeShader,
			SourceAccess = MemoryAccess.ShaderWrite,
			DestinationStage = stages,
			DestinationAccess = access,
		} );
	}

	void PublishResidentStamps( CommandList list, MemoryAccess access )
	{
		residentStamps.Clear();
		foreach ( var work in residentWork )
		{
			if ( work.WritesStamps && work.Stamps.IsValid && residentStamps.Add( work.Stamps ) )
				ResidentBufferReady( list, work.Stamps, PipelineStage.ComputeShader, access );
		}
	}

	/// <summary>
	/// A plan's multi-draws' first command slots and zeroed counts, as a view's region holds them: a compacted one's slots
	/// follow the plan's own fragments (<see cref="ResidentRun"/>).
	/// </summary>
	static uint[] ResidentRunWords( GpuDrivenPlan plan )
	{
		var words = new uint[plan.Runs.Length * 2];
		for ( int i = 0; i < plan.Runs.Length; i++ )
		{
			words[i * 2] = (uint)ResidentRun( plan, i, default ).First;
			if ( plan.Runs[i].Count == TaskTail ) words[i * 2 + 1] = 1;
		}
		return words;
	}

	/// <summary>A plan's multi-draw as a view's region draws it: a compacted one from <paramref name="compacted"/>, after the plan's fragments.</summary>
	static (int Bucket, BufferHandle Page, IndexFormat Format, int First, int Count) ResidentRun( GpuDrivenPlan plan, int i, BufferHandle compacted, BufferHandle compacted16 = default )
	{
		var run = plan.Runs[i];
		var page = run.Format == IndexFormat.UInt16 && compacted16.IsValid ? compacted16 : compacted;
		return plan.Compacted[i] ? run with { Page = page, First = run.First - plan.CompactBase + plan.Written } : run;
	}

	static bool ReadsStamps( ResidentAssignment work ) => work.Lists && !work.FromPrepass;

	/// <summary>The prepass plan this setup culls for view <paramref name="view"/> with ids, or null.</summary>
	GpuDrivenPlan PrepassOf( int view )
	{
		foreach ( var (v, plan, lists, _) in residentFound )
		{
			if ( v == view && !lists && plan.Key.Ids ) return plan;
		}

		return null;
	}

	/// <summary>The visibility whose stamps a cull writes or reads, or null for one that touches none.</summary>
	static BackendDevice.VisibilityView StampsOf( ResidentAssignment work ) => work.WritesStamps || ReadsStamps( work ) ? work.Visibility : null;

	/// <summary>The visibility whose stamps a group's dispatch binds.</summary>
	static BackendDevice.VisibilityView GroupVisibility( ReadOnlySpan<ResidentAssignment> group )
	{
		foreach ( var work in group )
		{
			if ( StampsOf( work ) is { } stamps ) return stamps;
		}

		return null;
	}

	/// <summary>Order a group's views by plan and cull them, in as many dispatches as <see cref="MaxCullRegionBytes"/> needs.</summary>
	void DispatchResident( ShaderFile shader, List<ResidentAssignment> group, ReadOnlySpan<GpuDrivenCull> views, uint frame, bool defer )
	{
		// Views by plan, in order of first appearance
		residentItems.Clear();
		foreach ( var work in group )
		{
			if ( !residentItems.Contains( work.Plan ) ) residentItems.Add( work.Plan );
		}

		residentOrdered.Clear();
		foreach ( var plan in residentItems )
		{
			foreach ( var work in group )
			{
				if ( ReferenceEquals( work.Plan, plan ) ) residentOrdered.Add( work );
			}
		}

		group.Clear();
		group.AddRange( residentOrdered );

		DispatchResidentSlice( shader, CollectionsMarshal.AsSpan( group ), views, frame, defer );
	}

	/// <summary>
	/// One dispatch over a slice's plans: the items, the views, and each view's region, in one allocation. A slice too big
	/// for one is halved, so its views keep their group budgets; a view too big alone, and a skipped dispatch's views, are
	/// marked <see cref="ResidentAssignment.Skipped"/>.
	/// </summary>
	void DispatchResidentSlice( ShaderFile shader, ReadOnlySpan<ResidentAssignment> group, ReadOnlySpan<GpuDrivenCull> views, uint frame, bool defer )
	{
		var tables = device.GpuDrivenTables;

		// An item per plan, or more where it has more views than one takes
		residentItems.Clear();
		for ( int w = 0, itemViews = 0; w < group.Length; w++, itemViews++ )
		{
			if ( w > 0 && itemViews < ResidentItemViews && ReferenceEquals( group[w].Plan, group[w - 1].Plan ) ) continue;
			residentItems.Add( group[w].Plan );
			itemViews = 0;
		}

		// Listing views go last. Their compaction and meshlet passes allocate slots from the run counts before
		// squeeze reduces them.
		var squeezeRuns = 0;
		var squeezeNow = 0;
		if ( InstancesResidentDraws )
		{
			foreach ( var work in group )
			{
				var runs = SqueezedRuns( work.Plan );
				squeezeRuns += runs;
				if ( !Listing( work ) ) squeezeNow += runs;
			}
		}

		var budgeted = BudgetResidentGroups( group, views, ReferenceEquals( shader, residentShader ) && residentSupportsGroups );
		var groupsAt = residentItems.Count * ResidentItemBytes + group.Length * ResidentViewBytes;
		var dispatch = MemoryMarshal.AsBytes( CollectionsMarshal.AsSpan( residentDispatch ) );
		var squeezeAt = groupsAt + dispatch.Length;
		var headerBytes = (squeezeAt + squeezeRuns * 8 + 15) & ~15;
		long bytes = headerBytes;
		var stagedBytes = headerBytes;
		var deviceRegion = DeviceCullRegions;
		foreach ( var work in group )
		{
			var listing = Listing( work );
			var layout = ResidentRegion( work );
			bytes += layout.Bytes;
			stagedBytes += layout.Listed + (listing ? ListedArguments.Size : 0) - (deviceRegion ? SeenBytes( work.Plan ) : 0) + (work.HiZ ? HiZHeadBytes( work.Plan.Runs.Length * MultiDraw.Size ) : 0);
		}

		if ( bytes > MaxCullRegionBytes )
		{
			if ( group.Length > 1 )
			{
				var half = group.Length / 2;
				DispatchResidentSlice( shader, group[..half], views, frame, defer );
				// The halves can hold one view's prepass and forward, which keep the same LOD levels
				if ( device.LodStore?.State is { IsValid: true } kept )
					ResidentBufferReady( recording.List, kept, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
				DispatchResidentSlice( shader, group[half..], views, frame, defer );
				return;
			}

			// Its call culls its own instead
			Gpu.Breadcrumb( $"resident cull region too big for one view, budgeted {budgeted}, MiB asked:", bytes >> 20 );
			group[0].Skipped = true;
			return;
		}

		var list = recording.List;
		if ( !deviceRegion ) System.Threading.Interlocked.Increment( ref device.HostCullRegions );
		var (buffer, slot, offset) = deviceRegion ? tables.AllocateDeviceCull( (int)bytes ) : tables.Allocate( (int)bytes );
		var upload = deviceRegion ? list.AllocateUpload( stagedBytes, 16 ) : default;
		var data = deviceRegion ? upload.Data : Gpu.Map( buffer ).Slice( (int)offset, (int)bytes );
		var items = MemoryMarshal.Cast<byte, ResidentCullItem>( data[..(residentItems.Count * ResidentItemBytes)] );
		var viewRecords = MemoryMarshal.Cast<byte, ResidentCullView>( data.Slice( residentItems.Count * ResidentItemBytes, group.Length * ResidentViewBytes ) );
		dispatch.CopyTo( data[groupsAt..] );
		var squeezeTable = MemoryMarshal.Cast<byte, uint>( data.Slice( squeezeAt, squeezeRuns * 8 ) );
		var squeezedNow = 0;
		var squeezedLater = squeezeNow;
		var visibility = GroupVisibility( group );

		var at = headerBytes;
		var stagedAt = headerBytes;
		var entries = 0u;
		// Entries by views submitted (before the cull skips groups of entries no view reaches), for the counters
		var candidates = 0L;
		var item = -1;
		for ( int w = 0; w < group.Length; w++ )
		{
			var work = group[w];
			var plan = work.Plan;
			if ( item < 0 || items[item].Views == ResidentItemViews || !ReferenceEquals( residentItems[item], plan ) )
			{
				item++;
				entries = (entries + 63) & ~63u;
				items[item] = new ResidentCullItem { FirstEntry = entries, Entries = (uint)plan.Entries, Records = (uint)plan.RecordsSlot, EntryMap = (uint)plan.EntryMap, FirstView = (uint)w, EntryRecords = (uint)plan.EntryRecords, Headers = (uint)plan.Headers | (plan.Packed ? 0x80000000u : 0) };
				entries += (uint)plan.Entries;
			}

			items[item].Views++;
			candidates += plan.Entries;

			// The view's region, as a call lays out its own: a prepass's meshlets in its view's buffers, a shadow call's in the
			// shadow views' (it has no visibility)
			var meshlets = ListsMeshlets( work );
			var listing = work.Lists || meshlets;
			var layout = ResidentRegion( work );
			// Staged for a device region without the survivor flags (the GPU clears those), so what follows them sits earlier
			var shift = deviceRegion ? SeenBytes( plan ) : 0;
			var inputBytes = layout.Listed + (listing ? ListedArguments.Size : 0) - shift;
			var region = deviceRegion ? data.Slice( stagedAt, inputBytes ) : data.Slice( at, (int)layout.Bytes );
			var (compacted, compacted16) = meshlets ? MeshletCompacted( work.Visibility ) : work.Visibility is { } own ? (own.Compacted, default) : default;
			var regionOffset = offset + at;

			ReadOnlySpan<uint> runWords = work.Budgeted
				? work.Words.AsSpan( 0, plan.Runs.Length * 2 )
				: plan.ResidentRunWords ??= ResidentRunWords( plan );
			runWords.CopyTo( MemoryMarshal.Cast<byte, uint>( region.Slice( layout.Runs - shift, runWords.Length * 4 ) ) );
			// A device region stages the Hi-Z tail's arguments after the rest of the view's input
			var hizHeadBytes = work.HiZ ? HiZHeadBytes( plan.Runs.Length * MultiDraw.Size ) : 0;
			var hizRuns = MemoryMarshal.Cast<uint, MultiDraw>( runWords );
			var hiz = !work.HiZ ? default : deviceRegion
				? WriteHiZTail( data.Slice( stagedAt + inputBytes, hizHeadBytes ), 0, hizRuns, layout.HiZFirstSlot, layout.HiZ, work.SecondPhase )
				: WriteHiZTail( region, layout.HiZ, hizRuns, layout.HiZFirstSlot, secondPhase: work.SecondPhase );
			WriteCullView( views[work.ViewIndex], region, plan.Key.NoColor, work.HiZ ? HiZBitsSlot( work.Visibility ) : uint.MaxValue, work.HiZ ? (uint)(regionOffset + hiz.Candidates) : 0, receivers: defer );
			if ( !deviceRegion ) region.Slice( CullViewBytes, SeenBytes( plan ) ).Clear();

			if ( listing )
			{
				MemoryMarshal.Write( region.Slice( layout.Listed - shift, ListedArguments.Size ), new ListedArguments { GroupsX = 0, GroupsY = 1, GroupsZ = 1, Entries = 0 } );
			}

			var firstInstance = (uint)((regionOffset + layout.Instances) / GpuDrivenTables.InstanceStride);
			var squeezeFirst = listing ? squeezedLater : squeezedNow;
			var squeezeCount = 0;
			if ( squeezeRuns > 0 )
			{
				for ( int i = 0; i < plan.Runs.Length; i++ )
				{
					if ( !Squeezes( plan, i ) ) continue;
					var entry = (squeezeFirst + squeezeCount) * 2;
					squeezeTable[entry] = (uint)(regionOffset + layout.Runs + i * MultiDraw.Size);
					squeezeTable[entry + 1] = (uint)(regionOffset + layout.Commands);
					squeezeCount++;
				}
			}

			if ( listing ) squeezedLater += squeezeCount;
			else squeezedNow += squeezeCount;

			work.Region = new CulledRegion( buffer, slot, regionOffset, layout.Runs, layout.Listed, layout.Instances, layout.FragmentWords, layout.Commands, firstInstance, listing ? compacted : default, meshlets ? compacted16 : default, hiz.Runs2, hiz.Listed2, hiz.Candidates, layout.HiZFirstSlot,
				listing ? offset + squeezeAt + squeezeFirst * 8 : 0, listing ? squeezeCount : 0 );
			viewRecords[w] = new ResidentCullView
			{
				View = (uint)regionOffset,
				Instances = (uint)(regionOffset + layout.Instances),
				Commands = (uint)(regionOffset + layout.Commands),
				Runs = (uint)(regionOffset + layout.Runs),
				FirstInstance = firstInstance,
				FragmentWords = (uint)(regionOffset + layout.FragmentWords) - firstInstance * 4,
				Listed = listing ? (uint)(regionOffset + layout.Listed) : 0,
				Flags = (work.FromPrepass ? 1u : 0u) | (work.WritesStamps ? 2u : 0u) | (meshlets ? 4u : 0u),
			};
			if ( deviceRegion )
			{
				list.CopyBuffer( upload.Buffer, upload.Offset + stagedAt, buffer, regionOffset, CullViewBytes );
				list.CopyBuffer( upload.Buffer, upload.Offset + stagedAt + CullViewBytes, buffer, regionOffset + layout.Runs, inputBytes - CullViewBytes );

				// Only views that count read the flags
				if ( CountsOnDevice( views[work.ViewIndex] ) ) list.FillBuffer( buffer, 0, regionOffset + CullViewBytes, SeenBytes( plan ) );
				if ( work.HiZ ) list.CopyBuffer( upload.Buffer, upload.Offset + stagedAt + inputBytes, buffer, regionOffset + layout.HiZ, hizHeadBytes );
				stagedAt += inputBytes + hizHeadBytes;
			}
			at += (int)layout.Bytes;
		}

		var slots = tables.Slots;
		var lodTable = device.LodStore?.Table ?? (-1, 0u);
		residentConstants ??= new byte[Marshal.SizeOf<ResidentCullConstants>()];
		var fades = device.LodFades();
		MemoryMarshal.Write( residentConstants, new ResidentCullConstants
		{
			Groups = budgeted ? (uint)(offset + groupsAt) : 0,
			GroupCount = (uint)residentDispatch.Count,
			Items = (uint)offset,
			ItemCount = (uint)residentItems.Count,
			Views = (uint)(offset + residentItems.Count * ResidentItemBytes),
			Entries = entries,
			Fragments = (uint)tables.FragmentSlot,
			Draws = (uint)slots.Draws,
			Frame = frame,
			FrameSlot = (uint)slot,
			MeshletRuns = device.MeshletStore is { } store ? (uint)store.RunSlotCovering( tables.DrawRecords ) : uint.MaxValue,
			LodTable = lodTable.Slot >= 0 ? (uint)lodTable.Slot : uint.MaxValue,
			LodCount = lodTable.Records,
			LodFadeNow = device.LodFadeNow,
			LodFadeTicks = fades.Ticks,
			Merge = InstancesResidentDraws ? 1u : 0u,
		} );
		if ( deviceRegion )
		{
			list.CopyBuffer( upload.Buffer, upload.Offset, buffer, offset, headerBytes );
			BarrierCullInputs( list );
		}
		var threads = budgeted ? Math.Max( 1, residentDispatch.Count * 64 ) : (int)entries;
		device.CountResidentCull( residentItems.Count, group.Length, budgeted ? residentDispatch.Count * 64 : entries, candidates );
		if ( defer )
		{
			// Its inputs are copied in now; the dispatch waits for the receiver masks
			var later = residentDeferred.Add();
			later.Shader = shader;
			later.Buffer = buffer;
			later.Entries = threads;
			later.LodFade = fades.States;
			residentConstants.CopyTo( later.Constants, 0 );
			later.SqueezeRuns = squeezeNow;
			later.SqueezeAt = (uint)(offset + squeezeAt);
			foreach ( var work in group )
			{
				var key = work.Plan.Key;
				var regionBytes = ResidentRegion( work ).Bytes;
				var (stages, access) = RegionReaders( key );
				later.Regions.Add( (work.Region.Buffer, work.Region.Offset, regionBytes, stages, access) );
				later.Assignments.Add( work );
			}
			return;
		}

		var culled = DispatchResidentShader( shader, buffer, visibility?.Stamps ?? default, threads, fades.States );
		if ( culled && squeezeNow > 0 )
		{
			// The empty commands the cull's instanced draws left, squeezed out of their multi-draws before anything draws them
			ResidentBufferReady( list, buffer, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			MemoryMarshal.Write( residentConstants, new ResidentCullConstants { Squeeze = (uint)(offset + squeezeAt), SqueezeRuns = (uint)squeezeNow, Merge = 1 } );
			culled = DispatchResidentShader( shader, buffer, default, squeezeNow * 64, default );
		}

		if ( !culled )
		{
			foreach ( var work in group ) work.Skipped = true;
		}
	}

	/// <summary>
	/// Squeeze listing views after compaction and meshlet slot allocation, or the lowered counts can reuse live
	/// instance records.
	/// </summary>
	void SqueezeResident( in CulledRegion region )
	{
		if ( device.ResidentCullShader is not { } shader ) return;

		ResidentBufferReady( recording.List, region.Buffer, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		residentConstants ??= new byte[Marshal.SizeOf<ResidentCullConstants>()];
		MemoryMarshal.Write( residentConstants, new ResidentCullConstants { Squeeze = (uint)region.SqueezeAt, SqueezeRuns = (uint)region.SqueezeRuns, Merge = 1 } );
		DispatchResidentShader( shader, region.Buffer, default, region.SqueezeRuns * 64, default );
	}

	// The key describes the available shaders. Only a bucket that can actually send meshlets
	// to them reserves compacted slots, including task runs.
	static bool ListsMeshlets( ResidentAssignment work ) => work.Plan.Key.Meshlets && work.Plan.CompactUsed > 0 && (work.Visibility is not null || !work.Plan.Key.Ids);

	/// <summary>Whether the cull lists a view's entries for a later pass (forward's compaction, the meshlet pass).</summary>
	static bool Listing( ResidentAssignment work ) => work.Lists || ListsMeshlets( work );

	/// <summary>Merge matching single-instance commands, then squeeze out the empty slots.</summary>
	internal static bool InstancesResidentDraws { get; set; } = true;

	/// <summary>Whether the squeeze pass runs over a plan's multi-draw: one the cull fills with draws, not a task run, its tail or a compacted one.</summary>
	static bool Squeezes( GpuDrivenPlan plan, int run ) => plan.Runs[run].Count >= 0 && !plan.Compacted[run];

	static int SqueezedRuns( GpuDrivenPlan plan )
	{
		var count = 0;
		for ( int i = 0; i < plan.Runs.Length; i++ )
		{
			if ( Squeezes( plan, i ) ) count++;
		}

		return count;
	}

	/// <summary>
	/// A new plan's entry records and batch headers, from the fragment and draw tables in host memory into its records in
	/// video memory: once, so the culls read only video memory (<see cref="ResidentCullEntryRecord"/>). False when it was
	/// skipped; a list thrown away or refused leaves them to write again (<see cref="End"/>).
	/// </summary>
	bool ExpandResident( ShaderFile shader, GpuDrivenPlan plan )
	{
		var tables = device.GpuDrivenTables;
		residentConstants ??= new byte[Marshal.SizeOf<ResidentCullConstants>()];
		MemoryMarshal.Write( residentConstants, new ResidentCullConstants
		{
			Entries = (uint)plan.Entries,
			Fragments = (uint)tables.FragmentSlot,
			Draws = (uint)tables.Slots.Draws,
			Expand = (uint)plan.EntryRecords,
			ExpandMap = (uint)plan.EntryMap,
			ExpandHeaders = (uint)plan.Headers,
			Packed = plan.Packed ? 1u : 0u,
		} );
		if ( !DispatchResidentShader( shader, plan.Records, default, plan.Entries, default ) ) return false;
		plan.EntryRecordsWritten = true;
		recording.Expanded.Add( plan );
		return true;
	}

	const string FrameAttribute = "BorealisCullFrame";
	const string StampsAttribute = "BorealisCullStamps";
	const string LevelsAttribute = "BorealisCullLevels";
	const string StatsAttribute = "BorealisCullStats";
	internal const string LodFadeAttribute = "BorealisLodFade";
	const string ConstantsAttribute = "BorealisResidentCull_t";
	ShaderFile residentShader;
	ShaderVariant residentVariant;
	PipelineHandle residentPipeline;
	bool residentGeneric;
	bool residentSupportsPacked;

	void PrepareResidentShader( ShaderFile shader )
	{
		if ( ReferenceEquals( residentShader, shader ) ) return;

		cullDrawer ??= new ShaderDrawer( device );
		residentAttributes ??= new ShaderAttributes();
		residentConstants ??= new byte[Marshal.SizeOf<ResidentCullConstants>()];
		residentShader = shader;
		residentVariant = cullDrawer.Variant( shader, residentAttributes );
		// A stale cooked shader must never see the packed layout or shortened output ranges.
		residentSupportsGroups = residentSupportsPacked = false;
		if ( residentVariant?.Compute?.Bytecode is not null )
		{
			// Cooked modules can omit the member names. Check the bound SPIR-V block by offset.
			foreach ( var resource in residentVariant.Resources )
			{
				if ( resource.Kind != ShaderResourceKind.ConstantBuffer || resource.Name != ConstantsAttribute ) continue;
				foreach ( var block in residentVariant.Compute.Reflection.Blocks )
				{
					if ( block.Set != resource.Set || block.Binding != resource.Binding ) continue;
					foreach ( var member in block.Members )
					{
						if ( member.Offset == (int)Marshal.OffsetOf<ResidentCullConstants>( nameof( ResidentCullConstants.GroupCount ) ) ) residentSupportsGroups = true;
						if ( member.Offset == (int)Marshal.OffsetOf<ResidentCullConstants>( nameof( ResidentCullConstants.Packed ) ) ) residentSupportsPacked = true;
					}
				}
			}
		}

		residentPipeline = residentVariant?.Compute?.Bytecode is null ? default : cullDrawer.ReflectedComputePipeline( residentVariant );
		residentGeneric = residentVariant is not null && System.Linq.Enumerable.Any( residentVariant.Resources, r => r.Kind == ShaderResourceKind.MaterialConstants );
		if ( residentPipeline.IsValid ) HandFilledConstants.CheckSize( residentVariant.Compute, ConstantsAttribute, residentConstants.Length );
	}

	/// <summary>
	/// Bind the region, stamps and constants directly for the resident cull. Variants with material constants use the
	/// generic binding path. False when it was skipped.
	/// </summary>
	bool DispatchResidentShader( ShaderFile shader, BufferHandle frameBuffer, BufferHandle stamps, int threads, BufferHandle lodFade )
	{
		if ( SkipCullsForTests ) return false;

		// Its groups in rows within the device's dispatch limits, a row's width in the constants
		var rowGroups = device.CullRowGroups;
		var groups = (threads + 63) / 64;
		var (columns, rows) = (Math.Min( groups, rowGroups ), (groups + rowGroups - 1) / rowGroups);
		MemoryMarshal.AsRef<ResidentCullConstants>( residentConstants.AsSpan() ).RowGroups = (uint)rowGroups;

		PrepareResidentShader( shader );
		var levels = device.LodStore?.State ?? default;
		var stats = device.CullStats?.Buffer ?? default;

		if ( residentGeneric )
		{
			residentAttributes.Clear();
			residentAttributes.Set( FrameAttribute, frameBuffer );
			if ( stamps.IsValid ) residentAttributes.Set( StampsAttribute, stamps );
			if ( levels.IsValid ) residentAttributes.Set( LevelsAttribute, levels );
			if ( stats.IsValid ) residentAttributes.Set( StatsAttribute, stats );
			if ( lodFade.IsValid ) residentAttributes.Set( LodFadeAttribute, lodFade );
			residentAttributes.SetData( ConstantsAttribute, residentConstants );
			return cullDrawer.Dispatch( recording.List, shader, residentAttributes, columns * 64, rows, 1 );
		}

		if ( !residentPipeline.IsValid ) return false;

		var variant = residentVariant;
		var resources = variant.Resources;
		var list = recording.List;
		list.SetPipeline( residentPipeline );
		Span<Binding> bindings = stackalloc Binding[16];
		for ( int set = 0; set < variant.Sets.Length; set++ )
		{
			if ( !variant.Sets[set].IsValid ) continue;

			var count = 0;
			for ( int i = 0; i < resources.Count; i++ )
			{
				var resource = resources[i];
				if ( resource.Set != set ) continue;
				if ( count == bindings.Length ) throw new InvalidOperationException( $"{variant} binds more than {bindings.Length} resources in set {set}" );

				var name = resource.Name;
				if ( resource.Kind == ShaderResourceKind.ConstantBuffer && name == ConstantsAttribute )
				{
					var size = (residentConstants.Length + 15) & ~15;
					var allocation = list.AllocateUpload( size, Gpu.Capabilities.UniformAlignment );
					allocation.Data[..size].Clear();
					residentConstants.CopyTo( allocation.Data );
					bindings[count++] = Binding.Uniform( resource.Binding, allocation.Buffer, allocation.Offset, size );
				}
				else if ( resource.Kind == ShaderResourceKind.Buffer && name == FrameAttribute ) bindings[count++] = Binding.Storage( resource.Binding, frameBuffer );
				else if ( resource.Kind == ShaderResourceKind.Buffer && name == StampsAttribute && stamps.IsValid ) bindings[count++] = Binding.Storage( resource.Binding, stamps );
				else if ( resource.Kind == ShaderResourceKind.Buffer && name == LevelsAttribute && levels.IsValid ) bindings[count++] = Binding.Storage( resource.Binding, levels );
				else if ( resource.Kind == ShaderResourceKind.Buffer && name == StatsAttribute && stats.IsValid ) bindings[count++] = Binding.Storage( resource.Binding, stats );
				else if ( resource.Kind == ShaderResourceKind.Buffer && name == LodFadeAttribute && lodFade.IsValid ) bindings[count++] = Binding.Storage( resource.Binding, lodFade );
				else bindings[count++] = device.Defaults.For( resource );
			}

			list.SetBindings( set, variant.Sets[set], bindings[..count] );
		}

		list.Dispatch( columns, rows, 1 );
		return true;
	}

	// One shared range per source mesh group, keyed by the fragment table offset of its header.
	readonly Dictionary<uint, int> residentMeshOffsets = new();

	int SharedMeshCount( ReadOnlySpan<BatchRecord> batches )
	{
		if ( !residentSupportsPacked || batches.Length > 32768 ) return 0;
		residentMeshOffsets.Clear();
		int count = 0;
		foreach ( ref readonly var batch in batches )
		{
			// Packed entries have a 15-bit batch, a prepass flag and a 16-bit element. Per-mesh
			// lighting has a different draw per element, so it needs the ordinary entry records.
			if ( (batch.Flags & 8) == 0 || (batch.Transform & MeshDrawList) != 0 || batch.Count > 65536 ) return 0;
			if ( residentMeshOffsets.TryAdd( batch.First, count ) ) count += (int)batch.Count;
		}
		return count;
	}

	/// <summary>
	/// Upload a plan's immutable batch records, entry map and filter words on first use. A compacting forward plan also
	/// marks entries covered by its prepass.
	/// </summary>
	bool PlanRecords( GpuDrivenPlan plan, GpuDrivenPlan prepass )
	{
		// Written again for a forward plan whose view's prepass now draws with another plan (the old buffer is let go)
		if ( plan.Records.IsValid && (!plan.Packed || residentSupportsPacked) && !(plan.Key.Lists && prepass is not null && !ReferenceEquals( plan.IdsFrom, prepass )) )
		{
			// Copied by a setup that then culled nothing: its entry records are still to write
			if ( !plan.EntryRecordsWritten && !residentExpands.Contains( plan ) ) residentExpands.Add( plan );
			return true;
		}

		if ( plan.Records.IsValid ) device.ResidentCulls.Release( plan.Records, Gpu );

		// Every owner, LOD and draw has a unique vertex range, including those without stamps.
		residentIds.Clear();
		if ( plan.Key.Lists && prepass is not null )
		{
			var prepassRecords = prepass.BatchRecords;
			foreach ( var batch in MemoryMarshal.Cast<uint, BatchRecord>( prepassRecords.AsSpan() ) )
			{
				if ( (batch.Flags & 1) != 0 && batch.FirstVertexBit != GpuDrivenTables.NoVisibility ) residentIds.Add( batch.FirstVertexBit );
			}

			plan.IdsFrom = prepass;
		}

		var records = plan.BatchRecords;
		var batches = records.Length / (CullBatchBytes / 4);
		var entries = 0;
		foreach ( var batch in MemoryMarshal.Cast<uint, BatchRecord>( records.AsSpan() ) ) entries += (int)batch.Count;
		if ( entries == 0 ) return false;

		var batchRecords = MemoryMarshal.Cast<uint, BatchRecord>( records.AsSpan() );
		var shared = plan.Groups is null ? 0 : SharedMeshCount( batchRecords );
		plan.Packed = shared > 0;
		var mapOffset = records.Length * 4;
		var movedOffset = mapOffset + entries * (plan.Packed ? sizeof( uint ) : Marshal.SizeOf<ResidentCullEntry>());
		var entryRecordsOffset = (movedOffset + (plan.Moved?.Length ?? 0) * 4 + 15) & ~15;
		// In packed plans the group bounds come first, followed by the headers with draw ranges
		// and then the shared placements. Other plans still expand into one full record per entry.
		var boundsOffset = entryRecordsOffset + (plan.Packed ? 0 : entries * ResidentCullEntryRecord.Size);
		var headersOffset = boundsOffset + (entries + 63) / 64 * ResidentGroupBoundsBytes;
		var meshesOffset = headersOffset + batches * (plan.Packed ? ResidentHeaderBytes + 16 : ResidentHeaderBytes);
		long bytes = meshesOffset + (long)shared * ResidentMeshRecord.Size;
		// Streaming changes entry counts a little on each rebuild. Dedicated Vulkan allocations are reused
		// by exact size, so group large plans into size classes with at most 1/16 extra space.
		if ( bytes >= 4 << 20 )
		{
			var step = 1L << (System.Numerics.BitOperations.Log2( (ulong)bytes ) - 4);
			bytes = (bytes + step - 1) & -step;
		}

		var copied = entryRecordsOffset;
		// Written into the frame's chunk and copied into video memory, before this setup's dispatches
		var buffer = Gpu.CreateBuffer( new BufferInfo { Size = bytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Memory = MemoryLocation.Device, Name = "Borealis resident plan" } );
		var (staging, _, stagingOffset) = device.GpuDrivenTables.Allocate( copied );
		var data = Gpu.Map( staging ).Slice( (int)stagingOffset, copied );
		MemoryMarshal.AsBytes( records.AsSpan() ).CopyTo( data );

		// A resident filter's moved words after the entry map, which each record's sixth word finds
		if ( plan.Moved is { } moved )
		{
			MemoryMarshal.AsBytes( moved.AsSpan() ).CopyTo( data[movedOffset..] );
			var written = MemoryMarshal.Cast<byte, BatchRecord>( data[..mapOffset] );
			for ( int b = 0; b < plan.MovedAt.Length; b++ )
			{
				if ( plan.MovedAt[b] >= 0 ) written[b].Moved = (uint)(movedOffset + plan.MovedAt[b] * 4);
			}
		}
		var map = MemoryMarshal.Cast<byte, ResidentCullEntry>( data[mapOffset..] );
		var packed = MemoryMarshal.Cast<byte, uint>( data[mapOffset..] );
		var uploaded = MemoryMarshal.Cast<byte, BatchRecord>( data[..mapOffset] );
		var at = 0;
		for ( int b = 0; b < batches; b++ )
		{
			var batch = batchRecords[b];
			var ids = (batch.Flags & 2) != 0 && residentIds.Contains( batch.FirstVertexBit ) ? ResidentCullEntry.PrepassIds : 0;
			if ( plan.Packed )
			{
				// Only the uploaded copy reuses Count. The low bit elects one batch to write these placements.
				ref var first = ref CollectionsMarshal.GetValueRefOrNullRef( residentMeshOffsets, batch.First );
				var writer = first >= 0;
				if ( writer ) first = ~first;
				uploaded[b].Count = (uint)(meshesOffset + ~first * ResidentMeshRecord.Size) | (writer ? 1u : 0u);
				var prefix = ((uint)b << 16) | ids;
				for ( uint e = 0; e < batch.Count; e++ ) packed[at++] = prefix | e;
			}
			else
			{
				for ( uint e = 0; e < batch.Count; e++ ) map[at++] = new ResidentCullEntry { Batch = (uint)b | ids, Element = e };
			}
		}

		recording.List.CopyBuffer( staging, stagingOffset, buffer, 0, copied );
		plan.RecordsSlot = Gpu.BindlessIndex( buffer );
		plan.Entries = entries;
		plan.EntryMap = mapOffset;
		plan.EntryRecords = entryRecordsOffset;
		plan.Headers = headersOffset;
		plan.EntryRecordsWritten = false;
		residentExpands.Add( plan );
		plan.Records = buffer;
		device.ResidentCulls.Own( plan, buffer );
		return true;
	}

	/// <summary>
	/// Draw a call's resident prefix from what the setup culled for its view and plan, then the view's own batches after it
	/// as a call of their own; false, having drawn nothing, when the setup culled nothing for it.
	/// </summary>
	bool DrawResidentCulled( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> batches, ReadOnlySpan<GpuBuffer.IndirectDrawIndexedArguments> args, TransformBuffer transforms, int depthBias, float slopeScaledDepthBias, Span<bool> drawn, in GpuDrivenCull cull, GpuDrivenPlan plan, int prefix )
	{
		if ( !device.GpuDrivenResidentCull || cull.View is null || plan.Drawn.Length != prefix ) return false;

		var (compact, shaders, visibility, ids, lists) = CullState( cull );
		var meshlets = MeshletsFor( cull, ids );
		if ( !compact || ids != plan.Key.Ids || lists != plan.Key.Lists || meshlets != plan.Key.Meshlets || (meshlets && MeshTasksFor( cull, ids )) != plan.Key.MeshTasks ) return false;

		var frame = device.GpuDrivenFrame;
		if ( device.ResidentCulls.Take( cull.View, plan, frame ) is not { Skipped: false } assignment ) return false;
		if ( (ids || lists) && (!ReferenceEquals( assignment.Visibility, visibility ) || assignment.Stamps != visibility.Stamps) ) return false;
		if ( lists && assignment.Region.Compacted != visibility.Compacted ) return false;

		var start = device.TimeDraws ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		var r = recording;
		var depth = r.Depth is null ? Format.Unknown : BackendDevice.FormatOf( r.Depth );
		var samples = (r.Color ?? r.Depth).Samples;
		var resolver = Resolver( device.MaterialCache );
		if ( ids && shaders.Ids is not null ) idsShaderVariant ??= Variant( shaders.Ids, "Default" );

		gpuDrivenBuckets = plan.Buckets;
		gpuDrivenBucketCount = plan.Buckets.Count;
		try
		{
			cullRuns.Clear();
			for ( int i = 0; i < plan.Runs.Length; i++ )
			{
				var run = ResidentRun( plan, i, assignment.Region.Compacted, assignment.Region.Compacted16 );
				if ( assignment.Budgeted ) run = run with { First = (int)assignment.Words[i * 2], Count = assignment.Counts[i] };
				cullRuns.Add( run );
			}

			// A prepass whose own batches follow: their call marks these ids with its own
			markLater = ids && prefix < batches.Length && device.MergedMarks;
			DrawCulledRegion( cull, assignment.Region, 0, compact, shaders, visibility, ids, lists, meshlets, depth, samples, depthBias, slopeScaledDepthBias, resolver, assignment.Fragments, dispatch: false, secondPhase: assignment.SecondPhase );
			plan.Drawn.AsSpan().CopyTo( drawn );
			TimeGpuDriven( start, drawn[..prefix], assignment.Fragments );
		}
		finally
		{
			markLater = false;
			gpuDrivenBuckets = ownBuckets;
			gpuDrivenBucketCount = 0;
		}

		System.Threading.Interlocked.Increment( ref device.ResidentCullCalls );

		// The view's own batches: a call of their own, with buckets, culling, ids and compaction of its own; the resident
		// ids are marked with theirs, or here when they drew none
		if ( CountsOnDevice( cull ) ) GpuCountedBatches = prefix;
		try
		{
			if ( prefix < batches.Length && PrepareGpuDrivenTargets() )
				DrawBucketed( shaderMode, batches[prefix..], args, transforms, depthBias, slopeScaledDepthBias, drawn[prefix..], cull with { Plan = null, PlanBatches = 0 }, null, 0 );
		}
		finally
		{
			MarkUnmarked();
		}

		return true;
	}
}

/// <summary>
/// The resident cull's state on a device: the plans each view's calls drew (by view and resident list, with the frame
/// last drawn), this frame's assignments, and the buffers of plans' records.
/// </summary>
internal sealed class ResidentCullState
{
	readonly Dictionary<(object View, object List), List<(GpuDrivenPlan.CallKey Key, uint Frame, uint Kept)>> calls = new();
	readonly Stack<List<(GpuDrivenPlan.CallKey Key, uint Frame, uint Kept)>> spareCalls = new();
	const int MaxSpareCalls = 256;
	readonly Dictionary<(object View, GpuDrivenPlan Plan), BackendContext.ResidentAssignment> assigned = new();
	readonly List<BackendContext.ResidentAssignment> pool = new();
	readonly List<(WeakReference<GpuDrivenPlan> Plan, BufferHandle Buffer)> owned = new();
	int pooled;
	uint frame;

	/// <summary>A call's kind is kept this many frames after it was last drawn.</summary>
	public const uint KeptFrames = 4;

	/// <summary>Keep shadow call keys longer because the light update budget can leave many frames between draws.</summary>
	public const uint KeptShadowFrames = 120;

	/// <summary>A call drew <paramref name="key"/> of <paramref name="list"/> in <paramref name="view"/>, whose kinds are kept <paramref name="kept"/> frames.</summary>
	public void Seen( object view, object list, in GpuDrivenPlan.CallKey key, uint now, uint kept = KeptFrames )
	{
		lock ( calls )
		{
			if ( !calls.TryGetValue( (view, list), out var keys ) ) calls[(view, list)] = keys = spareCalls.TryPop( out var spare ) ? spare : new();
			for ( int i = 0; i < keys.Count; i++ )
			{
				if ( keys[i].Key != key ) continue;
				keys[i] = (key, now, kept);
				return;
			}

			keys.Add( (key, now, kept) );
		}
	}

	/// <summary>The kinds of call a view drew of a list in the last few frames (<see cref="Seen"/>).</summary>
	public void Keys( object view, object list, uint now, List<GpuDrivenPlan.CallKey> into )
	{
		lock ( calls )
		{
			if ( !calls.TryGetValue( (view, list), out var keys ) ) return;
			foreach ( var (key, seen, kept) in keys )
			{
				if ( now - seen <= kept ) into.Add( key );
			}
		}
	}

	/// <summary>
	/// Before a setup's cull: on a new frame, forget last frame's assignments and calls not drawn for a while, and destroy
	/// the records of plans no call finds any more.
	/// </summary>
	public void BeginFrame( uint now, Device gpu )
	{
		if ( frame == now ) return;
		frame = now;

		// The assignments let go of what they named: kept in the pool, they held views (and so their visibility resources)
		// after the views had gone
		lock ( assigned )
		{
			for ( int i = 0; i < pooled; i++ )
			{
				var assignment = pool[i];
				(assignment.Plan, assignment.View, assignment.Visibility, assignment.Stamps) = (null, null, null, default);
			}

			assigned.Clear();
			pooled = 0;
		}

		lock ( calls )
		{
			// A dictionary may remove entries while it's enumerated; emptied lists are kept for the next view's calls (views come
			// and go as things move about)
			foreach ( var (key, keys) in calls )
			{
				for ( int i = keys.Count - 1; i >= 0; i-- )
				{
					if ( now - keys[i].Frame > keys[i].Kept ) keys.RemoveAt( i );
				}

				if ( keys.Count == 0 && calls.Remove( key ) && spareCalls.Count < MaxSpareCalls ) spareCalls.Push( keys );
			}
		}

		lock ( owned )
		{
			for ( int i = owned.Count - 1; i >= 0; i-- )
			{
				if ( owned[i].Plan.TryGetTarget( out var plan ) && !plan.Retired ) continue;
				gpu.Destroy( owned[i].Buffer );
				owned.RemoveAt( i );
			}
		}
	}

	/// <summary>
	/// A view that won't draw again (its owner disposed it): forget its calls and assignments now rather than when frames
	/// age them out, which at shutdown or with the view's renderer gone never happens.
	/// </summary>
	public void ForgetView( object view )
	{
		lock ( calls )
		{
			// Removing while enumerating is allowed for Dictionary
			foreach ( var key in calls.Keys )
			{
				if ( ReferenceEquals( key.View, view ) ) calls.Remove( key );
			}
		}

		lock ( assigned )
		{
			foreach ( var key in assigned.Keys )
			{
				if ( ReferenceEquals( key.View, view ) ) assigned.Remove( key );
			}

			foreach ( var assignment in pool )
			{
				if ( !ReferenceEquals( assignment.View, view ) ) continue;
				assignment.View = null;
				assignment.Plan = null;
			}
		}
	}

	/// <summary>How many views it keeps calls or assignments of, for tests.</summary>
	internal int HeldViews
	{
		get
		{
			var views = new HashSet<object>( ReferenceEqualityComparer.Instance );
			lock ( calls )
			{
				foreach ( var key in calls.Keys ) views.Add( key.View );
			}

			lock ( assigned )
			{
				foreach ( var key in assigned.Keys ) views.Add( key.View );
				foreach ( var assignment in pool )
				{
					if ( assignment.View is not null ) views.Add( assignment.View );
				}
			}

			return views.Count;
		}
	}

	/// <summary>Destroy every plan's records (the device is going).</summary>
	public void Dispose( Device gpu )
	{
		lock ( owned )
		{
			foreach ( var (_, buffer) in owned ) gpu.Destroy( buffer );
			owned.Clear();
		}
	}

	/// <summary>Destroy a plan's records buffer now (written again): after the frames that read it, as every destroy is.</summary>
	public void Release( BufferHandle buffer, Device gpu )
	{
		lock ( owned )
		{
			for ( int i = 0; i < owned.Count; i++ )
			{
				if ( owned[i].Buffer != buffer ) continue;
				owned.RemoveAt( i );
				gpu.Destroy( buffer );
				return;
			}
		}
	}

	/// <summary>A plan's records buffer, destroyed when the plan is retired or gone.</summary>
	public void Own( GpuDrivenPlan plan, BufferHandle buffer )
	{
		lock ( owned ) owned.Add( (new WeakReference<GpuDrivenPlan>( plan ), buffer) );
	}

	/// <summary>A new assignment of <paramref name="plan"/> in <paramref name="view"/> this frame; null when it has one.</summary>
	public BackendContext.ResidentAssignment Add( object view, GpuDrivenPlan plan, uint now )
	{
		lock ( assigned )
		{
			if ( frame != now || assigned.ContainsKey( (view, plan) ) ) return null;
			if ( pooled == pool.Count ) pool.Add( new() );
			var assignment = pool[pooled++];
			assignment.Plan = plan;
			assignment.View = view;
			assignment.Taken = 0;
			assigned[(view, plan)] = assignment;
			return assignment;
		}
	}

	/// <summary>This frame's assignment of <paramref name="plan"/> in <paramref name="view"/>, for the one call that draws it.</summary>
	public BackendContext.ResidentAssignment Take( object view, GpuDrivenPlan plan, uint now )
	{
		lock ( assigned )
		{
			if ( frame != now || !assigned.TryGetValue( (view, plan), out var assignment ) || assignment.Taken != 0 ) return null;
			assignment.Taken = 1;
			return assignment;
		}
	}
}

