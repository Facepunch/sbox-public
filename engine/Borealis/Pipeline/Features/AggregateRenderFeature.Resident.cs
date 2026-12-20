using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Views reuse resident batches by caster filter and visible tag classes. The GPU culls aggregate fragments and
/// mesh instances, selects mesh LODs and preserves static overlay order.
/// </summary>
internal sealed partial class AggregateRenderFeature
{
	/// <summary>Resident batches shared by views with the same caster filter and tag mask.</summary>
	internal sealed class ResidentList
	{
		public readonly List<Batch> Batches = new();

		/// <summary>Membership by world index. View-local preparation skips these objects.</summary>
		public bool[] Holds = [];

		/// <summary><see cref="Holds"/> as bytes, as a shadow view's culling reads them (<see cref="ViewPass.ResidentMembers"/>), and the version they're of.</summary>
		public byte[] HeldBytes;
		public int HeldVersion;

		/// <summary>Its resident meshes, by group, after its aggregates.</summary>
		public readonly List<MeshGroup> MeshGroups = new();

		/// <summary>Batches the device takes: the aggregates', then a batch per group, LOD and draw.</summary>
		public int DeviceCount;

		/// <summary>Whether a resident mesh reads the frame buffer copy.</summary>
		public bool ReadsFrameBuffer;

		/// <summary>
		/// Caster movement stamps by aggregate batch, compared against the shadow view's settling thresholds.
		/// </summary>
		public uint[] Moved;

		public int Version;

		/// <summary>Triangles and fragments of all its batches, for the stats.</summary>
		public long Triangles;
		public int Fragments;

		/// <summary>The batches as the device takes them, per depth kind, made once a frame (<see cref="DeviceBatches"/>).</summary>
		public readonly GpuContext.GpuDrivenBatch[][] Device = new GpuContext.GpuDrivenBatch[4][];
		public readonly int[] DeviceGeneration = [-1, -1, -1, -1];

		/// <summary>Revision of the device batches for each depth kind.</summary>
		public readonly int[] DeviceStamp = new int[4];

		/// <summary>Per depth kind, whether <see cref="Device"/> holds its mesh groups' batches, which no frame changes.</summary>
		public readonly bool[] DeviceMeshes = new bool[4];

		/// <summary>
		/// Instanced groups are last. These offsets and totals let <see cref="PatchInstanced"/> rebuild just that suffix.
		/// </summary>
		public int InstancedGroupsFrom, InstancedDeviceFrom, InstancedFragmentsFrom;
		public long InstancedTrianglesFrom;

		/// <summary>Whether the instanced groups are current for each depth kind.</summary>
		public readonly bool[] DeviceInstanced = new bool[4];

		/// <summary>Frame that requested each depth kind during layer planning.</summary>
		public readonly int[] DeviceWanted = [-1, -1, -1, -1];

		/// <summary>
		/// Instance revision and depth-only material used to build each depth kind.
		/// </summary>
		public readonly int[] DeviceInstances = new int[4];
		public readonly GpuMaterial[] DeviceDepthOnly = new GpuMaterial[4];

		/// <summary>Material epoch at the last depth-only check for each depth kind.</summary>
		public readonly int[] DeviceDepthEpoch = [-1, -1, -1, -1];

		/// <summary>Unforced depth batches that can change their material without changing the list.</summary>
		internal DepthBatchGroups DepthBatches;

		/// <summary>
		/// Each pooled array caches its own resident prefix and has room for view-local batches.
		/// </summary>
		public readonly Stack<Combined>[] Spare = [new(), new(), new(), new()];

		/// <summary>A main view's static overlays: a list per render order whose every overlay is resident, lowest first.</summary>
		public readonly List<OverlayOrder> Overlays = new();

		/// <summary>Whether it draws anything the views would otherwise collect and prepare.</summary>
		public bool HoldsAny => DeviceCount > 0 || Overlays.Count > 0;
	}

	/// <summary>
	/// Pooled batch storage. The stamp and version identify the resident prefix.
	/// </summary>
	internal sealed class Combined
	{
		public GpuContext.GpuDrivenBatch[] Batches = [];
		public int Stamp = -1, Version = -1, Count = -1;
	}

	/// <summary>
	/// Borrow space for a resident prefix and view-local batches, reusing a current prefix when possible. Return it
	/// with <see cref="ReturnCombined"/>.
	/// </summary>
	internal Combined TakeCombined( ResidentList list, int kind, ReadOnlySpan<GpuContext.GpuDrivenBatch> device, int total )
	{
		Combined combined;
		int stamp;
		lock ( list )
		{
			if ( !list.Spare[kind].TryPop( out combined ) ) combined = new Combined();
			stamp = list.DeviceStamp[kind];
		}

		if ( combined.Batches.Length < total )
		{
			if ( combined.Batches.Length > 0 ) BatchPool.Return( combined.Batches, true );
			combined.Batches = BatchPool.Rent( total );
			combined.Stamp = -1;
		}

		if ( combined.Stamp != stamp || combined.Version != list.Version || combined.Count != device.Length )
		{
			device.CopyTo( combined.Batches );
			System.Threading.Interlocked.Increment( ref combinedCopies );
			combined.Stamp = stamp;
			combined.Version = list.Version;
			combined.Count = device.Length;
		}

		return combined;
	}

	// Dropped lists' batch arrays, reused by the lists made after them
	static readonly System.Buffers.ArrayPool<GpuContext.GpuDrivenBatch> BatchPool = System.Buffers.ArrayPool<GpuContext.GpuDrivenBatch>.Shared;

	static void ReleaseList( ResidentList list )
	{
		// Its plans' GPU buffers go next frame rather than whenever the list is collected
		RenderHost.Current?.Device?.ReleaseResidentList( list );

		lock ( list )
		{
			for ( int kind = 0; kind < 4; kind++ )
			{
				if ( list.Device[kind] is { } device ) BatchPool.Return( device, true );
				list.Device[kind] = null;
				list.DeviceGeneration[kind] = -1;
				while ( list.Spare[kind].TryPop( out var combined ) )
				{
					if ( combined.Batches.Length > 0 ) BatchPool.Return( combined.Batches, true );
					combined.Batches = [];
				}
			}
		}
	}

	/// <summary>Number of resident prefix copies.</summary>
	internal int CombinedCopies => combinedCopies;
	int combinedCopies;

	/// <summary>Hand back an array from <see cref="TakeCombined"/>, its call's own batches (from the list's, to <paramref name="end"/>) cleared.</summary>
	internal static void ReturnCombined( ResidentList list, int kind, Combined combined, int end )
	{
		combined.Batches.AsSpan( combined.Count, Math.Max( end - combined.Count, 0 ) ).Clear();
		lock ( list ) list.Spare[kind].Push( combined );
	}

	/// <summary>
	/// Resident overlays at one render order, sorted by <see cref="MeshRenderFeature.ResidentOverlayKey"/>. Adjacent
	/// overlays sharing a bin form one group.
	/// </summary>
	internal sealed class OverlayOrder
	{
		public int RenderOrder;
		public int Version;
		public readonly List<MeshGroup> Groups = new();
		public GpuContext.GpuDrivenBatch[] Device = [];

		/// <summary>Triangles and overlays of all its batches, for the stats.</summary>
		public long Triangles;
		public int Fragments;
	}

	/// <summary>Aggregate state used to validate resident lists.</summary>
	struct Member
	{
		public AggregateObject Aggregate;
		public int Index;
		public int DrawVersion;
		public bool Visible, GameLayers, CastShadows, IsStatic, IsWorld, HiddenInCaptures, Overlay, Lightmapped;

		public LayerMatch LayerMatch;
		public uint[] Tags;
		public int SubWorld;
		public ShaderParameters BakedLighting;
		public int Class;

		/// <summary>When it last moved (<see cref="RenderWorld.MovedStamps"/>), for lists whose casters' settling decides.</summary>
		public ulong Moved;

		/// <summary>Its first kept transform slot, or -1 while it has frame entries (its first frame): then it isn't resident.</summary>
		public int FirstSlot;

		/// <summary>Its fragments' arguments' first index in the frame's arguments: the same every frame.</summary>
		public int FirstArg;

		/// <summary>Its first instance id at the last look, which quiet frames give it again.</summary>
		public int FirstInstance;
	}

	/// <summary>
	/// Cached mesh state. The draw version tracks residency, grouping and class, and the entry version tracks bounds
	/// and scale.
	/// </summary>
	struct MeshMember
	{
		public MeshObject Mesh;
		public int Index;
		public int DrawVersion;
		public int EntryVersion;
		public int Class;
		public ulong Moved;
		public ShaderParameters Probe;

		/// <summary>A static overlay: it goes in main views' overlay lists (<see cref="OverlayOrder"/>), not their mesh groups.</summary>
		public bool Overlay;

		/// <summary>Its kept transform slot, or -1 while it has none: then it isn't resident.</summary>
		public int Slot;

		/// <summary>
		/// It may move and stay resident (<see cref="Lives"/>): its groups' bounds are in model space, placed by its transform on
		/// the GPU, and a move takes it out of only the settled casters' lists until it keeps still again.
		/// </summary>
		public bool Live;

		/// <summary>A live member's model-space bounds and LOD scale as its groups have them: either changing puts it out to settle.</summary>
		public BBox Local;
		public float LodScale;

		/// <summary>
		/// The frame a live member was last seen to move (<see cref="TransformBuffer.Generation"/>; the rescan's while it's
		/// restless): the refresh settles it the settling frames after.
		/// </summary>
		public int MovedFrame;
	}

	/// <summary>
	/// Resident meshes of one model drawn alike, in a list. In main views each mesh keeps its own lightmap and probe
	/// (<see cref="GpuContext.ResidentMeshes.Lightmaps"/>); <see cref="Lightmap"/> and <see cref="Probe"/> are the first's.
	/// </summary>
	internal sealed class MeshGroup
	{
		public RenderMesh Mesh;
		public GpuMaterial Override;
		public bool OverrideBlends;
		public ShaderParameters Lightmap, Probe;
		public GpuContext.ResidentMeshes Owner;
		public RenderObject[] Members;

		/// <summary>
		/// Bit mask of animated LODs excluded from a split shadow-cache list. The pass over the cache draws these LODs.
		/// </summary>
		public ulong LiveLods;
	}

	/// <summary>
	/// Draw changes invalidate resident lists. Placement and transform changes invalidate the instanced owner.
	/// </summary>
	struct InstancedMember
	{
		public InstancedMeshObject Object;
		public int Index;
		public int DrawVersion;
		public int EntryVersion;
		public int Class;
		public ulong Moved;
		public bool CastShadows, GameLayers, IsStatic;

		/// <summary>The first slot of its kept run, or -1 while it has none (its first frame): then it isn't resident.</summary>
		public int Slot;
	}

	/// <summary>An instanced object's owner is found by the object and the list kind it's drawn in.</summary>
	readonly record struct InstancedKey( RenderObject Object, ResidentCasters Casters, uint Mask );

	/// <summary>
	/// Reuse requires matching placement and mesh references, slot, movement stamp and occlusion setting.
	/// Eviction uses the last list version that used this owner.
	/// </summary>
	sealed class InstancedOwner
	{
		public GpuContext.ResidentMeshes Owner;
		public int Version;
		public InstancedMeshObject.Placement Placement;
		public RenderMesh Mesh;
		public int Slot;
		public uint Moved;
		public MeshGroup Group;
	}

	/// <summary>
	/// Groups meshes by draw state. Main views use lighting-free attribute keys so per-instance lighting can vary
	/// within a group.
	/// </summary>
	readonly record struct MeshGroupKey( ResidentCasters Casters, uint Mask, RenderMesh Mesh, GpuMaterial Override, long? Lightmap, long? Probe, int Order = 0, int First = -1, bool NoOcclusion = false );

	/// <summary>A group's owner and the list version that last drew it: one no list of the last version drew is let go.</summary>
	sealed class MeshOwner
	{
		public GpuContext.ResidentMeshes Owner;
		public int Version;

		/// <summary>The group last made with it and its meshes, taken again while they're the same.</summary>
		public MeshGroup Group;
		public MeshObject[] Members;
	}

	/// <summary>An aggregate's tag class: what decides whether a view's root shows it.</summary>
	readonly record struct ClassKey( uint[] Tags, bool IsWorld, int SubWorld, bool HiddenInCaptures, bool Overlay );

	/// <summary>Tag classes a world's resident aggregates may fall in; more and none are resident.</summary>
	const int MaxResidentClasses = 32;

	/// <summary>Resident aggregates are the device's choice; this turns them off for the tests' comparisons.</summary>
	internal static bool ResidentEnabled { get; set; } = true;

	/// <summary>This system's views draw from resident lists (<see cref="RenderSystem.KeepsResidentLists"/>).</summary>
	internal bool KeepsLists { get; set; } = true;

	Member[] members = [];
	int memberCount;
	GpuBuffer.IndirectDrawIndexedArguments[] residentArgs = [];
	int residentArgCount;
	int residentArgsVersion;

	/// <summary>Moved each time a member's first instance does (<see cref="RefreshResident"/>): the lists' device batches name them.</summary>
	int residentInstances;

	int argPrefixCount;
	int argPrefixVersion = -1;
	RenderWorld residentWorld;
	int residentStructure = -1;
	int residentVersion;
	int residentPrograms;

	/// <summary>Most recent version that built lists. Owners unused by that version can be released.</summary>
	int listedVersion;
	readonly List<ClassKey> residentClasses = new();
	readonly Dictionary<(ResidentCasters Casters, uint Mask), ResidentList> residentLists = new();

	MeshMember[] meshMembers = [];
	int meshMemberCount;

