using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Group batches by shader variant, pipeline state and object attributes. Each bucket issues indirect multi-draws per
/// index page and fetches per-instance data from <see cref="GpuDrivenTables"/>.
/// </summary>
internal sealed partial class BackendContext
{
	static readonly StringToken GpuDrivenConstantsName = new( "BorealisGpuDriven_t" );

	// GPU-driven pipeline keys already observed ready on this context, avoiding per-batch cache.Get in steady state.
	readonly HashSet<(ShaderVariant Variant, bool PerDraw, Format Color, Format Depth, int Samples, bool DepthOnly, bool Normals, ToolsPass Tools, OverlayStencil Stencil)> readyGpuDrivenStandIns = new();
	long readyGpuDrivenStandInsGeneration;

	/// <summary>The table slots <c>sbox/gpu_driven.slangh</c>'s <c>BorealisGpuDriven_t</c> holds (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct GpuDrivenConstants
	{
		public uint Instances, Draws, Geometry, Materials;

		/// <summary>Where each instance's first vertex bit is, a word per instance (wraps); the instance records where there are no ids.</summary>
		public uint VertexBases;
		/// <summary>The lighting table's slot: a draw's lighting record is its flags' top 24 bits, in 16 bytes.</summary>
		public uint Lighting;
		public uint Pad1, Pad2;
	}

	/// <summary><c>borealis_gpu_driven_cull_cs</c>'s and <c>borealis_gpu_driven_compact_cs</c>'s <c>BorealisGpuDrivenCull_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct GpuDrivenCullConstants
	{
		/// <summary>Byte offsets in the frame's region: the view record (then a batch record each), the instance records, the commands.</summary>
		public uint Input, Batches, Instances, Commands;

		/// <summary>The first instance record's index, the fragment and draw tables' bindless slots, the multi-draws' byte offset (0 to keep every slot).</summary>
		public uint FirstInstance, Fragments, Draws, Runs;

		/// <summary>
		/// Capacity is in indices. FragmentWords and Listed are byte offsets, LodTable and MeshletRuns are bindless
		/// slots, and LodCount is the number of covered draw records.
		/// </summary>
		public uint Frame, Visibility, LodTable, Capacity, FragmentWords, Listed, MeshletRuns, LodCount;

		/// <summary>The meshlet store's corner runs' bindless slot (each draw record's lowest first corner and how many values from it), which compaction narrows a fragment's vertex bits to; none without a store.</summary>
		public uint Corners;

		/// <summary>
		/// This frame's stamp for LOD fades: time in ticks of 1/256 s (bits 0-13) and frame (bits 14-23) (<see cref="BackendDevice.LodFadeNow"/>);
		/// a fade's length, in ticks (<see cref="BackendDevice.LodFades"/>).
		/// </summary>
		public uint LodFadeNow, LodFadeTicks;

		/// <summary>The frame's transforms' bindless slot, for a mesh draw's instances tested against a receiver mask; none otherwise.</summary>
		public uint Transforms;
		/// <summary>The cull dispatch's groups a row (a group a batch): <see cref="BackendDevice.CullRowGroups"/>.</summary>
		public uint RowGroups;
		public uint MaskPages, Pad1, Pad2;
	}

	/// <summary><c>borealis_meshlet_cull_cs</c>'s <c>BorealisMeshletCull_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct MeshletCullConstants
	{
		/// <summary>Byte offsets in the region: the listed fragments, the instance records, the commands; the first instance record's index.</summary>
		public uint Listed, Instances, Commands, FirstInstance;

		/// <summary>The multi-draws' byte offset; the draw and meshlet run tables' bindless slots; the compacted buffer's indices.</summary>
		public uint Runs, Draws, RunTable, Capacity;

		/// <summary>Instance 0's fragment word's byte offset (none without ids); the depth target's samples; the pass (0 test, 1 place, 2 copy); the frame's stamp.</summary>
		public uint FragmentWords, Samples, Pass, Frame;

		/// <summary>The viewport's width and height, and the meshlet bits the view's buffer holds.</summary>
		public System.Numerics.Vector4 Viewport;

		/// <summary>World to clip, a row per clip coordinate.</summary>
		public System.Numerics.Vector4 ClipX, ClipY, ClipZ, ClipW;

		/// <summary>
		/// A two-phase Hi-Z prepass's second phase: its Hi-Z's level 0 size and levels (0: no Hi-Z test), and the byte offset of
		/// its <see cref="HiZCandidates"/>, whose occluded indices the meshlets it culls join.
		/// </summary>
		public uint HiZWidth, HiZHeight, HiZLevels, HiZCounts;

		/// <summary>The depth range the view draws into, which the Hi-Z holds (its minimum and maximum).</summary>
		public System.Numerics.Vector4 HiZDepth;
	}

	/// <summary><c>borealis_hiz_cs</c>'s <c>BorealisHiZ_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct HiZConstants
	{
		/// <summary>The pass (0 the build, from the depth, 2 the second phase's cull), level 0's size and the levels.</summary>
		public uint Pass, Width, Height, Levels;

		/// <summary>Unused; the depth target's size and samples.</summary>
		public uint Source, DepthWidth, DepthHeight, Samples;

		/// <summary>Byte offsets in the region: the candidates, the second phase's multi-draws, the first and second phases' listed fragments.</summary>
		public uint Candidates, Runs, Listed, Listed2;

		/// <summary>The instance records' and commands' byte offsets, the first instance record's index, instance 0's fragment word's byte offset.</summary>
		public uint Instances, Commands, FirstInstance, FragmentWords;

		/// <summary>The frame's stamp; 1: test against the Hi-Z, 2: write meshlet stamps; the build's groups, and the byte offset of its count of those done.</summary>
		public uint Frame, Flags, Groups, Counter;

		/// <summary>The viewport's width and height and its depth range, which the depth the Hi-Z holds was drawn into.</summary>
		public System.Numerics.Vector4 Viewport;

		/// <summary>World to clip, a row per clip coordinate.</summary>
		public System.Numerics.Vector4 ClipX, ClipY, ClipZ, ClipW;
	}

	/// <summary><c>borealis_gpu_driven_mark_cs</c>'s <c>BorealisGpuDrivenMark_t</c> (<see cref="HandFilledConstants"/>).</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct GpuDrivenMarkConstants
	{
		/// <summary>The ids target's size and samples, and the vertex bits in use.</summary>
		public uint Width, Height, Samples, Bits;

		/// <summary>
		/// A positive instance count filters IDs to this call's range unless their second word is zero or <c>uint.MaxValue</c>.
		/// Dirty capacity is measured in words.
		/// </summary>
		public uint CallSlot, CallFirst, CallInstances, DirtyCapacity;
	}

	/// <summary>A bucket: what one multi-draw shares, and the batches in it.</summary>
	internal sealed class GpuDrivenBucket
	{
		public ShaderVariant Variant;
		public BackendMaterial Material;

		/// <summary>A surface's GPU-driven pass and program, for a bucket of surface materials (<see cref="Variant"/> and <see cref="Material"/> are null then).</summary>
		public SurfaceProgram.PassObjects Surface;
		public SurfaceProgram SurfaceProgram;

		/// <summary>A surface bucket whose vertices need only their positions (it doesn't displace them): the ids prepass may pull those alone.</summary>
		public bool SurfacePositionsOnly;

		/// <summary>A surface bucket's materials' resolved render state (<see cref="SurfaceMaterial.RenderState"/>).</summary>
		public Borealis.Slang.SurfaceRenderState SurfaceState;

		/// <summary>A surface bucket's materials' feature values, which its pipelines are specialised for; null for none.</summary>
		public SurfaceFeatures SurfaceFeatures;
		public ShaderParameters Attributes;
		public bool DepthOnly, NoColor;
		public OverlayStencil Stencil;

		/// <summary>Its attributes but for their per-draw lighting (<see cref="BackendParameters.LightingFreeKey"/>): what it's found by.</summary>
		public long AttributesKey;

		/// <summary>The CPU-driven variant of its first material, when it's depth-only: what decides whether positions alone will do.</summary>
		public ShaderVariant CpuDriven;

		/// <summary>With <see cref="BackendDevice.GpuDrivenMaterialBuckets"/>, the one pixel material record its draws share; else 0.</summary>
		public uint PixelMaterial;
		/// <summary>Its batches, with the index page each draws from: sorted by page, a bucket is one multi-draw per page.</summary>
		public List<(int Page, int Batch)> Batches = new();
		public int Commands;

		/// <summary>Every fragment of its batches' aggregates: its commands when they're culled on the GPU.</summary>
		public int Fragments;

		/// <summary>
		/// Compacted slots its fragments' meshlets can take, by index size (<see cref="MeshletChunksOf"/>): what its compacted
		/// multi-draws hold when the call culls meshlets.
		/// </summary>
		public int MeshletChunks32, MeshletChunks16;

		/// <summary>Indices of its batches' largest fragment (an aggregate's largest): whether forward's compaction can meet a large one.</summary>
		public uint LargestIndices;

		/// <summary>The visibility-driven prepass draws it with ids (<see cref="BackendContext.DrawIds"/>).</summary>
		public bool Ids;

		/// <summary>
		/// Skinned vertices can leave the bind pose, so these batches cannot share positions-only ID or shadow draws
		/// with static meshes.
		/// </summary>
		public bool Skinned;

		/// <summary>Its batches' own object attributes (<see cref="GpuContext.GpuDrivenBatch.OwnAttributes"/>), one set per bucket; null for none.</summary>
		public ShaderParameters Own;

		/// <summary>The call's bucket made before it with the same <see cref="Own"/>, -1 for none (<see cref="BucketsOf"/>).</summary>
		public int NextOfOwn;

		/// <summary>With <see cref="Ids"/>: its variant has no pixel shader, so <c>borealis_gpu_driven_ids</c> draws it.</summary>
		public bool IdsShader;

		/// <summary>Task and mesh shaders draw this bucket's meshlets from a task run in the ID prepass.</summary>
		public bool MeshTasks;

		/// <summary>An ids bucket with aggregate fragments the prepass can send to the meshlet shaders.</summary>
		public bool PrepassMeshlets;

		/// <summary>Positions-only depth casters can use the meshlet culler's bounds in a shadow view.</summary>
		public bool ShadowMeshlets;

		/// <summary>While a census runs: its number in the frame (-1 until it draws), shader name and distinct materials.</summary>
		public int CensusId;
		public string CensusShader;
		public int CensusMaterials;

		/// <summary>A copy of what it draws with, without its batches, for a plan (<see cref="GpuDrivenPlan"/>).</summary>
		public GpuDrivenBucket Kept()
		{
			var kept = (GpuDrivenBucket)MemberwiseClone();
			kept.Batches = new();
			return kept;
		}
	}

	/// <summary>The current call's buckets: the context's own, or a plan's and then its own while it draws from one.</summary>
	List<GpuDrivenBucket> gpuDrivenBuckets;

	readonly List<GpuDrivenBucket> ownBuckets = new(), combinedBuckets = new();

	/// <summary>The first bucket a batch may join: those before it are a resident prefix's.</summary>
	int openBucket;

	/// <summary>Each batch's lighting record (<see cref="GpuDrivenTables.Lighting"/>), by its index in the call.</summary>
	uint[] batchLighting = [];
	static readonly StringToken BakedLightingToken = new( "BakedLightingConstantBuffer_t" );
	static readonly StringToken ProbeVolumeToken = new( "PerBatchLightProbeVolumeConstantBuffer_t" );
	int gpuDrivenBucketCount;

	internal override bool GpuDriven => device.DrawsAggregatesGpuDriven;

	/// <summary>Count a batch left to the CPU-driven path, for the report (<see cref="BackendDevice.GpuDrivenLeftCpuDriven"/>).</summary>
	void LeftCpuDriven<TMode>( ShaderFile shader, TMode mode, string why ) => LeftCpuDriven( shader.Name, mode, why );

	/// <summary>Count a batch of a shader or surface by name left to the CPU-driven path, for the report. Generic, so a mode's token isn't boxed when nothing counts.</summary>
	void LeftCpuDriven<TMode>( string shader, TMode mode, string why )
	{
		if ( Census ) device.Census?.Left( $"{DrawCensus.ShaderName( shader )} {mode} ({why})" );
		if ( !device.TimeDraws ) return;
		device.GpuDrivenLeftCpuDriven.AddOrUpdate( $"{shader} {mode} ({why})", 1, static ( _, n ) => n + 1 );
	}

	internal override void DrawGpuDriven( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> batches, ReadOnlySpan<GpuBuffer.IndirectDrawIndexedArguments> args, TransformBuffer transforms, int depthBias, float slopeScaledDepthBias, Span<bool> drawn, in GpuDrivenCull? cull = null )
	{
		GpuCountedBatches = 0;
		if ( !GpuDriven || recording is null || batches.IsEmpty || !PrepareGpuDrivenTargets() ) return;
		unlisted = device.ListedFragmentLimit < int.MaxValue && FragmentsOver( batches, device.ListedFragmentLimit );

		var prefix = cull is { Plan: not null } resident && UsesPlans ? Math.Clamp( resident.PlanBatches, 0, batches.Length ) : 0;
		GpuDrivenPlan plan = null;
		if ( prefix > 0 )
		{
			using ( Zones.GpuDrivenPlanFind.Start() ) plan = CurrentPlan( shaderMode, batches[..prefix], cull.Value );
		}

		if ( plan is not null )
		{
			// Culled already, by the setup's resident cull
			bool residentDrawn;
			using ( Zones.GpuDrivenResidentDraw.Start() ) residentDrawn = DrawResidentCulled( shaderMode, batches, args, transforms, depthBias, slopeScaledDepthBias, drawn, cull.Value, plan, prefix );
			if ( residentDrawn )
			{
				System.Threading.Interlocked.Increment( ref device.GpuDrivenPlanHits );
				return;
			}

			if ( DrawBucketed( shaderMode, batches, args, transforms, depthBias, slopeScaledDepthBias, drawn, cull, plan, prefix ) )
			{
				System.Threading.Interlocked.Increment( ref device.GpuDrivenPlanHits );
				return;
			}

			// Its other batches can't be culled on the GPU: the whole call the usual way
			drawn.Clear();
			prefix = 0;
		}

		DrawBucketed( shaderMode, batches, args, transforms, depthBias, slopeScaledDepthBias, drawn, cull, null, prefix );
	}

	/// <summary>
	/// Read the attachment formats for bucketing without starting a rendering scope. Culling and compaction don't
	/// consume these attachments; the raster runs open the scope and apply its clear after that compute work.
	/// </summary>
	bool PrepareGpuDrivenTargets()
	{
		var r = recording;
		if ( r.Rendering || suspendScopes || resumeFirst || device.Figure is not null || !boundValid ) return EnsureScope();

		var color = bound.Color as BackendTexture;
		var depth = bound.Depth as BackendTexture;
		if ( color is null && depth is null ) return false;
		r.Color = color;
		r.Depth = depth;
		r.Normals = color is null ? null : bound.Normals as BackendTexture;
		r.Slice = bound.DepthSlice;
		r.Srgb = bound.SrgbWrite;
		return true;
	}

