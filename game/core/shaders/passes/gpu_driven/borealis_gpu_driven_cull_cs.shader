// borealis_gpu_driven_cull_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Borealis GPU-driven aggregates: culls a layer's fragments by frustum and size and writes their instance records and indirect commands.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"
#include "sbox/record_offsets.slangh"
#include "sbox/lod_fade.slangh"
#include "sbox/gpu_driven_cull.slangh"
#include "sbox/receiver_mask.slangh"

// The visibility-driven forward pass: each fragment's frame stamp (written where the prepass draws ids, read in
// forward), the triangles that own a sample (marked after the prepass), and the index buffer of compacted triangles
RWByteAddressBuffer g_Stamps < Attribute( "BorealisCullStamps" ); >;
RWByteAddressBuffer g_Mask < Attribute( "BorealisCullMask" ); >;
RWByteAddressBuffer g_Compacted < Attribute( "BorealisCullCompacted" ); >;

cbuffer BorealisGpuDrivenCull_t
{
	uint g_nCullInput;			// byte offset of the view record, then a batch record each
	uint g_nCullBatches;
	uint g_nCullInstances;		// byte offset of the instance records
	uint g_nCullCommands;		// byte offset of the commands
	uint g_nCullFirstInstance;	// the first instance record's index in g_Frame
	uint g_nCullFragments;		// bindless slot of the fragment table
	uint g_nCullDraws;			// bindless slot of the draw table
	uint g_nCullRuns;			// byte offset of the multi-draws: first command slot and visible count each, or 0 to keep every slot
	uint g_nCullFrame;			// this frame's stamp
	uint g_nCullVisibility;		// bindless slot of each visibility fragment's first triangle bit
	uint g_nCullLodTable;		// bindless slot of the generated LOD table (128 bytes per draw record), or None
	uint g_nCullCapacity;		// indices g_Compacted holds
	uint g_nCullFragmentWords;	// g_Frame byte offset of instance 0's fragment word, for the id prepass (wraps)
	uint g_nCullListed;			// byte offset of the fragments forward compacts: dispatch arguments, then 32 bytes each
	uint g_nCullMeshletRuns;		// a prepass that culls meshlets: bindless slot of the meshlet runs (16 bytes per draw record); else None
	uint g_nCullLodCount;		// draw records the LOD table covers
	uint g_nCullCorners;		// compaction's (borealis_gpu_driven_compact_cs)
	uint g_nCullLodFadeNow;		// this frame's stamp for LOD fades: time in ticks of 1/256 s (bits 0-13) and frame (bits 14-23) (sbox/lod_fade.slangh)
	uint g_nCullLodFadeTicks;	// how long a LOD fade lasts, in ticks; 0: LODs switch at once
	uint g_nCullTransforms;	// bindless slot of the frame's transforms (g_TransformBuffer): for a mesh draw's instances against a receiver mask, and resident meshes' model-space bounds (ResidentLocalBounds); else None
	uint g_nCullRowGroups;		// the dispatch's groups a row: a group per batch, in rows within the device's dispatch limits
	uint g_nCullPad0;
	uint g_nCullPad1;
	uint g_nCullPad2;
};

groupshared uint g_nGroupSurvivors;
groupshared uint g_nGroupTriangles;

// Select the generated LOD using the view's bounds metric and the level stored for this visibility fragment.
uint ViewLevelDraw( uint nDrawRecord, uint4 vLod, float3 vEye, float3 vCenter, float3 vExtents, uint nFragment )
{
	float4 vErrors;
	float2 vMore;
	uint nLevels = LoadLevels( g_nCullLodTable, g_nCullLodCount, nDrawRecord, vErrors, vMore );
	if ( nLevels == 0 )
		return nDrawRecord;

	uint nLevel = PickLod( vLod.z, asfloat( vLod.w ), vEye, vCenter, vExtents, nLevels, vErrors, vMore, nFragment );
	uint2 vRange;
	return nLevel > 0 ? LevelDraw( g_nCullLodTable, nDrawRecord, nLevel, vRange ) : nDrawRecord;
}