	InstancedMember[] instancedMembers = [];
	int instancedMemberCount;
	(InstancedMeshObject Object, int DrawVersion)[] instancedKnown = [];
	readonly Dictionary<InstancedKey, InstancedOwner> instancedOwners = new();

	bool residentMeshes;
	long residentVolumesKey;
	readonly Dictionary<MeshGroupKey, MeshOwner> meshOwners = new();

	/// <summary>
	/// Cached resident candidates by world index, keyed by draw version, entry version and probe volumes. Rescans retry
	/// rejected meshes because shader variants may have become available.
	/// </summary>
	(MeshObject Mesh, int DrawVersion, int EntryVersion, long Volumes, ShaderParameters Probe)[] candidates = [];

	/// <summary>Number of resident candidates evaluated from scratch.</summary>
	internal int ResidentCandidatesChecked { get; private set; }

	/// <summary>Number of resident mesh owners released.</summary>
	internal int ResidentOwnersReleased { get; private set; }

	/// <summary>
	/// Meshes tracked here use view-local batches until their draw and entry versions stay unchanged for
	/// <see cref="SettleFrames"/> frames: from the frame a change to them was last seen, with their versions then, and the
	/// frame <see cref="Settle"/> looks at them next.
	/// </summary>
	readonly Dictionary<MeshObject, RestlessMesh> restless = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// A restless mesh: as <see cref="restless"/> says, and whether it's a live member (<see cref="MeshMember.Live"/>), which stays
	/// resident but out of the settled casters' lists, rather than one the lists leave out until it settles. <paramref name="DrawFrame"/>:
	/// the frame its draw was last seen to change, after which one that lives (<see cref="Lives"/>) may join while still moving.
	/// </summary>
	record struct RestlessMesh( int Frame, int Version, int Draw, int Due, bool Member, int DrawFrame );

	/// <summary>The restless meshes by when <see cref="Settle"/> looks at them next (a mesh's <see cref="RestlessMesh.Due"/>).</summary>
	readonly PriorityQueue<MeshObject, int> settleQueue = new();

	/// <summary>A mesh changed on <paramref name="frame"/>: it's restless, and looked at again when it could have settled.</summary>
	void Restless( MeshObject mesh, int frame, int version, int draw, bool member = false )
	{
		var due = frame + (member ? MemberLookFrames : SettleFrames);
		restless[mesh] = new RestlessMesh( frame, version, draw, due, member, frame );
		settleQueue.Enqueue( mesh, due );
	}

	/// <summary>
	/// How long a live member's restless entry waits in <see cref="settleQueue"/>: the refresh settles it, which looks at every
	/// member each frame; the queue only forgets one that's gone or no longer lives.
	/// </summary>
	int MemberLookFrames => SettleFrames * 16;

	/// <summary>The soonest frame a restless live member can settle (<see cref="MeshMember.MovedFrame"/>), as the last refresh found them.</summary>
	int memberDue = int.MaxValue;

	/// <summary>The frame of the last refresh, for a rescan: when it takes restless members to have last moved.</summary>
	int refreshFrame;

	/// <summary>
	/// Resident meshes that move stay resident, GPU-culled by bounds placed by their transforms (<see cref="MeshMember.Live"/>).
	/// Off, they leave the lists until they settle, as before; for comparisons.
	/// </summary>
	internal static bool LiveMeshes { get; set; } = !Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-no-live-resident", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Whether a mesh may move and stay resident: one that isn't static, in the main world (a skybox's lists are culled with the
	/// main world's transforms).
	/// </summary>
	bool Lives( MeshObject mesh ) => LiveMeshes && !Skybox && !mesh.IsStatic;