	/// <summary>
	/// Keep resident-prefix buckets separate so a later call can reuse their plan and bucket only its remaining
	/// batches.
	/// </summary>
	bool DrawBucketed( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> batches, ReadOnlySpan<GpuBuffer.IndirectDrawIndexedArguments> args, TransformBuffer transforms, int depthBias, float slopeScaledDepthBias, Span<bool> drawn, in GpuDrivenCull? cull, GpuDrivenPlan plan, int prefix, bool minimal = false )
	{
		using var zone = Zones.GpuDrivenBucketed.Start();
		var start = device.TimeDraws ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		gpuDrivenBuckets = ownBuckets;
		var tables = device.GpuDrivenTables;
		var cache = device.MaterialCache;
		var resolver = Resolver( cache );
		var r = recording;
		var color = r.Color is null ? Format.Unknown : FormatOfTarget( r.Color, r.Srgb );
		var depth = r.Depth is null ? Format.Unknown : BackendDevice.FormatOf( r.Depth );
		var stencil = depth.HasStencil() ? OverlayStencil : OverlayStencil.None;
		var samples = (r.Color ?? r.Depth).Samples;

		// Which bucket each batch goes in: its material's GPU-driven variant under its object attributes. A plan's buckets
		// come first, as it made them; no batch after them joins one
		gpuDrivenBucketCount = 0;
		openBucket = 0;
		bucketsByOwn.Clear();
		var totalCommands = 0;
		var totalIssued = 0;
		var totalFragments = 0;
		var prefixBuckets = 0;
		if ( plan is not null )
		{
			combinedBuckets.Clear();
			combinedBuckets.AddRange( plan.Buckets );
			combinedBuckets.AddRange( ownBuckets );
			gpuDrivenBuckets = combinedBuckets;
			gpuDrivenBucketCount = openBucket = prefixBuckets = plan.Buckets.Count;
			totalCommands = totalIssued = plan.Commands;
			totalFragments = plan.Fragments;
			plan.Drawn.AsSpan().CopyTo( drawn );
		}

		try
		{
			if ( batchLighting.Length < batches.Length ) Array.Resize( ref batchLighting, Math.Max( batches.Length, batchLighting.Length * 2 ) );

			// Culled on the GPU when every batch is a whole aggregate whose fragments' transforms are in order
			var gpuCull = device.GpuDrivenCulling && cull.HasValue && CullShader is not null;
			var vertexCache = (attributes.GetCombo( VertexAnimationCombo ) ?? 0) != 0;
			int? vertexCacheWas = null;

			// An id prepass whose object motion the ids resolve reads (only a view whose frame reads motion): skinned depth draws
			// write their ids with depth_only's pixel stage (D_BOREALIS_IDS)
			var skinnedIds = cull is { Ids: true, View: { } idsView } && r.Color is null && device.ExistingVisibility( idsView ) is { Motion: true } idsVisibility && idsVisibility.ClearedFrame == device.GpuDrivenFrame;
			var idsCombo = false;
			ShaderParameters lastAttributes = null, lastOwn = null;
			var lastAttributesSet = false;
			var lastLighting = 0u;
			var lastKey = 0L;
			var inOrder = GpuDrivenInOrder && !cull.HasValue && plan is null;
			var pendingPrefix = false;
			var stopped = false;
			var commandsBefore = 0;
			for ( int i = plan is null ? 0 : prefix; i < batches.Length; i++ )
			{
				// The batches after a resident prefix go in buckets of their own
				if ( i == prefix && plan is null && prefix > 0 ) openBucket = prefixBuckets = gpuDrivenBucketCount;

				ref readonly var batch = ref batches[i];
				var source = batch.Mesh?.Geometry as IBackendGeometry;
				DrawGeometry? orderedGeometry = null;

				// In order: nothing after a batch left to the caller; else only the last bucket, on its index page
				if ( inOrder )
				{
					if ( stopped || (i > 0 && totalCommands == commandsBefore && batches[i - 1].Count > 0) )
					{
						stopped = true;
						continue;
					}

					commandsBefore = totalCommands;
					openBucket = Math.Max( gpuDrivenBucketCount - 1, 0 );
					if ( gpuDrivenBucketCount > 0 && gpuDrivenBuckets[gpuDrivenBucketCount - 1].Batches is { Count: > 0 } last
						&& source is not null )
					{
						orderedGeometry = GeometryOf( batch, source );
						if ( orderedGeometry.Value.Pooled is { } inOrderPooled && inOrderPooled.IndexPageSlot != last[^1].Page ) openBucket = gpuDrivenBucketCount;
					}
				}
				if ( batch.TextureSize > 0 ) device.AskTextures( batch.Material, batch.TextureSize );

				// A surface material: its own GPU-driven passes, in buckets of its own (BackendContext.Surfaces.cs)
				var shadowTwoSided = batch.ShadowTwoSided && cull?.Shadow == true;
				if ( batch.Material is SurfaceMaterial surface )
				{
					if ( tables.Churns( surface, null ) )
					{
						LeftCpuDriven( surface.Name, shaderMode, "material records churn" );
						continue;
					}

					// A skinned one from the vertex cache with its skinned GPU-driven pass, under its own object attributes
					if ( source is not null && source.Use() && (orderedGeometry ?? GeometryOf( batch, source )).Pooled is { } surfacePooled )
					{
						SetObjectAttributes( batch.OwnAttributes, batch.ObjectAttributes );
						NextPassState( cache );
						if ( !lastAttributesSet || !ReferenceEquals( batch.ObjectAttributes, lastAttributes ) || !ReferenceEquals( batch.OwnAttributes, lastOwn ) )
						{
							(lastAttributes, lastOwn, lastAttributesSet) = (batch.ObjectAttributes, batch.OwnAttributes, true);
							lastLighting = tables.Lighting( Lookup( BakedLightingToken ) as byte[], Lookup( ProbeVolumeToken ) as byte[] );
							lastKey = AttributesKey( batch.ObjectAttributes );
						}

						batchLighting[i] = lastLighting;
						if ( SurfaceBucket( surface, shaderMode, batch.StripPixelShader || r.Color is null, batch.ObjectAttributes, lastKey, stencil, batch.Skinned, batch.VertexCache, batch.OwnAttributes, cull is null && batch.DrawIds, shadowTwoSided ) is { } surfaceBucket )
						{
							surfaceBucket.Batches.Add( (surfacePooled.IndexPageSlot, i) );
							device.Surfaces.CountGpuDriven();
							surfaceBucket.Commands += batch.Count;
							totalCommands += batch.Count;
							totalIssued += IssuedCommands( batch );
							var surfaceFragments = FragmentCount( batch );
							gpuCull &= surfaceFragments > 0 && (batch.Instances || batch.Owner is ResidentMeshes || transforms.InstanceSlot( batch.FirstInstance + surfaceFragments - 1 ) == transforms.InstanceSlot( batch.FirstInstance ) + surfaceFragments - 1);
							surfaceBucket.Fragments += surfaceFragments;
							CountMeshletChunks( surfaceBucket, batch, surfaceFragments, surfacePooled.IndexFormat, cull is { Shadow: true } );
							totalFragments += surfaceFragments;
						}
						else if ( batch.Skinned ) LeftCpuDriven( surface.Name, shaderMode, batch.VertexCache ? "surface, no skinned GPU-driven pass" : "surface, no GPU-driven pass" );
					}
					else if ( batch.Skinned ) LeftCpuDriven( surface.Name, shaderMode, batch.VertexCache ? "surface, vertex cache geometry not pooled" : "surface, geometry not pooled" );

					continue;
				}

				if ( batch.Material is not BackendMaterial { Shader: { } shader } m || source is null || !source.Use() ) continue;
				var geometry = orderedGeometry ?? GeometryOf( batch, source );
				if ( geometry.Pooled is not { } pooled )
				{
					LeftCpuDriven( shader, shaderMode, batch.VertexCache ? "vertex cache geometry not pooled" : "geometry not pooled" );
					continue;
				}

				// Vertex-cache draws need the same D_CS_VERTEX_ANIMATION variant as their CPU-driven draws. Restore the
				// combo after the call.
				if ( batch.VertexCache != vertexCache )
				{
					vertexCacheWas ??= attributes.GetCombo( VertexAnimationCombo ) ?? 0;
					vertexCache = batch.VertexCache;
					attributes.SetCombo( VertexAnimationCombo, vertexCache ? 1 : 0 );
				}

				if ( skinnedIds && batch.Skinned != idsCombo ) attributes.SetCombo( BorealisIdsCombo, (idsCombo = batch.Skinned) ? 1 : 0 );

				SetObjectAttributes( batch.OwnAttributes, batch.ObjectAttributes );
				NextPassState( cache );
				var mode = CachedModeName( shader, shaderMode );
				if ( mode is null ) continue;

				// Its lighting constants as the draw would read them (the object's, else the pass's), as a lighting record
				if ( batchLighting.Length < batches.Length ) Array.Resize( ref batchLighting, Math.Max( batches.Length, batchLighting.Length * 2 ) );
				// Consecutive batches mostly share their attributes (the world's lightmap, a probe volume): looked up once for them
				if ( !lastAttributesSet || !ReferenceEquals( batch.ObjectAttributes, lastAttributes ) || !ReferenceEquals( batch.OwnAttributes, lastOwn ) )
				{
					(lastAttributes, lastOwn, lastAttributesSet) = (batch.ObjectAttributes, batch.OwnAttributes, true);
					lastLighting = tables.Lighting( Lookup( BakedLightingToken ) as byte[], Lookup( ProbeVolumeToken ) as byte[] );
					lastKey = AttributesKey( batch.ObjectAttributes );
				}

				batchLighting[i] = lastLighting;

				comboLookup ??= name => LookupCombo( Token( name ) );
				specializationLookup ??= name => Integer( Lookup( Token( name ) ) );
				var variant = KeyedVariant( m, mode, gpuDriven: true, out var pending );
				if ( shadowTwoSided ) variant = variant?.TwoSided;
				pendingPrefix |= pending && i < prefix;
				if ( variant?.Vertex?.Bytecode is null )
				{
					LeftCpuDriven( shader, mode, "no variant" );
					continue;
				}

				// A stage reading its draw's numbers (SV_VertexID, SV_InstanceID) stays CPU-driven but in an unculled call's batch drawn
				// as one command from its first instance (game code's draws, DrawIds): a culled call's commands are one instance,
				// fragment or meshlet each, and other unculled draws differ from the CPU-driven one once the view's prepass writes ids
				// (PackageDrawIdsDrawAsCpuDriven), for a reason not found yet
				if ( variant.Vertex.Reflection is { ReadsDrawIds: true } && !(cull is null && batch.DrawIds) )
				{
					LeftCpuDriven( shader, mode, "reads SV_VertexID or SV_InstanceID" );
					continue;
				}

				if ( tables.Churns( m, variant.Vertex ) || tables.Churns( m, variant.Pixel ) )
				{
					LeftCpuDriven( shader, mode, "material records churn" );
					continue;
				}

				var noColor = batch.StripPixelShader || r.Color is null;
				var depthOnly = StripsPixelShader( m, variant, noColor, batch.StripPixelShader, LookupCombo( OpaqueFadeCombo ) is > 0 || idsCombo && variant.Pixel is { Bytecode: not null, GpuDriven: true } );
				if ( !depthOnly && variant.Pixel?.Bytecode is null )
				{
					LeftCpuDriven( shader, mode, "no pixel variant" );
					continue;
				}

				// One material per bucket where pixels read it, when asked: its record's offset is then the bucket's, uniform
				var pixelMaterial = 0u;
				if ( device.GpuDrivenMaterialBuckets && !depthOnly && batch.OwnAttributes is null )
				{
					pixelMaterial = MaterialRecord( tables, m, variant.Pixel, geometry.UncompressedTangentFrame );
				}

				// While an eligible shader's GPU-driven pipeline (and generic fallback) are still building on the builders, kick
				// off the build and leave this batch to the CPU-driven path so CompilingStandInFor draws it instead of skipping.
				if ( device.CompilingStandIns && !device.WaitsForAllPipelines )
				{
					var shaderGen = device.Shaders.FilesGeneration;
					if ( readyGpuDrivenStandInsGeneration != shaderGen )
					{
						readyGpuDrivenStandIns.Clear();
						readyGpuDrivenStandInsGeneration = shaderGen;
					}

					var perDraw = pixelMaterial != 0;
					var targetColor = noColor ? Format.Unknown : color;
					var hasNormals = !noColor && color != Format.Unknown && r.Normals is not null;
					var toolsPass = noColor || color == Format.Unknown ? ToolsPass.None : ToolsViewStage.ReadyPass( device.Shaders, ToolsPass );
					var readyKey = (variant, perDraw, targetColor, depth, samples, depthOnly, hasNormals, toolsPass, stencil);
					if ( !readyGpuDrivenStandIns.Contains( readyKey ) )
					{
						if ( device.Shaders.Modules?.CoveredByStandardSurface( shader ) != true )
						{
							readyGpuDrivenStandIns.Add( readyKey );
						}
						else
						{
							var pulledLayout = perDraw ? device.PulledLayoutMaterialPerDraw : device.PulledLayout;
							var pipelineKey = new MaterialObjectCache.Key( m, variant, pulledLayout, targetColor, depth, samples, depthOnly, true, Normals: hasNormals, Tools: (int)toolsPass, Stencil: (int)stencil );
							var materialObject = cache.Get( pipelineKey, immediate: false, (device, pulledLayout, pipelineKey, perDraw), static ( s, l ) => s.device.Pipeline( s.pipelineKey.Variant, s.pulledLayout, s.pipelineKey.Color, s.pipelineKey.Depth, s.pipelineKey.Samples, s.pipelineKey.DepthOnly, l.Sets, s.perDraw, normals: s.pipelineKey.Normals, tools: (ToolsPass)s.pipelineKey.Tools, stencil: (OverlayStencil)s.pipelineKey.Stencil ) );
							if ( Gpu.IsReady( materialObject.Pipeline ) )
							{
								readyGpuDrivenStandIns.Add( readyKey );
							}
							else
							{
#pragma warning disable CA2000 // The device keeps it with the material
								if ( !cache.Fallback( materialObject.Pipeline ).IsValid && device.CompilingStandInFor( m ) is not null )
#pragma warning restore CA2000
								{
									LeftCpuDriven( shader, mode, "pipeline compiling" );
									continue;
								}
							}
						}
					}
				}

				var bucket = FindBucket( variant, batch.ObjectAttributes, lastKey, depthOnly, noColor, pixelMaterial, m, mode, stencil, batch.Skinned, batch.OwnAttributes );
				bucket.Batches.Add( (pooled.IndexPageSlot, i) );
				bucket.Commands += batch.Count;
				totalCommands += batch.Count;
				totalIssued += IssuedCommands( batch );

				// A mesh draw's instances are its fragments, each with its own transform slot; an aggregate's need theirs in order
				var fragmentCount = FragmentCount( batch );
				gpuCull &= fragmentCount > 0 && (batch.Instances || batch.Owner is ResidentMeshes || transforms.InstanceSlot( batch.FirstInstance + fragmentCount - 1 ) == transforms.InstanceSlot( batch.FirstInstance ) + fragmentCount - 1);
				bucket.Fragments += fragmentCount;
				CountMeshletChunks( bucket, batch, fragmentCount, pooled.IndexFormat, cull is { Shadow: true } );
				totalFragments += fragmentCount;
			}

			if ( vertexCacheWas is { } was ) attributes.SetCombo( VertexAnimationCombo, was );
			if ( idsCombo ) attributes.SetCombo( BorealisIdsCombo, 0 );
			SetObjectAttributes( null );
			if ( plan is null && prefix == batches.Length ) prefixBuckets = gpuDrivenBucketCount;
			if ( gpuDrivenBucketCount == 0 ) return true;
			if ( plan is not null && !gpuCull ) return false;
			if ( Census ) CensusBuckets( batches );

			if ( gpuCull )
			{
				var culled = DrawGpuCulled( shaderMode, batches, transforms, cull.Value, totalFragments, color, depth, samples, depthBias, slopeScaledDepthBias, resolver, drawn, plan, prefix, pendingPrefix ? 0 : prefixBuckets, minimal );
				if ( culled is null )
				{
					// Only the GPU picks resident mesh LODs. Split before falling back to the CPU, without caching a partial plan.
					var part = cull.Value with { Plan = null, PlanBatches = 0 };
					if ( batches.Length == 1 )
					{
						if ( !minimal && batches[0].Owner is ResidentMeshes )
							DrawBucketed( shaderMode, batches, args, transforms, depthBias, slopeScaledDepthBias, drawn, part, null, 0, minimal: true );
						return true;
					}

					var mid = batches.Length / 2;
					var counted = GpuCountedBatches;
					DrawBucketed( shaderMode, batches[..mid], args, transforms, depthBias, slopeScaledDepthBias, drawn[..mid], part, null, 0 );
					// The caller can only skip a contiguous prefix of GPU-counted batches.
					if ( GpuCountedBatches != counted + mid ) part.StatsSlot = 0;
					DrawBucketed( shaderMode, batches[mid..], args, transforms, depthBias, slopeScaledDepthBias, drawn[mid..], part, null, 0 );
					return true;
				}
				if ( culled.Value && CountsOnDevice( cull.Value ) ) GpuCountedBatches += batches.Length;
				TimeGpuDriven( start, drawn, totalFragments );
				return true;
			}

			if ( !EnsureScope() ) return true;

			// One region this frame for every instance record (8 bytes) and command (20 bytes): a mesh draw's instances are one
			// command, an aggregate's fragments one each
			var instanceBytes = totalCommands * GpuDrivenTables.InstanceStride;
			var commandBase = (instanceBytes + 15) & ~15;
			var frameBytes = commandBase + totalIssued * GpuDrivenTables.CommandStride;
			var (frameBuffer, frameSlot, frameOffset) = tables.Allocate( frameBytes );
			var data = Gpu.Map( frameBuffer ).Slice( (int)frameOffset, frameBytes );
			var firstInstance = (uint)(frameOffset / GpuDrivenTables.InstanceStride);
			var instances = MemoryMarshal.Cast<byte, InstanceRecord>( data[..instanceBytes] );
			var commands = MemoryMarshal.Cast<byte, GpuBuffer.IndirectDrawIndexedArguments>( data.Slice( commandBase, totalIssued * GpuDrivenTables.CommandStride ) );

			// The tables' slots as the draws bind them: read again before a run is drawn when a table grew since (a record appended
			// for this call is past the end of the buffer at the slot read before)
			var generation = tables.Generation;
			SetTableSlots( tables, frameSlot, (uint)frameOffset - firstInstance * 4 );

			var written = 0;
			var issued = 0;
			for ( int b = 0; b < gpuDrivenBucketCount; b++ )
			{
				var bucket = gpuDrivenBuckets[b];

				// A bucket's one material, where it has one, is an object attribute: another bucket's moves a dynamic offset
				SetObjectAttributes( bucket.Own ?? (bucket.PixelMaterial != 0 ? device.GpuDrivenMaterialParameters( bucket.PixelMaterial ) : null), bucket.Attributes );
				NextPassState( cache );
				resolver.Begin( passEpoch );

				// The records, and each batch's commands, by index page
				var currentPage = default( BufferHandle );
				var currentFormat = IndexFormat.UInt16;
				var runStart = issued;
				var bound = false;

				bucket.Batches.Sort( static ( a, b ) => a.Page != b.Page ? a.Page.CompareTo( b.Page ) : a.Batch.CompareTo( b.Batch ) );
				foreach ( var (_, index) in bucket.Batches )
				{
					ref readonly var batch = ref batches[index];

					// Resident meshes draw only where the GPU picks their LOD: left undrawn here
					if ( batch.Owner is ResidentMeshes ) continue;

					var material = batch.Material;
					var geometry = GeometryOf( batch );
					var pooled = geometry.Pooled.Value;

					var (vertexMaterial, pixelMaterial) = Records( tables, bucket, material, geometry.UncompressedTangentFrame );
					var flags = (geometry.UncompressedTangentFrame ? 1u : 0u) | batchLighting[index] << 8;

					if ( pooled.IndexPage != currentPage )
					{
						if ( issued > runStart )
						{
							RebindIfGrown( tables, ref generation, ref bound, frameSlot, (uint)frameOffset - firstInstance * 4, cache, resolver );
							DrawRun( ref bound, bucket, color, depth, samples, depthBias, slopeScaledDepthBias, resolver, currentPage, currentFormat, frameBuffer, frameOffset + commandBase + runStart * GpuDrivenTables.CommandStride, issued - runStart );
						}

						currentPage = pooled.IndexPage;
						currentFormat = pooled.IndexFormat;
						runStart = issued;
					}

					// A mesh draw's instances: one draw record and one command drawing them all, each instance reading its own
					// record (the command's first instance onwards), as its CPU-driven instanced draw is one draw
					if ( batch.Instances && batch.Owner is null )
					{
						var arg = InstanceArguments( batch, geometry, 0 );
						var firstIndex = pooled.FirstIndex + arg.FirstIndex;
						var draw = tables.Draw( pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, firstIndex, arg.IndexCount, arg.BaseVertex, pooled.IndexPageSlot );
						commands[issued++] = new GpuBuffer.IndirectDrawIndexedArguments
						{
							IndexCount = arg.IndexCount,
							InstanceCount = (uint)batch.Count,
							FirstIndex = firstIndex,
							BaseVertex = arg.BaseVertex,
							FirstInstance = firstInstance + (uint)written,
						};

						for ( int f = 0; f < batch.Count; f++ )
						{
							var instance = batch.FirstInstance + f;
							instances[written++] = new InstanceRecord { Transform = (uint)(batch.DirectSlots ? (batch.SameSlot ? batch.FirstInstance : instance) : transforms.InstanceSlot( instance )), Draw = draw };
						}

						drawn[index] = true;
						continue;
					}

					// Hold the owner's draw lock throughout the fragment loop, including transform lookups and writes
					// to the instance and indirect command buffers.
					var owned = batch.Owner is null ? null : tables.DrawsOf( batch.Owner, pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, pooled.IndexPageSlot );
					var ownedTaken = false;
					try
					{
						if ( owned is not null ) System.Threading.Monitor.Enter( owned, ref ownedTaken );

						for ( int f = 0; f < batch.Count; f++ )
						{
							var arg = batch.Instances ? InstanceArguments( batch, geometry, f ) : args[batch.FirstArg + f];
							var firstIndex = pooled.FirstIndex + arg.FirstIndex;
							uint draw;
							if ( owned is null )
							{
								draw = tables.Draw( pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, firstIndex, arg.IndexCount, arg.BaseVertex, pooled.IndexPageSlot );
							}
							else
							{
								var slot = (int)arg.FirstInstance;
								if ( slot >= owned.Draws.Length ) Array.Resize( ref owned.Draws, Math.Max( slot + 1, owned.Draws.Length * 2 ) );

								ref var entry = ref owned.Draws[slot];
								if ( entry.IndexCount != arg.IndexCount || entry.FirstIndex != firstIndex || entry.BaseVertex != arg.BaseVertex )
									entry = new GpuDrivenTables.OwnerDraw( firstIndex, arg.IndexCount, arg.BaseVertex, tables.Draw( pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, firstIndex, arg.IndexCount, arg.BaseVertex, pooled.IndexPageSlot ) );
								draw = entry.Draw;
							}

							var instance = batch.FirstInstance + (int)arg.FirstInstance;
							instances[written] = new InstanceRecord { Transform = (uint)(batch.DirectSlots ? (batch.SameSlot ? batch.FirstInstance : instance) : transforms.InstanceSlot( instance )), Draw = draw };
							commands[issued++] = new GpuBuffer.IndirectDrawIndexedArguments
							{
								IndexCount = arg.IndexCount,
								InstanceCount = 1,
								FirstIndex = firstIndex,
								BaseVertex = arg.BaseVertex,
								FirstInstance = firstInstance + (uint)written,
							};
							written++;
						}
					}
					finally
					{
						if ( ownedTaken ) System.Threading.Monitor.Exit( owned );
					}

					drawn[index] = true;
				}

				if ( issued > runStart )
				{
					RebindIfGrown( tables, ref generation, ref bound, frameSlot, (uint)frameOffset - firstInstance * 4, cache, resolver );
					DrawRun( ref bound, bucket, color, depth, samples, depthBias, slopeScaledDepthBias, resolver, currentPage, currentFormat, frameBuffer, frameOffset + commandBase + runStart * GpuDrivenTables.CommandStride, issued - runStart );
				}

				bucket.Batches.Clear();
			}

			SetObjectAttributes( null );
			r.Binder = null;
			TimeGpuDriven( start, drawn, written, issued );
			return true;
		}
		finally
		{
			// The context's own buckets again, keeping any made beyond them while a plan's were in the list
			if ( plan is not null )
			{
				for ( int i = prefixBuckets + ownBuckets.Count; i < combinedBuckets.Count; i++ ) ownBuckets.Add( combinedBuckets[i] );
				combinedBuckets.Clear();
				gpuDrivenBuckets = ownBuckets;
			}
		}
	}

	static readonly StringToken VertexAnimationCombo = new( "D_CS_VERTEX_ANIMATION" );
	static readonly StringToken BorealisIdsCombo = new( "D_BOREALIS_IDS" );

	/// <summary>The GPU-driven constants with the tables' slots as they are now.</summary>
	void SetTableSlots( GpuDrivenTables tables, int frameSlot, uint vertexBases )
	{
		var slots = tables.Slots;
		SetConstants( GpuDrivenConstantsName, new GpuDrivenConstants { Instances = (uint)frameSlot, Draws = (uint)slots.Draws, Geometry = (uint)slots.Geometry, Materials = (uint)slots.Materials, VertexBases = vertexBases, Lighting = (uint)slots.Lighting } );
	}

	/// <summary>A table grew since <paramref name="generation"/>: the constants take the new slots, and the bucket binds again with them.</summary>
	void RebindIfGrown( GpuDrivenTables tables, ref int generation, ref bool bound, int frameSlot, uint vertexBases, MaterialObjectCache cache, PassResolver resolver )
	{
		if ( tables.Generation == generation ) return;
		generation = tables.Generation;
		SetTableSlots( tables, frameSlot, vertexBases );
		NextPassState( cache );
		resolver.Begin( passEpoch );
		bound = false;
	}

	/// <summary>What a batch draws from: its draw's geometry, or its vertex-cache form for a skinned draw from the cache.</summary>
	static DrawGeometry GeometryOf( in GpuDrivenBatch batch ) => GeometryOf( batch, (IBackendGeometry)batch.Mesh.Geometry );

	static DrawGeometry GeometryOf( in GpuDrivenBatch batch, IBackendGeometry source )
	{
		// A draw from the cache without its cache geometry (past what vertex ids count) has none: its plain geometry has no
		// TEXCOORD14 and 15, so every vertex would read the cache's first
		if ( batch.VertexCache ) return source is ISkinnedGeometry skinned && skinned.VertexCacheFor( batch.Draw.Mesh, batch.Draw.DrawCall ) is { } cache ? cache.Geometry : default;
		return source.For( batch.Draw.Mesh, batch.Draw.DrawCall );
	}

	/// <summary>
	/// Disable listing before choosing the plan key if one workgroup per fragment would exceed the dispatch limit.
	/// </summary>
	bool unlisted;

	static bool FragmentsOver( ReadOnlySpan<GpuDrivenBatch> batches, int limit )
	{
		long fragments = 0;
		foreach ( ref readonly var batch in batches )
		{
			fragments += FragmentCount( batch );
			if ( fragments > limit ) return true;
		}
		return false;
	}

	/// <summary>The indirect commands an unculled call draws a batch with: a mesh draw's instances one, an aggregate's fragments one each.</summary>
	static int IssuedCommands( in GpuDrivenBatch batch ) => batch.Instances && batch.Owner is null ? 1 : batch.Count;

	static int FragmentCount( in GpuDrivenBatch batch ) => batch.Instances ? batch.Count : batch.Owner switch
	{
		AggregateObject aggregate => aggregate.Fragments.Length,
		ResidentMeshes meshes => meshes.Count,
		_ => 0,
	};

	/// <summary>Instance <paramref name="instance"/> of a mesh draw's batch, as the arguments an aggregate's fragment has.</summary>
	static GpuBuffer.IndirectDrawIndexedArguments InstanceArguments( in GpuDrivenBatch batch, in DrawGeometry geometry, int instance ) => new()
	{
		IndexCount = (uint)batch.Draw.IndexCount,
		InstanceCount = 1,
		FirstIndex = (uint)batch.Draw.StartIndex,
		BaseVertex = geometry.BaseVertex,
		FirstInstance = (uint)instance,
	};

	/// <summary>
	/// Charge the call's elapsed time to its first bind. Each index page beyond a bucket's first counts as another
	/// draw. Its indirect draws are an unculled call's commands as written (<c>issued</c>: a mesh draw's instances one,
	/// resident meshes none), or with -1 a culled call's buckets' fragments.
	/// </summary>
	void TimeGpuDriven( long start, Span<bool> drawn, int commands, int issued = -1 )
	{
		if ( device.TimeDraws )
		{
			var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
			for ( int b = 0; b < gpuDrivenBucketCount; b++ )
			{
				device.DrawTimes.Add( b == 0 ? ticks : 0, bind: true, drawn: true );
				if ( issued < 0 ) device.DrawTimes.AddIndirect( gpuDrivenBuckets[b].Commands );
			}

			if ( issued >= 0 ) device.DrawTimes.AddIndirect( issued );
			for ( int i = gpuDrivenBucketCount; i < gpuDrivenRuns; i++ ) device.DrawTimes.Add( 0, bind: false, drawn: true );

			var drawnBatches = 0;
			foreach ( var d in drawn ) drawnBatches += d ? 1 : 0;
			device.DrawTimes.AddGpuDriven( drawnBatches, gpuDrivenBucketCount, gpuDrivenRuns, commands );
		}

		gpuDrivenRuns = 0;
	}

	ShaderFile CullShader => device.GpuDrivenCullShader;

	/// <summary>Skip every cull's dispatch, as one is while its pipeline is made (tests).</summary>
	internal static bool SkipCullsForTests { get; set; }

	/// <summary>
	/// Split culls at this size. Tests lower the threshold, but a single resident mesh batch still needs its LOD cull.
	/// </summary>
	internal static long MaxCullRegionBytes { get; set; } = CullAllocationLimit;

	// Offsets are ints and the allocator rounds chunks up to a power of two.
	const long CullAllocationLimit = 1L << 30;

	ShaderDrawer cullDrawer;
	ShaderAttributes cullAttributes;
	byte[] cullConstants;
	readonly List<(int Bucket, BufferHandle Page, IndexFormat Format, int First, int Count)> cullRuns = new();

	static class CullAttribute
	{
		public static readonly int Frame = AttributeIds.Of( "BorealisCullFrame" );
		public static readonly int Stats = AttributeIds.Of( "BorealisCullStats" );
		public static readonly int Levels = AttributeIds.Of( "BorealisCullLevels" );
		public static readonly int LodFade = AttributeIds.Of( LodFadeAttribute );
		public static readonly int Stamps = AttributeIds.Of( "BorealisCullStamps" );
		public static readonly int Mask = AttributeIds.Of( "BorealisCullMask" );
		public static readonly int Compacted = AttributeIds.Of( "BorealisCullCompacted" );
		public static readonly int HiZVisible = AttributeIds.Of( "BorealisHiZVisible" );
		public static readonly int MeshletStamps = AttributeIds.Of( "BorealisMeshletStamps" );
		public static readonly int MeshletCompacted = AttributeIds.Of( "BorealisMeshletCompacted" );
		public static readonly int MeshletCompacted16 = AttributeIds.Of( "BorealisMeshletCompacted16" );
		public static readonly int CullConstants = AttributeIds.Of( "BorealisGpuDrivenCull_t" );
		public static readonly int Ids = AttributeIds.Of( "BorealisIds" );
		public static readonly int Msaa = AttributeIds.Of( "D_MSAA" );
		public static readonly int MarkConstants = AttributeIds.Of( "BorealisGpuDrivenMark_t" );
		public static readonly int Dirty = AttributeIds.Of( "BorealisCullMaskDirty" );
		public static readonly int MaskClear = AttributeIds.Of( "D_MASK_CLEAR" );
	}

	const int CullViewBytes = CullViewRecord.Size;

	/// <summary>
	/// Mesh bounds precede the instance slots as two padded vectors. A nonzero fourth centre word disables
	/// receiver-mask testing for deforming meshes.
	/// </summary>
	const int InstanceBoxWords = 8;
	const int CullBatchBytes = BatchRecord.Size;

	/// <summary>
	/// Skip both phases of Hi-Z testing when the object opts out or its material can move vertices beyond their bounds.
	/// </summary>
	internal const uint BatchNoHiZ = 0x80000000u;

	/// <summary>
	/// Draw the whole fragment if the shader moves vertices beyond its meshlet bounds. Pair this flag with
	/// <see cref="BatchNoHiZ"/>.
	/// </summary>
	internal const uint BatchWhole = 0x40000000u;

	/// <summary>A batch record's vertex stride (its flags from bit 8) is below this, leaving its top bits to <see cref="BatchNoHiZ"/> and <see cref="BatchWhole"/>.</summary>
	internal const uint MaxBatchStride = 1u << 22;

	/// <summary>
	/// Deformed vertices can leave fragment and meshlet bounds. A recompiling surface continues to use its last
	/// compiled program.
	/// </summary>
	internal static bool MovesVertices( GpuMaterial material, bool surfaceDisplaces ) => surfaceDisplaces || material is not null && MovesVerticesKnown( material );