void WriteDraw( uint nSlot, uint nTransform, uint nDraw, uint nIndexCount, uint nInstanceCount, uint nFirstIndex, uint nBaseVertex )
{
	g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nTransform );
	g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nDraw );

	uint nCommand = g_nCullCommands + nSlot * 20;
	g_Frame.Store( nCommand, nIndexCount );
	g_Frame.Store( nCommand + 4, nInstanceCount );
	g_Frame.Store( nCommand + 8, nFirstIndex );
	g_Frame.Store( nCommand + 12, nBaseVertex );
	g_Frame.Store( nCommand + 16, g_nCullFirstInstance + nSlot );
}

// The next slot of multi-draw nRun
uint TakeSlot( uint nRun )
{
	uint nIndex;
	g_Frame.InterlockedAdd( g_nCullRuns + nRun * MultiDraw_Size + MultiDraw_Count, 1, nIndex );
	return g_Frame.Load( g_nCullRuns + nRun * MultiDraw_Size + MultiDraw_FirstSlot ) + nIndex;
}

[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	uint nBatch = vGroupId.y * g_nCullRowGroups + vGroupId.x;
	if ( nBatch >= g_nCullBatches )
		return;

	// View record (CullViewRecord): six planes, the camera and the squared size threshold, then whether it's a shadow view
	float4 vPlanes[6];
	// Broadcast the shared view record so the compiler can keep it in scalar registers.
	[unroll]
	for ( uint p = 0; p < 6; p++ )
		vPlanes[p] = WaveReadLaneFirst( asfloat( g_Frame.Load4( g_nCullInput + CullViewRecord_Planes + p * CullViewRecord_PlanesStride ) ) );
	float4 vCamera = WaveReadLaneFirst( asfloat( g_Frame.Load4( g_nCullInput + CullViewRecord_CameraAndThreshold ) ) );
	uint4 vViewFlags = WaveReadLaneFirst( uint4( g_Frame.Load( g_nCullInput + CullViewRecord_Flags ), g_Frame.Load( g_nCullInput + CullViewRecord_KeepsSmallMeshes ), g_Frame.Load( g_nCullInput + CullViewRecord_SettledStamp ), g_Frame.Load( g_nCullInput + CullViewRecord_RestlessStamp ) ) );
	bool bShadow = ( vViewFlags.x & 1 ) != 0;

	// A sun shadow view's receiver mask: its buffer's bindless slot (None: none) and the mask's byte offset in it
	uint2 vReceivers = WaveReadLaneFirst( uint2( g_Frame.Load( g_nCullInput + CullViewRecord_ReceiverMask ), g_Frame.Load( g_nCullInput + CullViewRecord_ReceiverMaskAt ) ) );

	// A resident filter (bits 1-2) and its settled and restless stamps: a batch's casters are kept by when each last moved,
	// their words found by its record's sixth word (none: every one is kept)
	uint nFilter = ( vViewFlags.x >> 1 ) & 3;

	// Resident meshes: whether their size cull is off (a static shadow cache, kept while the camera moves), and their LOD's
	// camera and tangent of half its field of view, and screen width or (a texel view) texels per unit
	bool bMeshSize = ( vViewFlags.y & 1 ) == 0;
	float4 vLodCamera = asfloat( g_Frame.Load4( g_nCullInput + CullViewRecord_LodCamera ) );
	uint4 vLod = uint4( g_Frame.Load( g_nCullInput + CullViewRecord_LodWidth ), g_Frame.Load( g_nCullInput + CullViewRecord_LodTexels ), g_Frame.Load( g_nCullInput + CullViewRecord_LodMode ), g_Frame.Load( g_nCullInput + CullViewRecord_LodUnits ) );
	float flLodWidth = asfloat( vLod.x );
	bool bLodTexels = vLod.y != 0;

	// The sixth BatchRecord word holds the compacted run or the byte offset of the per-instance moved stamps.
	uint nBatchAt = g_nCullInput + CullViewRecord_Size + nBatch * BatchRecord_Size;
	uint4 vBatch = uint4( g_Frame.Load( nBatchAt + BatchRecord_First ), g_Frame.Load( nBatchAt + BatchRecord_Count ), g_Frame.Load( nBatchAt + BatchRecord_Transform ), g_Frame.Load( nBatchAt + BatchRecord_Run ) );
	uint4 vVisibility = uint4( g_Frame.Load( nBatchAt + BatchRecord_FirstVisibility ), g_Frame.Load( nBatchAt + BatchRecord_Moved ), g_Frame.Load( nBatchAt + BatchRecord_Flags ), g_Frame.Load( nBatchAt + BatchRecord_FirstVertexBit ) );
	bool bInstances = ( vVisibility.z & 4 ) != 0;
	bool bMeshes = ( vVisibility.z & 8 ) != 0;
	// Resident meshes: bit 7 means the draw dithers its LOD cross-fades and distance fade (then below LOD 8)
	bool bBatchDithers = ( vVisibility.z & 0x88u ) == 0x88u;
	uint nBatchLod = ( vVisibility.z >> 4 ) & ( bBatchDithers ? 7u : 15u );
	uint nStride = ( vVisibility.z >> 8 ) & BatchStrideMask;

	ByteAddressBuffer fragments = g_bindless_VertexBuffers[ g_nCullFragments ];
	ByteAddressBuffer draws = g_bindless_VertexBuffers[ g_nCullDraws ];

	uint4 vHeader0 = 0;
	uint4 vHeader1 = 0;
	if ( bMeshes )
	{
		LoadMeshHeader( fragments, vBatch.x * ResidentMeshHeader_Size, vHeader0, vHeader1 );
	}

	// Counted for the draw counters (view flag 16), but not a mesh draw's instances, which the CPU culled and counts
	bool bCount = ( vViewFlags.x & 16 ) != 0 && !bInstances;
	uint nSurvivors = 0;
	uint nTriangles = 0;
	if ( nThread == 0 )
	{
		g_nGroupSurvivors = 0;
		g_nGroupTriangles = 0;
	}
	GroupMemoryBarrierWithGroupSync();

	for ( uint nBase = 0; nBase < vBatch.y; nBase += 64 )
	{

		uint i = nBase + nThread;
		if ( i < vBatch.y )
		{
			bool bVisible = true;
			float3 vBoxCenter = 0;
			float3 vBoxExtents = 0;
			uint nTransform;
			uint nDrawRecord;
			uint nBaseDraw;		// the draw record before its level, whose cluster LOD level it may draw
			if ( bInstances )
			{
				nTransform = g_Frame.Load( vBatch.z + i * 4 );
				nDrawRecord = vBatch.x;
				nBaseDraw = nDrawRecord;
			}
			else if ( bMeshes )
			{
				// Resident mesh record: centre and LOD scale, extents and transform slot. Culled as the CPU culls meshes, then
				// kept only where its LOD is the batch's
				uint nMeshAt = ( vBatch.x + 1 + i ) * ResidentMeshRecord_Size;
				float3 vCenter = asfloat( fragments.Load3( nMeshAt + ResidentMeshRecord_Center ) );
				float3 vExtents = asfloat( fragments.Load3( nMeshAt + ResidentMeshRecord_Extents ) );
				PlaceResidentBounds( vHeader0.x, g_nCullTransforms, fragments.Load( nMeshAt + ResidentMeshRecord_Transform ), vCenter, vExtents );
				vBoxCenter = vCenter;
				vBoxExtents = vExtents;

				bVisible = BoundsKept( vPlanes, vCamera, bMeshSize, vCenter, vExtents );

				// Fading in the view that owns LOD fades (flag 64): in its old LOD's batch too, the transform word carrying how
				nTransform = fragments.Load( nMeshAt + ResidentMeshRecord_Transform );
				if ( bVisible )
				{
					float flLodScale = asfloat( fragments.Load( nMeshAt + ResidentMeshRecord_LodScale ) );
					uint nFade;
					bVisible = MeshLodKept( vHeader0, vHeader1, vCenter, flLodScale, vLodCamera, flLodWidth, bLodTexels, ( vViewFlags.x & 64 ) != 0, nTransform, nBatchLod, bBatchDithers, g_nCullLodFadeNow, g_nCullLodFadeTicks, nFade );
					bVisible = bVisible && MeshFadeKept( MeshFadeShare( vHeader0, vHeader1, vCenter, vLodCamera ), bBatchDithers, nFade );
					nTransform |= nFade << 24;
				}
				nDrawRecord = ( vBatch.z & 0x80000000u ) != 0 ? fragments.Load( ( vBatch.z & 0x7fffffffu ) * FragmentRecord_Size + i * 4 ) : vBatch.z;
				nBaseDraw = nDrawRecord;

				// A model without LODs of its own: its draw's generated level, as a fragment's
				if ( bVisible && ( vHeader0.x & 0xff ) <= 1 )
					nDrawRecord = ViewLevelDraw( nDrawRecord, vLod, vLodCamera.xyz, vCenter, vExtents, vVisibility.x != None ? vVisibility.x + i : None );
			}
			else
			{
				// Fragment record: centre and draw record, extents and fragment index (bit 31: casts no shadow)
				uint nFragmentAt = ( vBatch.x + i ) * FragmentRecord_Size;
				float3 vCenter = asfloat( fragments.Load3( nFragmentAt + FragmentRecord_Center ) );
				float3 vExtents = asfloat( fragments.Load3( nFragmentAt + FragmentRecord_Extents ) );
				uint nInstance = fragments.Load( nFragmentAt + FragmentRecord_Instance );
				vBoxCenter = vCenter;
				vBoxExtents = vExtents;

				bVisible = !( bShadow && ( nInstance & 0x80000000u ) != 0 ) && BoundsKept( vPlanes, vCamera, true, vCenter, vExtents );

				nTransform = vBatch.z + ( nInstance & 0x7fffffffu );
				nDrawRecord = fragments.Load( nFragmentAt + FragmentRecord_Draw );
				nBaseDraw = nDrawRecord;

				// Its generated level in this view (LodMode and LodUnits): that level's draw record from here on
				if ( bVisible )
					nDrawRecord = ViewLevelDraw( nDrawRecord, vLod, vLodCamera.xyz, vCenter, vExtents, vVisibility.x != None ? vVisibility.x + i : None );
			}

			if ( nFilter != 0 && vVisibility.y != None && !TakesMoved( nFilter, g_Frame.Load( vVisibility.y + i * 4 ), vViewFlags.z, vViewFlags.w ) )
				bVisible = false;

			bool bMaskCulled = false;

			// Mesh bounds precede the transform slots in g_Frame. The fourth word flags deforming meshes whose pose can
			// escape these bounds.
			bool bInstanceBox = bInstances && ( vReceivers.x != None || ( vViewFlags.x & 8 ) != 0 ) && g_nCullTransforms != None && g_Frame.Load( vBatch.z - 20 ) == 0;
			if ( bVisible && bInstanceBox )
			{
				float3 vModelCenter = asfloat( g_Frame.Load3( vBatch.z - 32 ) );
				float3 vModelExtents = asfloat( g_Frame.Load3( vBatch.z - 16 ) );
				ByteAddressBuffer transforms = g_bindless_VertexBuffers[ g_nCullTransforms ];
				uint nEntry = ( nTransform & 0xffffffu ) * 64;
				float4 vRow0 = asfloat( transforms.Load4( nEntry ) );
				float4 vRow1 = asfloat( transforms.Load4( nEntry + 16 ) );
				float4 vRow2 = asfloat( transforms.Load4( nEntry + 32 ) );
				float3x3 mRotation = float3x3( vRow0.xyz, vRow1.xyz, vRow2.xyz );
				vBoxCenter = mul( mRotation, vModelCenter ) + float3( vRow0.w, vRow1.w, vRow2.w );
				vBoxExtents = mul( abs( mRotation ), vModelExtents );
			}

			// A caster whose shadow reaches no receiver of the view's map (sbox/receiver_mask.slangh)
			if ( bVisible && vReceivers.x != None && ( !bInstances || bInstanceBox ) )
			{
				bVisible = ReceiverMaskKeeps( g_bindless_VertexBuffers[ vReceivers.x ], vReceivers.y, vBoxCenter, vBoxExtents );
				bMaskCulled = !bVisible;
			}

			// The draw record's first index, index count, base vertex and index page
			uint nDrawAt = nDrawRecord * DrawRecord_Size;
			uint4 vDraw = uint4( draws.Load( nDrawAt + DrawRecord_FirstIndex ), draws.Load( nDrawAt + DrawRecord_IndexCount ), draws.Load( nDrawAt + DrawRecord_BaseVertex ), draws.Load( nDrawAt + DrawRecord_IndexPage ) );
			uint nFragment = vVisibility.x != None ? vVisibility.x + i : None;

			// The triangles the receiver mask left out, counted for whether it pays (CullStats slot 0, which no view's counts use)
			uint nMaskCulled = WaveActiveSum( bMaskCulled ? vDraw.y / 3 : 0u );
			if ( nMaskCulled != 0 && ( vViewFlags.x & 16 ) != 0 && WaveIsFirstLane() )
				CountMaskCulled( nMaskCulled );
			uint nVertexBase = vVisibility.w != None ? vVisibility.w + i * nStride : None;

			// Its cluster LOD level where this view's meshlet cull cuts it and forward draws the same cut (DrawsClusters)
			bool bCluster = false;
			uint nCluster = bVisible && g_nCullRuns != 0 ? ClusterLevelDraw( g_nCullLodTable, g_nCullLodCount, nBaseDraw ) : None;
			if ( nCluster != None )
			{
				bool bIds = nFragment != None && nVertexBase != None;
				bool bListedHere = bIds && ( vVisibility.z & 2 ) != 0 && g_Stamps.Load( nFragment * 4 ) == g_nCullFrame;
				bCluster = DrawsClusters( nCluster, g_nCullMeshletRuns, vVisibility.z, true, bShadow, bIds, bListedHere );
				if ( bCluster )
				{
					nDrawRecord = nCluster;
					nDrawAt = nDrawRecord * DrawRecord_Size;
					vDraw = uint4( draws.Load( nDrawAt + DrawRecord_FirstIndex ), draws.Load( nDrawAt + DrawRecord_IndexCount ), draws.Load( nDrawAt + DrawRecord_BaseVertex ), draws.Load( nDrawAt + DrawRecord_IndexPage ) );
				}
			}

			// A fragment the view's tests and filter keep, not one left for the Hi-Z's second phase
			bool bDeferred = g_nCullRuns != 0 && bVisible && HiZDeferred( vViewFlags, vVisibility, vBoxCenter, vBoxExtents, nTransform, nDrawRecord, vDraw.xyz, nVertexBase, nFragment, vBatch.w, true, g_nCullMeshletRuns, bInstanceBox, bCluster );
			if ( bCount && bVisible && !bDeferred )
			{
				nSurvivors++;
				nTriangles += vDraw.y / 3;
			}

			if ( g_nCullRuns == 0 )
			{
				// Without compacting every fragment keeps its slot, with no instance where it's culled
				WriteDraw( vBatch.w + i, nTransform, nDrawRecord, vDraw.y, bVisible ? 1u : 0u, vDraw.x, vDraw.z );
			}
			else if ( bVisible && !bDeferred )
			{
				// Forward over a fragment the prepass drew ids for this frame: listed for the compaction pass
				bool bListed = false;
				if ( ( vVisibility.z & 2 ) != 0 && nFragment != None && nVertexBase != None && g_Stamps.Load( nFragment * 4 ) == g_nCullFrame )
				{
					uint nAt;
					g_Frame.InterlockedAdd( g_nCullListed, 1, nAt );
					uint nEntry = g_nCullListed + ListedArguments_Size + nAt * ListedFragment_Size;
					g_Frame.Store( nEntry + ListedFragment_Transform, nTransform );
					g_Frame.Store( nEntry + ListedFragment_Draw, nDrawRecord );
					g_Frame.Store( nEntry + ListedFragment_VertexBase, nVertexBase + vDraw.z );
					g_Frame.Store( nEntry + ListedFragment_Run, vBatch.w );
					g_Frame.Store( nEntry + ListedFragment_CompactRun, vVisibility.y );
					g_Frame.Store( nEntry + ListedFragment_Fragment, nFragment );
					bListed = true;
				}

				// The meshlet pass consumes the compute list. Buckets with the task-run bit set instead reserve one
				// task group per fragment in borealis_meshlet_ids.
				bool bMeshlets = !bListed && ( vVisibility.z & 1 ) != 0 && ( vVisibility.z & BatchWhole ) == 0 && ( bShadow || ( vVisibility.z & 12 ) == 0 || bCluster ) && g_nCullMeshletRuns != None && g_bindless_VertexBuffers[ g_nCullMeshletRuns ].Load( nDrawRecord * MeshletRun_Size + MeshletRun_Count ) - 1 < 4096u;
				if ( bMeshlets && ( vVisibility.y & TaskRun ) != 0 )
				{
					uint nSlot = TakeSlot( vVisibility.y & ~TaskRun );
					g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nTransform );
					g_Frame.Store( g_nCullInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nDrawRecord );
					g_Frame.Store( g_nCullFragmentWords + ( g_nCullFirstInstance + nSlot ) * 4, nFragment != None ? nVertexBase : None );
					g_Frame.Store( g_nCullCommands + nSlot * 20, nFragment );
					if ( nFragment != None )
						g_Stamps.Store( nFragment * 4, g_nCullFrame );
					bListed = true;
				}
				else if ( bMeshlets )
				{
					uint nAt;
					g_Frame.InterlockedAdd( g_nCullListed, 1, nAt );
					uint nEntry = g_nCullListed + ListedArguments_Size + nAt * ListedFragment_Size;
					g_Frame.Store( nEntry + ListedFragment_Transform, nTransform );
					g_Frame.Store( nEntry + ListedFragment_Draw, nDrawRecord );
					g_Frame.Store( nEntry + ListedFragment_VertexBase, nFragment != None ? nVertexBase : None );
					g_Frame.Store( nEntry + ListedFragment_Run, vBatch.w );
					g_Frame.Store( nEntry + ListedFragment_CompactRun, vVisibility.y );
					g_Frame.Store( nEntry + ListedFragment_Reserved0, 0 );
					g_Frame.Store( nEntry + ListedFragment_Reserved1, 0 );
					g_Frame.Store( nEntry + ListedFragment_Fragment, nFragment );
					if ( nFragment != None )
						g_Stamps.Store( nFragment * 4, g_nCullFrame );
					bListed = true;
				}

				if ( !bListed )
				{
					uint nSlot = TakeSlot( vBatch.w );
					WriteDraw( nSlot, nTransform, nDrawRecord, vDraw.y, 1, vDraw.x, vDraw.z );

					// The prepass's ids: this instance's fragment, and its stamp for forward this frame
					if ( ( vVisibility.z & 1 ) != 0 && nFragment != None )
					{
						g_Frame.Store( g_nCullFragmentWords + ( g_nCullFirstInstance + nSlot ) * 4, nVertexBase );
						g_Stamps.Store( nFragment * 4, g_nCullFrame );
					}
				}
			}
		}

	}

	// The group's survivors: one atomic a batch, in the pass kind and slot the view says
	if ( nSurvivors > 0 )
	{
		InterlockedAdd( g_nGroupSurvivors, nSurvivors );
		InterlockedAdd( g_nGroupTriangles, nTriangles );
	}
	GroupMemoryBarrierWithGroupSync();
	if ( nThread == 0 && g_nGroupSurvivors > 0 )
		CountSurvivors( vViewFlags.x, 1, g_nGroupSurvivors, g_nGroupTriangles );
}