	/// <summary>A mesh's LOD scale as its group's records give it: its largest scale, or -1 - LOD for a fixed one.</summary>
	static float LodScaleOf( MeshObject obj )
	{
		var scale = obj.Transform.Scale;
		return obj.LodOverride >= 0 ? -1 - obj.LodOverride : MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) );
	}

	/// <summary>Frames a mesh that moved stays still before it's resident again.</summary>
	internal static int SettleFrames { get; set; } = 60;

	/// <summary>
	/// Last movement frame for nonstatic aggregates excluded from settled-caster lists.
	/// </summary>
	readonly Dictionary<RenderObject, int> restlessAggregates = new( ReferenceEqualityComparer.Instance );

	/// <summary>Number of settled-caster lists built.</summary>
	internal int SettledListsMade { get; private set; }

	/// <summary>Meshes rejected by the device use view-local batches.</summary>
	readonly HashSet<RenderObject> meshesLeft = new( ReferenceEqualityComparer.Instance );
	volatile bool meshesLeftChanged;

	// Rejected meshes miss this frame and return to view-local batches next frame.
	void MeshesLeft( List<MeshGroup> groups, GpuContext.ResidentMeshes owner )
	{
		foreach ( var group in groups )
		{
			if ( !ReferenceEquals( group.Owner, owner ) ) continue;
			lock ( meshesLeft )
			{
				foreach ( var mesh in group.Members ) meshesLeft.Add( mesh );
			}

			meshesLeftChanged = true;
		}
	}

	/// <summary>Which aggregates a view's resident list holds: a main view's, or a shadow view's casters by its <see cref="StaticFilter"/>.</summary>
	enum ResidentCasters
	{
		Main,
		All,
		Static,
		NotStatic,

		/// <summary>The far cascade's cache: static casters and those that aren't, while they keep still.</summary>
		Settled,

		/// <summary>A baked sun's far cascade cache: casters that aren't static, while they keep still.</summary>
		SettledNotStatic,

		/// <summary>
		/// <see cref="Settled"/> for the far cascade's cache, which picks LODs by its own texels (<see cref="ViewPass.SplitsLods"/>):
		/// it also holds the static casters that animate vertices at some LODs, at the LODs that don't.
		/// </summary>
		SettledLods,

		/// <summary><see cref="Static"/> for the far cascade's cache, as <see cref="SettledLods"/>.</summary>
		StaticLods,

		/// <summary>
		/// What's drawn over a cache (<see cref="StaticFilter.Unsettled"/>): meshes that aren't static and don't animate
		/// vertices, which the GPU takes while they haven't settled by the cache's stamps. One moving lately (<see cref="restless"/>)
		/// is taken whatever its stamp, until it keeps still and the list is made again. Aggregates and instanced meshes are
		/// left to the view's own batches.
		/// </summary>
		Unsettled,
	}

	/// <summary>Whether a list's casters are taken by when each last moved, on the GPU.</summary>
	static bool Settles( ResidentCasters casters ) => casters is ResidentCasters.Settled or ResidentCasters.SettledNotStatic or ResidentCasters.SettledLods;

	/// <summary>
	/// Whether a list holds when each caster last moved, for the GPU to take them by: made again when a live member starts or
	/// stops moving (<see cref="DropSettledLists"/>).
	/// </summary>
	static bool ByMoves( ResidentCasters casters ) => Settles( casters ) || casters == ResidentCasters.Unsettled;

	/// <summary>A moving member's word in an <see cref="ResidentCasters.Unsettled"/> list: past any cache's stamp, so always drawn over it.</summary>
	const uint AlwaysUnsettled = 0x7fffffffu;

	/// <summary>
	/// Whether views over a cache (<see cref="StaticFilter.Unsettled"/>) draw moving meshes from a resident list rather than
	/// cull them on the CPU. Off: as before, for comparisons.
	/// </summary>
	internal static bool UnsettledLists { get; set; } = !Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-no-unsettled-lists", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>Whether a list holds the LODs of a static caster that don't animate vertices, of one that animates others.</summary>
	static bool SplitsLods( ResidentCasters casters ) => casters is ResidentCasters.SettledLods or ResidentCasters.StaticLods;

	/// <summary>
	/// Shadow caches exclude animating casters. Split lists can retain their non-animating LODs.
	/// </summary>
	static bool LeavesOutAnimating( ResidentCasters casters, RenderObject obj ) => obj.AnimatesVertices && (SplitsLods( casters ) ? obj.AnimatesAllLods : ByMoves( casters ));

	/// <summary>Number of resident lists built.</summary>
	internal int ResidentListsMade { get; private set; }

	/// <summary>Resident list selected during preparation, or null.</summary>
	internal ResidentList ResidentFor( ViewPass pass ) => pass.State<Batches>( this ).Resident;

	/// <summary>
	/// Resolve residency once per view and frame. Either feature can prepare first.
	/// </summary>
	void PrepareResident( RenderWorld world, ViewPass pass, TransformBuffer transforms )
	{
		var state = pass.State<Batches>( this );
		if ( state.ResidentGeneration == transforms.Generation ) return;
		state.ResidentGeneration = transforms.Generation;

		var device = RenderHost.Current?.Device;
		state.OneRun = Occlusion is null && device is { DrawsAggregatesGpuDriven: true };
		state.Resident = null;
		// A world with culling boxes is culled on the CPU, object by object
		var resident = state.OneRun && ResidentEnabled && KeepsLists && device.DrawsAggregatesResident && world.CullingBoxes.Count == 0;

		// The frame's views all write into one args buffer: the resident aggregates' first, at the same place every frame
		if ( argGeneration != transforms.Generation )
		{
			argGeneration = transforms.Generation;
			argCount = 0;
			argPrefixCount = 0;
			lock ( residentViews ) residentViews.Clear();
			if ( resident )
			{
				using var zone = Zones.ResidentRefresh.Start();
				RefreshResident( world, transforms );
			}
			else
			{
				// A frame without a resident prefix can overwrite those positions with view-local args.
				argPrefixVersion = -1;
			}
		}

		if ( resident ) state.Resident = ResidentListFor( pass, device.CullsAggregatesGpuDriven ? WorkerSize( device ) : 0 );
		if ( state.Resident is not null )
		{
			lock ( residentViews ) residentViews.Add( pass );
		}
	}

	/// <summary>This frame's views with a resident list, which setup hands the device's resident cull.</summary>
	readonly List<ViewPass> residentViews = new();

	/// <summary>
	/// Whether a prepared view draws anything from a resident list, which its visible lists don't show.
	/// </summary>
	internal bool DrawsResident( ViewPass pass ) => pass.State<Batches>( this ).Resident is { } list && (list.Batches.Count > 0 || list.MeshGroups.Count > 0 || list.Overlays.Count > 0);

	readonly List<GpuContext.GpuDrivenCull> residentCulls = new();

	/// <summary>
	/// Submit main-world and skybox views together so the device can group culls that share visibility stamps.
	/// </summary>
	internal void CullResident( GpuContext context, AggregateRenderFeature skybox )
	{
		try
		{
			AppendResidentCulls( residentCulls );
			skybox?.AppendResidentCulls( residentCulls );
			if ( residentCulls.Count > 0 ) context.CullResident( CollectionsMarshal.AsSpan( residentCulls ) );
		}
		finally
		{
			residentCulls.Clear();
		}
	}

	void AppendResidentCulls( List<GpuContext.GpuDrivenCull> into )
	{
		lock ( residentViews )
		{
			foreach ( var pass in residentViews )
			{
				if ( pass.State<Batches>( this ).Resident is not { } list ) continue;
				into.Add( CullFor( pass, true, list, list.Version, list.DeviceCount ) );
			}
		}
	}

	/// <summary>
	/// Resident membership by world index for main-view collection, or null if collection needs all objects.
	/// </summary>
	internal bool[] CollectHolds( RenderWorld world, ViewPass pass, TransformBuffer transforms )
	{
		PrepareResident( world, pass, transforms );
		return pass.State<Batches>( this ).Resident is { HoldsAny: true } list ? list.Holds : null;
	}

	/// <summary>
	/// Resident mesh membership by world index, used to skip view-local preparation.
	/// </summary>
	internal bool[] ResidentMeshHolds( RenderWorld world, ViewPass pass, TransformBuffer transforms )
	{
		PrepareResident( world, pass, transforms );
		return pass.State<Batches>( this ).Resident is { } list && (list.MeshGroups.Count > 0 || list.Overlays.Count > 0) ? list.Holds : null;
	}

	/// <summary>A prepared main view's resident static overlays, a list per render order, lowest first; null or empty for none.</summary>
	internal List<OverlayOrder> ResidentOverlays( ViewPass pass ) => pass.IsShadow ? null : pass.State<Batches>( this ).Resident?.Overlays;

	/// <summary>
	/// Request a rescan when a view draws a newly changed overlay in a resident render order.
	/// </summary>
	internal void OverlaysStale() => overlaysStale = true;

	volatile bool overlaysStale;

	// ShadowSettings.AnimatedCasters when the members were last marked
	bool residentAnimatedCasters = true;

	/// <summary>
	/// Refresh membership once per frame, before view preparation. Resident aggregate arguments occupy a stable prefix
	/// of the shared buffer.
	/// </summary>
	void RefreshResident( RenderWorld world, TransformBuffer transforms )
	{
		var meshesWanted = MeshesResident();
		var overlaysWanted = meshesWanted && OverlaysResident();
		refreshFrame = transforms.Generation;
		var settled = meshesWanted && Settle( world, transforms.Generation );
		var volumesKey = meshesWanted && world.DrawnLightProbeVolumes.Count > 0 ? LightProbeVolume.Key( world.DrawnLightProbeVolumes, 0 ) : 0;

		// Retry rejected meshes when the device finishes compiling new material programs.
		var programs = meshesWanted ? RenderHost.Current?.Device?.ProgramsVersion ?? 0 : 0;
		if ( programs != residentPrograms )
		{
			lock ( meshesLeft ) meshesLeft.Clear();
		}

		var animatedCasters = RenderHost.Current?.Shadows.AnimatedCasters ?? true;

		var sameWorld = ReferenceEquals( world, residentWorld ) && meshesWanted == residentMeshes && overlaysWanted == residentOverlays && volumesKey == residentVolumesKey
			&& !meshesLeftChanged && !overlaysStale && !settled && programs == residentPrograms && animatedCasters == residentAnimatedCasters;
		if ( !sameWorld || world.MeshStructure != residentStructure )
		{
			residentPrograms = programs;
			residentAnimatedCasters = animatedCasters;

			// A structure-only change can preserve lists if their members still occupy the same indices.
			Rescan( world, sameWorld ? transforms.Generation : -1 );
		}

		// The resident prefix keeps its place and is rewritten only when its contents changed.
		if ( argPrefixVersion != residentArgsVersion )
		{
			if ( args.Length < residentArgCount ) Array.Resize( ref args, Math.Max( residentArgCount, args.Length * 2 ) );
			residentArgs.AsSpan( 0, residentArgCount ).CopyTo( args );
			argPrefixVersion = residentArgsVersion;
		}
		argCount = argPrefixCount = residentArgCount;

		// A live member that may have settled is looked at, for the settled casters' lists to take it again
		if ( memberDue <= transforms.Generation ) quietChanges = -1;
		if ( Quiet( world, transforms ) ) return;
		var firstInstance = transforms.InstanceCount;
		var allKept = true;

		var drawVersions = world.DrawVersions;
		var entryVersions = world.EntryVersions;
		var movedStamps = world.MovedStamps;
		var changed = false;
		var instancedChanged = false;
		var settling = SettleAggregates( transforms.Generation );
		for ( int m = 0; m < memberCount; m++ )
		{
			ref var member = ref members[m];
			var aggregate = member.Aggregate;
			var index = member.Index;

			if ( member.DrawVersion != drawVersions[index] || member.Visible != aggregate.Visible
				|| member.GameLayers != aggregate.GameLayers || member.CastShadows != aggregate.CastShadows || member.IsStatic != aggregate.IsStatic
				|| member.IsWorld != aggregate.IsWorld || member.HiddenInCaptures != aggregate.HiddenInCaptures || member.Overlay != aggregate.Overlay
				|| member.LayerMatch != aggregate.LayerMatch || !ReferenceEquals( member.Tags, aggregate.Tags ) || member.SubWorld != world.SubWorlds[index]
				|| member.Lightmapped != aggregate.Lightmapped || !ReferenceEquals( member.BakedLighting, aggregate.BakedLighting ) )
			{
				// Changed geometry can shift argument offsets throughout the resident prefix.
				Rescan( world );
				RefreshResident( world, transforms );
				return;
			}

			if ( !member.IsStatic && member.Moved != movedStamps[index] )
			{
				member.Moved = movedStamps[index];
				restlessAggregates[aggregate] = transforms.Generation;
				settling = true;
			}

			// Its transforms, kept between frames, rewritten when its entry version moves
			if ( aggregate.Fragments.Length == 0 ) continue;
			var instance = WriteTransforms( aggregate, index, entryVersions[index], transforms );

			// Device batches refer to first-instance indices directly.
			if ( member.FirstInstance != instance )
			{
				member.FirstInstance = instance;
				residentInstances++;
			}

			var slot = transforms.InstanceSlot( instance );
			if ( slot >= transforms.FrameBase ) slot = -1;
			allKept &= slot >= 0;
			if ( slot != member.FirstSlot )
			{
				member.FirstSlot = slot;
				changed = true;
			}
		}

		// Each instanced object has its own persistent run. Each placement uses one entry, or one per draw
		// across all LODs if the model has draw tints.
		var instancedEntryVersions = world.EntryVersions;
		for ( int m = 0; m < instancedMemberCount; m++ )
		{
			ref var member = ref instancedMembers[m];
			var obj = member.Object;
			var index = member.Index;
			if ( member.DrawVersion != drawVersions[index] || member.CastShadows != obj.CastShadows || member.GameLayers != obj.GameLayers || member.IsStatic != obj.IsStatic )
			{
				Rescan( world );
				RefreshResident( world, transforms );
				return;
			}

			if ( !member.IsStatic && member.Moved != movedStamps[index] )
			{
				member.Moved = movedStamps[index];
				restlessAggregates[obj] = transforms.Generation;
				settling = true;
			}

			var slot = transforms.KeptRunFor( index, obj, obj.RunLength, instancedEntryVersions[index], out var write );
			if ( write ) obj.WriteEntries( transforms, slot, true );
			allKept &= slot >= 0;
			if ( slot != member.Slot || member.EntryVersion != instancedEntryVersions[index] )
			{
				member.Slot = slot;
				member.EntryVersion = instancedEntryVersions[index];
				instancedChanged = true;
			}
		}

		var matrices = world.LocalToWorld;
		var moved = false;

		// Each member's checks and kept entry side by side when there are many (players and props moving write thousands of
		// entries a frame): each writes only its own member and slot. What touches more is done here after, in order
		var parallel = meshMemberCount >= MinParallelMembers && JobDispatcher.MaxDegreeOfParallelism > 1;
		if ( parallel )
		{
			if ( memberChecks.Length < meshMemberCount ) memberChecks = new (MemberCheck, int)[Math.Max( meshMemberCount, memberChecks.Length * 2 )];
			JobDispatcher.ForBatched( meshMemberCount, (Feature: this, World: world, Transforms: transforms), static ( s, start, end ) => s.Feature.CheckMembers( s.World, s.Transforms, start, end ) );
		}

		var restlessAt = RestlessAt( world );
		var due = int.MaxValue;
		for ( int m = 0; m < meshMemberCount; m++ )
		{
			ref var member = ref meshMembers[m];
			var index = member.Index;
			var (check, slot) = parallel ? memberChecks[m] : (CheckMember( ref member, drawVersions, entryVersions, movedStamps, matrices, transforms, out var own ), own);

			// Changed meshes use view-local batches until they settle
			if ( (check & MemberCheck.Expel) != 0 )
			{
				Restless( member.Mesh, transforms.Generation, entryVersions[index], drawVersions[index] );
				moved = true;
				continue;
			}

			// A live one that only moved stays resident, its bounds placed by its transform on the GPU: only the settled casters'
			// lists leave it out until it keeps still
			if ( (check & MemberCheck.Moved) != 0 )
			{
				if ( !restlessAt[index] )
				{
					Restless( member.Mesh, transforms.Generation, entryVersions[index], drawVersions[index], member: true );
					restlessAt[index] = true;
					settling = true;
				}
			}
			else if ( restlessAt[index] && transforms.Generation - member.MovedFrame >= SettleFrames )
			{
				// Kept still the settling frames: the settled casters' lists take it again
				restless.Remove( member.Mesh );
				restlessAt[index] = false;
				settling = true;
			}

			if ( restlessAt[index] ) due = Math.Min( due, member.MovedFrame + SettleFrames );

			if ( (check & MemberCheck.Wrote) != 0 ) transforms.KeptWritten( slot );
			if ( (check & MemberCheck.Slot) != 0 )
			{
				slot = member.Mesh.Mesh.HasDrawTints ? TintedRun( member.Mesh, index, matrices[index], entryVersions[index], transforms )
					: transforms.KeptSlotFor( index, member.Mesh, matrices[index], entryVersions[index] );
			}

			if ( slot >= transforms.FrameBase ) slot = -1;
			allKept &= slot >= 0;
			if ( slot != member.Slot )
			{
				member.Slot = slot;
				changed = true;
			}
		}

		memberDue = due;
		if ( moved )
		{
			Rescan( world );
			RefreshResident( world, transforms );
			return;
		}

		if ( changed ) DropResidentLists();
		else
		{
			if ( instancedChanged ) PatchInstanced();
			if ( settling ) DropSettledLists();
			else if ( allKept && !instancedChanged ) KeepQuiet( world, transforms, firstInstance );
		}
	}

	/// <summary>What <see cref="CheckMember"/> found of a mesh member.</summary>
	[Flags]
	enum MemberCheck : byte
	{
		None = 0,

		/// <summary>It changed other than by moving: out of the lists until it settles.</summary>
		Expel = 1,

		/// <summary>A live member that moved: it stays, restless.</summary>
		Moved = 2,

		/// <summary>Its kept entry was written again: to upload (<see cref="TransformBuffer.KeptWritten"/>).</summary>
		Wrote = 4,

		/// <summary>Its slot is to look up in order: it has none yet, or a run of tinted entries.</summary>
		Slot = 8,
	}

	/// <summary>Mesh members a refresh checks side by side.</summary>
	internal const int MinParallelMembers = 4096;

	(MemberCheck Check, int Slot)[] memberChecks = [];

	void CheckMembers( RenderWorld world, TransformBuffer transforms, int start, int end )
	{
		var drawVersions = world.DrawVersions;
		var entryVersions = world.EntryVersions;
		var movedStamps = world.MovedStamps;
		var matrices = world.LocalToWorld;
		for ( int m = start; m < end; m++ )
		{
			var check = CheckMember( ref meshMembers[m], drawVersions, entryVersions, movedStamps, matrices, transforms, out var slot );
			memberChecks[m] = (check, slot);
		}
	}

	/// <summary>
	/// Whether a mesh member changed, and its kept entry where it has one already (written again if it changed): touching only
	/// the member and its own slot, so members can be checked side by side.
	/// </summary>
	MemberCheck CheckMember( ref MeshMember member, ReadOnlySpan<int> drawVersions, ReadOnlySpan<int> entryVersions, ReadOnlySpan<ulong> movedStamps, ReadOnlySpan<Matrix> matrices, TransformBuffer transforms, out int slot )
	{
		slot = -1;
		var check = MemberCheck.None;
		var index = member.Index;
		var obj = member.Mesh;
		if ( member.DrawVersion != drawVersions[index] || member.EntryVersion != entryVersions[index] || (!obj.IsStatic && member.Moved != movedStamps[index]) )
		{
			if ( !member.Live || obj.IsStatic || member.DrawVersion != drawVersions[index] || obj.LocalBounds != member.Local || LodScaleOf( obj ) != member.LodScale ) return MemberCheck.Expel;
			(member.EntryVersion, member.Moved, member.MovedFrame) = (entryVersions[index], movedStamps[index], transforms.Generation);
			check = MemberCheck.Moved;
		}

		if ( obj.Mesh.HasDrawTints ) return check | MemberCheck.Slot;
		slot = transforms.CurrentKeptSlot( index, obj, matrices[index], entryVersions[index], out var wrote );
		if ( slot == TransformBuffer.NoKeptSlot ) return check | MemberCheck.Slot;
		return wrote ? check | MemberCheck.Wrote : check;
	}

	/// <summary>
	/// By world index: whether a live member is restless (<see cref="restless"/>), so a refresh needn't look it up for each that
	/// moves. Made again from <see cref="restless"/> when the world's structure changes.
	/// </summary>
	bool[] restlessAt = [];
	int restlessAtStructure = -1;
	RenderWorld restlessAtWorld;

	Span<bool> RestlessAt( RenderWorld world )
	{
		var count = world.Objects.Length;
		if ( restlessAt.Length < count || !ReferenceEquals( restlessAtWorld, world ) || restlessAtStructure != world.Structure )
		{
			if ( restlessAt.Length < count ) restlessAt = new bool[Math.Max( count, restlessAt.Length * 2 )];
			Array.Clear( restlessAt );
			foreach ( var (mesh, entry) in restless )
			{
				if ( entry.Member && mesh.IndexIn( world ) is var index && index >= 0 ) restlessAt[index] = true;
			}

			(restlessAtWorld, restlessAtStructure) = (world, world.Structure);
		}

		return restlessAt.AsSpan( 0, count );
	}

	/// <summary>Number of in-place updates to instanced groups.</summary>
	internal int InstancedPatches { get; private set; }

	/// <summary>A patched list's version: below zero, so it's never a version <see cref="ResidentListFor"/> gives a list.</summary>
	int patchedVersion;

	/// <summary>
	/// Rebuild the instanced suffix of each list and retain unchanged owners. A new list version invalidates device
	/// plans and view membership marks.
	/// </summary>
	void PatchInstanced()
	{
		foreach ( var ((casters, mask), list) in residentLists )
		{
			lock ( list )
			{
				for ( int m = 0; m < instancedMemberCount; m++ ) list.Holds[instancedMembers[m].Index] = false;
				list.MeshGroups.RemoveRange( list.InstancedGroupsFrom, list.MeshGroups.Count - list.InstancedGroupsFrom );
				list.DeviceCount = list.InstancedDeviceFrom;
				list.Triangles = list.InstancedTrianglesFrom;
				list.Fragments = list.InstancedFragmentsFrom;
				AddInstancedGroups( list, casters, mask, casters != ResidentCasters.Main );
				list.Version = --patchedVersion;
				Array.Clear( list.DeviceInstanced );
			}

			InstancedPatches++;
		}
	}

	/// <summary>
	/// Before the shadow views' culls start: each view's resident list, and for a view that has one, the members it leaves out of
	/// its culling (<see cref="ViewPass.ResidentMembers"/>): those its own list holds, and no others (a settled list leaves out
	/// casters that moved lately, and a list leaves out the tag classes its view doesn't show). Not for what's drawn over the far
	/// cascade's cache, which counts the casters it takes. Off for the tests' comparisons.
	/// </summary>
	internal void LeaveResidentOut( RenderWorld world, ReadOnlySpan<ViewPass> passes, TransformBuffer transforms )
	{
		if ( !ShadowsLeaveResidentOut ) return;
		foreach ( var pass in passes )
		{
			PrepareResident( world, pass, transforms );
			if ( pass.State<Batches>( this ).Resident is not { } list ) continue;
			var held = HeldBytes( list );
			pass.ResidentMembers = held;

			// The query skips resident members, so conservatively count a nonempty resident list as visible.
			pass.ResidentInView = list.DeviceCount > 0;
			if ( pass.StaticFilter == StaticFilter.Unsettled ) CountNewlySettled( world, pass, list );
			var tree = pass.StaticFilter is StaticFilter.NoStatic or StaticFilter.SettledNoStatic or StaticFilter.Unsettled ? world.DynamicTree : world.Tree;
			pass.TreeKept = TreeKept( tree, held, list, list.Version );
		}
	}

	/// <summary>
	/// A view over a cache counts the casters it drew that have settled since (<see cref="ViewPass.NewlySettled"/>), for the
	/// cache to be drawn again with them: its list's meshes, which the CPU no longer culls, are counted here, any one
	/// enough. A member that moved lately can't have settled, so only those that have kept still are looked at.
	/// </summary>
	void CountNewlySettled( RenderWorld world, ViewPass pass, ResidentList list )
	{
		if ( pass.NewlySettled is not { Value: 0 } count || !ReferenceEquals( world, residentWorld ) ) return;
		var stamps = world.MovedStamps;
		var holds = list.Holds;
		var moving = RestlessAt( world );
		for ( int m = 0; m < meshMemberCount; m++ )
		{
			var index = meshMembers[m].Index;
			if ( !holds[index] || moving[index] || meshMembers[m].Mesh.IsStatic ) continue;
			var moved = stamps[index];
			if ( !Shadows.SettledCasters.SettledBy( moved, pass.SettledStamp, pass.RestlessStamp ) && Shadows.SettledCasters.Settled( moved ) )
			{
				count.Value++;
				return;
			}
		}
	}

	/// <summary>A list's <see cref="ResidentList.Holds"/> as bytes, copied again only when the list's version moves.</summary>
	static byte[] HeldBytes( ResidentList list )
	{
		if ( list.HeldBytes is { } held && list.HeldVersion == list.Version && held.Length == list.Holds.Length ) return held;
		held = list.HeldBytes is { } old && old.Length == list.Holds.Length ? old : new byte[list.Holds.Length];
		MemoryMarshal.Cast<bool, byte>( list.Holds.AsSpan() ).CopyTo( held );
		(list.HeldBytes, list.HeldVersion) = (held, list.Version);
		return held;
	}

	internal static bool ShadowsLeaveResidentOut { get; set; } = true;

	/// <summary>
	/// For the main view's collect, after <see cref="CollectHolds"/>: the world tree's node marks leaving out what its resident
	/// list holds, or null when its marks are not ready.
	/// </summary>
	internal bool[] CollectTreeKept( RenderWorld world, ViewPass pass )
	{
		if ( pass.State<Batches>( this ).Resident is not { HoldsAny: true } list ) return null;
		return TreeKept( world.Tree, MemoryMarshal.Cast<bool, byte>( list.Holds.AsSpan() ), list, list.Version );
	}

	/// <summary>A tree and source version seen together, with node marks once that pair spans two frames.</summary>
	sealed class TreeMarks
	{
		public Culling.SpatialTree Tree;
		public int TreeVersion;
		public object Source;
		public int SourceVersion;
		public int SeenAt;
		public bool Ready;
		public bool[] Kept = [];
	}

	readonly TreeMarks[] treeMarks = [new(), new(), new(), new()];
	int nextMarks;

	/// <summary>
	/// Build node marks once the same tree and membership survive two frames. The first frame uses per-object culling.
	/// </summary>
	bool[] TreeKept( Culling.SpatialTree tree, ReadOnlySpan<byte> leftOut, object source, int sourceVersion )
	{
		foreach ( var marks in treeMarks )
		{
			if ( !ReferenceEquals( marks.Tree, tree ) || marks.TreeVersion != tree.Version || !ReferenceEquals( marks.Source, source ) || marks.SourceVersion != sourceVersion )
				continue;

			if ( !marks.Ready )
			{
				if ( marks.SeenAt == argGeneration ) return null;
				tree.Mark( leftOut, ref marks.Kept );
				marks.Ready = true;
			}

			return marks.Kept;
		}

		var made = treeMarks[nextMarks++ % treeMarks.Length];
		made.Tree = tree;
		made.TreeVersion = tree.Version;
		made.Source = source;
		made.SourceVersion = sourceVersion;
		made.SeenAt = argGeneration;
		made.Ready = false;
		return null;
	}

	/// <summary>
	/// Reuse the resident prefix on consecutive frames when all members retain their slots and none have changed.
	/// </summary>
	internal static bool QuietRefresh { get; set; } = true;

	/// <summary>Frames between keeping each member's kept slots used while quiet, well inside <see cref="TransformBuffer.SlotLifetime"/>.</summary>
	const int QuietTouchFrames = 16;

	/// <summary><see cref="RenderWorld.Changes"/> at the look the quiet frames take, or -1 while there's none.</summary>
	long quietChanges = -1;
	TransformBuffer quietTransforms;

	/// <summary>The transforms' frame the last refresh ran in: a frame without one (resident off, or the system not drawn) looks again.</summary>
	int quietFrame = -1;

	/// <summary>Start and contents of the instance-ID prefix replayed on quiet frames.</summary>
	int quietFirstInstance;
	uint[] quietIds = [];
	int quietIdCount;

	/// <summary>The members' world indices, aggregates then meshes, and the next member a quiet frame keeps used.</summary>
	int[] quietIndices = [];
	int quietTouch;

	/// <summary>Number of frames that reused the resident prefix.</summary>
	internal int QuietFrames { get; private set; }

	void KeepQuiet( RenderWorld world, TransformBuffer transforms, int firstInstance )
	{
		// Restless meshes aren't members, and Settle looks at them before a quiet frame can begin: with players and props always
		// moving, the members would otherwise be gone over every frame
		if ( !QuietRefresh || restlessAggregates.Count > 0 ) return;
		quietChanges = world.Changes;
		quietTransforms = transforms;
		quietFrame = transforms.Frame;
		quietFirstInstance = firstInstance;

		var ids = transforms.InstancesFrom( firstInstance );
		if ( quietIds.Length < ids.Length ) quietIds = new uint[ids.Length];
		ids.CopyTo( quietIds );
		quietIdCount = ids.Length;

		var count = memberCount + meshMemberCount + instancedMemberCount;
		if ( quietIndices.Length < count ) quietIndices = new int[count];
		for ( int m = 0; m < memberCount; m++ ) quietIndices[m] = members[m].Index;
		for ( int m = 0; m < meshMemberCount; m++ ) quietIndices[memberCount + m] = meshMembers[m].Index;
		for ( int m = 0; m < instancedMemberCount; m++ ) quietIndices[memberCount + meshMemberCount + m] = instancedMembers[m].Index;
	}

	/// <summary>A member's first kept slot by its place among the aggregates, meshes and instanced objects.</summary>
	int QuietSlot( int m ) => m < memberCount ? members[m].FirstSlot : m - memberCount < meshMemberCount ? meshMembers[m - memberCount].Slot : instancedMembers[m - memberCount - meshMemberCount].Slot;

	/// <summary>
	/// Replay instance IDs at their prior offsets and touch persistent slots in rotation to prevent eviction.
	/// </summary>
	bool Quiet( RenderWorld world, TransformBuffer transforms )
	{
		if ( quietChanges < 0 ) return false;
		if ( !QuietRefresh || !ReferenceEquals( transforms, quietTransforms ) || transforms.Frame != quietFrame + 1 || transforms.InstanceCount != quietFirstInstance
			|| restlessAggregates.Count > 0 )
		{
			quietChanges = -1;
			return false;
		}

		var count = memberCount + meshMemberCount + instancedMemberCount;
		if ( world.Changes != quietChanges )
		{
			var changedAt = world.ChangedAt;
			foreach ( var index in quietIndices.AsSpan( 0, count ) )
			{
				if ( changedAt[index] > quietChanges )
				{
					quietChanges = -1;
					return false;
				}
			}

			// Only objects the lists don't hold changed
			quietChanges = world.Changes;
		}

		// Replay the resident prefix and register its runs for any pass that draws them the CPU-driven way this frame.
		transforms.AddInstances( quietIds.AsSpan( 0, quietIdCount ) );
		for ( int m = 0; m < memberCount; m++ )
		{
			ref readonly var member = ref members[m];
			if ( member.FirstSlot < 0 ) continue;
			transforms.SetAggregateFirstInstance( member.Index, member.FirstInstance );
		}

		quietFrame = transforms.Frame;

		var touches = (count + QuietTouchFrames - 1) / QuietTouchFrames;
		for ( int i = 0; i < touches; i++ )
		{
			if ( quietTouch >= count ) quietTouch = 0;
			var m = quietTouch++;
			transforms.KeepUsed( QuietSlot( m ) );
		}

		QuietFrames++;
		return true;
	}

	/// <summary>
	/// Remove aggregates that settled or left the world. Return true when settled-caster lists need rebuilding.
	/// </summary>
	bool SettleAggregates( int frame )
	{
		if ( restlessAggregates.Count == 0 ) return false;

		List<RenderObject> done = null;
		var settled = false;
		foreach ( var (aggregate, moved) in restlessAggregates )
		{
			var gone = aggregate.IndexIn( residentWorld ) < 0;
			if ( !gone && frame - moved < SettleFrames ) continue;
			(done ??= new()).Add( aggregate );
			settled |= !gone;
		}

		if ( done is not null )
		{
			foreach ( var aggregate in done ) restlessAggregates.Remove( aggregate );
		}

		return settled;
	}

	readonly List<(ResidentCasters, uint)> staleListKeys = new();

	/// <summary>
	/// Invalidate the lists that hold when their casters moved (<see cref="ByMoves"/>). Unused group owners are released on
	/// the next full invalidation.
	/// </summary>
	void DropSettledLists()
	{
		staleListKeys.Clear();
		foreach ( var key in residentLists.Keys )
		{
			if ( ByMoves( key.Casters ) ) staleListKeys.Add( key );
		}

		foreach ( var key in staleListKeys )
		{
			ReleaseList( residentLists[key] );
			residentLists.Remove( key );
		}
	}

	/// <summary>
	/// A resident mesh with draw tints: its kept run of an entry per draw of every LOD, each its tint times the draw's (as
	/// <see cref="TransformBuffer.TintedSlotsFor"/> writes them as frame entries), or -1 the frame before it's made.
	/// </summary>
	static int TintedRun( MeshObject obj, int index, in Matrix matrix, int version, TransformBuffer transforms )
	{
		var mesh = obj.Mesh;
		var count = 0;
		for ( int lod = 0; lod < mesh.LodCount; lod++ ) count += mesh.DrawsForLod( lod ).Length;
		var first = transforms.KeptRunFor( index, obj, count, version, out var write );
		if ( first < 0 || !write ) return first;

		var tint = obj.Tint;
		var slot = first;
		for ( int lod = 0; lod < mesh.LodCount; lod++ )
		{
			foreach ( ref readonly var draw in mesh.DrawsForLod( lod ) )
			{
				var drawTint = draw.Tint ?? Vector3.One;
				transforms.WriteKept( slot++, matrix, new Color( tint.r * drawTint.x, tint.g * drawTint.y, tint.b * drawTint.z, tint.a ) );
			}
		}

		return first;
	}

	/// <summary>
	/// Restart the settling delay for changed meshes and forget removed meshes. Return true when a mesh becomes
	/// eligible again (a live member the refresh settles, <see cref="MeshMember.MovedFrame"/>; here it's only forgotten when gone,
	/// or waits as any other when it no longer lives). Every moving prop and player is restless, so only the meshes whose delay could have run out are
	/// looked at: when one changed since, the world's change counts (<see cref="RenderWorld.ChangedAt"/>, noted here each
	/// frame) say on which frame this would have seen it last, and its delay runs from there.
	/// </summary>
	bool Settle( RenderWorld world, int frame )
	{
		if ( restless.Count == 0 )
		{
			settleQueue.Clear();
			return false;
		}

		NoteChanges( world, frame );
		var entryVersions = world.EntryVersions;
		var drawVersions = world.DrawVersions;
		var changedAt = world.ChangedAt;
		var settled = false;
		while ( settleQueue.TryPeek( out var mesh, out var due ) && due <= frame )
		{
			settleQueue.Dequeue();
			ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef( restless, mesh );

			// Settled already, or looked at again since this was queued
			if ( Unsafe.IsNullRef( ref entry ) || entry.Due != due ) continue;

			var index = mesh.IndexIn( world );
			var known = ReferenceEquals( restlessAtWorld, world ) && index >= 0 && index < restlessAt.Length;
			if ( index < 0 )
			{
				restless.Remove( mesh );
				continue;
			}

			// A live member: the refresh settles it. One that no longer lives (made static, say) waits as any other
			if ( entry.Member )
			{
				if ( Lives( mesh ) ) entry = entry with { Due = frame + MemberLookFrames };
				else
				{
					entry = new RestlessMesh( frame, entryVersions[index], drawVersions[index], frame + SettleFrames, false, frame );
					if ( known ) restlessAt[index] = false;
				}

				settleQueue.Enqueue( mesh, entry.Due );
				continue;
			}

			// The frame it was last seen to change: its own unless it changed since. A version change the counts can't place (they
			// aren't kept that far back, or it came with no count) is taken as seen now
			var versions = entryVersions[index] != entry.Version || drawVersions[index] != entry.Draw;
			var seen = ChangesSeen( entry.Frame );
			int last;
			if ( seen >= 0 && changedAt[index] <= seen ) last = versions ? frame : entry.Frame;
			else if ( seen < 0 && versions ) last = frame;
			else last = FrameSeeing( changedAt[index], frame );
			if ( frame - last >= SettleFrames )
			{
				settled = true;
				if ( known ) restlessAt[index] = false;
				restless.Remove( mesh );
				continue;
			}

			// One that lives and only moves since its draw last changed (spawned moving, say) joins the lists as a restless member
			var drawFrame = drawVersions[index] != entry.Draw ? frame : entry.DrawFrame;
			var member = frame - drawFrame >= SettleFrames && Lives( mesh );
			if ( member )
			{
				settled = true;
				if ( known ) restlessAt[index] = true;
			}

			entry = new RestlessMesh( last, entryVersions[index], drawVersions[index], member ? frame + MemberLookFrames : last + SettleFrames, member, drawFrame );
			settleQueue.Enqueue( mesh, entry.Due );
		}

		return settled;
	}

	// RenderWorld.Changes as Settle found it on each of the last frames, oldest first in the ring from changesStart
	int[] changeFrames = [];
	long[] changeCounts = [];
	int changesStart, changesCount;
	RenderWorld changesWorld;

	void NoteChanges( RenderWorld world, int frame )
	{
		var capacity = SettleFrames + 2;
		if ( !ReferenceEquals( world, changesWorld ) || changeFrames.Length != capacity )
		{
			changeFrames = new int[capacity];
			changeCounts = new long[capacity];
			(changesStart, changesCount, changesWorld) = (0, 0, world);
		}

		// Looked again in the same frame (after a rescan): what it saw then counts as seen this frame
		if ( changesCount > 0 && changeFrames[(changesStart + changesCount - 1) % capacity] == frame )
		{
			changeCounts[(changesStart + changesCount - 1) % capacity] = world.Changes;
			return;
		}

		if ( changesCount == capacity )
		{
			changesStart = (changesStart + 1) % capacity;
			changesCount--;
		}

		changeFrames[(changesStart + changesCount) % capacity] = frame;
		changeCounts[(changesStart + changesCount) % capacity] = world.Changes;
		changesCount++;
	}

	/// <summary>The world's change count Settle saw on <paramref name="frame"/>, or -1 if it didn't look then or no longer knows.</summary>
	long ChangesSeen( int frame )
	{
		for ( int i = changesCount - 1; i >= 0; i-- )
		{
			var at = (changesStart + i) % changeFrames.Length;
			if ( changeFrames[at] == frame ) return changeCounts[at];
			if ( changeFrames[at] < frame ) break;
		}

		return -1;
	}

	/// <summary>
	/// The first frame Settle would have seen a change counted <paramref name="change"/>: the first it looked whose count had
	/// reached it. The oldest it knows when it reached it before that (an upper bound), and <paramref name="frame"/> if none did.
	/// </summary>
	int FrameSeeing( long change, int frame )
	{
		int low = 0, high = changesCount;
		while ( low < high )
		{
			var middle = (low + high) >> 1;
			if ( changeCounts[(changesStart + middle) % changeFrames.Length] >= change ) high = middle;
			else low = middle + 1;
		}

		return low < changesCount ? changeFrames[(changesStart + low) % changeFrames.Length] : frame;
	}

	/// <summary>Debug tinting requires view-local draws.</summary>
	bool MeshesResident() => Meshes is { DebugViews: DebugViews.None, UseMeshMaterials: true } && RenderHost.Current?.Device is { DrawsMeshesResident: true };

	static bool OverlaysResident() => RenderHost.Current?.Device is { DrawsOverlaysResident: true };

	/// <summary>Whether <see cref="Rescan"/> made static overlays resident.</summary>
	bool residentOverlays;

	/// <summary>
	/// Nonresident overlays can block their render order. Blockers with tag class -1 bypass the view mask.
	/// </summary>
	readonly List<(int Index, int Class, bool After)> overlayBlockers = new();

	/// <summary>
	/// Rebuild membership, tag classes and argument offsets. A structure-only rescan preserves unchanged lists and
	/// gives new nonstatic meshes time to settle.
	/// </summary>
	void Rescan( RenderWorld world, int structureFrame = -1 )
	{
		using var zone = Zones.ResidentRescan.Start();
		var keeps = structureFrame >= 0 && KeepMembers();
		residentWorld = world;
		residentStructure = world.MeshStructure;
		quietChanges = -1;
		memberCount = 0;
		meshMemberCount = 0;
		instancedMemberCount = 0;
		residentArgCount = 0;
		residentArgsVersion++;
		residentClasses.Clear();
		residentMeshes = MeshesResident();
		residentOverlays = residentMeshes && OverlaysResident();
		overlayBlockers.Clear();
		meshesLeftChanged = false;
		overlaysStale = false;
		var volumes = world.DrawnLightProbeVolumes;
		residentVolumesKey = residentMeshes && volumes.Count > 0 ? LightProbeVolume.Key( volumes, 0 ) : 0;

		var objects = world.Objects;
		var drawVersions = world.DrawVersions;
		var subWorlds = world.SubWorlds;
		for ( int i = 0; i < objects.Length; i++ )
		{
			if ( objects[i] is not AggregateObject aggregate ) continue;

			var key = new ClassKey( aggregate.Tags, aggregate.IsWorld, subWorlds[i], aggregate.HiddenInCaptures, aggregate.Overlay );
			var cls = ClassOf( key );
			if ( cls < 0 )
			{
				// Too many tag classes: none resident, every view prepares its own
				memberCount = 0;
				residentArgCount = 0;
				break;
			}

			if ( memberCount == members.Length ) Array.Resize( ref members, Math.Max( 16, members.Length * 2 ) );
			var fragments = aggregate.Fragments;
			if ( residentArgs.Length < residentArgCount + fragments.Length ) Array.Resize( ref residentArgs, Math.Max( residentArgCount + fragments.Length, residentArgs.Length * 2 ) );
			for ( int f = 0; f < fragments.Length; f++ ) residentArgs[residentArgCount + f] = fragments[f].Args;

			members[memberCount++] = new Member
			{
				Aggregate = aggregate,
				Index = i,
				DrawVersion = drawVersions[i],
				Visible = aggregate.Visible,
				GameLayers = aggregate.GameLayers,
				CastShadows = aggregate.CastShadows,
				IsStatic = aggregate.IsStatic,
				IsWorld = aggregate.IsWorld,
				HiddenInCaptures = aggregate.HiddenInCaptures,
				Overlay = aggregate.Overlay,
				LayerMatch = aggregate.LayerMatch,
				Tags = aggregate.Tags,
				SubWorld = subWorlds[i],
				Lightmapped = aggregate.Lightmapped,
				BakedLighting = aggregate.BakedLighting,
				Class = cls,
				Moved = world.MovedStamps[i],
				FirstSlot = -1,
				FirstArg = residentArgCount,
			};

			residentArgCount += fragments.Length;
		}

		// Reuse a candidate and its probe while its object and versions match.
		var device = RenderHost.Current?.Device;
		if ( residentMeshes && device is not null )
		{
			var entryVersions = world.EntryVersions;
			var centers = world.BoundsCenter;
			var extents = world.BoundsExtents;
			if ( candidates.Length < objects.Length ) Array.Resize( ref candidates, Math.Max( objects.Length, candidates.Length * 2 ) );
			for ( int i = 0; i < objects.Length; i++ )
			{
				if ( objects[i] is InstancedMeshObject instanced )
				{
					ScanInstanced( world, i, instanced, device );
					continue;
				}

				if ( objects[i] is not MeshObject mesh ) continue;

				// A static overlay that isn't resident keeps its render order out of the lists
				var overlay = mesh.LayerMatch == LayerMatch.StaticOverlay;
				if ( overlay && !residentOverlays ) continue;
				if ( overlay ) mesh.MayBeResident = true;
				if ( restless.TryGetValue( mesh, out var restlessMesh ) && !(restlessMesh.Member && Lives( mesh )) )
				{
					// A member's that no longer lives waits as any other, from now
					if ( restlessMesh.Member )
					{
						Restless( mesh, refreshFrame, entryVersions[i], drawVersions[i] );
						if ( ReferenceEquals( restlessAtWorld, world ) && i < restlessAt.Length ) restlessAt[i] = false;
					}

					if ( overlay ) BlockOverlay( mesh, i );
					continue;
				}

				ref var known = ref candidates[i];
				var unseen = !ReferenceEquals( known.Mesh, mesh );
				if ( unseen || known.DrawVersion != drawVersions[i] || known.EntryVersion != entryVersions[i] || known.Volumes != residentVolumesKey )
				{
					known = default;
					ResidentCandidatesChecked++;
					if ( !(overlay ? Meshes.ResidentOverlayCandidate( mesh, device ) : Meshes.ResidentCandidate( mesh, device )) )
					{
						if ( overlay ) BlockOverlay( mesh, i, Meshes.OverlayDrawnAfter( mesh, device ) );
						continue;
					}

					known = (mesh, drawVersions[i], entryVersions[i], residentVolumesKey, MeshRenderFeature.ResidentProbe( mesh, volumes, residentVolumesKey, centers[i], extents[i] ));
				}

				if ( unseen && structureFrame >= 0 && !mesh.IsStatic )
				{
					Restless( mesh, structureFrame, entryVersions[i], drawVersions[i] );
					if ( overlay ) BlockOverlay( mesh, i );
					continue;
				}

				lock ( meshesLeft )
				{
					if ( meshesLeft.Count > 0 && meshesLeft.Contains( mesh ) )
					{
						if ( overlay ) BlockOverlay( mesh, i );
						continue;
					}
				}

				var cls = ClassOf( new ClassKey( mesh.Tags, mesh.IsWorld, subWorlds[i], mesh.HiddenInCaptures, false ) );
				if ( cls < 0 )
				{
					if ( overlay ) overlayBlockers.Add( (i, -1, false) );
					continue;
				}

				if ( meshMemberCount == meshMembers.Length ) Array.Resize( ref meshMembers, Math.Max( 64, meshMembers.Length * 2 ) );
				mesh.MayBeResident = true;
				var live = !overlay && Lives( mesh );
				meshMembers[meshMemberCount++] = new MeshMember
				{
					Mesh = mesh,
					Index = i,
					DrawVersion = drawVersions[i],
					EntryVersion = entryVersions[i],
					Class = cls,
					Moved = world.MovedStamps[i],
					Probe = known.Probe,
					Overlay = overlay,
					Slot = -1,
					Live = live,
					Local = live ? mesh.LocalBounds : default,
					LodScale = live ? LodScaleOf( mesh ) : 0,
					MovedFrame = refreshFrame,
				};
			}
		}

		if ( keeps && SameMembers() )
		{
			RestoreMembers();
			return;
		}

		DropResidentLists();
	}

	// The members before a rescan that may keep the lists (Rescan's structureFrame), kept between rescans
	Member[] keptMembers = [];
	MeshMember[] keptMeshMembers = [];
	InstancedMember[] keptInstancedMembers = [];
	readonly List<ClassKey> keptClasses = new();
	readonly List<(int Index, int Class, bool After)> keptBlockers = new();
	int keptMemberCount, keptMeshMemberCount, keptInstancedMemberCount, keptArgCount, keptArgsVersion;

	/// <summary>Hold the members as they are before a rescan, to compare with what it finds; false while there are no lists to keep.</summary>
	bool KeepMembers()
	{
		if ( residentLists.Count == 0 ) return false;
		if ( keptMembers.Length < memberCount ) keptMembers = new Member[Math.Max( memberCount, keptMembers.Length * 2 )];
		if ( keptMeshMembers.Length < meshMemberCount ) keptMeshMembers = new MeshMember[Math.Max( meshMemberCount, keptMeshMembers.Length * 2 )];
		if ( keptInstancedMembers.Length < instancedMemberCount ) keptInstancedMembers = new InstancedMember[Math.Max( instancedMemberCount, keptInstancedMembers.Length * 2 )];
		members.AsSpan( 0, memberCount ).CopyTo( keptMembers );
		meshMembers.AsSpan( 0, meshMemberCount ).CopyTo( keptMeshMembers );
		instancedMembers.AsSpan( 0, instancedMemberCount ).CopyTo( keptInstancedMembers );
		(keptMemberCount, keptMeshMemberCount, keptInstancedMemberCount) = (memberCount, meshMemberCount, instancedMemberCount);
		(keptArgCount, keptArgsVersion) = (residentArgCount, residentArgsVersion);
		keptClasses.Clear();
		foreach ( var key in residentClasses ) keptClasses.Add( key );
		keptBlockers.Clear();
		foreach ( var blocker in overlayBlockers ) keptBlockers.Add( blocker );
		return true;
	}

	/// <summary>Whether a rescan found what <see cref="KeepMembers"/> held: the same objects at the same places, drawn alike.</summary>
	bool SameMembers()
	{
		if ( memberCount != keptMemberCount || meshMemberCount != keptMeshMemberCount || instancedMemberCount != keptInstancedMemberCount || residentArgCount != keptArgCount ) return false;
		if ( residentClasses.Count != keptClasses.Count || overlayBlockers.Count != keptBlockers.Count ) return false;
		for ( int c = 0; c < residentClasses.Count; c++ )
		{
			if ( residentClasses[c] != keptClasses[c] ) return false;
		}

		for ( int b = 0; b < overlayBlockers.Count; b++ )
		{
			if ( overlayBlockers[b] != keptBlockers[b] ) return false;
		}

		for ( int m = 0; m < memberCount; m++ )
		{
			ref readonly var a = ref members[m];
			ref readonly var b = ref keptMembers[m];
			if ( !ReferenceEquals( a.Aggregate, b.Aggregate ) || a.Index != b.Index || a.DrawVersion != b.DrawVersion || a.Visible != b.Visible || a.GameLayers != b.GameLayers
				|| a.CastShadows != b.CastShadows || a.IsStatic != b.IsStatic || a.IsWorld != b.IsWorld || a.HiddenInCaptures != b.HiddenInCaptures || a.Overlay != b.Overlay
				|| a.Lightmapped != b.Lightmapped || a.LayerMatch != b.LayerMatch || !ReferenceEquals( a.Tags, b.Tags ) || a.SubWorld != b.SubWorld
				|| !ReferenceEquals( a.BakedLighting, b.BakedLighting ) || a.Class != b.Class || a.FirstArg != b.FirstArg ) return false;
		}

		for ( int m = 0; m < meshMemberCount; m++ )
		{
			ref readonly var a = ref meshMembers[m];
			ref readonly var b = ref keptMeshMembers[m];
			// A live member that moved has the same records: its bounds are in model space
			if ( !ReferenceEquals( a.Mesh, b.Mesh ) || a.Index != b.Index || a.DrawVersion != b.DrawVersion || (a.EntryVersion != b.EntryVersion && !(a.Live && b.Live)) || a.Class != b.Class
				|| !ReferenceEquals( a.Probe, b.Probe ) || a.Overlay != b.Overlay || a.Live != b.Live || a.Local != b.Local || a.LodScale != b.LodScale ) return false;
		}

		for ( int m = 0; m < instancedMemberCount; m++ )
		{
			ref readonly var a = ref instancedMembers[m];
			ref readonly var b = ref keptInstancedMembers[m];
			if ( !ReferenceEquals( a.Object, b.Object ) || a.Index != b.Index || a.DrawVersion != b.DrawVersion || a.EntryVersion != b.EntryVersion || a.Class != b.Class
				|| a.CastShadows != b.CastShadows || a.GameLayers != b.GameLayers || a.IsStatic != b.IsStatic ) return false;
		}

		return true;
	}

	/// <summary>Put back the members <see cref="KeepMembers"/> held, with what they kept between frames (slots, instances, moved stamps).</summary>
	void RestoreMembers()
	{
		keptMembers.AsSpan( 0, memberCount ).CopyTo( members );
		keptMeshMembers.AsSpan( 0, meshMemberCount ).CopyTo( meshMembers );
		keptInstancedMembers.AsSpan( 0, instancedMemberCount ).CopyTo( instancedMembers );
		residentArgsVersion = keptArgsVersion;
		ResidentListsKept++;
	}

	/// <summary>Number of membership rescans that retained the resident lists.</summary>
	internal int ResidentListsKept { get; private set; }

	void BlockOverlay( MeshObject mesh, int index, bool after = false ) => overlayBlockers.Add( (index, ClassOf( new ClassKey( mesh.Tags, mesh.IsWorld, residentWorld.SubWorlds[index], mesh.HiddenInCaptures, false ) ), after) );

	int ClassOf( in ClassKey key )
	{
		for ( int c = 0; c < residentClasses.Count; c++ )
		{
			var known = residentClasses[c];
			if ( known.IsWorld == key.IsWorld && known.SubWorld == key.SubWorld && known.HiddenInCaptures == key.HiddenInCaptures && known.Overlay == key.Overlay
				&& known.Tags.AsSpan().SequenceEqual( key.Tags ) ) return c;
		}

		if ( residentClasses.Count == MaxResidentClasses ) return -1;
		residentClasses.Add( key );
		return residentClasses.Count - 1;
	}

	readonly List<MeshGroupKey> staleOwnerKeys = new();
	readonly List<InstancedKey> staleInstancedKeys = new();

	/// <summary>
	/// Release owners unused by the last version that built lists. An intermediate version with no lists cannot
	/// establish which owners are unused.
	/// </summary>
	void DropResidentLists()
	{
		foreach ( var list in residentLists.Values ) ReleaseList( list );
		residentLists.Clear();
		staleOwnerKeys.Clear();
		var before = meshMemberCount + instancedMemberCount == 0 ? int.MaxValue : listedVersion;
		foreach ( var (key, owner) in meshOwners )
		{
			if ( owner.Version < before ) staleOwnerKeys.Add( key );
		}

		foreach ( var key in staleOwnerKeys )
		{
			ReleaseOwner( meshOwners[key].Owner );
			meshOwners.Remove( key );
		}

		staleInstancedKeys.Clear();
		foreach ( var (key, owner) in instancedOwners )
		{
			if ( owner.Version < before ) staleInstancedKeys.Add( key );
		}

		foreach ( var key in staleInstancedKeys )
		{
			ReleaseOwner( instancedOwners[key].Owner );
			instancedOwners.Remove( key );
		}

		residentVersion++;
	}

	void ReleaseOwner( GpuContext.ResidentMeshes owner )
	{
		ResidentOwnersReleased++;
		RenderHost.Current?.Device?.ReleaseResident( owner );
	}

	/// <summary>
	/// Select the resident list by shadow caster filter and visible tag classes.
	/// </summary>
	ResidentList ResidentListFor( ViewPass pass, int textureSize )
	{
		if ( memberCount == 0 && meshMemberCount == 0 && instancedMemberCount == 0 ) return null;

		var shadow = pass.IsShadow;
		var settled = RenderHost.Current?.Device is { DrawsSettledResident: true };
		var casters = !shadow ? ResidentCasters.Main : pass.StaticFilter switch
		{
			StaticFilter.Any => ResidentCasters.All,
			StaticFilter.NoStatic => ResidentCasters.NotStatic,
			// GPU settling filters by movement stamp. Without it, only static casters come from the list.
			StaticFilter.Settled when pass.SplitsLods => settled ? ResidentCasters.SettledLods : ResidentCasters.StaticLods,
			StaticFilter.Settled => settled ? ResidentCasters.Settled : ResidentCasters.Static,
			StaticFilter.SettledNoStatic when settled => ResidentCasters.SettledNotStatic,
			StaticFilter.Unsettled when settled && UnsettledLists => ResidentCasters.Unsettled,
			_ => (ResidentCasters)(-1),
		};
		if ( casters < 0 ) return null;

		// The classes the root shows, as the collect's tag test would have it for any aggregate of each
		var mask = 0u;
		for ( int c = 0; c < residentClasses.Count; c++ )
		{
			var key = residentClasses[c];
			if ( RootShows( pass.Root, key ) ) mask |= 1u << c;
		}

		if ( residentLists.TryGetValue( (casters, mask), out var list ) ) return list;

		using var zone = Zones.ResidentLists.Start();
		list = new ResidentList { Version = residentVersion };
		listedVersion = residentVersion;
		if ( list.Holds.Length < residentWorld.Count ) list.Holds = new bool[residentWorld.Count];
		var settles = Settles( casters );
		for ( int m = 0; m < (casters == ResidentCasters.Unsettled ? 0 : memberCount); m++ )
		{
			ref readonly var member = ref members[m];
			var aggregate = member.Aggregate;
			if ( member.FirstSlot < 0 || (mask & 1u << member.Class) == 0 || !member.Visible ) continue;
			if ( shadow ? !(member.CastShadows && member.LayerMatch == LayerMatch.None && TakesCaster( casters, SplitsLods( casters ) ? member.IsStatic : member.IsStatic && !aggregate.AnimatesVertices )) : !member.GameLayers ) continue;
			if ( settles && !member.IsStatic && restlessAggregates.ContainsKey( aggregate ) ) continue;

			// An aggregate animates as a single draw. Swaying casters belong in the pass over the cache.
			if ( shadow && (LeavesOutAnimating( casters, aggregate ) || (aggregate.AnimatesVertices && RenderHost.Current?.Shadows.AnimatedCasters == false)) ) continue;

			var fragments = aggregate.Fragments;
			long indices = 0;
			var count = 0;
			for ( int i = 0; i < fragments.Length; i++ )
			{
				if ( shadow && (fragments[i].Flags & FragmentFlags.DoNotCastShadows) != 0 ) continue;
				indices += fragments[i].Args.IndexCount;
				count++;
			}

			if ( count == 0 ) continue;

			// Fragments that cast no shadow are culled on the GPU; the batch keeps every argument for the CPU-driven way
			list.Batches.Add( new Batch( aggregate, member.Index, member.FirstArg, fragments.Length, -1, indices / 3, SortKey( aggregate ), textureSize ) );
			list.Holds[member.Index] = true;
			list.Triangles += indices / 3;
			list.Fragments += count;
		}

		list.Batches.Sort( ByKey );
		list.DeviceCount = list.Batches.Count;
		if ( settles )
		{
			// Settled-caster lists store the movement stamp for each aggregate.
			var stamps = residentWorld.MovedStamps;
			list.Moved = new uint[list.Batches.Count];
			for ( int i = 0; i < list.Moved.Length; i++ )
			{
				var aggregate = list.Batches[i].Aggregate;
				list.Moved[i] = GpuContext.MovedWord( stamps[aggregate.IndexIn( residentWorld )], aggregate.IsStatic );
			}

			SettledListsMade++;
		}

		if ( meshMemberCount > 0 ) AddMeshGroups( list, casters, mask, shadow );
		(list.InstancedGroupsFrom, list.InstancedDeviceFrom, list.InstancedTrianglesFrom, list.InstancedFragmentsFrom) = (list.MeshGroups.Count, list.DeviceCount, list.Triangles, list.Fragments);
		if ( instancedMemberCount > 0 && casters != ResidentCasters.Unsettled ) AddInstancedGroups( list, casters, mask, shadow );
		if ( meshMemberCount > 0 && !shadow && residentOverlays ) AddOverlays( list, mask );
		residentLists[(casters, mask)] = list;
		ResidentListsMade++;
		return list;
	}

	/// <summary>
	/// A list's resident meshes, in groups of one model drawn alike: a shadow view's casters by model and override, a main
	/// view's by its lightmap and probe too. A group whose meshes are as they were keeps its owner, so the device keeps its records.
	/// </summary>
	void AddMeshGroups( ResidentList list, ResidentCasters casters, uint mask, bool shadow )
	{
		var device = RenderHost.Current?.Device;
		var animated = RenderHost.Current?.Shadows.AnimatedCasters != false;
		var groups = groupMembers;
		for ( int m = 0; m < meshMemberCount; m++ )
		{
			ref readonly var member = ref meshMembers[m];
			var obj = member.Mesh;
			if ( member.Slot < 0 || member.Overlay || (mask & 1u << member.Class) == 0 ) continue;
			if ( shadow ? !(obj.CastShadows && (animated || !obj.AnimatesVertices) && TakesCaster( casters, SplitsLods( casters ) ? obj.IsStatic : obj.CachesAsStatic )) : !obj.GameLayers ) continue;

			// A live member that moved lately isn't a settled caster: the settled lists take it again once it keeps still
			if ( member.Live && Settles( casters ) && restless.ContainsKey( obj ) ) continue;

			if ( LeavesOutAnimating( casters, obj ) ) continue;
			list.ReadsFrameBuffer |= !shadow && obj.WantsFrameBufferCopy;

			var lightmap = shadow || obj.LightmapAttributes is null ? (long?)null : device?.LightingFreeKey( obj.LightmapAttributes ) ?? 0;
			var probe = shadow || member.Probe is null ? (long?)null : device?.LightingFreeKey( member.Probe ) ?? 0;
			// A main view's meshes that opt out of occlusion culling in groups of their own, which the GPU never Hi-Z tests
			var key = new MeshGroupKey( casters, mask, obj.Mesh, obj.MaterialOverride, lightmap, probe, NoOcclusion: !shadow && !obj.OcclusionCulling );
			if ( !groups.TryGetValue( key, out var members ) ) groups[key] = members = spareGroupMembers.TryPop( out var spare ) ? spare : new List<int>();
			members.Add( m );
		}

		var centers = residentWorld.BoundsCenter;
		var extents = residentWorld.BoundsExtents;
		foreach ( var (key, members) in groups )
		{
			// Worked out in scratch: copied into arrays of their own only for a new owner
			var count = members.Count;
			if ( groupScratch.Slots.Length < count ) groupScratch = new GroupScratch( Math.Max( count, groupScratch.Slots.Length * 2 ) );
			var groupCenters = groupScratch.Centers.AsSpan( 0, count );
			var groupExtents = groupScratch.Extents.AsSpan( 0, count );
			var slots = groupScratch.Slots.AsSpan( 0, count );
			var scales = groupScratch.Scales.AsSpan( 0, count );
			var lightmaps = groupScratch.Lightmaps.AsSpan( 0, count );
			var probes = groupScratch.Probes.AsSpan( 0, count );
			var moved = groupScratch.Moved.AsSpan( 0, count );
			var objects = groupScratch.Objects.AsSpan( 0, count );
			var (hasLightmaps, hasProbes, hasMoved) = (key.Lightmap.HasValue, key.Probe.HasValue, ByMoves( casters ));

			// A group with a live member has its meshes' bounds in model space, placed by their transforms on the GPU
			var local = false;
			for ( int i = 0; i < count && !local; i++ ) local = meshMembers[members[i]].Live;
			for ( int i = 0; i < count; i++ )
			{
				ref readonly var member = ref meshMembers[members[i]];
				var obj = member.Mesh;
				if ( local )
				{
					var bounds = obj.LocalBounds;
					groupCenters[i] = bounds.Center;
					groupExtents[i] = bounds.Size * 0.5f;
				}
				else
				{
					groupCenters[i] = centers[member.Index];
					groupExtents[i] = extents[member.Index];
				}

				slots[i] = member.Slot;
				scales[i] = LodScaleOf( obj );
				lightmaps[i] = hasLightmaps ? obj.LightmapAttributes : null;
				probes[i] = hasProbes ? member.Probe : null;
				moved[i] = !hasMoved ? 0 : casters == ResidentCasters.Unsettled && member.Live && restless.ContainsKey( obj ) ? AlwaysUnsettled : GpuContext.MovedWord( member.Moved, obj.IsStatic );
				objects[i] = obj;
				list.Holds[member.Index] = true;
			}

			// Each mesh's own lighting only where they differ
			hasLightmaps &= !AllSame( lightmaps );
			hasProbes &= !AllSame( probes );
			if ( !hasMoved ) moved = default;

			// Keep the device records when the group membership and per-instance data match.
			var firstMember = meshMembers[members[0]];
			meshOwners.TryGetValue( key, out var kept );
			var owner = kept?.Owner;
			if ( owner is null || owner.LocalBounds != local || !owner.Slots.AsSpan().SequenceEqual( slots ) || !owner.Centers.AsSpan().SequenceEqual( groupCenters )
				|| !owner.Extents.AsSpan().SequenceEqual( groupExtents ) || !owner.LodScales.AsSpan().SequenceEqual( scales )
				|| !SameLighting( owner.Lightmaps, lightmaps, hasLightmaps ) || !SameLighting( owner.Probes, probes, hasProbes ) || !owner.Moved.AsSpan().SequenceEqual( moved ) )
			{
				if ( owner is not null ) ReleaseOwner( owner );
				owner = new GpuContext.ResidentMeshes( key.Mesh, groupCenters.ToArray(), groupExtents.ToArray(), slots.ToArray(), scales.ToArray(), hasLightmaps ? lightmaps.ToArray() : null,
					hasProbes ? probes.ToArray() : null, hasMoved ? moved.ToArray() : null );
				owner.NoOcclusion = key.NoOcclusion;
				owner.LocalBounds = local;
				meshOwners[key] = kept = new MeshOwner { Owner = owner };
			}

			kept.Version = residentVersion;
			if ( kept.Members is null || !SameReferences( kept.Members, objects ) ) kept.Members = objects.ToArray();

			var first = firstMember.Mesh;
			var overrideBlends = key.Override is not null && (first.OverrideTranslucent || first.OverrideAlphaTest);
			var lightmap = key.Lightmap.HasValue ? first.LightmapAttributes : null;
			var probe = key.Probe.HasValue ? firstMember.Probe : null;
			var live = SplitsLods( casters ) ? first.Animation.Animating : 0;
			if ( kept.Group is not { } group || !ReferenceEquals( group.Members, kept.Members ) || group.Mesh != key.Mesh || group.Override != key.Override || group.OverrideBlends != overrideBlends
				|| group.Lightmap != lightmap || group.Probe != probe || group.Owner != owner || group.LiveLods != live )
			{
				kept.Group = group = new MeshGroup
				{
					Members = kept.Members,
					Mesh = key.Mesh,
					Override = key.Override,
					OverrideBlends = overrideBlends,
					Lightmap = lightmap,
					Probe = probe,
					Owner = owner,
					LiveLods = live,
				};
			}

			list.MeshGroups.Add( group );

			for ( int lod = 0; lod < key.Mesh.LodCount; lod++ ) list.DeviceCount += key.Mesh.DrawsForLod( lod ).Length;
			list.Triangles += (long)key.Mesh.TrianglesForLod( 0 ) * count;
			list.Fragments += count;
		}

		foreach ( var (_, members) in groups )
		{
			members.Clear();
			spareGroupMembers.Push( members );
		}

		groups.Clear();
		groupScratch.Lightmaps.AsSpan().Clear();
		groupScratch.Probes.AsSpan().Clear();
		groupScratch.Objects.AsSpan().Clear();
	}

	// AddMeshGroups's scratch (main thread): each group's member indices, lists to hold them, and a group's values
	readonly Dictionary<MeshGroupKey, List<int>> groupMembers = new();
	readonly Stack<List<int>> spareGroupMembers = new();
	GroupScratch groupScratch = new( 64 );

	sealed class GroupScratch( int size )
	{
		public readonly Vector3[] Centers = new Vector3[size], Extents = new Vector3[size];
		public readonly int[] Slots = new int[size];
		public readonly float[] Scales = new float[size];
		public readonly ShaderParameters[] Lightmaps = new ShaderParameters[size], Probes = new ShaderParameters[size];
		public readonly uint[] Moved = new uint[size];
		public readonly MeshObject[] Objects = new MeshObject[size];
	}

	static bool SameReferences<T>( T[] a, ReadOnlySpan<T> b ) where T : class
	{
		if ( a.Length != b.Length ) return false;
		for ( int i = 0; i < a.Length; i++ )
		{
			if ( !ReferenceEquals( a[i], b[i] ) ) return false;
		}

		return true;
	}

	/// <summary>
	/// Register eligible instanced objects by tag class. Cache the device eligibility check by draw version.
	/// </summary>
	void ScanInstanced( RenderWorld world, int i, InstancedMeshObject obj, GpuDevice device )
	{
		if ( obj.Count == 0 || obj.Mesh is null ) return;

		var drawVersions = world.DrawVersions;
		if ( instancedKnown.Length < world.Count ) Array.Resize( ref instancedKnown, Math.Max( world.Count, instancedKnown.Length * 2 ) );
		ref var known = ref instancedKnown[i];
		if ( !ReferenceEquals( known.Object, obj ) || known.DrawVersion != drawVersions[i] )
		{
			known = default;
			ResidentCandidatesChecked++;
			if ( !Meshes.ResidentCandidate( obj, device ) ) return;
			known = (obj, drawVersions[i]);
		}

		lock ( meshesLeft )
		{
			if ( meshesLeft.Count > 0 && meshesLeft.Contains( obj ) ) return;
		}

		var cls = ClassOf( new ClassKey( obj.Tags, obj.IsWorld, world.SubWorlds[i], obj.HiddenInCaptures, false ) );
		if ( cls < 0 ) return;

		if ( instancedMemberCount == instancedMembers.Length ) Array.Resize( ref instancedMembers, Math.Max( 8, instancedMembers.Length * 2 ) );
		instancedMembers[instancedMemberCount++] = new InstancedMember
		{
			Object = obj,
			Index = i,
			DrawVersion = drawVersions[i],
			EntryVersion = world.EntryVersions[i],
			Class = cls,
			Moved = world.MovedStamps[i],
			CastShadows = obj.CastShadows,
			GameLayers = obj.GameLayers,
			IsStatic = obj.IsStatic,
			Slot = -1,
		};
	}

	/// <summary>
	/// Build one group per instanced object. Immutable placement data and slot identity determine whether its device
	/// owner can be reused.
	/// </summary>
	void AddInstancedGroups( ResidentList list, ResidentCasters casters, uint mask, bool shadow )
	{
		var settles = Settles( casters );
		var animated = RenderHost.Current?.Shadows.AnimatedCasters != false;
		for ( int m = 0; m < instancedMemberCount; m++ )
		{
			ref readonly var member = ref instancedMembers[m];
			var obj = member.Object;
			if ( member.Slot < 0 || (mask & 1u << member.Class) == 0 ) continue;
			if ( shadow ? !(obj.CastShadows && (animated || !obj.AnimatesVertices) && TakesCaster( casters, SplitsLods( casters ) ? obj.IsStatic : obj.CachesAsStatic )) : !obj.GameLayers ) continue;

			// As for meshes and aggregates: the far cascade's cache leaves out what animates, and what moved until it keeps still
			if ( LeavesOutAnimating( casters, obj ) || (settles && !obj.IsStatic && restlessAggregates.ContainsKey( obj )) ) continue;

			var model = obj.Mesh;
			var placement = obj.Placed;
			var moved = settles ? GpuContext.MovedWord( member.Moved, obj.IsStatic ) : 0;
			var key = new InstancedKey( obj, casters, mask );
			instancedOwners.TryGetValue( key, out var kept );
			var noOcclusion = !shadow && !obj.OcclusionCulling;
			if ( kept is null || !ReferenceEquals( kept.Placement, placement ) || !ReferenceEquals( kept.Mesh, model ) || kept.Slot != member.Slot || kept.Moved != moved || kept.Owner.NoOcclusion != noOcclusion || kept.Owner.Fade != obj.Fade )
			{
				if ( kept is not null ) ReleaseOwner( kept.Owner );

				// The placements' arrays are never changed once made, so the owner shares them
				var count = placement.Centers.Length;
				var per = obj.EntriesPerInstance;
				var slots = new int[count];
				for ( int i = 0; i < count; i++ ) slots[i] = member.Slot + i * per;
				uint[] movedWords = null;
				if ( settles )
				{
					movedWords = new uint[count];
					Array.Fill( movedWords, moved );
				}

				// Cross-faded LODs in main views, for draws whose material can dither them; shadows switch at once
				var owner = new GpuContext.ResidentMeshes( model, placement.Centers, placement.Extents, slots, placement.Scales, null, null, movedWords ) { FadesLods = !shadow && model.LodCount > 1 && DithersLodFade( model ) };
				owner.NoOcclusion = noOcclusion;
				owner.Fade = obj.Fade;
				instancedOwners[key] = kept = new InstancedOwner { Owner = owner, Placement = placement, Mesh = model, Slot = member.Slot, Moved = moved };
			}

			kept.Version = residentVersion;
			var live = SplitsLods( casters ) ? obj.Animation.Animating : 0;
			if ( kept.Group is null || kept.Group.LiveLods != live ) kept.Group = new MeshGroup { Members = [obj], Mesh = model, Owner = kept.Owner, LiveLods = live };
			list.MeshGroups.Add( kept.Group );
			list.Holds[member.Index] = true;

			for ( int lod = 0; lod < model.LodCount; lod++ ) list.DeviceCount += model.DrawsForLod( lod ).Length;
			list.Triangles += (long)model.TrianglesForLod( 0 ) * placement.Centers.Length;
			list.Fragments += placement.Centers.Length;
		}
	}

	/// <summary>Whether a draw of <paramref name="model"/> has a material that dithers a LOD cross-fade.</summary>
	static bool DithersLodFade( RenderMesh model )
	{
		for ( int lod = 0; lod < model.LodCount; lod++ )
		{
			foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
			{
				if ( draw.Material is { DithersLodFade: true } ) return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Build ordered resident batches for each eligible overlay render order. Blocked orders stay with the view.
	/// </summary>
	void AddOverlays( ResidentList list, uint mask )
	{
		var objects = residentWorld.Objects;
		HashSet<int> blocked = null;
		foreach ( var (index, cls, after) in overlayBlockers )
		{
			if ( index >= objects.Length || objects[index] is not MeshObject { GameLayers: true, LayerMatch: LayerMatch.StaticOverlay } blocker ) continue;
			if ( cls >= 0 && (mask & 1u << cls) == 0 ) continue;

			// One with callbacks records on the main thread: the view draws every overlay itself
			if ( blocker.Callbacks is not null ) return;
			if ( !after ) (blocked ??= new()).Add( blocker.RenderOrder );
		}

		var entries = new List<(ulong Key, int Member)>();
		for ( int m = 0; m < meshMemberCount; m++ )
		{
			ref readonly var member = ref meshMembers[m];
			var obj = member.Mesh;
			if ( !member.Overlay || (mask & 1u << member.Class) == 0 || !obj.GameLayers ) continue;
			if ( member.Slot < 0 )
			{
				(blocked ??= new()).Add( obj.RenderOrder );
				continue;
			}

			entries.Add( (MeshRenderFeature.ResidentOverlayKey( obj, member.Probe, member.Index ), m) );
		}

		entries.Sort( static ( a, b ) => a.Key != b.Key ? a.Key.CompareTo( b.Key ) : a.Member.CompareTo( b.Member ) );
		for ( int i = 0; i < entries.Count; )
		{
			var end = i + 1;
			while ( end < entries.Count && entries[end].Key >> 32 == entries[i].Key >> 32 ) end++;
			var order = (int)(uint)(entries[i].Key >> 32) ^ int.MinValue;
			if ( blocked is null || !blocked.Contains( order ) ) list.Overlays.Add( OverlayOrderOf( list, mask, order, CollectionsMarshal.AsSpan( entries )[i..end] ) );
			i = end;
		}
	}

	/// <summary>
	/// Group adjacent overlays sharing a bin, preserving draw order and reusing owners for unchanged groups.
	/// </summary>
	OverlayOrder OverlayOrderOf( ResidentList list, uint mask, int renderOrder, ReadOnlySpan<(ulong Key, int Member)> entries )
	{
		var device = RenderHost.Current?.Device;
		var centers = residentWorld.BoundsCenter;
		var extents = residentWorld.BoundsExtents;
		var order = new OverlayOrder { RenderOrder = renderOrder, Version = residentVersion };
		var deviceCount = 0;
		for ( int g = 0; g < entries.Length; )
		{
			ref readonly var first = ref meshMembers[entries[g].Member];
			var obj = first.Mesh;
			var end = g + 1;
			while ( end < entries.Length && SameOverlayBin( first, meshMembers[entries[end].Member] ) ) end++;

			var count = end - g;
			var groupCenters = new Vector3[count];
			var groupExtents = new Vector3[count];
			var slots = new int[count];
			var scales = new float[count];
			var objects = new MeshObject[count];
			for ( int i = 0; i < count; i++ )
			{
				ref readonly var member = ref meshMembers[entries[g + i].Member];
				groupCenters[i] = centers[member.Index];
				groupExtents[i] = extents[member.Index];
				slots[i] = member.Slot;
				var scale = member.Mesh.Transform.Scale;
				scales[i] = MathF.Max( MathF.Abs( scale.x ), MathF.Max( MathF.Abs( scale.y ), MathF.Abs( scale.z ) ) );
				objects[i] = member.Mesh;
				list.Holds[member.Index] = true;
			}

			var lightmap = obj.LightmapAttributes is null ? (long?)null : device?.LightingFreeKey( obj.LightmapAttributes ) ?? 0;
			var probe = first.Probe is null ? (long?)null : device?.LightingFreeKey( first.Probe ) ?? 0;
			var key = new MeshGroupKey( ResidentCasters.Main, mask, obj.Mesh, obj.MaterialOverride, lightmap, probe, renderOrder, first.Index );
			meshOwners.TryGetValue( key, out var kept );
			var owner = kept?.Owner;
			if ( owner is null || !owner.Slots.AsSpan().SequenceEqual( slots ) || !owner.Centers.AsSpan().SequenceEqual( groupCenters )
				|| !owner.Extents.AsSpan().SequenceEqual( groupExtents ) || !owner.LodScales.AsSpan().SequenceEqual( scales ) )
			{
				if ( owner is not null ) ReleaseOwner( owner );
				owner = new GpuContext.ResidentMeshes( obj.Mesh, groupCenters, groupExtents, slots, scales );
				meshOwners[key] = kept = new MeshOwner { Owner = owner };
			}

			kept.Version = residentVersion;
			order.Groups.Add( new MeshGroup
			{
				Members = objects,
				Mesh = obj.Mesh,
				Override = obj.MaterialOverride,
				OverrideBlends = obj.MaterialOverride is not null && (obj.OverrideTranslucent || obj.OverrideAlphaTest),
				Lightmap = obj.LightmapAttributes,
				Probe = first.Probe,
				Owner = owner,
			} );

			deviceCount += obj.Mesh.DrawsForLod( 0 ).Length;
			order.Triangles += (long)obj.Mesh.TrianglesForLod( 0 ) * count;
			order.Fragments += count;
			g = end;
		}

		// Made once: they name no frame's instances, and only the overlay layer draws them
		order.Device = new GpuContext.GpuDrivenBatch[deviceCount];
		MeshDeviceBatches( order.Groups, 0, false, false, order.Device );
		return order;
	}

	/// <summary>Whether two resident overlays share a bin, as the mesh feature's runs need (<see cref="MeshRenderFeature.Bin"/>).</summary>
	static bool SameOverlayBin( in MeshMember a, in MeshMember b )
	{
		var x = a.Mesh;
		var y = b.Mesh;
		return ReferenceEquals( x.Mesh, y.Mesh ) && ReferenceEquals( x.MaterialOverride, y.MaterialOverride ) && ReferenceEquals( x.LightmapAttributes, y.LightmapAttributes )
			&& ReferenceEquals( a.Probe, b.Probe ) && (x.MaterialOverride is null || (x.OverrideTranslucent || x.OverrideAlphaTest) == (y.OverrideTranslucent || y.OverrideAlphaTest));
	}

	static bool AllSame( ReadOnlySpan<ShaderParameters> attributes )
	{
		for ( int i = 1; i < attributes.Length; i++ )
		{
			if ( !ReferenceEquals( attributes[i], attributes[0] ) ) return false;
		}

		return true;
	}

	static bool SameLighting( ShaderParameters[] a, ReadOnlySpan<ShaderParameters> b, bool hasB )
	{
		if ( a is null || !hasB ) return a is null && !hasB;
		return SameReferences( a, b );
	}

	/// <summary>
	/// Emit one device batch per group, LOD and draw from <paramref name="first"/> onward. Return false while depth
	/// material selection is pending.
	/// </summary>
	internal bool MeshDeviceBatches( List<MeshGroup> groups, int first, bool depth, bool forceDepthOnly, Span<GpuContext.GpuDrivenBatch> made )
	{
		var at = 0;
		var settled = true;
		for ( int g = first; g < groups.Count; g++ )
		{
			var group = groups[g];
			var mesh = group.Mesh;
			var owner = group.Owner;
			for ( int lod = 0; lod < mesh.LodCount; lod++ )
			{
				var draws = mesh.DrawsForLod( lod );

				// What a list that splits LODs leaves to the view over the cache: no batch for a LOD whose draws animate vertices
				if ( (group.LiveLods & RenderMesh.LodAnimation.Bit( lod )) != 0 )
				{
					made.Slice( at, draws.Length ).Clear();
					at += draws.Length;
					continue;
				}

				for ( int d = 0; d < draws.Length; d++ )
				{
					ref readonly var draw = ref draws[d];
					if ( depth && group.Override is null && draw.Material is { DepthOnlyPending: true } ) settled = false;
					var material = Meshes.MaterialFor( group.Override, group.OverrideBlends, draw, depth, forceDepthOnly, out var strip );
					if ( material is null )
					{
						made[at++] = default;
						continue;
					}

					// The first mesh's lighting, and each mesh's own where the group's meshes differ in it
					var probe = depth || group.Probe is null || !RenderMesh.ReadsLightProbe( draw, material ) ? null : group.Probe;
					var lighting = draw.Lightmapped ? (depth ? null : group.Lightmap) : probe;
					var meshLighting = lighting is null ? null : draw.Lightmapped ? owner.Lightmaps : owner.Probes;
					made[at++] = new GpuContext.GpuDrivenBatch( material, mesh, draw, lighting, strip, d, owner.Count, 0, (long)(draw.IndexCount / 3) * owner.Count, owner, TextureSize: 0, Lod: lod, MeshLighting: meshLighting );
				}
			}
		}

		return settled;
	}


	/// <summary>Whether a shadow view's list of these casters holds a static or moving caster.</summary>
	static bool TakesCaster( ResidentCasters casters, bool isStatic ) => casters switch
	{
		ResidentCasters.Static or ResidentCasters.StaticLods => isStatic,
		ResidentCasters.NotStatic or ResidentCasters.SettledNotStatic or ResidentCasters.Unsettled => !isStatic,
		_ => true,
	};

	/// <summary>Whether a view whose root is <paramref name="root"/> shows an aggregate of this class (<see cref="RenderView.Shows(RenderObject, int)"/>).</summary>
	static bool RootShows( RenderView root, in ClassKey key )
	{
		var subWorld = key.SubWorld;
		if ( subWorld != 0 && (root.SubWorlds & (1UL << (subWorld - 1))) == 0 ) return false;
		if ( root.Capture && (key.HiddenInCaptures || key.Overlay) ) return false;
		return root.ShowsTags( key.Tags, key.IsWorld );
	}

	/// <summary>
	/// Groups unforced depth batches by source material and draw flags. A material change updates every batch in the
	/// group through its chain of indices.
	/// </summary>
	internal sealed class DepthBatchGroups
	{
		readonly int[] next;
		readonly List<int> heads = new();

		public DepthBatchGroups( ReadOnlySpan<GpuContext.GpuDrivenBatch> batches )
		{
			next = new int[batches.Length];
			var groups = new Dictionary<GpuMaterial, int[]>( ReferenceEqualityComparer.Instance );
			for ( int i = 0; i < batches.Length; i++ )
			{
				var draw = batches[i].Draw;
				if ( draw.Material is not { } material ) continue;

				ref var byFlags = ref CollectionsMarshal.GetValueRefOrAddDefault( groups, material, out _ );
				byFlags ??= new int[8];
				ref var group = ref byFlags[(draw.ShadowFastPath ? 1 : 0) | (draw.Translucent ? 2 : 0) | (draw.AlphaTest ? 4 : 0)];
				if ( group == 0 )
				{
					next[i] = -1;
					heads.Add( i );
					group = heads.Count;
				}
				else
				{
					next[i] = heads[group - 1];
					heads[group - 1] = i;
				}
			}
		}

		public bool Refresh( AggregateRenderFeature feature, Span<GpuContext.GpuDrivenBatch> batches, bool rebuilt )
		{
			var changed = false;
			foreach ( var head in heads )
			{
				ref var first = ref batches[head];
				var material = feature.MaterialFor( first.Draw, true, false, out var strip );
				if ( !rebuilt && ReferenceEquals( first.Material, material ) && first.StripPixelShader == strip ) continue;

				// On a rebuild the members were made individually: bring them all to the group's current choice.
				for ( int i = head; i >= 0; i = next[i] )
				{
					ref var batch = ref batches[i];
					if ( ReferenceEquals( batch.Material, material ) && batch.StripPixelShader == strip ) continue;
					batch = batch with { Material = material, StripPixelShader = strip };
					changed = true;
				}
			}

			return changed;
		}
	}

	/// <summary>Which of a list's device batch arrays a layer draws: by whether it draws depth, and whether it forces the depth-only material.</summary>
	static int DeviceKind( bool depth, bool forceDepthOnly ) => (depth ? 1 : 0) | (forceDepthOnly ? 2 : 0);

	/// <summary>
	/// Mark the depth kinds required by planned layers so setup can prepare them on the main thread.
	/// </summary>
	void WantDeviceBatches( Batches state, MeshLayer layer )
	{
		if ( state.Resident is not { } list || state.ResidentGeneration != argGeneration || layer.OcclusionPhase == OcclusionPhase.Late ) return;
		list.DeviceWanted[DeviceKind( layer.Depth, layer.ForceDepthFastPath )] = argGeneration;
	}

	/// <summary>
	/// Prepare requested batch arrays before workers start recording.
	/// </summary>
	void MakeDeviceBatches()
	{
		lock ( residentViews )
		{
			foreach ( var pass in residentViews )
			{
				var state = pass.State<Batches>( this );
				if ( state.Resident is not { DeviceCount: > 0 } list || state.ResidentGeneration != argGeneration ) continue;
				for ( int kind = 0; kind < 4; kind++ )
				{
					if ( list.DeviceWanted[kind] == argGeneration ) DeviceBatches( list, (kind & 1) != 0, (kind & 2) != 0 );
				}
			}
		}
	}

	/// <summary>
	/// Cache device batches per depth kind during setup or, on first use, under the list lock. Instance offsets and
	/// depth-material changes can invalidate batches within the same list.
	/// </summary>
	ReadOnlySpan<GpuContext.GpuDrivenBatch> DeviceBatches( ResidentList list, bool depth, bool forceDepthOnly )
	{
		var kind = DeviceKind( depth, forceDepthOnly );

		// Publish the generation after filling the batches so workers see complete data.
		if ( System.Threading.Volatile.Read( ref list.DeviceGeneration[kind] ) == argGeneration && list.Device[kind] is { } ready ) return ready.AsSpan( 0, list.DeviceCount );

		lock ( list )
		{
			// Read the epoch before querying materials so a concurrent change is detected next frame.
			var epoch = GpuMaterial.DepthOnlyEpoch;
			var made = list.Device[kind];
			if ( list.DeviceGeneration[kind] == argGeneration && made is not null ) return made.AsSpan( 0, list.DeviceCount );

			var changed = false;
			var batches = CollectionsMarshal.AsSpan( list.Batches );
			var rebuilt = made is null || made.Length < list.DeviceCount || !ReferenceEquals( list.DeviceDepthOnly[kind], depthOnlyMaterial );
			if ( rebuilt )
			{
				if ( made is null || made.Length < list.DeviceCount )
				{
					if ( made is not null ) BatchPool.Return( made, true );
					list.Device[kind] = made = BatchPool.Rent( list.DeviceCount );
					made.AsSpan().Clear();
					list.DeviceMeshes[kind] = false;
					if ( depth && !forceDepthOnly ) list.DepthBatches = null;
					changed = true;
				}

				var moved = list.Moved;
				for ( int i = 0; i < batches.Length; i++ )
				{
					var batch = DeviceBatch( batches[i], depth, forceDepthOnly );
					if ( moved is not null ) batch = batch with { Moved = moved[i] };
					changed |= !made[i].Equals( batch );
					made[i] = batch;
				}

				list.DeviceDepthOnly[kind] = depthOnlyMaterial;
			}
			else if ( list.DeviceInstances[kind] != residentInstances )
			{
				for ( int i = 0; i < batches.Length; i++ )
				{
					ref var batch = ref made[i];
					var instance = transforms.AggregateFirstInstance( batches[i].ObjectIndex );
					if ( batch.Material is null || instance == batch.FirstInstance ) continue;
					batch = batch with { FirstInstance = instance };
					changed = true;
				}
			}

			// A material's depth-only answer only changes with the epoch (or the batches were made again)
			if ( depth && !forceDepthOnly && depthOnlyMaterial is not null && !batches.IsEmpty && (rebuilt || list.DeviceDepthEpoch[kind] != epoch) )
			{
				var prefix = made.AsSpan( 0, batches.Length );
				var groups = list.DepthBatches ??= new DepthBatchGroups( prefix );
				changed |= groups.Refresh( this, prefix, rebuilt );
			}

			if ( depth && !forceDepthOnly && !rebuilt && list.DeviceDepthEpoch[kind] != epoch ) list.DeviceMeshes[kind] = false;

			list.DeviceInstances[kind] = residentInstances;
			list.DeviceDepthEpoch[kind] = epoch;

			// Mesh groups' batches name no frame's instances: made once their materials have settled
			if ( !list.DeviceMeshes[kind] )
			{
				list.DeviceMeshes[kind] = list.DeviceInstanced[kind] = MeshDeviceBatches( list.MeshGroups, 0, depth, forceDepthOnly, made.AsSpan( batches.Length, list.DeviceCount - batches.Length ) );
				changed = true;
			}
			else if ( !list.DeviceInstanced[kind] )
			{
				list.DeviceInstanced[kind] = MeshDeviceBatches( list.MeshGroups, list.InstancedGroupsFrom, depth, forceDepthOnly, made.AsSpan( list.InstancedDeviceFrom, list.DeviceCount - list.InstancedDeviceFrom ) );
				changed = true;
			}

			if ( changed ) list.DeviceStamp[kind]++;
			System.Threading.Volatile.Write( ref list.DeviceGeneration[kind], argGeneration );
			return made.AsSpan( 0, list.DeviceCount );
		}
	}
}