	/// <summary>
	/// Upload the view and one batch record per batch. The cull shader reads cached fragment bounds and emits instance
	/// records and indirect commands for the pass. Returns null if the call needs splitting.
	/// </summary>
	bool? DrawGpuCulled( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> batches, TransformBuffer transforms, in GpuDrivenCull cull, int totalFragments, Format color, Format depth, int samples, int depthBias, float slopeScaledDepthBias, PassResolver resolver, Span<bool> drawn, GpuDrivenPlan plan, int prefix, int prefixBuckets, bool minimal )
	{
		var tables = device.GpuDrivenTables;
		var cache = device.MaterialCache;
		var r = recording;

		// A plan's buckets have its records; the rest have their batches
		var batchCount = plan is not null ? plan.BatchRecords.Length / (CullBatchBytes / 4) : 0;
		var instanceFragments = 0;
		var prefixRecords = 0;
		var canKeep = plan is null && prefixBuckets > 0 && cull.Plan is not null && UsesPlans;

		// Store mesh bounds ahead of the instance slots for receiver-mask and Hi-Z tests. The cull shader transforms
		// the bounds per instance.
		var masked = ReceiverMaskSlot( cull ) >= 0;
		var boxes = masked || !cull.Shadow && device.HiZOcclusion;
		// Only aggregates can list meshlets during the ID prepass. A cached prefix that can do
		// so already has compacted runs (or a task run) reserved for them.
		var prepassCandidate = plan is { CompactUsed: > 0 };
		for ( int b = plan is not null ? prefixBuckets : 0; b < gpuDrivenBucketCount; b++ )
		{
			batchCount += gpuDrivenBuckets[b].Batches.Count;
			if ( canKeep && b < prefixBuckets )
			{
				// Each kept bucket needs a first batch for its material and attribute checks.
				canKeep = gpuDrivenBuckets[b].Batches.Count > 0;
				prefixRecords = batchCount;
			}
			foreach ( var (_, index) in gpuDrivenBuckets[b].Batches )
			{
				if ( batches[index].Instances ) instanceFragments += batches[index].Count + (boxes ? InstanceBoxWords : 0);
				else prepassCandidate |= batches[index].Owner is AggregateObject;
			}
		}

		// The visibility-driven forward pass: the view's ids and lists, compacting only
		var (compact, shaders, visibility, ids, lists) = CullState( cull );
		// Without lists or Hi-Z, even a full 24-bit range of mesh transform slots fits in one region.
		if ( minimal ) lists = false;
		var meshlets = !minimal && compact && (!ids || prepassCandidate) && MeshletsFor( cull, ids );
		var meshTasks = meshlets && MeshTasksNow( cull, compact, ids, visibility );
		var listing = lists || meshlets;

		// The view and per-batch inputs precede the per-fragment outputs. Compacted slots follow the ordinary
		// instance records and commands.
		var slotCount = totalFragments;
		if ( listing )
		{
			slotCount += plan?.CompactUsed ?? 0;
			for ( int b = plan is not null ? prefixBuckets : 0; b < gpuDrivenBucketCount; b++ )
			{
				var (slots32, slots16) = CompactSlots( gpuDrivenBuckets[b], meshlets, lists );
				slotCount += slots32 + slots16;
			}
		}

		var hiz = !minimal && !meshTasks && ids && HiZFor( cull, visibility, totalFragments );
		var hizFirstSlot = hiz ? slotCount : 0;
		slotCount += hizFirstSlot;

		// At most a multi-draw per batch (a run per index page, each with a batch at least), and two more per bucket: its
		// compacted triangles and their 16-bit meshlets, or its task run and tail
		var runCapacity = batchCount + 2 * gpuDrivenBucketCount;
		var runsOffset = CullViewBytes + batchCount * CullBatchBytes;
		var transformSlotsOffset = (runsOffset + (compact ? runCapacity * MultiDraw.Size : 0) + 15) & ~15;
		var filter = cull.Filter != ResidentFilter.None && !listing;
		var movedOffset = transformSlotsOffset + ((instanceFragments * 4 + 15) & ~15);
		var listedOffset = movedOffset + (filter ? (totalFragments * 4 + 15) & ~15 : 0);
		var instancesAt = listedOffset + (listing ? ListedArguments.Size + (long)totalFragments * ListedFragment.Size : 0);
		var fragmentsAt = instancesAt + (long)slotCount * GpuDrivenTables.InstanceStride;
		var commandsAt = (fragmentsAt + (ids ? slotCount * 4L : 0) + 15) & ~15L;
		var bytes = commandsAt + (long)slotCount * GpuDrivenTables.CommandStride;

		// A prepass culled in two phases: the Hi-Z tail after the rest
		var hizAt = (bytes + 15) & ~15L;
		if ( hiz ) bytes = hizAt + HiZHeadBytes( runCapacity * MultiDraw.Size ) + (long)totalFragments * HiZCandidate.Size;
		if ( bytes > (minimal ? CullAllocationLimit : MaxCullRegionBytes) )
		{
			Gpu.Breadcrumb( "call's cull region too big, MiB asked:", bytes >> 20 );
			drawn.Clear();
			return null;
		}

		var (instanceOffset, fragmentOffset, commandOffset, hizTail, frameBytes) = ((int)instancesAt, (int)fragmentsAt, (int)commandsAt, (int)hizAt, (int)bytes);
		var deviceRegion = DeviceCullRegions;
		if ( !deviceRegion ) System.Threading.Interlocked.Increment( ref device.HostCullRegions );
		var (frameBuffer, frameSlot, frameOffset) = deviceRegion ? tables.AllocateDeviceCull( frameBytes ) : tables.Allocate( frameBytes );
		var headBytes = listedOffset + (listing ? ListedArguments.Size : 0);
		// Keep all CPU inputs before the GPU-written list entries so one copy stages them together.
		var hizHeadBytes = hiz ? HiZHeadBytes( runCapacity * MultiDraw.Size ) : 0;
		var upload = deviceRegion ? r.List.AllocateUpload( headBytes + hizHeadBytes, 16 ) : default;
		var data = deviceRegion ? upload.Data : Gpu.Map( frameBuffer ).Slice( (int)frameOffset, frameBytes );
		var firstInstance = (uint)((frameOffset + instanceOffset) / GpuDrivenTables.InstanceStride);
		// A new bucket can still turn out to be ineligible, for example because the material
		// can't write IDs. Wait until the first meshlet bucket unless the prefix needs it.
		var (compacted, compacted16) = lists ? (visibility.Compacted, default) : meshlets && plan is { CompactUsed: > 0 } ? MeshletCompacted( visibility ) : default;

		if ( listing )
		{
			// The compaction's dispatch: a group per listed fragment, counted up by the culling (the meshlet passes: a group
			// per chunk of each), and where its entries start past the arguments
			MemoryMarshal.Write( data.Slice( listedOffset, ListedArguments.Size ), new ListedArguments { GroupsX = 0, GroupsY = 1, GroupsZ = 1, Entries = 0 } );
		}
		var batchRecords = MemoryMarshal.Cast<byte, uint>( data.Slice( CullViewBytes, batchCount * CullBatchBytes ) );
		var transformSlots = MemoryMarshal.Cast<byte, uint>( data.Slice( transformSlotsOffset, instanceFragments * 4 ) );
		var slotsWritten = 0;
		var movedTarget = MemoryMarshal.Cast<byte, uint>( data.Slice( movedOffset, filter ? totalFragments * 4 : 0 ) );
		var movedBase = (uint)(frameOffset + movedOffset);
		var movedWritten = 0;

		// Each batch's record and its fragments' slots, bucket by bucket and page by page, and the multi-draws they make; a
		// batch drawn as it was last frame takes its records from the view's memo
		var memo = device.GpuDrivenRecordMemo && cull.View is not null ? device.RecordMemosFor( cull.View ).For( shaderMode.Value, r.Color is null, ids, lists ) : null;
		var memoTaken = false;
		var memoHits = 0;
		GpuDrivenRecordMemo.Slot unkept = default;
		var written = plan?.Written ?? 0;
		var compactWritten = totalFragments + (plan?.CompactUsed ?? 0);
		var record = plan is not null ? plan.BatchRecords.Length / (CullBatchBytes / 4) : 0;

		// Keep the resident prefix first so its records and multi-draws form contiguous ranges. Ordered calls use
		// stable per-fragment slots.
		var checks = canKeep && (compact || cull.KeepsOrder) ? new (GpuMaterial, ShaderParameters, ShaderVariant, int, int)[prefixBuckets] : null;

		// Write the resident prefix into the plan's own array, then upload it once. Reading records
		// or moved words back from uncached mapped memory can take milliseconds on large maps.
		var keptRecords = checks is not null ? new uint[prefixRecords * (CullBatchBytes / 4)] : null;
		var cullBatches = MemoryMarshal.Cast<uint, BatchRecord>( keptRecords is not null ? keptRecords.AsSpan() : batchRecords );
		var movedScratch = checks is not null && filter ? ArrayPool<uint>.Shared.Rent( totalFragments ) : null;
		var movedWords = movedScratch is not null ? movedScratch.AsSpan( 0, totalFragments ) : movedTarget;
		var (prefixWritten, prefixCompact, prefixRuns) = (0, 0, 0);
		try
		{
			if ( memo is not null ) System.Threading.Monitor.TryEnter( memo, ref memoTaken );
			cullRuns.Clear();
			if ( plan is not null )
			{
				// The plan's records and multi-draws, as the call that made it wrote them
				plan.BatchRecords.CopyTo( batchRecords );
				cullRuns.AddRange( plan.Runs );

				// A resident filter's moved words, which its records' sixth word finds
				if ( filter && plan.Moved is { } moved )
				{
					moved.CopyTo( movedWords );
					movedWritten = moved.Length;
					for ( int i = 0; i < plan.MovedAt.Length; i++ )
					{
						if ( plan.MovedAt[i] >= 0 ) cullBatches[i].Moved = movedBase + (uint)plan.MovedAt[i] * 4;
					}
				}

				// Forward's compacted triangles come from this frame's compacted buffer, which turns over each frame, after
				// this call's own slots; a meshlet call's 16-bit runs from its 16-bit buffer
				for ( int i = 0; i < cullRuns.Count; i++ )
				{
					if ( plan.Compacted[i] ) cullRuns[i] = cullRuns[i] with { Page = cullRuns[i].Format == IndexFormat.UInt16 && compacted16.IsValid ? compacted16 : compacted, First = cullRuns[i].First - plan.CompactBase + totalFragments };
				}

				// The ids shader, which this context may not have made yet
				if ( ids && shaders.Ids is not null ) idsShaderVariant ??= Variant( shaders.Ids, "Default" );
			}

			for ( int b = plan is null ? 0 : prefixBuckets; b < gpuDrivenBucketCount; b++ )
			{
				var bucket = gpuDrivenBuckets[b];
				SetObjectAttributes( bucket.Own, bucket.Attributes );
				NextPassState( cache );

				// An opaque depth pass without a pixel shader can use the ID shader only when its vertices need
				// positions alone.
				var ownPixel = bucket.Surface is not null ? bucket.Surface.Pass.Pixel is not null : bucket.Variant.Pixel?.Bytecode is not null && bucket.Variant.Pixel.GpuDriven;
				if ( ids && !ownPixel && shaders.Ids is not null ) idsShaderVariant ??= Variant( shaders.Ids, "Default" );
				bucket.IdsShader = ids && !ownPixel && !bucket.Skinned && (bucket.CpuDriven is not null || bucket.SurfacePositionsOnly) && shaders.Ids is not null && idsShaderVariant is not null;
				// Not a cut-out whose colour biases its depth: drawn unbiased here, its colour keeps its own depth test and coverage,
				// so it draws whole in forward rather than only the triangles its ids kept
				bucket.Ids = ids && (ownPixel || bucket.IdsShader) && !(bucket.Surface is not null && bucket.SurfaceState.AlphaTest && SurfaceProgram.HasDepthBias( bucket.SurfaceState ));
				var bucketLists = lists && !bucket.DepthOnly;

				// Shadow meshlet bounds are valid for depth-only buckets that read positions alone. Static mesh draws
				// request meshlets here, while aggregate draws request them when writing their records.
				bucket.ShadowMeshlets = meshlets && !ids && bucket.CpuDriven is not null && !bucket.Skinned;
				var withMeshlets = false;
				foreach ( var (_, index) in bucket.Batches )
				{
					if ( !bucket.ShadowMeshlets ) break;
					ref readonly var batch = ref batches[index];
					var geometry = GeometryOf( batch );
					if ( !ReadsOnlyPositions( bucket.CpuDriven, geometry.Layout ) ) bucket.ShadowMeshlets = false;
					if ( batch.Owner is AggregateObject && !batch.Instances ) withMeshlets = true;
					else if ( batch.Mesh.Geometry is BackendModel model && geometry.Pooled is { } pooledMesh )
					{
						RequestMeshlets( device.MeshletStore, pooledMesh, model, batch.Draw, geometry.BaseVertex );
						withMeshlets = true;
					}
				}

				bucket.ShadowMeshlets &= withMeshlets;

				var currentPage = default( BufferHandle );
				var currentFormat = IndexFormat.UInt16;
				var runStart = written;

				bucket.Batches.Sort( static ( a, b ) => a.Page != b.Page ? a.Page.CompareTo( b.Page ) : a.Batch.CompareTo( b.Batch ) );
				var aggregateFragments = 0;
				foreach ( var (_, index) in bucket.Batches )
				{
					if ( !bucket.Ids ) break;
					ref readonly var batch = ref batches[index];
					if ( !batch.Instances && batch.Owner is AggregateObject aggregate ) aggregateFragments += aggregate.Fragments.Length;
					if ( bucket.IdsShader && bucket.CpuDriven is not null && !ReadsOnlyPositions( bucket.CpuDriven, GeometryOf( batch ).Layout ) )
						bucket.Ids = bucket.IdsShader = false;
					if ( aggregateFragments > 0 && !bucket.IdsShader ) break;
				}

				bucket.PrepassMeshlets = meshlets && bucket.Ids && aggregateFragments > 0;
				if ( (bucket.PrepassMeshlets || bucket.ShadowMeshlets) && !compacted.IsValid )
					(compacted, compacted16) = MeshletCompacted( visibility );
				var bucketCompact = bucketLists || bucket.PrepassMeshlets || bucket.ShadowMeshlets;

				// Its meshlets culled and drawn by task and mesh shaders: a task group per listed fragment, as many as a task draw takes
				bucket.MeshTasks = meshTasks && bucket.PrepassMeshlets && bucket.IdsShader && aggregateFragments <= MaxTaskGroups;

				// What its stages' material records read of the attributes: the same for each of its batches. A depth-only
				// bucket has a pixel record only when it draws ids with its own pixel shader, which its depth pass strips
				var pixelRecord = !bucket.DepthOnly || bucket.Ids && !bucket.IdsShader;
				var vertexAttributes = bucket.Surface is null && bucket.Variant.Vertex is { } vertexStage ? AttributeHash( vertexStage ) : 0;
				var pixelAttributes = bucket.Surface is null && pixelRecord && bucket.Variant.Pixel is { } pixelStage ? AttributeHash( pixelStage ) : 0;
				var stages = (object)bucket.Surface ?? bucket.Variant;

				// What a plan of this call checks of the bucket before it's used again
				if ( checks is not null && b < prefixBuckets )
				{
					checks[b] = (batches[bucket.Batches[0].Batch].Material, batches[bucket.Batches[0].Batch].ObjectAttributes, bucket.Variant, vertexAttributes, pixelAttributes);
				}

				foreach ( var (_, index) in bucket.Batches )
				{
					ref readonly var batch = ref batches[index];
					var material = batch.Material;
					var geometry = GeometryOf( batch );
					var pooled = geometry.Pooled.Value;
					var flags = (geometry.UncompressedTangentFrame ? 1u : 0u) | (pooled.IndexFormat == IndexFormat.UInt32 ? 2u : 0u) | batchLighting[index] << 8;

					// The ids shader draws from a mesh's positions-only record (code-made meshes have one) when the vertex shader reads nothing
					// else these vertices have
					var positions = bucket.CpuDriven is not null && bucket.IdsShader && pooled.PositionsRecord != 0;

					if ( pooled.IndexPage != currentPage )
					{
						if ( written > runStart ) cullRuns.Add( (b, currentPage, currentFormat, runStart, written - runStart) );
						currentPage = pooled.IndexPage;
						currentFormat = pooled.IndexFormat;
						runStart = written;
					}

					ref var cullBatch = ref cullBatches[record];
					var hiZFlags = HiZFlags( batch, bucket.Surface is not null && !bucket.SurfacePositionsOnly );
					uint visibilityFirst, vertexBase, kind;
					int fragmentCount;
					if ( batch.Instances )
					{
						// A mesh draw's instances: its draw record, and each instance's transform slot in the frame's region; the
						// caller culled them, and each has a run of vertex bits of its own, a stride apart, made for this frame
						if ( positions && ReadsOnlyPositions( bucket.CpuDriven, geometry.Layout ) ) pooled = pooled with { GeometryRecord = pooled.PositionsRecord };
						var (vertexMaterial, pixelMaterial) = Records( tables, bucket, material, geometry.UncompressedTangentFrame, vertexAttributes, pixelAttributes );
						fragmentCount = batch.Count;
						cullBatch.First = tables.Draw( pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, pooled.FirstIndex + (uint)batch.Draw.StartIndex, (uint)batch.Draw.IndexCount, geometry.BaseVertex, pooled.IndexPageSlot );
						if ( boxes )
						{
							var bounds = batch.Mesh.Bounds;
							var center = bounds.Center;
							var extents = bounds.Size * 0.5f;
							var box = transformSlots.Slice( slotsWritten, InstanceBoxWords );
							var deforms = batch.Skinned || batch.VertexCache || batch.DirectSlots;
							(box[0], box[1], box[2], box[3]) = (BitConverter.SingleToUInt32Bits( center.x ), BitConverter.SingleToUInt32Bits( center.y ), BitConverter.SingleToUInt32Bits( center.z ), deforms ? 1u : 0u);
							(box[4], box[5], box[6], box[7]) = (BitConverter.SingleToUInt32Bits( extents.x ), BitConverter.SingleToUInt32Bits( extents.y ), BitConverter.SingleToUInt32Bits( extents.z ), 0);
							slotsWritten += InstanceBoxWords;
						}

						cullBatch.Transform = (uint)(frameOffset + transformSlotsOffset + slotsWritten * 4);
						for ( int k = 0; k < fragmentCount; k++ ) transformSlots[slotsWritten++] = (uint)(batch.DirectSlots ? batch.FirstInstance + (batch.SameSlot ? 0 : k) : transforms.InstanceSlot( batch.FirstInstance + k ));

						var stride = (uint)pooled.VertexCount;
						(visibilityFirst, vertexBase) = visibility is not null && stride < MaxBatchStride
							? tables.FrameVisibility( (batch.FirstInstance, batch.Mesh, batch.Draw.Mesh, batch.Draw.DrawCall), fragmentCount, pooled.VertexCount )
							: (GpuDrivenTables.NoVisibility, GpuDrivenTables.NoVisibility);
						kind = 4u | stride << 8;
					}
					else if ( batch.Owner is ResidentMeshes meshes )
					{
						// Resident meshes: their group's records (a header with the model's LODs, then each mesh's bounds, LOD
						// scale and transform slot), this draw's record, and a run of vertex bits each, made once
						if ( positions && ReadsOnlyPositions( bucket.CpuDriven, geometry.Layout ) ) pooled = pooled with { GeometryRecord = pooled.PositionsRecord };
						var (vertexMaterial, pixelMaterial) = Records( tables, bucket, material, geometry.UncompressedTangentFrame, vertexAttributes, pixelAttributes );
						fragmentCount = meshes.Count;
						// A tinted model's draws each have their own entries, so records of their own
						var keys = meshes.VisibilityKeys[batch.Lod];
						var tinted = meshes.Tinted && (uint)batch.FirstArg < (uint)keys.Length;
						var slotOffset = tinted ? meshes.TintOffsets[batch.Lod] + batch.FirstArg : 0;
						if ( meshes.FadesLods ) device.WantLodFade();
						cullBatch.First = tables.FragmentsOf( tinted ? keys[batch.FirstArg] : meshes, 0, 0, 0, 0, fragmentCount + 1, (Meshes: meshes, Offset: slotOffset), static ( s, bytes ) => WriteResidentMeshes( s.Meshes, s.Offset, bytes ), releasable: true );
						cullBatch.Transform = tables.Draw( pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, pooled.FirstIndex + (uint)batch.Draw.StartIndex, (uint)batch.Draw.IndexCount, geometry.BaseVertex, pooled.IndexPageSlot );

						// Meshes that differ in their lighting: a draw record each, listed in the fragment table (bit 31)
						if ( batch.MeshLighting is { } meshLighting && meshLighting.Length == fragmentCount && (uint)batch.FirstArg < (uint)keys.Length )
							cullBatch.Transform = MeshLightingDraws( tables, keys[batch.FirstArg], meshLighting, bucket.Attributes, pooled, vertexMaterial, pixelMaterial, flags & 0xff, pooled.FirstIndex + (uint)batch.Draw.StartIndex, (uint)batch.Draw.IndexCount, geometry.BaseVertex ) | MeshDrawList;

						// A model without LODs of its own: its draw's generated levels, which the culls pick per mesh (not an
						// overlay's, which keeps the surface under it, nor a material's that places its vertices itself)
						if ( device.MeshLods && device.LodStore is { } lods && !cull.KeepsOrder && material.PlacesVertices != true && batch.Mesh.Geometry is BackendModel { GeneratesLevels: true } lodModel && lodModel.File.LodCount <= 1 )
						{
							var lodColor = r.Color is not null && !bucket.DepthOnly;
							if ( lodModel.FirstLodRequest( batch.Draw.Mesh, batch.Draw.DrawCall, lodColor ) ) RequestLods( lods, pooled, lodModel, batch.Draw, geometry.BaseVertex, lodColor );
						}

						// Moving instances skip both Hi-Z and meshlet culling. Paired resident plans identify their
						// prepass by vertex range, so these draws need no per-instance stamp or history.
						var stride = (uint)pooled.VertexCount;
						var maskOnly = meshes.Placement is not null && (hiZFlags & BatchWhole) != 0 && device.GpuDrivenResidentCull && device.GpuDrivenResidentListsFromIds;
						(visibilityFirst, vertexBase) = visibility is not null && stride < MaxBatchStride && (long)stride * fragmentCount < int.MaxValue && (uint)batch.FirstArg < (uint)keys.Length
							? tables.Visibility( tables.VisibilityKey( meshes, batch.Lod, batch.FirstArg ), fragmentCount, (int)stride * fragmentCount, maskOnly )
							: (GpuDrivenTables.NoVisibility, GpuDrivenTables.NoVisibility);

						// A material reload can make a previously moving draw eligible for meshlet culling.
						// Don't pair it with a mask-only range that the meshlet prepass cannot mark.
						if ( visibilityFirst == GpuDrivenTables.NoVisibility && (hiZFlags & BatchWhole) == 0 ) vertexBase = GpuDrivenTables.NoVisibility;

						// Bit 7: this draw dithers its LOD cross-fades or distance fade (its material dithers them), only below LOD 8
						// so the bit is free
						kind = 8u | (uint)batch.Lod << 4 | ((meshes.FadesLods || meshes.FadesByDistance) && batch.Lod < 8 && material.DithersLodFade ? 0x80u : 0) | stride << 8;
					}
					else
					{
						var aggregate = (AggregateObject)batch.Owner;
						fragmentCount = aggregate.Fragments.Length;

						// Its records as last frame's, when everything they were looked up by is the same; a ringing material's are
						// this frame's copies (GpuDrivenTables.Rings), looked up afresh
						ref var kept = ref memoTaken ? ref memo.At( record ) : ref unkept;
						var version = MaterialVersion( material );
						var visible = visibility is not null;
						var epoch = tables.VisibilityEpoch;
						var recordEpoch = tables.RecordEpoch;
						if ( memoTaken && ReferenceEquals( kept.Material, material ) && kept.Version == version && !tables.Rings( material ) && ReferenceEquals( kept.Stages, stages ) && kept.DepthOnly == bucket.DepthOnly && kept.PixelRecord == pixelRecord
							&& kept.VertexAttributes == vertexAttributes && kept.PixelAttributes == pixelAttributes && ReferenceEquals( kept.Owner, aggregate ) && kept.Fragments == fragmentCount
							&& kept.Flags == flags && kept.Pooled == pooled && ReferenceEquals( kept.Layout, geometry.Layout ) && ReferenceEquals( kept.CpuDriven, bucket.CpuDriven ) && kept.Positions == positions && kept.Visibility == visible && kept.VisibilityEpoch == epoch && kept.RecordEpoch == recordEpoch )
						{
							memoHits++;
						}
						else
						{
							var used = positions && ReadsOnlyPositions( bucket.CpuDriven, geometry.Layout ) ? pooled with { GeometryRecord = pooled.PositionsRecord } : pooled;
							var (vertexMaterial, pixelMaterial) = Records( tables, bucket, material, geometry.UncompressedTangentFrame, vertexAttributes, pixelAttributes );
							var lods = material.PlacesVertices != true && batch.Mesh.Geometry is BackendModel { GeneratesLevels: true } ? device.LodStore : null;
							var lodColor = lods is not null && r.Color is not null && !bucket.DepthOnly;
							var fragmentRecords = tables.FragmentsOf( aggregate, used.GeometryRecord, vertexMaterial, pixelMaterial, flags, fragmentCount,
								(Tables: tables, Aggregate: aggregate, Pooled: used, Vertex: vertexMaterial, Pixel: pixelMaterial, Flags: flags, Meshlets: device.MeshletStore, Model: batch.Mesh.Geometry as BackendModel, batch.Draw.Mesh, batch.Draw.DrawCall,
									Lods: lods, Color: lodColor),
								static ( s, bytes ) =>
								{
									WriteFragments( s.Tables, s.Aggregate, s.Pooled, s.Vertex, s.Pixel, s.Flags, bytes );
									if ( s.Meshlets is not null && s.Model is not null ) RequestMeshlets( s.Meshlets, s.Aggregate, s.Pooled, s.Model, s.Mesh, s.DrawCall );
									if ( s.Lods is not null && !s.Color ) RequestLods( s.Lods, s.Aggregate, s.Pooled, s.Model, s.Mesh, s.DrawCall, color: false );
								}, releasable: true, indexPage: used.IndexPageSlot,
								requestColorLods: lodColor ? static s => RequestLods( s.Lods, s.Aggregate, s.Pooled, s.Model, s.Mesh, s.DrawCall, color: true ) : null );
							var (first, firstVertex) = visible ? tables.Visibility( aggregate, fragmentCount, pooled.VertexCount ) : (GpuDrivenTables.NoVisibility, GpuDrivenTables.NoVisibility);
							kept = new GpuDrivenRecordMemo.Slot
							{
								Material = material,
								Version = version,
								Stages = stages,
								DepthOnly = bucket.DepthOnly,
								PixelRecord = pixelRecord,
								VertexAttributes = vertexAttributes,
								PixelAttributes = pixelAttributes,
								Owner = aggregate,
								Fragments = fragmentCount,
								Flags = flags,
								Pooled = pooled,
								Layout = geometry.Layout,
								CpuDriven = bucket.CpuDriven,
								Positions = positions,
								Visibility = visible,
								Vertex = vertexMaterial,
								Pixel = pixelMaterial,
								FragmentRecords = fragmentRecords,
								VisibilityFirst = first,
								VertexBase = firstVertex,
								VisibilityEpoch = epoch,
								RecordEpoch = recordEpoch,
							};
						}

						cullBatch.First = kept.FragmentRecords;
						cullBatch.Transform = (uint)transforms.InstanceSlot( batch.FirstInstance );
						(visibilityFirst, vertexBase) = (kept.VisibilityFirst, kept.VertexBase);
						kind = 0;
					}

					cullBatch.Count = (uint)fragmentCount;
					cullBatch.Run = compact ? (uint)cullRuns.Count : (uint)written;
					cullBatch.FirstVisibility = vertexBase != GpuDrivenTables.NoVisibility ? visibilityFirst : GpuDrivenTables.NoVisibility;
					cullBatch.Moved = filter ? WriteMoved( batch, fragmentCount, movedWords, movedBase, ref movedWritten ) : 0;
					cullBatch.Flags = (bucket.Ids || bucket.ShadowMeshlets ? 1u : 0u) | (bucketLists ? 2u : 0u) | kind | hiZFlags;
					cullBatch.FirstVertexBit = vertexBase;
					record++;
					written += fragmentCount;
					drawn[index] = true;
				}

				if ( written > runStart ) cullRuns.Add( (b, currentPage, currentFormat, runStart, written - runStart) );

				// A task run reserves one slot per listed fragment. Two trailing words of 1 complete the indirect
				// dispatch dimensions after its count.
				if ( bucketCompact && bucket.MeshTasks )
				{
					var taskRun = cullRuns.Count;
					cullRuns.Add( (b, default, IndexFormat.UInt32, compactWritten, TaskRunCount( aggregateFragments )) );
					cullRuns.Add( (b, default, IndexFormat.UInt32, 1, TaskTail) );
					compactWritten += aggregateFragments;
					System.Diagnostics.Debug.Assert( compactWritten <= slotCount );
					for ( int i = record - bucket.Batches.Count; i < record; i++ ) cullBatches[i].Moved = (uint)taskRun | TaskRunBit;
				}

				// Compacted triangles: one more multi-draw for the bucket, from the compacted index buffer
				else if ( bucketCompact )
				{
					var compactRun = cullRuns.Count;
					var (slots32, slots16) = CompactSlots( bucket, meshlets, lists );
					cullRuns.Add( (b, compacted, IndexFormat.UInt32, compactWritten, slots32) );
					compactWritten += slots32;

					// Meshlets of ranges with 16-bit indices: the next multi-draw, from the 16-bit compacted buffer
					if ( meshlets )
					{
						cullRuns.Add( (b, compacted16, IndexFormat.UInt16, compactWritten, slots16) );
						compactWritten += slots16;
					}
					for ( int i = record - bucket.Batches.Count; i < record; i++ ) cullBatches[i].Moved = (uint)compactRun;
				}

				if ( checks is not null && b == prefixBuckets - 1 )
				{
					(prefixWritten, prefixCompact, prefixRuns) = (written, compactWritten - totalFragments, cullRuns.Count);
					// The suffix writes directly to the frame, continuing at the same record index.
					cullBatches = MemoryMarshal.Cast<uint, BatchRecord>( batchRecords );
				}
			}
		}
		finally
		{
			if ( memoTaken ) System.Threading.Monitor.Exit( memo );
		}

		if ( memoHits > 0 ) System.Threading.Interlocked.Add( ref device.GpuDrivenRecordMemoHits, memoHits );
		if ( movedScratch is not null ) movedWords[..movedWritten].CopyTo( movedTarget );
		if ( checks is not null )
		{
			// Upload before KeepPlan makes the moved offsets relative.
			keptRecords.CopyTo( batchRecords );
			KeepPlan( shaderMode, batches[..prefix], cull, color, depth, samples, totalFragments, checks, keptRecords, drawn[..prefix], compacted, prefixWritten, prefixCompact, prefixRuns, filter ? movedWords : default, movedBase );
		}
		if ( movedScratch is not null ) ArrayPool<uint>.Shared.Return( movedScratch );
		if ( device.GpuDrivenRecordLog is { } log )
		{
			lock ( log ) log.Add( batchRecords.ToArray() );
		}

		SetObjectAttributes( null );

		// Each multi-draw's first slot, and its count from 0, which the culling counts up; a task run's tail 1 and 1
		var runs = MemoryMarshal.Cast<byte, MultiDraw>( data.Slice( runsOffset, compact ? cullRuns.Count * MultiDraw.Size : 0 ) );
		for ( int i = 0; i < runs.Length; i++ ) runs[i] = new MultiDraw { FirstSlot = (uint)cullRuns[i].First, Count = cullRuns[i].Count == TaskTail ? 1u : 0u };

		// The view record, with the Hi-Z tail's candidates where the prepass is culled in two phases
		var hizOffsets = !hiz ? default : deviceRegion ? WriteHiZTail( data.Slice( headBytes, hizHeadBytes ), 0, runs, hizFirstSlot, hizTail ) : WriteHiZTail( data, hizTail, runs, hizFirstSlot );
		WriteCullView( cull, data, r.Color is null, hiz ? HiZBitsSlot( visibility ) : uint.MaxValue, hiz ? (uint)(frameOffset + hizOffsets.Candidates) : 0, receivers: true );

		if ( deviceRegion )
		{
			CloseScope( flushClears: false );
			// The listed entries and output slots are GPU-written. Copy just the header and CPU inputs.
			r.List.CopyBuffer( upload.Buffer, upload.Offset, frameBuffer, frameOffset, headBytes );
			if ( hiz ) r.List.CopyBuffer( upload.Buffer, upload.Offset + headBytes, frameBuffer, frameOffset + hizTail, hizHeadBytes );
			BarrierCullInputs( r.List );
		}

		// The view's mask and stamps were cleared before the frame's segments (BeginGpuDrivenView)
		var region = new CulledRegion( frameBuffer, frameSlot, frameOffset, runsOffset, listedOffset, instanceOffset, fragmentOffset, commandOffset, firstInstance, compacted, compacted16, hizOffsets.Runs2, hizOffsets.Listed2, hizOffsets.Candidates, hizFirstSlot );
		if ( DrawCulledRegion( cull, region, batchCount, compact, shaders, visibility, ids, lists, meshlets, depth, samples, depthBias, slopeScaledDepthBias, resolver, totalFragments, dispatch: true ) ) return true;

		// Its cull was skipped (its pipeline is still being made): nothing wrote the commands, so the batches go the CPU-driven way
		drawn.Clear();
		return false;
	}

	// The census and figure read regions back through the CPU's mapping.
	bool DeviceCullRegions => !Gpu.Adapter.Integrated && !Census && device.Figure is null;

	static void BarrierCullInputs( CommandList list )
		=> list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead );

	/// <summary>Offsets into the frame chunk are in bytes. FirstInstance is a record index.</summary>
	internal readonly record struct CulledRegion( BufferHandle Buffer, int Slot, long Offset, int Runs, int Listed, int Instances, int FragmentWords, int Commands, uint FirstInstance, BufferHandle Compacted, BufferHandle Compacted16 = default,
		int Runs2 = 0, int Listed2 = 0, int Candidates = 0, int HiZFirstSlot = 0, long SqueezeAt = 0, int SqueezeRuns = 0 )
	{
		/// <summary>Whether its prepass is culled in two phases: its view deferred candidates to the Hi-Z tail (<see cref="WriteHiZTail"/>).</summary>
		public bool HiZ => Candidates != 0;
	}

	/// <summary>
	/// Cull a call's region (<paramref name="dispatch"/>; otherwise the setup's resident cull did), compact forward's listed
	/// fragments, draw the prepass's ids and mark them, then draw <see cref="cullRuns"/> from the region's commands. False,
	/// having drawn nothing, when the cull was skipped.
	/// </summary>
	bool DrawCulledRegion( in GpuDrivenCull cull, in CulledRegion region, int batchCount, bool compact, (BackendMaterial Ids, ShaderFile Mark, ShaderFile Compact) shaders, BackendDevice.VisibilityView visibility, bool ids, bool lists, bool meshlets,
		Format depth, int samples, int depthBias, float slopeScaledDepthBias, PassResolver resolver, int totalFragments, bool dispatch, ReadOnlySpan<(int First, int Count)> secondPhase = default )
	{
		var r = recording;
		var tables = device.GpuDrivenTables;
		var cache = device.MaterialCache;
		var (frameBuffer, frameSlot, frameOffset) = (region.Buffer, region.Slot, region.Offset);
		var (runsOffset, listedOffset, instanceOffset, fragmentOffset, commandOffset) = (region.Runs, region.Listed, region.Instances, region.FragmentWords, region.Commands);
		var (firstInstance, compacted) = (region.FirstInstance, region.Compacted);
		var slots = tables.Slots;

		// Call state enables visibility, but the buckets decide whether there's any work for each pass.
		var (idsBuckets, listBuckets, computeMeshlets, taskMeshlets) = CullPaths( ids, lists, meshlets );
		var surfaceVisibility = lists;
		// The opt-in Hi-Z/figure/whole-ids paths also expose this work to diagnostics.
		ids &= idsBuckets || region.HiZ || visibility is { Whole: true } || device.Figure is not null;
		// A call without ID draws must leave the frame stamp alone because its target may still contain an earlier
		// frame's IDs.
		var (idsFrameWas, hizWroteWas) = visibility is null ? default : (visibility.IdsFrame, visibility.HiZWrote);
		if ( ids ) visibility.IdsFrame = device.GpuDrivenFrame;
		lists &= listBuckets || HiZWritesBits( visibility ) || device.Figure is not null;
		var meshletPass = computeMeshlets || taskMeshlets;

		// Outside the rendering scope: the culling, the compaction, the meshlet pass and the ids' own rendering scope. A call
		// the setup culled for that draws no ids, lists or meshlets stays in the scope
		if ( dispatch || ids || lists || meshletPass ) CloseScope( flushClears: false );

		// A resident raster-only call already has commands. Only the cull and list compaction read these attributes.
		if ( dispatch || lists )
		{
			cullDrawer ??= new ShaderDrawer( device );
			cullAttributes ??= new ShaderAttributes();
			cullConstants ??= new byte[Marshal.SizeOf<GpuDrivenCullConstants>()];
			var lods = device.LodStore;
			var lodTable = lods?.Table ?? (-1, 0u);

			// Forward's compaction sets the visible bits of the view's next prepass (two-phase Hi-Z occlusion)
			var hizBits = lists && HiZWritesBits( visibility ) && visibility.HiZVisible[visibility.HiZCurrent].IsValid;
			if ( hizBits ) visibility.HiZWrote = true;
			var fades = device.LodFades();
			MemoryMarshal.Write( cullConstants, new GpuDrivenCullConstants
			{
				Input = (uint)frameOffset,
				Batches = (uint)batchCount,
				Instances = (uint)(frameOffset + instanceOffset),
				Commands = (uint)(frameOffset + commandOffset),
				FirstInstance = firstInstance,
				Fragments = (uint)tables.FragmentSlot,
				Draws = (uint)slots.Draws,
				Runs = compact ? (uint)(frameOffset + runsOffset) : 0,
				Frame = device.GpuDrivenFrame,
				Capacity = visibility is { CompactedCapacity: > 0 } ? (uint)visibility.CompactedCapacity : BackendDevice.VisibilityCompactedIndices,
				Visibility = hizBits ? 1u : 0u,
				MaskPages = visibility is { PagedMask: true } ? 1u : 0u,
				FragmentWords = (uint)(frameOffset + fragmentOffset) - firstInstance * 4,
				Listed = lists || meshletPass ? (uint)(frameOffset + listedOffset) : 0,
				MeshletRuns = meshletPass || lists && MeshletStampsReady( visibility ) ? (uint)device.MeshletStore.RunSlotCovering( tables.DrawRecords ) : uint.MaxValue,
				LodTable = lodTable.Slot >= 0 ? (uint)lodTable.Slot : uint.MaxValue,
				LodCount = lodTable.Records,
				Corners = lists && device.MeshletStore is { } cornerStore ? (uint)cornerStore.CornerSlotCovering( tables.DrawRecords ) : uint.MaxValue,
				LodFadeNow = device.LodFadeNow,
				LodFadeTicks = fades.Ticks,
				Transforms = (ReceiverMaskSlot( cull ) >= 0 || region.HiZ) && attributes.Get( TransformBufferName ) is GpuBuffer { Resource: BackendBuffer { Live: true } transformBuffer } ? (uint)Gpu.BindlessIndex( transformBuffer.Handle ) : uint.MaxValue,
				RowGroups = (uint)device.CullRowGroups,
			} );
			cullAttributes.Clear();
			cullAttributes.SetById( CullAttribute.Frame, frameBuffer );
			if ( CountsOnDevice( cull ) ) cullAttributes.SetById( CullAttribute.Stats, device.CullStats.Buffer );
			if ( lods is not null ) cullAttributes.SetById( CullAttribute.Levels, lods.State );
			if ( fades.States.IsValid ) cullAttributes.SetById( CullAttribute.LodFade, fades.States );
			if ( visibility is not null )
			{
				cullAttributes.SetById( CullAttribute.Stamps, visibility.Stamps );
				cullAttributes.SetById( CullAttribute.Mask, visibility.Mask );
				cullAttributes.SetById( CullAttribute.Compacted, lists ? compacted : visibility.Compacted );
				cullAttributes.SetById( CullAttribute.HiZVisible, hizBits ? visibility.HiZVisible[visibility.HiZCurrent] : visibility.Stamps );
				if ( MeshletStampsReady( visibility ) )
				{
					cullAttributes.SetById( CullAttribute.MeshletStamps, visibility.MeshletStamps );
					cullAttributes.SetById( CullAttribute.MeshletCompacted, visibility.PrepassCompacted );
					cullAttributes.SetById( CullAttribute.MeshletCompacted16, visibility.PrepassCompacted16 );
				}
			}

			cullAttributes.SetDataById( CullAttribute.CullConstants, cullConstants );
		}

		// View buffers append disjoint ranges until the next clear. Shared shadow buffers can be overwritten.
		if ( cull.Shadow && meshletPass ) r.List.Barrier( PipelineStage.VertexInput, MemoryAccess.IndexRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite );
		var timer = device.PassTimer;
		if ( dispatch )
		{
			var cullScope = timer?.Begin( r.List, ids ? "GPU-driven cull (ids)" : lists ? "GPU-driven cull (lists)" : "GPU-driven cull", PassTimer.ScopeKind.Own, count: false ) ?? -1;
			r.List.Marker( "GPU-driven cull" );
			// A group a batch, in rows within the device's dispatch limits
			var rowGroups = device.CullRowGroups;
			var culled = !SkipCullsForTests && cullDrawer.Dispatch( r.List, CullShader, cullAttributes, Math.Min( batchCount, rowGroups ) * 64, (batchCount + rowGroups - 1) / rowGroups, 1 );
			r.List.Marker( "end GPU-driven cull" );
			timer?.End( r.List, cullScope );
			if ( !culled )
			{
				// Nothing drew ids, or wrote the next prepass's visible bits
				if ( visibility is not null ) (visibility.IdsFrame, visibility.HiZWrote) = (idsFrameWas, hizWroteWas);
				return false;
			}
		}

		// Forward's listed fragments: a group each, which counts its triangles that own a sample and draws them or the whole
		if ( lists )
		{
			if ( dispatch ) r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.ComputeShader, MemoryAccess.IndirectRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			var compactScope = timer?.Begin( r.List, "GPU-driven compact", PassTimer.ScopeKind.Own, count: false ) ?? -1;
			r.List.Marker( "GPU-driven compact" );
			System.Threading.Interlocked.Increment( ref device.ForwardCompactions );

			// The view's list of large fragments: none listed, then a group a fragment (the cull's arguments), each large one
			// listed instead; then a group a part of each listed, to count, decide and copy
			var largeList = visibility is not null ? device.CompactLargeFor( visibility ) : default;
			var large = largeList.IsValid && LargestFragmentIndices() / 3 > CompactLargeTriangles;
			cullAttributes.SetById( Ids.BorealisCompactLarge, large ? largeList : compacted );
			if ( large )
			{
				r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
				r.List.UpdateBuffer<uint>( largeList, [0u, 1u, 1u, (uint)Math.Min( visibility.CompactParts, device.CompactPartLimit ), 0u, 1u, 1u, 0u, (uint)visibility.CompactLargeFragments, (uint)CompactBitsParts( visibility.CompactParts ), 0u, 0u] );
				r.List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			}

			cullAttributes.SetComboById( CompactParts, large ? 1 : 0 );
			cullDrawer.DispatchIndirect( r.List, shaders.Compact, cullAttributes, frameBuffer, frameOffset + listedOffset );
			if ( large )
			{
				for ( int mode = 2; mode <= 4; mode++ )
				{
					r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead );
					cullAttributes.SetComboById( CompactParts, mode );
					cullDrawer.DispatchIndirect( r.List, shaders.Compact, cullAttributes, largeList, mode == 3 ? 16 : 0 );
				}

				cullAttributes.SetComboById( CompactParts, 0 );
			}

			r.List.Marker( "end GPU-driven compact" );
			timer?.End( r.List, compactScope );
		}

		// The prepass's listed fragments: a group each, which draws its meshlets that can reach a sample (buckets drawn with
		// task and mesh shaders list none)
		if ( computeMeshlets ) DispatchMeshlets( cull, region, visibility, samples, dispatch );

		// A resident listing region's squeeze, now the passes above have taken their slots in its multi-draws
		if ( region.SqueezeRuns > 0 && (lists || meshletPass) ) SqueezeResident( region );

		// A depth-only call outside its rendering scope (a prepass drawing ids, a shadow view's meshlet pass): its commands
		// nearest first, in its view's copy jobs buffer meanwhile
		if ( SortsDepthRuns && compact && r.Color is null && (ids || meshletPass) && !region.HiZ && !taskMeshlets && device.MeshletCullShader is not null )
		{
			if ( visibility is not null && !visibility.MeshletJobs.IsValid ) device.PrepassCompactedFor( visibility );
			var jobs = visibility is not null ? visibility.MeshletJobs : device.ShadowMeshletBuffersNow().Jobs;
			if ( jobs.IsValid ) SortRuns( cull, region, jobs, cullRuns.Count );
		}

		// Only the culling's writes before the draws' reads of them: the draws before it needn't drain
		var readers = PipelineStage.DrawIndirect | PipelineStage.VertexInput | PipelineStage.VertexShader | (taskMeshlets ? PipelineStage.TaskShader | PipelineStage.MeshShader : 0);
		if ( dispatch || lists || meshletPass ) r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, readers, MemoryAccess.IndirectRead | MemoryAccess.IndexRead | MemoryAccess.ShaderRead );
		r.Pipeline = default;
		r.Binder = null;

		var vertexBases = ids ? (uint)(frameOffset + fragmentOffset) - firstInstance * 4 : (uint)(frameOffset + instanceOffset) - firstInstance * 4;
		SetConstants( GpuDrivenConstantsName, new GpuDrivenConstants { Instances = (uint)frameSlot, Draws = (uint)slots.Draws, Geometry = (uint)slots.Geometry, Materials = (uint)slots.Materials, VertexBases = vertexBases, Lighting = (uint)slots.Lighting } );

		// Two-phase culling draws last frame's visible fragments first. Their depth builds the Hi-Z pyramid used to
		// test the remaining candidates.
		idsCall = default;
		if ( ids ) AddIdsCall( visibility, frameSlot, firstInstance, (fragmentOffset - instanceOffset) / GpuDrivenTables.InstanceStride, vertexBases );
		if ( ids && region.HiZ )
		{
			DrawIds( cull, visibility, shaders, frameBuffer, frameOffset, commandOffset, runsOffset, firstInstance, depth, samples, depthBias, slopeScaledDepthBias, resolver, mark: false );
			HiZSecondPhase( cull, region, visibility, samples, computeMeshlets );
			r.Pipeline = default;
			r.Binder = null;
			SetConstants( GpuDrivenConstantsName, new GpuDrivenConstants { Instances = (uint)frameSlot, Draws = (uint)slots.Draws, Geometry = (uint)slots.Geometry, Materials = (uint)slots.Materials, VertexBases = vertexBases, Lighting = (uint)slots.Lighting } );
			DrawIds( cull, visibility, shaders, frameBuffer, frameOffset, commandOffset + region.HiZFirstSlot * GpuDrivenTables.CommandStride, region.Runs2, firstInstance, depth, samples, depthBias, slopeScaledDepthBias, resolver, clearIds: false, secondPhase: secondPhase );
		}
		else if ( ids ) DrawIds( cull, visibility, shaders, frameBuffer, frameOffset, commandOffset, runsOffset, firstInstance, depth, samples, depthBias, slopeScaledDepthBias, resolver );

		// A depth-only call that drew all its runs with ids has no ordinary rendering to reopen.
		if ( (suspendScopes || clearColor || clearDepth) && !EnsureScope() ) return true;

		var color = r.Color is null ? Format.Unknown : FormatOfTarget( r.Color, r.Srgb );
		var bound = false;
		var lastBucket = -1;
		for ( int i = 0; i < cullRuns.Count; i++ )
		{
			var run = cullRuns[i];
			var bucket = gpuDrivenBuckets[run.Bucket];
			if ( bucket.Ids || run.Count == 0 ) continue;
			if ( !r.Rendering && !EnsureScope() ) return true;
			if ( run.Bucket != lastBucket )
			{
				lastBucket = run.Bucket;
				SetObjectAttributes( bucket.Own ?? (bucket.PixelMaterial != 0 ? device.GpuDrivenMaterialParameters( bucket.PixelMaterial ) : null), bucket.Attributes );
				NextPassState( cache );
				resolver.Begin( passEpoch );
				bound = false;
			}

			if ( Census ) censusCompacted = run.First >= totalFragments;
			surfaceDepthFromIds = surfaceVisibility;
			DrawRun( ref bound, bucket, color, depth, samples, depthBias, slopeScaledDepthBias, resolver, run.Page, run.Format, frameBuffer, frameOffset + commandOffset + run.First * GpuDrivenTables.CommandStride, run.Count, compact ? frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.CountOffset : -1 );
			censusCompacted = false;
			surfaceDepthFromIds = false;
		}

		// Debug only: the forward pass's multi-draws again, into the figure's targets
		if ( device.Figure is { } figure && r.Color is not null && !cull.Shadow && compact && device.FigureMaterial is { } figureMaterial )
			DrawFigure( figure, figureMaterial, visibility, frameBuffer, frameOffset, commandOffset, runsOffset, lists ? listedOffset : -1, depth, resolver );

		SetObjectAttributes( null );
		r.Binder = null;
		return true;
	}

	byte[] meshletConstants;
	ShaderAttributes meshletAttributes;
	byte[] hizConstants;
	ShaderAttributes hizAttributes;

	/// <summary>
	/// Build Hi-Z from first-phase depth and test deferred candidates before the second ID pass. Draw every candidate
	/// when the view cannot use the depth target.
	/// </summary>
	void HiZSecondPhase( in GpuDrivenCull cull, in CulledRegion region, BackendDevice.VisibilityView visibility, int samples, bool computeMeshlets )
	{
		using var zone = Zones.HiZ.Start();
		var r = recording;
		var shader = device.HiZShader;
		var depthTexture = r.Depth;
		var test = depthTexture is not null && !depthTexture.IsArray && !depthTexture.IsCube && depthTexture.Width == visibility.Width && depthTexture.Height == visibility.Height
			&& bound.DepthSlice == 0 && bound.Viewport.Left == 0 && bound.Viewport.Top == 0 && visibility.HiZ.IsValid;
		var m = cull.WorldToClip;
		var constants = new HiZConstants
		{
			Width = (uint)visibility.HiZWidth,
			Height = (uint)visibility.HiZHeight,
			Levels = (uint)visibility.HiZLevels,
			DepthWidth = (uint)visibility.Width,
			DepthHeight = (uint)visibility.Height,
			Samples = (uint)Math.Max( samples, 1 ),
			Candidates = (uint)(region.Offset + region.Candidates),
			Runs = (uint)(region.Offset + region.Runs2),
			Listed = computeMeshlets ? (uint)(region.Offset + region.Listed) : 0,
			Listed2 = (uint)(region.Offset + region.Listed2),
			Instances = (uint)(region.Offset + region.Instances),
			Commands = (uint)(region.Offset + region.Commands),
			FirstInstance = region.FirstInstance,
			FragmentWords = (uint)(region.Offset + region.FragmentWords) - region.FirstInstance * 4,
			Frame = device.GpuDrivenFrame,
			Flags = (test ? 1u : 0u) | (MeshletStampsReady( visibility ) ? 2u : 0u),
			Viewport = new System.Numerics.Vector4( cull.ViewportSize.x, cull.ViewportSize.y, bound.MinZ, bound.MaxZ ),
			ClipX = new System.Numerics.Vector4( m.M11, m.M21, m.M31, m.M41 ),
			ClipY = new System.Numerics.Vector4( m.M12, m.M22, m.M32, m.M42 ),
			ClipZ = new System.Numerics.Vector4( m.M13, m.M23, m.M33, m.M43 ),
			ClipW = new System.Numerics.Vector4( m.M14, m.M24, m.M34, m.M44 ),
		};

		hizConstants ??= new byte[Marshal.SizeOf<HiZConstants>()];
		hizAttributes ??= new ShaderAttributes();
		cullDrawer ??= new ShaderDrawer( device );
		var frameBuffer = region.Buffer;
		void Bind( in HiZConstants values, bool fromDepth )
		{
			MemoryMarshal.Write( hizConstants, values );
			hizAttributes.Clear();
			hizAttributes.SetById( Ids.BorealisHiZ, visibility.HiZ );
			hizAttributes.SetById( Ids.BorealisCullFrame, frameBuffer );
			hizAttributes.SetById( Ids.BorealisCullStamps, visibility.Stamps );
			hizAttributes.SetById( Ids.BorealisMeshletStamps, (values.Flags & 2) != 0 ? visibility.MeshletStamps : visibility.Stamps );
			hizAttributes.SetCombo( "D_HIZ_DEPTH", fromDepth ? 1 : 0 );
			hizAttributes.SetCombo( "D_MSAA", fromDepth && samples > 1 ? 1 : 0 );
			if ( fromDepth ) hizAttributes.SetById( Ids.BorealisHiZDepth, depthTexture.Handle );
			hizAttributes.SetData( "BorealisHiZ_t", hizConstants );
		}

		// Reuse the pyramid within the same list until depth is cleared. Intervening draws can only bring depth
		// nearer, so the first build stays conservative.
		var timer = device.PassTimer;
		if ( test && !HiZBuiltFor( visibility, device.GpuDrivenFrame, r.List, depthTexture ) )
		{
			var buildScope = timer?.Begin( r.List, "Hi-Z build", PassTimer.ScopeKind.Own, count: false ) ?? -1;
			r.List.Marker( "Hi-Z build" );
			Transition( depthTexture, ImageLayout.ShaderRead );
			r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			var recorded = RecordHiZBuild( r.List, cullDrawer, shader, hizAttributes, hizConstants, constants, visibility.HiZ, visibility.HiZCounter, depthTexture.Handle, samples, frameBuffer );
			Transition( depthTexture, ImageLayout.DepthTarget );
			r.List.Marker( "end Hi-Z build" );
			timer?.End( r.List, buildScope );

			if ( recorded ) (visibility.HiZBuiltFrame, visibility.HiZBuiltBy, visibility.HiZBuiltDepth, visibility.HiZBuiltClears) = (device.GpuDrivenFrame, r.List, depthTexture, System.Threading.Volatile.Read( ref depthTexture.DepthClears ));
			else
			{
				(visibility.HiZBuiltFrame, visibility.HiZBuiltBy, visibility.HiZBuiltDepth) = (0, null, null);
				test = false;
				constants.Flags &= ~1u;
			}
		}

		// After the first phase's cull and the Hi-Z's writes
		var cullScope = timer?.Begin( r.List, "Hi-Z cull", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "Hi-Z cull" );
		r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.DrawIndirect | PipelineStage.VertexInput | PipelineStage.VertexShader | PipelineStage.FragmentShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead | MemoryAccess.IndexRead,
			PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead );
		constants.Pass = 2;
		Bind( constants, fromDepth: false );
		cullDrawer.DispatchIndirect( r.List, shader, hizAttributes, region.Buffer, region.Offset + region.Candidates );
		r.List.Marker( "end Hi-Z cull" );
		timer?.End( r.List, cullScope );

		// The second phase's listed fragments' meshlets, into its multi-draws, those behind the Hi-Z culled and counted too
		if ( computeMeshlets )
		{
			r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.ComputeShader, MemoryAccess.IndirectRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
			var hiz = test ? (visibility.HiZ, (uint)(region.Offset + region.Candidates), new System.Numerics.Vector4( bound.MinZ, bound.MaxZ, 0, 0 )) : default;
			DispatchMeshlets( cull, region with { Runs = region.Runs2, Listed = region.Listed2 }, visibility, samples, culledHere: false, hiz );
		}

		// Its counts, for the view's decision and the diagnostics (BackendDevice.CountHiZ): the region stays in video memory
		var (counts, countsOffset) = device.CountHiZ( test, visibility );
		if ( counts.IsValid )
		{
			r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
			r.List.CopyBuffer( region.Buffer, region.Offset + region.Candidates + HiZCandidates.CountOffset, counts, countsOffset, 16 );
			r.List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
		}

		r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.VertexInput | PipelineStage.VertexShader | PipelineStage.FragmentShader, MemoryAccess.IndirectRead | MemoryAccess.IndexRead | MemoryAccess.ShaderRead );
	}

	/// <summary>
	/// Whether the view's Hi-Z holds a build of <paramref name="depth"/> this frame in <paramref name="list"/>, recorded since
	/// the depth was last cleared (<see cref="RecordHiZBuild"/> recorded its dispatch).
	/// </summary>
	internal static bool HiZBuiltFor( BackendDevice.VisibilityView visibility, uint frame, object list, BackendTexture depth )
		=> visibility.HiZBuiltFrame == frame && ReferenceEquals( visibility.HiZBuiltBy, list ) && ReferenceEquals( visibility.HiZBuiltDepth, depth )
			&& visibility.HiZBuiltClears == System.Threading.Volatile.Read( ref depth.DepthClears );

	/// <summary>
	/// Build Hi-Z from shader-readable depth. Each group builds levels 0 through 3, and the last group finishes the
	/// pyramid and resets the shared counter.
	/// </summary>
	internal static bool RecordHiZBuild( CommandList list, ShaderDrawer drawer, ShaderFile shader, ShaderAttributes attributes, byte[] constantBytes, HiZConstants constants, BufferHandle hiz, int counter, TextureHandle depth, int samples, BufferHandle unused )
	{
		var (groupsX, groupsY) = ((int)(constants.Width + 7) / 8, (int)(constants.Height + 7) / 8);
		constants.Pass = 0;
		constants.Samples = (uint)Math.Max( samples, 1 );
		constants.Groups = (uint)(groupsX * groupsY);
		constants.Counter = (uint)counter;
		MemoryMarshal.Write( constantBytes, constants );
		attributes.Clear();
		attributes.SetById( Ids.BorealisHiZ, hiz );
		attributes.SetById( Ids.BorealisCullFrame, unused );
		attributes.SetById( Ids.BorealisCullStamps, unused );
		attributes.SetById( Ids.BorealisMeshletStamps, unused );
		attributes.SetCombo( "D_HIZ_DEPTH", 1 );
		attributes.SetCombo( "D_MSAA", samples > 1 ? 1 : 0 );
		attributes.SetById( Ids.BorealisHiZDepth, depth );
		attributes.SetData( "BorealisHiZ_t", constantBytes );
		return shader is not null && drawer.Dispatch( list, shader, attributes, groupsX * 16, groupsY * 16, 1 );
	}

	/// <summary>
	/// Whether a view's meshlet bits can be read: its prepass culled meshlets since its stamps were cleared, so forward's
	/// compaction scans only the meshlets the prepass kept where it stamped them this frame.
	/// </summary>
	bool MeshletStampsReady( BackendDevice.VisibilityView visibility ) => visibility is { MeshletStampsCleared: true } && device.MeshletStore is not null
		&& visibility.PrepassCompacted.IsValid && visibility.PrepassCompacted16.IsValid && visibility.MeshletStamps.IsValid;

	/// <summary>Chunks of 1024 meshlets a listed fragment has at most (4096 meshlets), each with a compacted slot of its own.</summary>
	internal const uint MeshletChunks = 4;

	/// <summary>Meshlets in one chunk of <c>borealis_meshlet_cull_cs</c>, which draws each chunk's kept ones with a command of its own.</summary>
	const uint ChunkMeshlets = 1024;

	/// <summary>
	/// Compacted slots a fragment of <paramref name="indexCount"/> indices can take: a chunk of its meshlets each, at most
	/// <see cref="MeshletChunks"/>. Every meshlet has a triangle, so it has no more chunks than its triangles fill; one at least.
	/// </summary>
	internal static int MeshletChunksOf( uint indexCount ) => (int)Math.Clamp( (Math.Min( indexCount / 3, MeshletChunks * ChunkMeshlets ) + ChunkMeshlets - 1) / ChunkMeshlets, 1u, MeshletChunks );

	/// <summary>The most indices one of a batch's fragments has.</summary>
	static uint IndicesOf( in GpuDrivenBatch batch ) => !batch.Instances && batch.Owner is AggregateObject aggregate ? aggregate.MaxIndexCount : (uint)Math.Max( batch.Draw.IndexCount, 0 );

	/// <summary>
	/// Compacted slots each of a batch's fragments can take when the call culls meshlets: <see cref="MeshletChunksOf"/>. None
	/// outside a shadow view unless they're an aggregate's, the only ones the culls list there.
	/// </summary>
	static int MeshletSlotsOf( in GpuDrivenBatch batch, bool shadow ) => shadow || !batch.Instances && batch.Owner is AggregateObject ? MeshletChunksOf( IndicesOf( batch ) ) : 0;

	/// <summary>Count a batch's fragments' meshlet chunks (<see cref="MeshletSlotsOf"/>) into its bucket, by its index size.</summary>
	static void CountMeshletChunks( GpuDrivenBucket bucket, in GpuDrivenBatch batch, int fragments, IndexFormat format, bool shadow )
	{
		bucket.LargestIndices = Math.Max( bucket.LargestIndices, IndicesOf( batch ) );
		var chunks = fragments * MeshletSlotsOf( batch, shadow );
		if ( format == IndexFormat.UInt32 ) bucket.MeshletChunks32 += chunks;
		else bucket.MeshletChunks16 += chunks;
	}

	/// <summary>
	/// Meshlet runs reserve compacted slots by chunk and index size. Forward listing also needs a 32-bit slot per
	/// fragment.
	/// </summary>
	static (int Slots32, int Slots16) CompactSlots( GpuDrivenBucket bucket, bool meshlets, bool lists )
		=> meshlets ? (Math.Max( lists ? bucket.Fragments : 1, bucket.MeshletChunks32 ), Math.Max( 1, bucket.MeshletChunks16 )) : (bucket.Fragments, 0);

	/// <summary><c>borealis_meshlet_cull_cs</c>'s pass that tests and places a shadow call's meshlets (side and far planes only).</summary>
	const uint ShadowMeshletPass = 2;

	/// <summary>Copy dispatch arguments follow the requested job count. Only jobs that fit contribute groups.</summary>
	internal const int MeshletCopyArguments = 4;

	/// <summary>
	/// Where a call that culls meshlets puts its kept ones' indices, 32-bit and 16-bit: a prepass in its view's prepass
	/// compacted buffers, a shadow call (no visibility) in the shadow views' shared ones.
	/// </summary>
	(BufferHandle Compacted, BufferHandle Compacted16) MeshletCompacted( BackendDevice.VisibilityView visibility )
	{
		if ( visibility is null )
		{
			var shadow = device.ShadowMeshletBuffersNow();
			return (shadow.Compacted, shadow.Compacted16);
		}

		var compacted = device.PrepassCompactedFor( visibility );
		return (compacted, visibility.PrepassCompacted16);
	}

	/// <summary>
	/// Cull the listed fragments one group per fragment and enqueue a copy job per surviving meshlet. A second dispatch
	/// copies the indices for those jobs.
	/// </summary>
	void DispatchMeshlets( in GpuDrivenCull cull, in CulledRegion region, BackendDevice.VisibilityView visibility, int samples, bool culledHere, (BufferHandle Buffer, uint Counts, System.Numerics.Vector4 Depth) hiz = default )
	{
		using var zone = Zones.MeshletCull.Start();
		System.Threading.Interlocked.Increment( ref device.MeshletPasses );
		var r = recording;
		var m = cull.WorldToClip;

		// A call the setup culled for (the resident cull) dispatches no culling of its own, so this may be the context's first dispatch
		cullDrawer ??= new ShaderDrawer( device );

		// A shadow call (no visibility): the shared shadow buffers, from their start; no fragment words, stamps or sample grid
		var shadow = visibility is null ? device.ShadowMeshletBuffersNow() : null;
		var (stamps, jobs) = shadow is not null ? (shadow.Stamps, shadow.Jobs) : (visibility.MeshletStamps, visibility.MeshletJobs);
		var constants = new MeshletCullConstants
		{
			Listed = (uint)(region.Offset + region.Listed),
			Instances = (uint)(region.Offset + region.Instances),
			Commands = (uint)(region.Offset + region.Commands),
			FirstInstance = region.FirstInstance,
			Runs = (uint)(region.Offset + region.Runs),
			Draws = (uint)device.GpuDrivenTables.Slots.Draws,
			RunTable = (uint)device.MeshletStore.RunSlotCovering( device.GpuDrivenTables.DrawRecords ),
			Capacity = (uint)Math.Min( device.MeshletCompactedLimit, shadow is not null ? shadow.Capacity : visibility is { PrepassCapacity: > 0 } ? visibility.PrepassCapacity : BackendDevice.PrepassCompactedIndices ),
			FragmentWords = shadow is not null ? uint.MaxValue : (uint)(region.Offset + region.FragmentWords) - region.FirstInstance * 4,
			Samples = shadow is not null ? 0u : (uint)samples,
			Frame = device.GpuDrivenFrame,
			Viewport = new System.Numerics.Vector4( cull.ViewportSize.x, cull.ViewportSize.y, Math.Min( device.MeshletJobLimit, shadow is not null || visibility.JobCapacity <= 0 ? BackendDevice.MeshletJobCapacity : visibility.JobCapacity ), device.MeshletCopyWidth ),
			ClipX = new System.Numerics.Vector4( m.M11, m.M21, m.M31, m.M41 ),
			ClipY = new System.Numerics.Vector4( m.M12, m.M22, m.M32, m.M42 ),
			ClipZ = new System.Numerics.Vector4( m.M13, m.M23, m.M33, m.M43 ),
			ClipW = new System.Numerics.Vector4( m.M14, m.M24, m.M34, m.M44 ),
			HiZWidth = hiz.Buffer.IsValid ? (uint)visibility.HiZWidth : 0,
			HiZHeight = hiz.Buffer.IsValid ? (uint)visibility.HiZHeight : 0,
			HiZLevels = hiz.Buffer.IsValid ? (uint)visibility.HiZLevels : 0,
			HiZCounts = hiz.Counts,
			HiZDepth = hiz.Depth,
		};

		meshletConstants ??= new byte[Marshal.SizeOf<MeshletCullConstants>()];
		meshletAttributes ??= new ShaderAttributes();
		var (frameBuffer, compacted, compacted16) = (region.Buffer, region.Compacted, region.Compacted16);
		void Bind()
		{
			MemoryMarshal.Write( meshletConstants, constants );
			meshletAttributes.Clear();
			meshletAttributes.SetById( Ids.BorealisCullFrame, frameBuffer );
			meshletAttributes.SetById( Ids.BorealisMeshletCompacted, compacted );
			meshletAttributes.SetById( Ids.BorealisMeshletCompacted16, compacted16 );
			meshletAttributes.SetById( Ids.BorealisMeshletStamps, stamps );
			meshletAttributes.SetById( Ids.BorealisMeshletJobs, jobs );
			meshletAttributes.SetById( Ids.BorealisHiZ, hiz.Buffer.IsValid ? hiz.Buffer : jobs );
			meshletAttributes.SetById( Ids.g_TransformBuffer, LentInstances.Transforms );
			meshletAttributes.SetData( "BorealisMeshletCull_t", meshletConstants );
		}

		var timer = device.PassTimer;
		var scope = timer?.Begin( r.List, "GPU-driven meshlets", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "GPU-driven meshlets" );

		// No copy jobs yet: after an earlier call's copy read them (and, sharing a shadow call's cursors, its pass counted them up)
		r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		// The jobs asked for and the copy dispatch's groups (X, Y, Z: none, a row, one), which the test pass counts up
		r.List.FillBuffer( jobs, 0, 0, 8 );
		r.List.FillBuffer( jobs, 1, 8, 8 );

		// A shadow call's kept triangles from the start of the shared buffers: the calls before it have drawn from them
		if ( shadow is not null )
		{
			r.List.FillBuffer( compacted, BackendDevice.VisibilityView.CompactedCursorIndices, 0, 4 );
			r.List.FillBuffer( compacted16, BackendDevice.VisibilityView.CompactedCursorIndices, 0, 4 );
		}
		r.List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead );

		// After the culling that listed them, in this list or the setup's: test and place, then copy
		if ( culledHere ) r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.ComputeShader, MemoryAccess.IndirectRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		constants.Pass = shadow is not null ? ShadowMeshletPass : 0;
		Bind();
		cullDrawer.DispatchIndirect( r.List, device.MeshletCullShader, meshletAttributes, region.Buffer, region.Offset + region.Listed );
		r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.ComputeShader, MemoryAccess.IndirectRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		constants.Pass = 1;
		Bind();
		cullDrawer.DispatchIndirect( r.List, device.MeshletCullShader, meshletAttributes, jobs, MeshletCopyArguments );

		r.List.Marker( "end GPU-driven meshlets" );
		timer?.End( r.List, scope );
	}

	/// <summary>
	/// Sort each multi-draw nearest first after the cull, meshlet and squeeze passes have written its commands. The
	/// sort reuses the meshlet copy-job buffer.
	/// </summary>
	void SortRuns( in GpuDrivenCull cull, in CulledRegion region, BufferHandle jobs, int runs )
	{
		var r = recording;
		var m = cull.WorldToClip;
		meshletConstants ??= new byte[Marshal.SizeOf<MeshletCullConstants>()];
		MemoryMarshal.Write( meshletConstants, new MeshletCullConstants
		{
			Instances = (uint)(region.Offset + region.Instances),
			Commands = (uint)(region.Offset + region.Commands),
			FirstInstance = region.FirstInstance,
			Runs = (uint)(region.Offset + region.Runs),
			Pass = 3,
			// The commands sorted in the jobs buffer meanwhile: as many as its room for jobs holds
			Viewport = new System.Numerics.Vector4( 0, 0, (Gpu.SizeOf( jobs ) - 16) / 16, 0 ),
			ClipZ = new System.Numerics.Vector4( m.M13, m.M23, m.M33, m.M43 ),
			ClipW = new System.Numerics.Vector4( m.M14, m.M24, m.M34, m.M44 ),
		} );

		cullDrawer ??= new ShaderDrawer( device );
		meshletAttributes ??= new ShaderAttributes();
		meshletAttributes.Clear();
		meshletAttributes.SetById( Ids.BorealisCullFrame, region.Buffer );
		meshletAttributes.SetById( Ids.BorealisMeshletJobs, jobs );
		// Unread by the sort, bound for the shader's other passes' declarations
		meshletAttributes.SetById( Ids.BorealisMeshletCompacted, jobs );
		meshletAttributes.SetById( Ids.BorealisMeshletCompacted16, jobs );
		meshletAttributes.SetById( Ids.BorealisMeshletStamps, jobs );
		meshletAttributes.SetById( Ids.BorealisHiZ, jobs );
		meshletAttributes.SetById( Ids.g_TransformBuffer, LentInstances.Transforms );
		meshletAttributes.SetComboById( Ids.MeshletSort, 1 );
		meshletAttributes.SetData( "BorealisMeshletCull_t", meshletConstants );

		var timer = device.PassTimer;
		var scope = timer?.Begin( r.List, "GPU-driven sort", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.Transfer, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		cullDrawer.Dispatch( r.List, device.MeshletCullShader, meshletAttributes, runs * MeshletSortThreads, 1, 1 );
		r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.DrawIndirect | PipelineStage.ComputeShader, MemoryAccess.IndirectRead | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		timer?.End( r.List, scope );
	}

	/// <summary>
	/// Depth-only draws can sort indirect commands front to back so early depth testing rejects more samples.
	/// </summary>
	internal static bool SortsDepthRuns { get; set; }

	/// <summary>Split the ID pass into contiguous material paths only when profiling overdraw.</summary>
	internal static bool ProfileIds { get; set; } = BackendDevice.HasSwitch( "-profile-ids" );

	static string IdScope( GpuDrivenBucket bucket, bool clipped )
	{
		if ( bucket.IdsShader ) return clipped ? "Clipped IDs / positions" : "IDs / positions";
		if ( bucket.Surface is not null && bucket.SurfaceState.AlphaTest )
		{
			if ( !bucket.SurfacePositionsOnly ) return clipped ? "Clipped IDs / displaced cutouts" : "IDs / displaced cutouts";
			return clipped ? "Clipped IDs / cutouts" : "IDs / cutouts";
		}
		return clipped ? "Clipped IDs / other materials" : "IDs / other materials";
	}

	/// <summary>The sort pass's group size (<c>SortThreads</c> in <c>borealis_meshlet_cull_cs</c>): a group a multi-draw.</summary>
	const int MeshletSortThreads = 512;

	/// <summary>Whether resident calls may be drawn from plans now: not while a census or the record log watches each call.</summary>
	bool UsesPlans => device.DrawsAggregatesResident && !Census && device.GpuDrivenRecordLog is null && CullShader is not null;

	/// <summary>Enable ID drawing and forward compaction only after this frame's visibility state has been cleared.</summary>
	(bool Compact, (BackendMaterial Ids, ShaderFile Mark, ShaderFile Compact) Shaders, BackendDevice.VisibilityView Visibility, bool Ids, bool Lists) CullState( in GpuDrivenCull cull )
	{
		var r = recording;
		var compact = !cull.KeepsOrder && device.GpuDrivenCompaction && device.SupportsDrawIndirectCount;
		var shaders = compact && device.GpuDrivenVisibility && cull.View is not null && (cull.Ids || cull.Visibility) ? device.GpuDrivenVisibilityShaders : default;
		// Only a prepass makes a view's state: a view without one (the 3D skybox's at Low) never clears it, so it was let go
		// as idle and made again every few dozen frames
		var visibility = shaders.Mark is not null && shaders.Compact is not null && r.Depth is not null ? device.VisibilityFor( cull.View, Gpu.InfoOf( r.Depth.Handle ), make: cull.Ids ) : null;
		var ready = visibility is not null && visibility.ClearedFrame == device.GpuDrivenFrame;

		// A prepass draws ids once the view's ids targets are there, which only prepasses that draw ids ask for
		var ids = visibility is not null && cull.Ids && r.Color is null && device.IdsTargetsFor( visibility ) && ready;
		var lists = ready && cull.Visibility && !unlisted && visibility.IdsReady;
		if ( lists ) visibility.ListsFrame = visibility.ClearedFrame;
		return (compact, shaders, visibility, ids, lists);
	}

	/// <summary>Meshlet culling lists fragments from an ID prepass or an eligible depth-only shadow call.</summary>
	bool MeshletsFor( in GpuDrivenCull cull, bool ids ) => !unlisted && (ids || ShadowMeshletsFor( cull )) && cull.Filter == ResidentFilter.None && device.MeshletStore is not null && device.MeshletCullShader is not null;

	/// <summary>
	/// Resident filters use the same record word as meshlet culling, so filtered shadow calls draw whole fragments.
	/// </summary>
	bool ShadowMeshletsFor( in GpuDrivenCull cull ) => cull.Shadow && device.ShadowMeshlets && !cull.KeepsOrder && recording?.Color is null;

	/// <summary>
	/// Whether a call that culls meshlets draws some with task and mesh shaders: <c>borealis_meshlet_ids</c> takes its buckets
	/// drawn with <c>borealis_gpu_driven_ids</c> where the device has them (<see cref="BackendDevice.MeshletIds"/>).
	/// </summary>
	bool MeshTasksFor( in GpuDrivenCull cull, bool ids ) => ids && MeshletsFor( cull, ids ) && device.MeshletIds is not null;

	/// <summary>What the call's buckets can draw or list, including buckets copied from a kept plan.</summary>
	(bool Ids, bool Lists, bool ComputeMeshlets, bool TaskMeshlets) CullPaths( bool ids, bool lists, bool meshlets )
	{
		var (hasIds, hasLists, compute, tasks) = (false, false, false, false);
		if ( ids || lists || meshlets )
		{
			for ( int b = 0; b < gpuDrivenBucketCount; b++ )
			{
				var bucket = gpuDrivenBuckets[b];
				hasIds |= bucket.Ids;
				hasLists |= !bucket.DepthOnly;
				if ( meshlets && bucket.ShadowMeshlets ) compute = true;
				if ( !meshlets || !bucket.PrepassMeshlets ) continue;
				if ( bucket.MeshTasks ) tasks = true;
				else compute = true;
			}
		}
		return (hasIds, hasLists, compute, tasks);
	}

	/// <summary>
	/// Defer candidates only for eligible main-view prepasses when the view enables two-phase Hi-Z for this frame.
	/// </summary>
	bool HiZFor( in GpuDrivenCull cull, BackendDevice.VisibilityView visibility, int fragments )
	{
		if ( !device.HiZOcclusion || fragments < device.HiZMinFragments || fragments > device.ListedFragmentLimit || cull.Shadow || cull.Filter != ResidentFilter.None || cull.KeepsOrder || device.MeshletIds is not null
			|| device.HiZShader is null || visibility is null ) return false;
		var frame = device.GpuDrivenFrame;
		visibility.HiZEligibleFrame = frame;
		return visibility.HiZDecidedFrame == frame && visibility.HiZTwoPhase && visibility.HiZVisible[0].IsValid && visibility.HiZVisible[1].IsValid && visibility.HiZ.IsValid
			&& HiZBitsSlot( visibility ) != uint.MaxValue && HiZVariantsReady( device.HiZShader, (recording?.Color ?? recording?.Depth)?.Samples ?? 1 );
	}

	ShaderFile hizVariantsReady;
	int hizSampleModesReady;
	ShaderDrawer readyDrawer;
	ShaderAttributes readyAttributes;

	/// <summary>
	/// Only defer candidates once all variants needed to cull and draw them are ready, including the build for this
	/// sample count.
	/// </summary>
	bool HiZVariantsReady( ShaderFile shader, int samples )
	{
		var mode = samples > 1 ? 2 : 1;
		if ( !ReferenceEquals( hizVariantsReady, shader ) ) (hizVariantsReady, hizSampleModesReady) = (shader, 0);
		if ( (hizSampleModesReady & mode) != 0 ) return true;
		// A drawer and attributes of its own: asking for a variant changes what the culls' drawer last found
		readyDrawer ??= new ShaderDrawer( device );
		readyAttributes ??= new ShaderAttributes();
		if ( !HiZVariantsReady( readyDrawer, shader, readyAttributes, msaa: samples > 1 ) ) return false;
		if ( device.MeshletCullShader is { } meshlets && !MeshletVariantReady( readyDrawer, meshlets, readyAttributes ) ) return false;
		hizSampleModesReady |= mode;
		return true;
	}

	/// <summary>
	/// Whether <c>borealis_hiz_cs</c>'s variants the second phase dispatches have their compute stage (none missing, none still
	/// compiling): the cull, and the build from single-sampled or (<paramref name="msaa"/>) multisampled depth.
	/// </summary>
	internal static bool HiZVariantsReady( ShaderDrawer drawer, ShaderFile shader, ShaderAttributes attributes, bool msaa )
	{
		if ( shader is null ) return false;
		foreach ( var (fromDepth, multisampled) in (ReadOnlySpan<(int, int)>)[(0, 0), (1, msaa ? 1 : 0)] )
		{
			attributes.Clear();
			attributes.SetCombo( "D_HIZ_DEPTH", fromDepth );
			attributes.SetCombo( "D_MSAA", multisampled );
			if ( drawer.Variant( shader, attributes )?.Compute?.Bytecode is null ) return false;
		}

		return true;
	}

	/// <summary>
	/// Whether the meshlet pass's cull variant (<c>borealis_meshlet_cull_cs</c>, unsorted) has its compute stage: a second
	/// phase's candidate listed for it draws only through that dispatch.
	/// </summary>
	internal static bool MeshletVariantReady( ShaderDrawer drawer, ShaderFile shader, ShaderAttributes attributes )
	{
		attributes.Clear();
		attributes.SetComboById( Ids.MeshletSort, 0 );
		return shader is not null && drawer.Variant( shader, attributes )?.Compute?.Bytecode is not null;
	}

	/// <summary>Forward writes visibility bits only when the view might use two-phase Hi-Z in its next prepass.</summary>
	bool HiZWritesBits( BackendDevice.VisibilityView visibility )
		=> device.HiZOcclusion && visibility is not null && visibility.HiZDecidedFrame == device.GpuDrivenFrame && visibility.HiZWriteBits;

	/// <summary>Use the last compiled program to check for displacement when a stand-in draws the pass.</summary>
	static bool MovesVerticesKnown( GpuMaterial material ) => material switch
	{
		SurfaceMaterial { Program: { } program } => program.Displaces || material.AnimatesVertices == true,
		SurfaceMaterial => false,
		_ => material.AnimatesVertices == true || material.PlacesVertices == true,
	};

	static uint HiZFlags( in GpuDrivenBatch batch, bool surfaceDisplaces )
	{
		// The draw's own material too: a depth pass may draw it with a stand-in (depth_only, its shadow fast path)
		if ( MovesVertices( batch.Material, surfaceDisplaces ) || batch.Draw.Material is { } own && !ReferenceEquals( own, batch.Material ) && MovesVerticesKnown( own ) ) return BatchNoHiZ | BatchWhole;
		return batch.NoHiZ || batch.Owner is AggregateObject { OcclusionCulling: false } || batch.Owner is ResidentMeshes { NoOcclusion: true } ? BatchNoHiZ : 0;
	}

	uint HiZBitsSlot( BackendDevice.VisibilityView visibility ) => Gpu.BindlessIndex( visibility.HiZVisible[visibility.HiZCurrent ^ 1] ) is >= 0 and var slot ? (uint)slot : uint.MaxValue;

	/// <summary>A GPU-culled call's kind, for its plan: what decides its buckets and records besides the batches.</summary>
	GpuDrivenPlan.CallKey PlanKey( StringToken shaderMode, in GpuDrivenCull cull, Format color, Format depth, int samples )
	{
		var (compact, _, visibility, ids, lists) = CullState( cull );
		return new GpuDrivenPlan.CallKey( shaderMode.Value, color, depth, samples, recording.Color is null, ids, lists, visibility is not null, cull.KeepsOrder, cull.Filter, MeshletsFor( cull, ids ), MeshTasksNow( cull, compact, ids, visibility ), depth.HasStencil() ? OverlayStencil : OverlayStencil.None, cull.Shadow );
	}

	/// <summary>
	/// Plans must agree on the task-shader path because task runs have no index page. A new set of
	/// buffers includes room for kept triangles whenever task shaders are available. Looking up a
	/// plan shouldn't allocate that set for views that never draw meshlets.
	/// </summary>
	bool MeshTasksNow( in GpuDrivenCull cull, bool compact, bool ids, BackendDevice.VisibilityView visibility )
		=> compact && MeshTasksFor( cull, ids ) && visibility is not null && (!visibility.PrepassCompacted.IsValid || visibility.MeshletKept);

	/// <summary>Reuse the resident prefix plan only while its records and draw state match.</summary>
	GpuDrivenPlan CurrentPlan( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> prefix, in GpuDrivenCull cull )
	{
		var r = recording;
		var color = r.Color is null ? Format.Unknown : FormatOfTarget( r.Color, r.Srgb );
		var depth = r.Depth is null ? Format.Unknown : BackendDevice.FormatOf( r.Depth );
		var samples = (r.Color ?? r.Depth).Samples;

		var key = PlanKey( shaderMode, cull, color, depth, samples );

		// What the next frame's resident cull culls for this view; a call that keeps its order culls itself
		if ( device.GpuDrivenResidentCull && cull.View is not null && !cull.KeepsOrder )
			device.ResidentCulls.Seen( cull.View, cull.Plan, key, device.GpuDrivenFrame, cull.Shadow ? ResidentCullState.KeptShadowFrames : ResidentCullState.KeptFrames );

		var plans = device.PlansFor( cull.Plan );
		var plan = plans.Find( key, cull.PlanVersion, prefix.Length, device.GpuDrivenTables );
		if ( plan is null ) return null;
		if ( PlanCurrent( plan, shaderMode ) ) return plan;

		plans.Drop( key );
		return null;
	}

	/// <summary>
	/// Recheck material versions and bucket state before reusing a plan. After a full match, the pass-input fingerprint
	/// can validate the bucket checks.
	/// </summary>
	bool PlanCurrent( GpuDrivenPlan plan, StringToken shaderMode )
	{
		var tables = device.GpuDrivenTables;
		if ( tables.AnyRings )
		{
			foreach ( var (material, _) in plan.Materials ) if ( tables.Rings( material ) ) return false;
			foreach ( var (material, _) in plan.SurfaceMaterials ) if ( tables.Rings( material ) ) return false;
			foreach ( var material in plan.OtherMaterials ) if ( tables.Rings( material ) ) return false;
		}

		// Reuse this frame's material version, attribute version and geometry checks.
		// Each call still checks for ringing materials and validates pass inputs or bucket state.
		var frame = device.GpuDrivenFrame;
		if ( System.Threading.Volatile.Read( ref plan.CheckedFrame ) != frame )
		{
			foreach ( var (material, version) in plan.Materials )
			{
				if ( MaterialVersion( material ) != version ) return false;
			}

			foreach ( var (material, version) in plan.SurfaceMaterials )
			{
				if ( material.Version != version ) return false;
			}

			foreach ( var (attributes, version) in plan.Attributes )
			{
				if ( attributes.Version != version ) return false;
			}

			// Its records name its models' pages: a model freed since (its pages given back) makes it again without it, and the
			// rest are noted as drawn this frame
			foreach ( var model in plan.Models )
			{
				if ( !model.Use() ) return false;
			}

			foreach ( var geometry in plan.Geometries )
			{
				if ( !geometry.Use() ) return false;
			}

			System.Threading.Volatile.Write( ref plan.CheckedFrame, frame );
		}

		var cache = device.MaterialCache;

		var reads = System.Threading.Volatile.Read( ref plan.Reads );
		if ( reads is not null && PlanReadsCurrent( reads ) )
		{
			// Left as a full check leaves them
			if ( plan.Checks.Length > 0 ) NextPassState( cache );
			SetObjectAttributes( null );
			return true;
		}

		comboLookup ??= name => LookupCombo( Token( name ) );
		specializationLookup ??= name => Integer( Lookup( Token( name ) ) );
		var current = true;
		for ( int b = 0; b < plan.Checks.Length && current; b++ )
		{
			var (first, attributes, variant, vertexAttributes, pixelAttributes) = plan.Checks[b];
			var bucket = plan.Buckets[b];
			SetObjectAttributes( null, attributes );
			NextPassState( cache );

			// A surface's: the same GPU-driven pass of its program under the pass's attributes now
			if ( bucket.Surface is not null )
			{
				current = first is SurfaceMaterial surface && surface.RenderState == bucket.SurfaceState && device.Surfaces.For( surface ) is { } program && ReferenceEquals( program, bucket.SurfaceProgram )
					&& ReferenceEquals( program.GpuDrivenPass( bucket.NoColor, bucket.SurfaceState.AlphaTest, LookupCombo( LightmapCombo ) is > 0, bucket.SurfaceState.DrawsTranslucent ), bucket.Surface );
				continue;
			}

			if ( first is not BackendMaterial material )
			{
				current = false;
				break;
			}

			var mode = CachedModeName( material.Shader, shaderMode );
			var now = mode is null ? null : KeyedVariant( material, mode, gpuDriven: true, out _ );
			if ( !SameDrawing( now, variant ) )
			{
				current = false;
				break;
			}

			if ( !ReferenceEquals( attributes, bucket.Attributes ) )
			{
				SetObjectAttributes( null, bucket.Attributes );
				NextPassState( cache );
			}

			var pixelRecord = !bucket.DepthOnly || bucket.Ids && !bucket.IdsShader;
			current = (bucket.Variant.Vertex is { } vertexStage ? AttributeHash( vertexStage ) : 0) == vertexAttributes
				&& (pixelRecord && bucket.Variant.Pixel is { } pixelStage ? AttributeHash( pixelStage ) : 0) == pixelAttributes;
		}

		SetObjectAttributes( null );
		if ( !current ) return false;

		// What it read is kept from the second check on: a plan that doesn't pass its first isn't worked out for it
		if ( reads is null ) System.Threading.Interlocked.CompareExchange( ref plan.Reads, MakePlanReads( plan ), null );
		else reads.Keep( planReadValues.AsSpan( 0, reads.ValueCount ) );

		return true;
	}

	// The values PlanReadsCurrent read for the plan PlanCurrent checks, which a check that passes in full keeps
	long[] planReadValues = [];

	/// <summary>
	/// Match pass inputs against the first saved fingerprint or the latest alternate, then check the surface programs.
	/// Keep the sampled inputs in <see cref="planReadValues"/>.
	/// </summary>
	bool PlanReadsCurrent( GpuDrivenPlanReads reads )
	{
		var (combos, integers, hashed) = (reads.Combos, reads.Integers, reads.Hashed);
		var count = reads.ValueCount;
		if ( planReadValues.Length < count ) planReadValues = new long[Math.Max( count, planReadValues.Length * 2 )];

		// As LookupCombo and Lookup fall back to them, and as AttributeHash hashes them; the object attributes the checks read
		// first are the plan's, whose versions are compared already
		var values = planReadValues;
		var at = 0;
		for ( int i = 0; i < combos.Length; i++ ) values[at++] = Read( attributes.GetCombo( combos[i] ) );
		for ( int i = 0; i < integers.Length; i++ ) values[at++] = Read( Integer( attributes.Get( integers[i] ) ) );
		for ( int i = 0; i < hashed.Length; i++ ) values[at++] = (uint)(attributes.Get( hashed[i] )?.GetHashCode() ?? 0);

		if ( !reads.Matches( values.AsSpan( 0, at ) ) ) return false;

		// Where SurfaceShaders.For answers with the material's program without looking further
		foreach ( var (surface, program) in reads.Surfaces )
		{
			if ( program is not { Stale: false } || !ReferenceEquals( surface.Program, program ) || !ReferenceEquals( program.Device, device ) ) return false;
		}

		return true;

		static long Read( int? value ) => value is int set ? 1L << 32 | (uint)set : 0;
	}

	/// <summary>Collect the pass inputs that affect bucket variants, specialization and material record hashes.</summary>
	GpuDrivenPlanReads MakePlanReads( GpuDrivenPlan plan )
	{
		var seen = new HashSet<long>();
		List<StringToken> combos = new(), integers = new(), hashed = new();
		HashSet<(SurfaceMaterial, SurfaceProgram)> surfaces = new();
		for ( int b = 0; b < plan.Checks.Length; b++ )
		{
			var first = plan.Checks[b].Material;
			var bucket = plan.Buckets[b];
			if ( bucket.Surface is not null )
			{
				Add( combos, 0, LightmapCombo );
				if ( first is SurfaceMaterial surface ) surfaces.Add( (surface, bucket.SurfaceProgram) );
				continue;
			}

			if ( first is not BackendMaterial { Inputs: { } inputs } ) continue;
			foreach ( var (_, token) in inputs.Combos ) Add( combos, 0, token );
			foreach ( var (_, token) in inputs.Specialization ) Add( integers, 1, token );

			var pixelRecord = !bucket.DepthOnly || bucket.Ids && !bucket.IdsShader;
			if ( bucket.Variant.Vertex is { } vertexStage )
			{
				foreach ( var name in StageAttributesOf( vertexStage ).Tokens ) Add( hashed, 2, name );
			}

			if ( pixelRecord && bucket.Variant.Pixel is { } pixelStage )
			{
				foreach ( var name in StageAttributesOf( pixelStage ).Tokens ) Add( hashed, 2, name );
			}
		}

		return new GpuDrivenPlanReads
		{
			Combos = combos.ToArray(),
			Integers = integers.ToArray(),
			Hashed = hashed.ToArray(),
			Surfaces = [.. surfaces],
		};

		void Add( List<StringToken> list, int kind, StringToken name )
		{
			if ( seen.Add( (long)kind << 32 | name.Value ) ) list.Add( name );
		}
	}

	/// <summary>
	/// Cache the resident prefix's buckets, records and runs independently of the remaining draws. Filtered plans also
	/// retain their moved words.
	/// </summary>
	void KeepPlan( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> batches, in GpuDrivenCull cull, Format color, Format depth, int samples, int totalFragments,
		(GpuMaterial, ShaderParameters, ShaderVariant, int, int)[] checks, uint[] records, ReadOnlySpan<bool> drawn, BufferHandle compactedBuffer, int written, int compactUsed, int runs,
		ReadOnlySpan<uint> moved, uint movedBase )
	{
		var (movedWords, movedAt) = KeptMoved( records, moved, movedBase );

		var buckets = new List<GpuDrivenBucket>( checks.Length );
		var (commands, fragments) = (0, 0);
		for ( int b = 0; b < checks.Length; b++ )
		{
			buckets.Add( gpuDrivenBuckets[b].Kept() );
			commands += gpuDrivenBuckets[b].Commands;
			fragments += gpuDrivenBuckets[b].Fragments;
		}

		var compacted = new bool[runs];
		for ( int i = 0; i < runs; i++ ) compacted[i] = compactedBuffer.IsValid && cullRuns[i].Count != TaskTail && (cullRuns[i].Page == compactedBuffer || cullRuns[i].First >= totalFragments);

		var scratch = planScratch ??= new();
		var (materials, surfaces, others, attributes, models, geometries, seen) = (scratch.Materials, scratch.Surfaces, scratch.Others, scratch.Attributes, scratch.Models, scratch.Geometries, scratch.Seen);
		(BackendMaterial, int)[] keptMaterials;
		(SurfaceMaterial, int)[] keptSurfaces;
		GpuMaterial[] keptOthers;
		(BackendParameters, int)[] keptAttributes;
		BackendModel[] keptModels;
		IBackendGeometry[] keptGeometries;
		try
		{
			foreach ( ref readonly var batch in batches )
			{
				if ( batch.Material is { } material && seen.Add( material ) )
				{
					if ( material is BackendMaterial native ) materials.Add( (native, native.Version) );
					else if ( material is SurfaceMaterial surface ) surfaces.Add( (surface, surface.Version) );
					else others.Add( material );
				}
				// A freed one's batches drew nothing. BackendMesh's default Use has no liveness or lifetime work.
				if ( batch.Mesh?.Geometry is IBackendGeometry geometry && geometry is not BackendMesh && seen.Add( geometry ) )
				{
					if ( geometry is BackendModel model )
					{
						if ( model.Use() ) models.Add( model );
					}
					else if ( geometry.Use() ) geometries.Add( geometry );
				}
				if ( batch.ObjectAttributes is BackendParameters parameters && seen.Add( parameters ) ) attributes.Add( (parameters, parameters.Version) );
				if ( batch.MeshLighting is null ) continue;
				foreach ( var meshLighting in batch.MeshLighting )
				{
					if ( meshLighting is BackendParameters each && seen.Add( each ) ) attributes.Add( (each, each.Version) );
				}
			}

			(keptMaterials, keptSurfaces, keptOthers) = (materials.ToArray(), surfaces.ToArray(), others.ToArray());
			(keptAttributes, keptModels, keptGeometries) = (attributes.ToArray(), models.ToArray(), geometries.ToArray());
		}
		finally
		{
			// A plan every frame is what this does: its lists and set are kept for the next, as long as they stay modest
			var big = seen.Count > PlanScratch.KeepUpTo;
			seen.Clear();
			materials.Clear();
			surfaces.Clear();
			others.Clear();
			attributes.Clear();
			models.Clear();
			geometries.Clear();
			if ( big ) planScratch = null;
		}

		var key = PlanKey( shaderMode, cull, color, depth, samples );
		device.PlansFor( cull.Plan ).Keep( new GpuDrivenPlan
		{
			Key = key,
			Version = cull.PlanVersion,
			VisibilityEpoch = device.GpuDrivenTables.VisibilityEpoch,
			RecordEpoch = device.GpuDrivenTables.RecordEpoch,
			Batches = batches.Length,
			Commands = commands,
			Fragments = fragments,
			Written = written,
			CompactUsed = compactUsed,
			CompactBase = totalFragments,
			Buckets = buckets,
			Checks = checks,
			Materials = keptMaterials,
			SurfaceMaterials = keptSurfaces,
			OtherMaterials = keptOthers,
			Attributes = keptAttributes,
			Models = keptModels,
			Geometries = keptGeometries,
			BatchRecords = records,
			Groups = key.KeepsOrder ? null : ResidentGroups( batches, records, checks.Length, written, key.MeshTasks, cull.Shadow ),
			Moved = movedWords,
			MovedAt = movedAt,
			Runs = CollectionsMarshal.AsSpan( cullRuns )[..runs].ToArray(),
			Compacted = compacted,
			Drawn = drawn.ToArray(),
		} );
		System.Threading.Interlocked.Increment( ref device.GpuDrivenPlanBuilds );
	}

	/// <summary>The lists and set <see cref="KeepPlan"/> gathers what a plan's batches draw with in, per thread: recording threads make plans every frame.</summary>
	sealed class PlanScratch
	{
		/// <summary>Distinct objects a plan may name before its thread lets these go.</summary>
		public const int KeepUpTo = 1 << 16;

		public readonly HashSet<object> Seen = new( ReferenceEqualityComparer.Instance );
		public readonly List<(BackendMaterial, int)> Materials = new();
		public readonly List<(SurfaceMaterial, int)> Surfaces = new();
		public readonly List<GpuMaterial> Others = new();
		public readonly List<(BackendParameters, int)> Attributes = new();
		public readonly List<BackendModel> Models = new();
		public readonly List<IBackendGeometry> Geometries = new();
	}

	[ThreadStatic] static PlanScratch planScratch;

	/// <summary>
	/// Save filter words relative to the plan. Restore frame-relative offsets when copying the records into a new
	/// region.
	/// </summary>
	static (uint[] Moved, int[] MovedAt) KeptMoved( uint[] records, ReadOnlySpan<uint> moved, uint movedBase )
	{
		if ( moved.IsEmpty ) return (null, null);

		var batches = MemoryMarshal.Cast<uint, BatchRecord>( records.AsSpan() );
		var movedAt = new int[batches.Length];
		var total = 0;
		for ( int i = 0; i < batches.Length; i++ )
		{
			movedAt[i] = -1;
			if ( batches[i].Moved == GpuDrivenTables.NoVisibility ) continue;

			movedAt[i] = total;
			total += (int)batches[i].Count;
		}

		var kept = new uint[total];
		for ( int i = 0; i < batches.Length; i++ )
		{
			if ( movedAt[i] < 0 ) continue;

			var first = (int)((batches[i].Moved - movedBase) / 4);
			moved.Slice( first, (int)batches[i].Count ).CopyTo( kept.AsSpan( movedAt[i] ) );
			batches[i].Moved = GpuDrivenTables.NoVisibility;
		}

		return (kept, movedAt);
	}

	/// <summary>
	/// A batch's moved words for a resident filter, one per fragment or mesh, and their byte offset in the frame's region; or
	/// <see cref="GpuDrivenTables.NoVisibility"/> for a batch every view keeps (static, or the view's own).
	/// </summary>
	static uint WriteMoved( in GpuDrivenBatch batch, int count, Span<uint> words, uint wordsBase, ref int written )
	{
		if ( batch.Instances ) return GpuDrivenTables.NoVisibility;
		if ( batch.Owner is ResidentMeshes meshes )
		{
			if ( meshes.Moved is not { } moved || moved.Length != count ) return GpuDrivenTables.NoVisibility;
			moved.CopyTo( words[written..] );
		}
		else
		{
			if ( batch.Moved == MovedNone ) return GpuDrivenTables.NoVisibility;
			words.Slice( written, count ).Fill( batch.Moved );
		}

		var offset = wordsBase + (uint)written * 4;
		written += count;
		return offset;
	}

	// Keep an array here. RuntimeHelpers.CreateSpan can allocate a field info stub per view.
	static readonly uint[] EmptyDirtyList = [0u, 1u, 1u, 0u];

	internal override void ReadIds( object view, IdsReads reads ) => device.ReadIds( view, reads );

	/// <summary>Clear the view's mask before workers record any passes. Stamps need clearing only on first use.</summary>
	internal override void BeginGpuDrivenView( object view, IdsReads reads = IdsReads.None )
	{
		if ( !GpuDriven || !device.GpuDrivenVisibility || recording is null || device.ExistingVisibility( view ) is not { } visibility ) return;
		var frame = device.GpuDrivenFrame;
		if ( visibility.ClearedFrame == frame ) return;

		device.DecideIds( visibility, reads );
		device.PrepareIdsTargets( visibility );
		device.PrepareOwnerDepth( visibility );
		visibility.ClearedFrame = frame;

		var tables = device.GpuDrivenTables;
		var r = recording;
		CloseScope( flushClears: false );

		// Zero owner depth suppresses object motion for pixels that no prepass call claims.
		if ( visibility.OwnerFrame == frame )
		{
			r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.OwnerDepth, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.ComputeShader, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			r.List.ClearTexture( visibility.OwnerDepth );
			r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.OwnerDepth, ImageLayout.CopyDestination, ImageLayout.General, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite | MemoryAccess.ShaderRead ) );
		}
		// Only the view's compute, index and mesh-shader accesses can overlap reuse of its buffers.
		var meshStages = device.Gpu.Capabilities.MeshShaders ? PipelineStage.TaskShader | PipelineStage.MeshShader : 0;
		r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.VertexInput | PipelineStage.Transfer | meshStages,
			MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );

		// What the view's last frame asked of its buffers, their cursors as they are, for the CPU to grow them by
		// (BackendDevice.GrowByDemand); before the clears below set them back
		if ( visibility.Demand.IsValid )
		{
			r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.Transfer, MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
			var at = (int)(frame % BackendDevice.DemandFrames);
			var slot = (long)at * BackendDevice.DemandBytes;
			byte kinds = 0;
			if ( visibility.PrepassCursorsSet && visibility.PrepassCompacted.IsValid )
			{
				r.List.CopyBuffer( visibility.PrepassCompacted, 0, visibility.Demand, slot, 4 );
				r.List.CopyBuffer( visibility.PrepassCompacted16, 0, visibility.Demand, slot + 4, 4 );
				kinds |= BackendDevice.DemandPrepass;
			}

			if ( visibility.CompactedCursorSet && visibility.Compacted.IsValid )
			{
				r.List.CopyBuffer( visibility.Compacted, 0, visibility.Demand, slot + 8, 4 );
				kinds |= BackendDevice.DemandCompacted;
			}

			// The dirty list's count, its header's fourth word
			if ( visibility.DirtyHeaderSet && visibility.Dirty.IsValid )
			{
				r.List.CopyBuffer( visibility.Dirty, 12, visibility.Demand, slot + 12, 4 );
				kinds |= BackendDevice.DemandDirty;
			}

			(visibility.DemandFrame[at], visibility.DemandDeviceFrame[at], visibility.DemandKinds[at]) = (frame, device.Gpu.FrameNumber, kinds);
			r.List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.Transfer | PipelineStage.ComputeShader, MemoryAccess.TransferWrite | MemoryAccess.ShaderWrite );
		}
		// Clear dirty words when the list is complete. Otherwise clear the used range, clamped to the view's actual
		// mask capacity.
		if ( visibility.PagedMask )
		{
			// The directory covers owners and frame draws. The dirty list indexes physical words.
			r.List.FillBuffer( visibility.Mask, 0, BackendDevice.MaskPayloadBytes, BackendDevice.MaskDirectoryClearBytes( tables.MaskBits ) );
			if ( !ClearDirtyWords( visibility ) )
				r.List.FillBuffer( visibility.Mask, 0, 0, BackendDevice.MaskPayloadBytes );
		}
		else if ( !ClearDirtyWords( visibility ) )
		{
			var meshBits = Math.Max( tables.LastFrameVisibilityBits, 1L << 16 );
			var (owners, ownersSize) = BackendDevice.MaskRange( visibility.MaskBits, 0, Math.Max( (tables.VisibilityBits / 8 + 3) & ~3L, 4 ) );
			var (meshes, meshesSize) = BackendDevice.MaskRange( visibility.MaskBits, tables.FrameBitBase / 8, Math.Min( (meshBits / 8 + 4) & ~3L, GpuDrivenTables.FrameMeshVisibilityBits / 8 ) );
			if ( ownersSize > 0 ) r.List.FillBuffer( visibility.Mask, 0, owners, ownersSize );
			if ( meshesSize > 0 ) r.List.FillBuffer( visibility.Mask, 0, meshes, meshesSize );
		}

		// The list empty for this frame's marks: no groups yet (of 1 by 1), no words
		if ( visibility.Dirty.IsValid )
		{
			r.List.UpdateBuffer<uint>( visibility.Dirty, EmptyDirtyList );
			(visibility.DirtyFrame, visibility.DirtyKept, visibility.DirtyHeaderSet) = (frame, true, true);
		}

		if ( !visibility.StampsCleared ) r.List.FillBuffer( visibility.Stamps, 0 );
		visibility.StampsCleared = true;

		// Two-phase Hi-Z reads the previous frame's visible bits. Decide whether to use them before clearing this
		// frame's output.
		visibility.HiZReadValid = false;
		(visibility.HiZTwoPhase, visibility.HiZWriteBits, visibility.HiZDecidedFrame) = (false, false, frame);
		if ( device.HiZOcclusion && device.HiZShader is not null && device.MeshletIds is null && visibility.HiZEligibleFrame > 0 && frame - visibility.HiZEligibleFrame <= 2 )
		{
			var fresh = device.HiZBuffersFor( visibility );
			visibility.HiZReadValid = visibility.HiZWrote && !fresh;
			visibility.DecideHiZ( device, frame );
			visibility.HiZCurrent ^= 1;
			if ( visibility.HiZWriteBits ) r.List.FillBuffer( visibility.HiZVisible[visibility.HiZCurrent], 0 );
			if ( visibility.HiZTwoPhase ) r.List.FillBuffer( visibility.HiZ, 0, visibility.HiZCounter, 4 );
		}

		visibility.HiZWrote = false;

		// Clear once per frame so later resolves and tools views can read IDs from every call.
		if ( visibility.Whole && visibility.IdsReady )
		{
			r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Ids, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			r.List.ClearTexture( visibility.Ids );
			r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Ids, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ColorTargetOutput | PipelineStage.ComputeShader, MemoryAccess.ColorTargetRead | MemoryAccess.ColorTargetWrite | MemoryAccess.ShaderRead ) );
			if ( visibility.IdsCalls.IsValid )
			{
				r.List.FillBuffer( visibility.IdsCalls, 0 );
				visibility.IdsCallCount = 0;
			}
		}

		// This frame's compacted buffer's cursor, past itself: the forward pass's calls take their triangles' ranges from it
		r.List.FillBuffer( visibility.Compacted, BackendDevice.VisibilityView.CompactedCursorIndices, 0, 4 );
		visibility.CompactedCursorSet = true;
		if ( visibility.PrepassCompacted.IsValid )
		{
			r.List.FillBuffer( visibility.PrepassCompacted, BackendDevice.VisibilityView.CompactedCursorIndices, 0, 4 );
			r.List.FillBuffer( visibility.PrepassCompacted16, BackendDevice.VisibilityView.CompactedCursorIndices, 0, 4 );
			visibility.PrepassCursorsSet = true;
			if ( !visibility.MeshletStampsCleared )
			{
				r.List.FillBuffer( visibility.MeshletStamps, 0 );
			}
			visibility.MeshletStampsCleared = true;

			// The kept triangles' cursor, which task shaders count up (borealis_meshlet_ids)
			if ( visibility.MeshletKept ) r.List.FillBuffer( visibility.MeshletStamps, 0, BackendDevice.MeshletKeptAt, 4 );
		}
		r.List.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader | PipelineStage.Transfer | PipelineStage.DrawIndirect | meshStages,
			MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.TransferWrite | MemoryAccess.IndirectRead );
	}

	/// <summary>
	/// Clear only the mask words marked dirty last frame. An incomplete dirty list requires a full clear between the
	/// same barriers.
	/// </summary>
	bool ClearDirtyWords( BackendDevice.VisibilityView visibility )
	{
		if ( !visibility.DirtyKept || visibility.DirtyFrame == 0 || !visibility.Dirty.IsValid || device.GpuDrivenVisibilityShaders.Mark is not { } shader ) return false;

		var r = recording;
		r.List.Barrier( PipelineStage.Transfer | PipelineStage.ComputeShader, MemoryAccess.TransferWrite | MemoryAccess.ShaderWrite, PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead );
		var markConstants = this.markConstants ??= new byte[Marshal.SizeOf<GpuDrivenMarkConstants>()];
		MemoryMarshal.Write( markConstants, new GpuDrivenMarkConstants { Bits = visibility.PagedMask ? BackendDevice.MaskPayloadBytes * 8u : (uint)visibility.MaskBits, DirtyCapacity = (uint)visibility.DirtyCapacity } );
		cullDrawer ??= new ShaderDrawer( device );
		cullAttributes ??= new ShaderAttributes();
		cullAttributes.Clear();
		cullAttributes.SetById( CullAttribute.Mask, visibility.Mask );
		cullAttributes.SetById( CullAttribute.Dirty, visibility.Dirty );
		cullAttributes.SetComboById( CullAttribute.MaskClear, 1 );
		cullAttributes.SetDataById( CullAttribute.MarkConstants, markConstants );
		if ( !cullDrawer.DispatchIndirect( r.List, shader, cullAttributes, visibility.Dirty, 0 ) ) return false;

		// The list's header is reset next, and the marks read the mask
		r.List.Barrier( PipelineStage.ComputeShader | PipelineStage.DrawIndirect, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite | MemoryAccess.IndirectRead, PipelineStage.Transfer | PipelineStage.ComputeShader, MemoryAccess.TransferWrite | MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		return true;
	}

	/// <summary>
	/// Register the ID call's region so the resolve can map instance records to vertex bases. The resolve supplies the
	/// read barrier.
	/// </summary>
	void AddIdsCall( BackendDevice.VisibilityView visibility, int frameSlot, uint firstInstance, int instances, uint vertexBases )
	{
		if ( !visibility.Resolves || !visibility.IdsCalls.IsValid ) return;
		idsCall = ((uint)frameSlot, firstInstance, (uint)instances);
		var k = System.Threading.Interlocked.Increment( ref visibility.IdsCallCount ) - 1;
		if ( k >= BackendDevice.VisibilityView.MaxIdsCalls ) return;
		Span<uint> entry = [(uint)frameSlot, firstInstance, (uint)instances, vertexBases];
		recording.List.UpdateBuffer<uint>( visibility.IdsCalls, entry, k * (long)BackendDevice.VisibilityView.IdsCallBytes );
	}

	/// <summary>The call <see cref="AddIdsCall"/> last put in the table, whose ids its mark marks (none: every id).</summary>
	(uint Slot, uint First, uint Instances) idsCall;

	static readonly StringToken FigureConstantsName = new( "BorealisGpuDrivenFigure_t" );
	static readonly ConditionalWeakTable<ShaderVariant, object[]> FigureLayouts = new();
	ShaderVariant figureVariant;

	/// <summary>
	/// Replay forward multi-draws into the visibility capture's count and colour targets. The capture requires a
	/// single-sample view of matching size.
	/// </summary>
	void DrawFigure( VisibilityFigure figure, BackendMaterial figureMaterial, BackendDevice.VisibilityView visibility, BufferHandle frameBuffer, long frameOffset, int commandOffset, int runsOffset, int listedOffset, Format depth, PassResolver resolver )
	{
		var r = recording;
		var cache = device.MaterialCache;
		var target = Gpu.InfoOf( figure.Count );
		var depthInfo = Gpu.InfoOf( r.Depth.Handle );
		if ( depthInfo.Width != target.Width || depthInfo.Height != target.Height || depthInfo.Samples != 1 ) return;
		if ( (figureVariant ??= Variant( figureMaterial, "Default" )) is null ) return;

		// Where its commands and counts are, for the figure's counts once the frame is done
		var runs = new List<(int First, long CountOffset, int Max)>();
		for ( int i = 0; i < cullRuns.Count; i++ ) runs.Add( (cullRuns[i].First, frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.CountOffset, cullRuns[i].Count) );
		figure.Passes.Add( (frameBuffer, frameOffset + commandOffset, runs, listedOffset >= 0 ? frameOffset + listedOffset : -1, -1) );
		// The ids of the view with the most fragments (the main view's, not the 3D skybox's)
		var fragments = 0;
		foreach ( var run in cullRuns ) fragments += run.Count;
		if ( visibility is not null && fragments > figure.VisibilityFragments )
		{
			figure.VisibilityFragments = fragments;
			device.FigureVisibility = (visibility.Ids, visibility.Mask, device.GpuDrivenTables.VisibilityBits, device.GpuDrivenTables.FrameVisibilityBits);
			device.FigureFrameBitBase = device.GpuDrivenTables.FrameBitBase;
		}

		CloseScope( flushClears: false );
		var first = !figure.Cleared;
		figure.Cleared = true;

		Span<int> modes = figure.DepthTestedTriangles ? [0, 1, 2] : [0, 3];
		foreach ( var mode in modes )
		{
			// The count target for the count, the colour target for the rest (cleared before its first mode)
			var texture = mode == 0 ? figure.Count : figure.Colour;
			var clear = first && mode <= 1 || first && mode == 3;
			if ( clear ) r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			else r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( texture, ImageLayout.ColorTarget, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite | MemoryAccess.ColorTargetRead ) );
			OrderStores( r.Depth, ImageLayout.DepthTarget );
			r.List.BeginRendering(
				[new ColorTarget { Texture = texture, Load = clear ? LoadOp.Clear : LoadOp.Load, Store = StoreOp.Store, ClearColor = mode == 0 ? default : new System.Numerics.Vector4( 0.02f, 0.025f, 0.035f, 1 ) }],
				new DepthTarget { Texture = r.Depth.Handle, Layer = bound.DepthSlice, Load = LoadOp.Load, Store = StoreOp.Store } );
			ApplyViewport( r );
			r.Pipeline = default;

			SetConstants( FigureConstantsName, new System.Numerics.Vector4( BitConverter.UInt32BitsToSingle( (uint)mode ), 0, 0, 0 ) );
			var lastBucket = -1;
			for ( int i = 0; i < cullRuns.Count; i++ )
			{
				var run = cullRuns[i];
				var bucket = gpuDrivenBuckets[run.Bucket];
				if ( bucket.Variant is null ) continue; // surfaces aren't in the figure
				if ( run.Bucket != lastBucket )
				{
					lastBucket = run.Bucket;
					SetObjectAttributes( bucket.Own, bucket.Attributes );
					NextPassState( cache );
					resolver.Begin( passEpoch );
					var layout = FigureLayouts.GetValue( bucket.Variant, static _ => [new object(), new object(), new object(), new object()] )[mode];
					var key = new MaterialObjectCache.Key( figureMaterial, figureVariant, layout, mode == 0 ? Format.R16Float : Format.RGBA8Unorm, depth, 1, false, true );
					var materialObject = cache.Get( key, immediate: false, (device, key, stateFrom: bucket.Variant, mode), static ( s, l ) => s.device.FigurePipeline( s.key.Variant, s.stateFrom, s.mode, s.key.Depth, l.Sets ) );
					resolver.LayerEpoch = layerEpoch;
					materialObject.Bind( r.List, ref r.Pipeline, passEpoch, resolver );
				}

				r.List.SetIndexBuffer( run.Page, run.Format, 0 );
				r.List.DrawIndexedIndirectCount( frameBuffer, frameOffset + commandOffset + run.First * GpuDrivenTables.CommandStride, frameBuffer, frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.CountOffset, run.Count, GpuDrivenTables.CommandStride );
			}

			r.List.EndRendering();
			Stored( r.Depth );
			r.Pipeline = default;
			r.Binder = null;
		}

		SetObjectAttributes( null );
	}

	byte[] markConstants;
	ShaderVariant idsShaderVariant, meshIdsVariant;

	/// <summary><c>borealis_meshlet_ids</c>'s push constants (<c>BorealisMeshletTask_t</c>), per task draw.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct MeshletTaskConstants
	{
		/// <summary>World to clip, a row per clip coordinate.</summary>
		public System.Numerics.Vector4 ClipX, ClipY, ClipZ, ClipW;

		/// <summary>The viewport's width and height.</summary>
		public System.Numerics.Vector2 Viewport;

		/// <summary>The depth target's samples; the task run's byte offset in the frame buffer; the region's first instance record; the meshlet run table's bindless slot.</summary>
		public uint Samples, RunAt, FirstInstance, RunTable;

		/// <summary>The region's commands' byte offset; the frame's stamp; the kept triangles' byte offset in the meshlet stamps and how many fit.</summary>
		public uint Commands, Frame, KeptAt, KeptCapacity;

		/// <summary>The faces the pipeline culls, which the mesh shader culls first: 0 none, 1 front, 2 back.</summary>
		public uint CullMode;
	}

	/// <summary>
	/// The large-fragment list contains dispatch arguments, capacities, per-part counts, per-fragment metadata and
	/// cached coverage bits for the first parts.
	/// </summary>
	internal static long CompactLargeBytes( int parts, int fragments ) => 48 + parts * 4L + fragments * (4 + CompactMaxParts) * 4L + CompactBitsParts( parts ) * 256L;
	/// <summary>
	/// Splitting large fragments across workgroups costs three dependent dispatches. Smaller fragments stay in one
	/// group.
	/// </summary>
	internal const uint CompactLargeTriangles = 4096;

	/// <summary>Indices of the largest fragment the current call's buckets can list (<see cref="GpuDrivenBucket.LargestIndices"/>).</summary>
	uint LargestFragmentIndices()
	{
		var largest = 0u;
		for ( int b = 0; b < gpuDrivenBucketCount; b++ ) largest = Math.Max( largest, gpuDrivenBuckets[b].LargestIndices );
		return largest;
	}

	internal static int CompactBitsParts( int parts ) => Math.Min( parts, 2048 );
	internal const uint CompactMaxParts = 64;
	/// <summary>The attribute ids the GPU-driven passes' own dispatches bind by: found once, not by name each dispatch.</summary>
	static class Ids
	{
		public static readonly int BorealisCullFrame = AttributeIds.Of( "BorealisCullFrame" );
		public static readonly int BorealisCullStats = AttributeIds.Of( "BorealisCullStats" );
		public static readonly int BorealisCullLevels = AttributeIds.Of( "BorealisCullLevels" );
		public static readonly int BorealisCullStamps = AttributeIds.Of( "BorealisCullStamps" );
		public static readonly int BorealisCullMask = AttributeIds.Of( "BorealisCullMask" );
		public static readonly int BorealisCullCompacted = AttributeIds.Of( "BorealisCullCompacted" );
		public static readonly int BorealisHiZVisible = AttributeIds.Of( "BorealisHiZVisible" );
		public static readonly int BorealisMeshletStamps = AttributeIds.Of( "BorealisMeshletStamps" );
		public static readonly int BorealisMeshletCompacted = AttributeIds.Of( "BorealisMeshletCompacted" );
		public static readonly int BorealisMeshletCompacted16 = AttributeIds.Of( "BorealisMeshletCompacted16" );
		public static readonly int BorealisCompactLarge = AttributeIds.Of( "BorealisCompactLarge" );
		public static readonly int BorealisHiZ = AttributeIds.Of( "BorealisHiZ" );
		public static readonly int BorealisHiZDepth = AttributeIds.Of( "BorealisHiZDepth" );
		public static readonly int BorealisMeshletJobs = AttributeIds.Of( "BorealisMeshletJobs" );
		public static readonly int MeshletSort = AttributeIds.Of( "D_SORT" );
		public static readonly int g_TransformBuffer = AttributeIds.Of( "g_TransformBuffer" );
		public static readonly int BorealisIds = AttributeIds.Of( "BorealisIds" );
	}

	static readonly int CompactParts = AttributeIds.Of( "D_PARTS" );

	/// <summary>A batch record's sixth word's bit for a bucket drawn with task and mesh shaders: the rest is its task run.</summary>
	const uint TaskRunBit = 0x80000000u;

	/// <summary>A task run's count in <see cref="cullRuns"/> (negative, with its slots): what tells it from a multi-draw.</summary>
	static int TaskRunCount( int slots ) => -1 - slots;

	/// <summary>The count of the run after a task run, whose words are 1 and 1: the task draw's second and third group counts.</summary>
	internal const int TaskTail = int.MinValue;

	/// <summary>Task groups a task run may launch: a draw's first group count, at most 65535 where the device allows only the minimum.</summary>
	const int MaxTaskGroups = 65535;

	/// <summary>The material object key's layout for <c>borealis_gpu_driven_ids</c> drawing a variant's depth: one object per variant.</summary>
	sealed record IdsLayout( VertexLayout Layout, ShaderVariant StateFrom );
	static readonly ConditionalWeakTable<ShaderVariant, IdsLayout> IdsLayouts = new();

	// Found without making the delegate that would make one
	IdsLayout IdsLayoutOf( ShaderVariant stateFrom ) => IdsLayouts.TryGetValue( stateFrom, out var known ) ? known : IdsLayouts.GetValue( stateFrom, v => new IdsLayout( device.PulledLayout, v ) );

	/// <summary>
	/// Target 1 receives the triangle ID for covered samples. Target 0 retains the authored output for
	/// alpha-to-coverage before the mark pass records visible triangles.
	/// </summary>
	void DrawIds( in GpuDrivenCull cull, BackendDevice.VisibilityView visibility, (BackendMaterial Ids, ShaderFile Mark, ShaderFile Compact) shaders, BufferHandle frameBuffer, long frameOffset, int commandOffset, int runsOffset, uint firstInstance, Format depth, int samples, int depthBias, float slopeScaledDepthBias, PassResolver resolver,
		bool clearIds = true, bool mark = true, ReadOnlySpan<(int First, int Count)> secondPhase = default )
	{
		var r = recording;
		var cache = device.MaterialCache;
		var depthTexture = r.Depth;

		// Over the ids an earlier call of the view left unmarked (MarkLater), which this call's mark marks with its own
		if ( unmarked.Visibility is not null && !ReferenceEquals( unmarked.Visibility, visibility ) ) MarkUnmarked();
		var merged = unmarked.Visibility is not null;
		if ( merged ) clearIds = false;

		var timer = device.PassTimer;
		var idsScope = timer?.Begin( r.List, "GPU-driven ids", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "GPU-driven ids" );
		// Order this pass after earlier ID writes and mark reads. Preserve earlier IDs for the second phase and the
		// normals resolve.
		var loadIds = !clearIds || visibility.Whole;
		var idsBefore = !clearIds ? ImageLayout.ColorTarget : visibility.Whole ? ImageLayout.ShaderRead : ImageLayout.Undefined;
		r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Ids, idsBefore, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput | PipelineStage.ComputeShader, MemoryAccess.ColorTargetWrite, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite | MemoryAccess.ColorTargetRead ) );
		r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Scratch, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
		// A pending depth/stencil clear belongs to the first raster scope (a Hi-Z built before it no longer holds: HiZBuiltFor).
		// The ids targets have the depth target's size.
		if ( clearDepth ) System.Threading.Interlocked.Increment( ref depthTexture.DepthClears );
		Transition( depthTexture, ImageLayout.DepthTarget );
		OrderStores( depthTexture, ImageLayout.DepthTarget );
		r.List.BeginRendering(
			[new ColorTarget { Texture = visibility.Scratch, Load = LoadOp.DontCare, Store = StoreOp.DontCare }, new ColorTarget { Texture = visibility.Ids, Load = loadIds ? LoadOp.Load : LoadOp.Clear, Store = StoreOp.Store, ClearColor = default }],
			new DepthTarget { Texture = depthTexture.Handle, Layer = bound.DepthSlice, Load = clearDepth ? LoadOp.Clear : LoadOp.Load, Store = StoreOp.Store } );
		clearDepth = false;
		ApplyViewport( r );
		r.Pipeline = default;

		var lastBucket = -1;
		var lastTask = false;
		var split = ProfileIds && idsScope >= 0;
		var clipped = split && cull.View is ViewPass { View.ClipPlane: not null };
		string path = null;
		int pathScope = -1;
		for ( int i = 0; i < cullRuns.Count; i++ )
		{
			var run = cullRuns[i];
			var bucket = gpuDrivenBuckets[run.Bucket];
			if ( !bucket.Ids || run.Count is TaskTail or 0 ) continue;
			if ( !secondPhase.IsEmpty )
			{
				var (first, count) = secondPhase[i];
				if ( count == 0 ) continue;
				run = run with { First = first, Count = count };
			}
			if ( split && IdScope( bucket, clipped ) is { } next && next != path )
			{
				if ( pathScope >= 0 ) timer.End( r.List, pathScope );
				path = next;
				pathScope = timer.Begin( r.List, path, PassTimer.ScopeKind.Own, count: false );
			}
			var censusBefore = Census ? PassTimer.Recorded.Of( r.List ) : default;

			// A task run: borealis_meshlet_ids with the bucket's culling, depth and stencil, its group counts the run's count and tail
			if ( run.Count < 0 )
			{
				if ( run.Bucket != lastBucket || !lastTask )
				{
					lastBucket = run.Bucket;
					lastTask = true;
					attributes.Set( "BorealisMeshletStamps", visibility.MeshletStampsAttribute );
					SetObjectAttributes( bucket.Own, bucket.Attributes );
					NextPassState( cache );
					resolver.Begin( passEpoch );
					var meshIds = device.MeshletIds;
					var meshVariant = meshIdsVariant ??= Variant( meshIds, "Default" );
					var stateFrom = bucket.Variant ?? idsShaderVariant;
					var key = new MaterialObjectCache.Key( meshIds, meshVariant, IdsLayoutOf( stateFrom ), visibility.IdsFormat, depth, samples, false, true, Stencil: (int)bucket.Stencil );
					var meshObject = cache.Get( key, immediate: false, (device, key, stateFrom), static ( s, l ) => s.device.Pipeline( s.key.Variant, s.device.PulledLayout, s.key.Color, s.key.Depth, s.key.Samples, false, l.Sets, ids: true, stateFrom: s.stateFrom, stencil: (OverlayStencil)s.key.Stencil ) );
					resolver.LayerEpoch = layerEpoch;
					meshObject.Bind( r.List, ref r.Pipeline, passEpoch, resolver );
					// Ids pipelines bias depth (the pass's): set it, whatever an earlier colour draw's surface left
					r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
					BackendDevice.SetStencilReference( r.List, depth, (OverlayStencil)key.Stencil, stateFrom.State );
				}

				var m = cull.WorldToClip;
				r.List.PushConstants( new MeshletTaskConstants
				{
					ClipX = new System.Numerics.Vector4( m.M11, m.M21, m.M31, m.M41 ),
					ClipY = new System.Numerics.Vector4( m.M12, m.M22, m.M32, m.M42 ),
					ClipZ = new System.Numerics.Vector4( m.M13, m.M23, m.M33, m.M43 ),
					ClipW = new System.Numerics.Vector4( m.M14, m.M24, m.M34, m.M44 ),
					Viewport = new System.Numerics.Vector2( cull.ViewportSize.x, cull.ViewportSize.y ),
					Samples = (uint)samples,
					RunAt = (uint)(frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.FirstSlotOffset),
					FirstInstance = firstInstance,
					RunTable = (uint)device.MeshletStore.RunSlotCovering( device.GpuDrivenTables.DrawRecords ),
					Commands = (uint)(frameOffset + commandOffset),
					Frame = device.GpuDrivenFrame,
					KeptAt = BackendDevice.MeshletKeptAt,
					KeptCapacity = visibility.KeptCapacity,
					CullMode = (uint)((bucket.Variant ?? idsShaderVariant).State.Cull),
				} );
				r.List.DrawMeshTasksIndirect( frameBuffer, frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.CountOffset );
				gpuDrivenRuns++;
				continue;
			}

			if ( run.Bucket != lastBucket || lastTask )
			{
				lastBucket = run.Bucket;
				lastTask = false;
				SetObjectAttributes( bucket.Own ?? (bucket.PixelMaterial != 0 ? device.GpuDrivenMaterialParameters( bucket.PixelMaterial ) : null), bucket.Attributes );
				NextPassState( cache );
				resolver.Begin( passEpoch );
				MaterialObject materialObject = null;
				if ( bucket.Surface is not null && !bucket.IdsShader )
				{
					// A surface's own GPU-driven pass, writing ids beside its coverage
					BindSurfaceGpuDriven( bucket, visibility.IdsFormat, depth, samples, ids: true );
				}
				else if ( bucket.IdsShader )
				{
					// borealis_gpu_driven_ids with the bucket's culling, depth and stencil: keyed by a layout object per bucket variant
					var stateFrom = bucket.Variant ?? idsShaderVariant;
					var idsLayout = IdsLayoutOf( stateFrom );
					var key = new MaterialObjectCache.Key( shaders.Ids, idsShaderVariant, idsLayout, visibility.IdsFormat, depth, samples, false, true, Stencil: (int)bucket.Stencil );
					materialObject = cache.Get( key, immediate: false, (device, key, stateFrom), static ( s, l ) => s.device.Pipeline( s.key.Variant, s.device.PulledLayout, s.key.Color, s.key.Depth, s.key.Samples, false, l.Sets, ids: true, stateFrom: s.stateFrom, stencil: (OverlayStencil)s.key.Stencil ) );
				}
				else
				{
					var perDraw = bucket.PixelMaterial != 0;
					var layout = perDraw ? device.PulledLayoutMaterialPerDraw : device.PulledLayout;
					var key = new MaterialObjectCache.Key( bucket.Material, bucket.Variant, layout, visibility.IdsFormat, depth, samples, false, true, Stencil: (int)bucket.Stencil );
					materialObject = cache.Get( key, immediate: false, (device, layout, key, perDraw), static ( s, l ) => s.device.Pipeline( s.key.Variant, s.layout, s.key.Color, s.key.Depth, s.key.Samples, false, l.Sets, s.perDraw, ids: true, stencil: (OverlayStencil)s.key.Stencil ) );
				}

				resolver.LayerEpoch = layerEpoch;
				materialObject?.Bind( r.List, ref r.Pipeline, passEpoch, resolver );
				r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
				if ( materialObject is not null ) BackendDevice.SetStencilReference( r.List, depth, bucket.Stencil, (bucket.Variant ?? idsShaderVariant).State );
			}

			r.List.SetIndexBuffer( run.Page, run.Format, 0 );
			r.List.DrawIndexedIndirectCount( frameBuffer, frameOffset + commandOffset + run.First * GpuDrivenTables.CommandStride, frameBuffer, frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.CountOffset, run.Count, GpuDrivenTables.CommandStride );
			gpuDrivenRuns++;
			if ( Census ) CensusMultiDraw( bucket, DrawCensus.Path.BucketIds, censusBefore, frameBuffer, frameOffset + commandOffset + run.First * GpuDrivenTables.CommandStride, run.Count, frameOffset + runsOffset + i * MultiDraw.Size + MultiDraw.CountOffset );
		}

		if ( pathScope >= 0 ) timer.End( r.List, pathScope );
		r.List.EndRendering();
		Stored( depthTexture );
		r.List.Marker( "end GPU-driven ids" );
		timer?.End( r.List, idsScope );
		r.Pipeline = default;
		r.Binder = null;
		SetObjectAttributes( null );

		// Before any later draw can win depth over these ids: the depth each pixel's id was drawn at, for object motion. Once a
		// call: a first Hi-Z phase's ids (unmarked) are the second's call's too, recorded after it
		if ( mark ) RecordOwnerDepth( visibility, depthTexture );
		if ( !mark ) return;

		// Left for the view's next call to mark with its own, or marked here: every id when it marks an earlier call's too
		if ( markLater )
		{
			unmarked = (visibility, shaders.Mark);
			return;
		}

		unmarked = default;
		if ( merged ) System.Threading.Interlocked.Increment( ref device.MarksMerged );
		Mark( visibility, shaders.Mark, merged ? default : idsCall );
	}

	/// <summary>
	/// Whether a call's ids are left unmarked for the call after it (<see cref="BackendDevice.MergedMarks"/>), and the ids
	/// and mark shader of a call that left them.
	/// </summary>
	bool markLater;
	(BackendDevice.VisibilityView Visibility, ShaderFile Mark) unmarked;

	/// <summary>Mark the ids a call left unmarked for a call after it that drew none: outside a rendering scope.</summary>
	void MarkUnmarked()
	{
		if ( unmarked.Visibility is not { } visibility ) return;
		var shader = unmarked.Mark;
		unmarked = default;
		CloseScope( flushClears: false );
		Mark( visibility, shader, default );
	}

	/// <summary>
	/// <c>borealis_gpu_driven_mark_cs</c> over the view's ids: every distinct id of each pixel's samples sets its triangle's
	/// bit, only <paramref name="call"/>'s ids where it names one (normals from the ids, whose target keeps earlier calls').
	/// </summary>
	void Mark( BackendDevice.VisibilityView visibility, ShaderFile shader, (uint Slot, uint First, uint Instances) call )
	{
		var r = recording;
		var timer = device.PassTimer;
		r.List.Barrier( Borealis.Vulkan.TextureBarrier.Transition( visibility.Ids, ImageLayout.ColorTarget, ImageLayout.ShaderRead, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
		var markConstants = this.markConstants ??= new byte[Marshal.SizeOf<GpuDrivenMarkConstants>()];
		var frameBits = device.GpuDrivenTables.FrameVisibilityBits;

		// Its set words in the view's dirty list, where this frame's clear readied it; else the next clear fills the mask
		var dirtyCapacity = visibility.Dirty.IsValid && visibility.DirtyFrame == device.GpuDrivenFrame ? (uint)visibility.DirtyCapacity : 0u;
		if ( dirtyCapacity == 0 ) visibility.DirtyKept = false;
		MemoryMarshal.Write( markConstants, new GpuDrivenMarkConstants
		{
			Width = (uint)visibility.Width,
			Height = (uint)visibility.Height,
			Samples = (uint)visibility.Samples,
			Bits = (uint)Math.Min( frameBits > 0 ? device.GpuDrivenTables.FrameBitBase + frameBits : device.GpuDrivenTables.VisibilityBits, visibility.MaskBits )
				| (visibility.PagedMask ? 0x80000000u : 0u),
			CallSlot = call.Slot,
			CallFirst = call.First,
			CallInstances = call.Instances,
			DirtyCapacity = dirtyCapacity,
		} );
		cullDrawer ??= new ShaderDrawer( device );
		cullAttributes ??= new ShaderAttributes();
		cullAttributes.Clear();
		cullAttributes.SetById( CullAttribute.Ids, visibility.Ids );
		cullAttributes.SetById( CullAttribute.Mask, visibility.Mask );
		// Bound either way; a mark that keeps no words leaves it untouched
		cullAttributes.SetById( CullAttribute.Dirty, visibility.Dirty.IsValid ? visibility.Dirty : visibility.Mask );
		cullAttributes.SetComboById( CullAttribute.Msaa, visibility.Samples > 1 ? 1 : 0 );
		cullAttributes.SetDataById( CullAttribute.MarkConstants, markConstants );
		var markScope = timer?.Begin( r.List, "GPU-driven mark", PassTimer.ScopeKind.Own, count: false ) ?? -1;
		r.List.Marker( "GPU-driven mark" );
		cullDrawer.Dispatch( r.List, shader, cullAttributes, visibility.Width, visibility.Height, 1 );
		r.List.Marker( "end GPU-driven mark" );
		timer?.End( r.List, markScope );

		// The mask and stamps for the forward pass's culling, in a later list
		r.List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
	}
	/// <summary>Ask for the meshlets of each of an aggregate's fragments' index ranges, built off the frame (<see cref="Meshlets.MeshletStore"/>).</summary>
	static void RequestMeshlets( Meshlets.MeshletStore store, AggregateObject aggregate, PooledGeometry pooled, BackendModel model, int mesh, int drawCall )
	{
		if ( Meshlets.MeshletStore.SourceOf( model, mesh, drawCall, pooled.IndexPage, pooled.IndexFormat ) is not { } source ) return;
		foreach ( ref readonly var fragment in aggregate.Fragments )
		{
			var arg = fragment.Args;
			var range = pooled.Range( arg.FirstIndex, arg.IndexCount, arg.BaseVertex );
			store.Request( range, source with { IndexBase = source.IndexBase + (int)arg.FirstIndex, VertexBase = source.VertexBase + arg.BaseVertex } );
		}
	}

	/// <summary>
	/// Ask for the meshlets of a model's static mesh draw (an instance batch's or resident meshes' draw), once a draw: a shadow
	/// view culls them (the ids prepass lists only aggregates' fragments).
	/// </summary>
	static void RequestMeshlets( Meshlets.MeshletStore store, PooledGeometry pooled, BackendModel model, in RenderMesh.Draw draw, int baseVertex )
	{
		if ( !model.FirstMeshletRequest( draw.Mesh, draw.DrawCall ) ) return;
		if ( Meshlets.MeshletStore.SourceOf( model, draw.Mesh, draw.DrawCall, pooled.IndexPage, pooled.IndexFormat ) is not { } source ) return;
		var range = pooled.Range( (uint)draw.StartIndex, (uint)draw.IndexCount, baseVertex );
		store.Request( range, source with { IndexBase = source.IndexBase + draw.StartIndex, VertexBase = source.VertexBase + baseVertex } );
	}

	/// <summary>
	/// Ask for the generated levels of each of an aggregate's fragments' index ranges, built off the frame
	/// (<see cref="Lods.LodStore"/>); <paramref name="color"/> for a colour pass's records, which publish them.
	/// </summary>
	static void RequestLods( Lods.LodStore store, AggregateObject aggregate, PooledGeometry pooled, BackendModel model, int mesh, int drawCall, bool color )
	{
		if ( Meshlets.MeshletStore.SourceOf( model, mesh, drawCall, pooled.IndexPage, pooled.IndexFormat ) is not { } source ) return;
		var material = store.Labelled && (uint)mesh < (uint)model.File.Meshes.Count && (uint)drawCall < (uint)model.File.Meshes[mesh].DrawCalls.Count ? model.File.Meshes[mesh].DrawCalls[drawCall].Material : null;
		var fragments = aggregate.Fragments;
		for ( int i = 0; i < fragments.Length; i++ )
		{
			var arg = fragments[i].Args;
			var range = pooled.Range( arg.FirstIndex, arg.IndexCount, arg.BaseVertex );
			var label = material is null ? default : new Lods.LodStore.Label( material, aggregate.Centers[i], aggregate.Extents[i] );
			store.Request( range, source with { IndexBase = source.IndexBase + (int)arg.FirstIndex, VertexBase = source.VertexBase + arg.BaseVertex }, color, label );
		}
	}

	/// <summary>
	/// Ask for the generated levels of a model's static mesh draw (resident meshes'), built off the frame; <paramref name="color"/>
	/// for a colour pass's, which publishes them.
	/// </summary>
	static void RequestLods( Lods.LodStore store, PooledGeometry pooled, BackendModel model, in RenderMesh.Draw draw, int baseVertex, bool color )
	{
		if ( Meshlets.MeshletStore.SourceOf( model, draw.Mesh, draw.DrawCall, pooled.IndexPage, pooled.IndexFormat ) is not { } source ) return;
		var range = pooled.Range( (uint)draw.StartIndex, (uint)draw.IndexCount, baseVertex );
		var label = store.Labelled ? new Lods.LodStore.Label( model.File.Meshes[draw.Mesh].DrawCalls[draw.DrawCall].Material, default, default ) : default;
		store.Request( range, source with { IndexBase = source.IndexBase + draw.StartIndex, VertexBase = source.VertexBase + baseVertex }, color, label );
	}

	static void WriteFragments( GpuDrivenTables tables, AggregateObject aggregate, PooledGeometry pooled, uint vertexMaterial, uint pixelMaterial, uint flags, Span<byte> bytes )
	{
		var records = MemoryMarshal.Cast<byte, FragmentRecord>( bytes );
		var fragments = aggregate.Fragments;
		var centers = aggregate.Centers;
		var extents = aggregate.Extents;
		for ( int i = 0; i < fragments.Length; i++ )
		{
			var arg = fragments[i].Args;
			var firstIndex = pooled.FirstIndex + arg.FirstIndex;
			records[i] = new FragmentRecord
			{
				Center = centers[i],
				Draw = tables.Draw( pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, firstIndex, arg.IndexCount, arg.BaseVertex, pooled.IndexPageSlot ),
				Extents = extents[i],
				Instance = arg.FirstInstance | ((fragments[i].Flags & FragmentFlags.DoNotCastShadows) != 0 ? 0x80000000u : 0u),
			};
		}
	}

	/// <summary>
	/// The header packs the LOD count, switch count (bits 8-15), fade flag (bit 16), distance fade flag (bit 17) and switch
	/// distances 1 through 7, the last two the distance fade's start and end when it has one. Each mesh supplies bounds, LOD
	/// scale and transform slot.
	/// </summary>
	static void WriteResidentMeshes( ResidentMeshes meshes, int slotOffset, Span<byte> bytes )
	{
		ref var header = ref MemoryMarshal.AsRef<ResidentMeshHeader>( bytes[..ResidentMeshHeader.Size] );
		var switches = meshes.SwitchDistances;
		var fades = meshes.FadesByDistance;
		header.Lods = (uint)meshes.LodCount | (uint)switches.Length << 8 | (meshes.FadesLods ? 1u << 16 : 0) | (fades ? 1u << 17 : 0);
		var distances = header.SwitchDistances;
		for ( int i = 0; i < distances.Length; i++ ) distances[i] = i + 1 < switches.Length ? switches[i + 1] : 0;

		// The distance fade, in the two switch distances its model doesn't use (ResidentMeshes.FadesByDistance)
		if ( fades )
		{
			distances[^2] = meshes.Fade.Start;
			distances[^1] = meshes.Fade.End;
		}

		var records = MemoryMarshal.Cast<byte, ResidentMeshRecord>( bytes[ResidentMeshHeader.Size..] );
		for ( int i = 0; i < meshes.Count; i++ )
		{
			records[i] = new ResidentMeshRecord { Center = meshes.Centers[i], LodScale = meshes.LodScales[i], Extents = meshes.Extents[i], Transform = (uint)(meshes.Slots[i] + slotOffset) };
		}
	}

	/// <summary>A resident mesh batch's draw word with this bit is a list of a draw record per mesh in the fragment table.</summary>
	const uint MeshDrawList = 0x80000000u;

	/// <summary>
	/// Cache per-mesh draw records when lighting differs within a resident batch. Lighting attribute versions
	/// participate in the cache key.
	/// </summary>
	uint MeshLightingDraws( GpuDrivenTables tables, object owner, ShaderParameters[] lighting, ShaderParameters restore, PooledGeometry pooled, uint vertexMaterial, uint pixelMaterial, uint flags, uint firstIndex, uint indexCount, int baseVertex )
	{
		var versions = new HashCode();
		ShaderParameters last = null;
		foreach ( var attributes in lighting )
		{
			if ( ReferenceEquals( attributes, last ) ) continue;
			versions.Add( RuntimeHelpers.GetHashCode( attributes ) );
			versions.Add( attributes is BackendParameters parameters ? parameters.Version : 0 );
			last = attributes;
		}

		var key = flags | (uint)versions.ToHashCode() << 8;
		var state = (Context: this, Tables: tables, Lighting: lighting, Restore: restore, Draw: (pooled.GeometryRecord, vertexMaterial, pixelMaterial, flags, firstIndex, indexCount, baseVertex, pooled.IndexPageSlot));
		return tables.FragmentsOf( owner, pooled.GeometryRecord, vertexMaterial, pixelMaterial, key, (lighting.Length + 7) / 8, state,
			static ( s, bytes ) => s.Context.WriteMeshLightingDraws( s.Tables, s.Lighting, s.Restore, s.Draw, MemoryMarshal.Cast<byte, uint>( bytes ) ), releasable: true, indexPage: pooled.IndexPageSlot );
	}

	void WriteMeshLightingDraws( GpuDrivenTables tables, ShaderParameters[] lighting, ShaderParameters restore, (uint Geometry, uint Vertex, uint Pixel, uint Flags, uint FirstIndex, uint IndexCount, int BaseVertex, int IndexPage) d, Span<uint> words )
	{
		var cache = device.MaterialCache;
		ShaderParameters last = null;
		var draw = 0u;
		for ( int i = 0; i < lighting.Length; i++ )
		{
			if ( i == 0 || !ReferenceEquals( lighting[i], last ) )
			{
				last = lighting[i];
				SetObjectAttributes( null, last );
				NextPassState( cache );
				var record = tables.Lighting( Lookup( BakedLightingToken ) as byte[], Lookup( ProbeVolumeToken ) as byte[] );
				draw = tables.Draw( d.Geometry, d.Vertex, d.Pixel, d.Flags | record << 8, d.FirstIndex, d.IndexCount, d.BaseVertex, d.IndexPage );
			}

			words[i] = draw;
		}

		SetObjectAttributes( null, restore );
		NextPassState( cache );
	}

	/// <summary>Multi-draws recorded by the current <see cref="DrawGpuDriven"/>, for the timings.</summary>
	int gpuDrivenRuns;

	/// <summary>A material's version, which moves on whenever its values, textures or itself change.</summary>
	static int MaterialVersion( GpuMaterial material ) => material switch { BackendMaterial m => m.Version, SurfaceMaterial s => s.Version, _ => 0 };

	/// <summary>A bucket's key for attributes: the same for attributes that differ only in what each draw's lighting record holds.</summary>
	static long AttributesKey( ShaderParameters attributes ) => attributes switch { null => 0L, BackendParameters parameters => parameters.LightingFreeKey, _ => (uint)RuntimeHelpers.GetHashCode( attributes ) | 1L << 62 };

	/// <summary>Variants can share a bucket only when the pipeline, bound sets and material record layouts agree.</summary>
	static bool SameDrawing( ShaderVariant a, ShaderVariant b )
	{
		if ( ReferenceEquals( a, b ) ) return true;
		if ( a is null || b is null || !ReferenceEquals( a.Shader, b.Shader ) || !ReferenceEquals( a.Mode, b.Mode ) ) return false;
		if ( !SameStage( a.Vertex, b.Vertex ) || !SameStage( a.Pixel, b.Pixel ) ) return false;
		return SameState( a.State, b.State ) && System.Linq.Enumerable.SequenceEqual( a.Resources, b.Resources );
	}

	static bool SameStage( ShaderStage a, ShaderStage b ) => a is null || b is null
		? a is null && b is null
		: ReferenceEquals( a.Dynamic, b.Dynamic ) && MemoryExtensions.SequenceEqual<SpecializationConstant>( a.Constants, b.Constants );

	static bool SameState( ShaderPipelineState a, ShaderPipelineState b ) => a.Cull == b.Cull && a.Wireframe == b.Wireframe && a.DepthClip == b.DepthClip
		&& a.DepthBiasConstant == b.DepthBiasConstant && a.DepthBiasSlope == b.DepthBiasSlope && a.DepthBiasClamp == b.DepthBiasClamp && a.DepthTest == b.DepthTest && a.DepthWrite == b.DepthWrite
		&& a.DepthCompare == b.DepthCompare && a.StencilTest == b.StencilTest && a.StencilFront == b.StencilFront && a.StencilBack == b.StencilBack
		&& a.StencilReadMask == b.StencilReadMask && a.StencilWriteMask == b.StencilWriteMask && a.StencilReference == b.StencilReference
		&& a.AlphaToCoverage == b.AlphaToCoverage && MemoryExtensions.SequenceEqual<BlendState>( a.Blend, b.Blend );

	GpuDrivenBucket FindBucket( ShaderVariant variant, ShaderParameters attributes, long key, bool depthOnly, bool noColor, uint pixelMaterial, BackendMaterial material, string mode, OverlayStencil stencil, bool skinned = false, ShaderParameters own = null )
	{
		// Attributes that differ only in their lighting share a bucket: the variants read it from each draw's lighting record
		var head = BucketsOf( own );
		for ( int i = head; i >= openBucket; i = gpuDrivenBuckets[i].NextOfOwn )
		{
			var bucket = gpuDrivenBuckets[i];
			if ( SameDrawing( bucket.Variant, variant ) && bucket.AttributesKey == key && bucket.DepthOnly == depthOnly && bucket.NoColor == noColor && bucket.Stencil == stencil && bucket.PixelMaterial == pixelMaterial && bucket.Skinned == skinned ) return bucket;
		}

		var made = NewBucket( own, head );
		made.Variant = variant;
		made.Surface = null;
		made.SurfaceState = default;
		made.SurfaceFeatures = null;
		made.SurfaceProgram = null;
		made.SurfacePositionsOnly = false;
		made.Attributes = attributes;
		made.AttributesKey = key;
		made.DepthOnly = depthOnly;
		made.CpuDriven = depthOnly ? Variant( material, mode ) : null;
		made.NoColor = noColor;
		made.Stencil = stencil;
		made.PixelMaterial = pixelMaterial;
		made.Material = material;
		made.Batches.Clear();
		made.Commands = 0;
		made.Ids = false;
		made.Skinned = skinned;
		made.Own = own;
		made.Fragments = 0;
		made.MeshletChunks32 = made.MeshletChunks16 = 0;
		made.LargestIndices = 0;
		return made;
	}

	// Each own attribute set's (or none's) newest bucket in the call: the finders walk only the buckets of the batch's set,
	// rather than every bucket made before (quadratic for many objects with sets of their own)
	readonly Dictionary<object, int> bucketsByOwn = new( ReferenceEqualityComparer.Instance );
	static readonly object NoOwn = new();

	/// <summary>The call's newest bucket of <paramref name="own"/>'s set, -1 for none; older ones follow <see cref="GpuDrivenBucket.NextOfOwn"/>.</summary>
	int BucketsOf( ShaderParameters own ) => bucketsByOwn.TryGetValue( (object)own ?? NoOwn, out var head ) ? head : -1;

	/// <summary>The call's next bucket, for <paramref name="own"/>'s set, after <paramref name="head"/> (<see cref="BucketsOf"/>).</summary>
	GpuDrivenBucket NewBucket( ShaderParameters own, int head )
	{
		if ( gpuDrivenBucketCount == gpuDrivenBuckets.Count ) gpuDrivenBuckets.Add( new GpuDrivenBucket() );
		var made = gpuDrivenBuckets[gpuDrivenBucketCount];
		made.NextOfOwn = head;
		bucketsByOwn[(object)own ?? NoOwn] = gpuDrivenBucketCount++;
		return made;
	}

	static int pagelessRuns;

	/// <summary>
	/// Draw with indices from the current page and indirect arguments from the commands buffer.
	/// A nonnegative count offset selects GPU-counted draws.
	/// </summary>
	void DrawRun( ref bool bound, GpuDrivenBucket bucket, Format color, Format depth, int samples, int depthBias, float slopeScaledDepthBias, PassResolver resolver,
		BufferHandle page, IndexFormat format, BufferHandle commands, long offset, int count, long countOffset = -1 )
	{
		// Task runs have no index page. Skip them if a caller reaches the indexed path.
		if ( !page.IsValid )
		{
			System.Threading.Interlocked.Increment( ref pagelessRuns );
			return;
		}

		var r = recording;
		var censusBefore = Census ? PassTimer.Recorded.Of( r.List ) : default;
		if ( !bound && bucket.Surface is not null )
		{
			BindSurfaceGpuDriven( bucket, bucket.NoColor ? Format.Unknown : color, depth, samples, ids: false );
			if ( bucket.NoColor ) r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
			else if ( bucket.SurfaceState.HasDepthBias ) r.List.SetDepthBias( bucket.SurfaceState.DepthBias, bucket.SurfaceState.SlopeDepthBias );
			bound = true;
		}

		if ( !bound )
		{
			var cache = device.MaterialCache;
			var perDraw = bucket.PixelMaterial != 0;
			var layout = perDraw ? device.PulledLayoutMaterialPerDraw : device.PulledLayout;
			var key = new MaterialObjectCache.Key( bucket.Material, bucket.Variant, layout, bucket.NoColor ? Format.Unknown : color, depth, samples, bucket.DepthOnly, true, Normals: !bucket.NoColor && color != Format.Unknown && r.Normals is not null, Tools: bucket.NoColor || color == Format.Unknown ? 0 : (int)ToolsViewStage.ReadyPass( device.Shaders, ToolsPass ), Stencil: (int)bucket.Stencil );
			var materialObject = cache.Get( key, immediate: false, (device, layout, key, perDraw), static ( s, l ) => s.device.Pipeline( s.key.Variant, s.layout, s.key.Color, s.key.Depth, s.key.Samples, s.key.DepthOnly, l.Sets, s.perDraw, normals: s.key.Normals, tools: (ToolsPass)s.key.Tools, stencil: (OverlayStencil)s.key.Stencil ) );
			resolver.LayerEpoch = layerEpoch;
			materialObject.Bind( r.List, ref r.Pipeline, passEpoch, resolver );
			if ( bucket.NoColor ) r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
			else if ( bucket.Variant?.State.HasDepthBias == true ) r.List.SetDepthBias( bucket.Variant.State.DepthBiasConstant, bucket.Variant.State.DepthBiasSlope, bucket.Variant.State.DepthBiasClamp );
			BackendDevice.SetStencilReference( r.List, depth, (OverlayStencil)key.Stencil, bucket.Variant?.State );
			bound = true;
		}

		r.List.SetIndexBuffer( page, format, 0 );
		var scope = BeginBucketScope( bucket );
		if ( countOffset >= 0 ) r.List.DrawIndexedIndirectCount( commands, offset, commands, countOffset, count, GpuDrivenTables.CommandStride );
		else r.List.DrawIndexedIndirect( commands, offset, count, GpuDrivenTables.CommandStride );
		device.PassTimer?.End( r.List, scope );
		gpuDrivenRuns++;
		if ( Census ) CensusMultiDraw( bucket, DrawCensus.Path.Bucket, censusBefore, commands, offset, count, countOffset );
	}

	/// <summary>Material records contain CPU-driven shader constants followed by bindless texture slots.</summary>
	uint MaterialRecord( GpuDrivenTables tables, BackendMaterial material, ShaderStage stage, bool uncompressedTangentFrame ) => stage is null ? 0 : MaterialRecord( tables, material, stage, uncompressedTangentFrame, AttributeHash( stage ) );

	/// <summary><see cref="MaterialRecord(GpuDrivenTables, BackendMaterial, ShaderStage, bool)"/> with the stage's <see cref="AttributeHash"/> already worked out.</summary>
	uint MaterialRecord( GpuDrivenTables tables, BackendMaterial material, ShaderStage stage, bool uncompressedTangentFrame, int attributeHash )
	{
		if ( stage is null ) return 0;

		var key = new GpuDrivenTables.MaterialRecordKey( material, material.Version, stage, uncompressedTangentFrame, attributeHash );
		if ( tables.TryMaterial( key, out var known ) ) return known;

		var size = Math.Max( stage.MaterialBuffer.Size, 4 );
		var textures = stage.RecordTextures;
		for ( int i = 0; i < textures.Length; i++ ) size = Math.Max( size, textures[i].Offset + 4 );

		return tables.Material( key, size, (Context: this, Material: material, Stage: stage, Uncompressed: uncompressedTangentFrame), static ( s, record ) => s.Context.WriteMaterialRecord( s.Material, s.Stage, s.Uncompressed, record ) );
	}

	/// <summary>A stage's attribute-sourced constants as <see cref="AttributeHash"/> reads them, and its last hash.</summary>
	sealed class StageAttributes
	{
		public StringToken[] Tokens;
		public bool Layered;
		public int LayerNames = int.MinValue;
		public long PassEpoch = -1, LayerEpoch = -1;
		public int Hash;
	}

	readonly Dictionary<ShaderStage, StageAttributes> attributeHashes = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// Cache the attribute hash per stage and pass. Include the object layer only when it can override an input.
	/// </summary>
	int AttributeHash( ShaderStage stage )
	{
		var known = StageAttributesOf( stage );

		// Whether an object's attributes can set one (without material objects, which keep the names objects set, assumed so)
		var layerNames = device.MaterialObjects ? device.MaterialCache.LayerNames : int.MinValue + 1;
		if ( known.LayerNames != layerNames )
		{
			var layered = !device.MaterialObjects;
			foreach ( var token in known.Tokens ) layered |= device.MaterialCache.IsLayerName( token.Value );
			(known.Layered, known.LayerNames, known.PassEpoch) = (layered, layerNames, -1);
		}

		var layer = known.Layered ? layerEpoch : 0;
		if ( known.PassEpoch == passEpoch && known.LayerEpoch == layer ) return known.Hash;

		var hash = new HashCode();
		foreach ( var token in known.Tokens ) AddAttributeValue( ref hash, Lookup( token ) );
		(known.PassEpoch, known.LayerEpoch, known.Hash) = (passEpoch, layer, hash.ToHashCode());
		return known.Hash;
	}

	/// <summary>Include the type so an unset attribute and an explicit zero contribute different inputs to the hash.</summary>
	internal static void AddAttributeValue( ref HashCode hash, object value )
	{
		hash.Add( value?.GetType() );
		hash.Add( value );
	}

	StageAttributes StageAttributesOf( ShaderStage stage )
	{
		if ( !attributeHashes.TryGetValue( stage, out var known ) ) attributeHashes[stage] = known = new StageAttributes { Tokens = AttributeNamesOf( stage ) };
		return known;
	}

	/// <summary>
	/// Cache the attribute tokens used by this stage's record key. The vertex layout supplies tangent format
	/// separately.
	/// </summary>
	static StringToken[] AttributeNamesOf( ShaderStage stage )
	{
		List<StringToken> found = null;
		var constants = stage.MaterialConstants;
		for ( int i = 0; i < constants.Length; i++ )
		{
			var variable = constants[i].Variable;
			if ( variable.Source != VariableSource.Attribute || variable.Attribute == "UncompressedTangentFrame" ) continue;
			(found ??= []).Add( Token( variable.Attribute ) );
		}

		return found?.ToArray() ?? [];
	}

	void WriteMaterialRecord( BackendMaterial material, ShaderStage stage, bool uncompressedTangentFrame, Span<byte> record )
	{
		var constants = Math.Min( stage.MaterialBuffer.Size, record.Length );
		if ( constants > 0 )
			WriteMaterialConstants( material, stage, uncompressedTangentFrame, record[..constants] );

		var textures = stage.RecordTextures;
		for ( int i = 0; i < textures.Length; i++ )
		{
			var (variable, offset) = textures[i];
			material.Textures.TryGetValue( variable.Name, out var texture );
			var srgb = variable.RenderStateId == 1;
			int slot;
			if ( texture is { IsValid: true } && Gpu.BindlessIndex( texture.Handle ) is >= 0 and var index )
			{
				// SrgbRead( true ) textures read the sRGB view, one after the linear one, where the format has one
				slot = index + (srgb && Gpu.InfoOf( texture.Handle ).Format.HasSrgb() ? 1 : 0);
			}
			else
			{
				slot = device.MissingTextureViewIndex( srgb );
			}

			BinaryPrimitives.WriteInt32LittleEndian( record[offset..], slot );
		}
	}
}
