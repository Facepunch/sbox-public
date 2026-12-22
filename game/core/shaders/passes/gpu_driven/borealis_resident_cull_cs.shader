// borealis_resident_cull_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Borealis resident cull: culls every view's resident batches in one dispatch, a thread per entry looping over the views, and writes their instance records and indirect commands.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"
#include "sbox/record_offsets.slangh"
#include "sbox/lod_fade.slangh"
#include "sbox/gpu_driven_cull.slangh"
#include "sbox/receiver_mask.slangh"

// The visibility-driven forward pass: each fragment's frame stamp, written where a prepass view draws ids and read by its
// forward view in the next dispatch
RWByteAddressBuffer g_Stamps < Attribute( "BorealisCullStamps" ); >;

cbuffer BorealisResidentCull_t
{
	uint g_nResidentItems;		// byte offset of the items, 32 bytes each (ResidentCullItem)
	uint g_nResidentItemCount;
	uint g_nResidentViews;		// byte offset of the views, 32 bytes each (ResidentCullView)
	uint g_nResidentEntries;	// threads: every item's entries
	uint g_nResidentFragments;	// bindless slot of the fragment table
	uint g_nResidentDraws;		// bindless slot of the draw table
	uint g_nResidentFrame;		// this frame's stamp
	uint g_nResidentFrameSlot;	// bindless slot of g_Frame, read there where a whole wave reads the same words
	uint g_nResidentExpand;		// not 0: expand one plan's entries (g_Frame is its records), writing its entry records here
	uint g_nResidentExpandMap;	// its entry map
	uint g_nResidentExpandHeaders;	// its batches' headers
	uint g_nResidentMeshletRuns;	// bindless slot of the meshlet runs (16 bytes per draw record), or None
	uint g_nResidentLodTable;		// bindless slot of the generated LOD table (128 bytes per draw record), or None
	uint g_nResidentLodCount;		// draw records the LOD table covers
	uint g_nResidentLodFadeNow;	// this frame's stamp for LOD fades: time in ticks of 1/256 s (bits 0-13) and frame (bits 14-23) (sbox/lod_fade.slangh)
	uint g_nResidentLodFadeTicks;	// how long a LOD fade lasts, in ticks; 0: LODs switch at once
	uint g_nResidentSqueeze;		// not 0: squeeze the empty commands out of multi-draws: byte offset of a table of them, two words each (run record, commands)
	uint g_nResidentSqueezeRuns;	// the table's multi-draws, a group each
	uint g_nResidentMerge;		// not 0: one-instance draws of the same command share an instanced one (WaveTakeDrawSlot)
	uint g_nResidentRowGroups;	// the dispatch's groups a row: in rows within the device's dispatch limits
	uint g_nResidentGroups;		// nonzero: byte offset of (original first entry, possible views) per dispatched group
	uint g_nResidentGroupCount;
	uint g_nResidentPacked;		// expansion of a plan with shared mesh records and a one-word entry map
};

// A batch record (BatchRecord) as the culls read it: first, count, transform and run; then first visibility fragment,
// moved words or compacted run, flags and first vertex bit
void LoadBatch( ByteAddressBuffer records, uint nAt, out uint4 vBatch, out uint4 vVisibility )
{
	vBatch = uint4( records.Load( nAt + BatchRecord_First ), records.Load( nAt + BatchRecord_Count ), records.Load( nAt + BatchRecord_Transform ), records.Load( nAt + BatchRecord_Run ) );
	vVisibility = uint4( records.Load( nAt + BatchRecord_FirstVisibility ), records.Load( nAt + BatchRecord_Moved ), records.Load( nAt + BatchRecord_Flags ), records.Load( nAt + BatchRecord_FirstVertexBit ) );
}

void LoadBatch( RWByteAddressBuffer records, uint nAt, out uint4 vBatch, out uint4 vVisibility )
{
	vBatch = uint4( records.Load( nAt + BatchRecord_First ), records.Load( nAt + BatchRecord_Count ), records.Load( nAt + BatchRecord_Transform ), records.Load( nAt + BatchRecord_Run ) );
	vVisibility = uint4( records.Load( nAt + BatchRecord_FirstVisibility ), records.Load( nAt + BatchRecord_Moved ), records.Load( nAt + BatchRecord_Flags ), records.Load( nAt + BatchRecord_FirstVertexBit ) );
}

// All lanes participate. Count contributing lanes with one atomic per wave.
uint WaveAppend( bool bTake, uint nCounter )
{
	uint nCount = WaveActiveCountBits( bTake );
	uint nBase = 0;
	if ( nCount > 0 && WaveIsFirstLane() )
		g_Frame.InterlockedAdd( nCounter, nCount, nBase );
	return WaveReadLaneFirst( nBase ) + WavePrefixCountBits( bTake );
}

// Lanes targeting the same multi-draw share one slot allocation. All lanes participate.
uint WaveTakeSlot( bool bTake, uint nRuns, uint nRun, ByteAddressBuffer frame )
{
	uint nSlot = 0;
	bool bPending = bTake;
	while ( WaveActiveAnyTrue( bPending ) )
	{
		uint nLeader = WaveActiveMin( bPending ? nRun : None );
		bool bMine = bPending && nRun == nLeader;
		uint nCount = WaveActiveCountBits( bMine );
		uint nPrefix = WavePrefixCountBits( bMine );
		uint nBase = 0;
		if ( WaveIsFirstLane() )
		{
			g_Frame.InterlockedAdd( nRuns + nLeader * MultiDraw_Size + MultiDraw_Count, nCount, nBase );
			nBase += frame.Load( nRuns + nLeader * MultiDraw_Size + MultiDraw_FirstSlot );
		}
		nBase = WaveReadLaneFirst( nBase );
		if ( bMine )
		{
			nSlot = nBase + nPrefix;
			bPending = false;
		}
	}
	return nSlot;
}

// All lanes participate in grouping matching runs and commands into consecutive instance slots. The first lane writes
// the instanced command and the remaining lanes leave empty commands for the squeeze pass.
uint WaveTakeDrawSlot( bool bTake, uint nRuns, uint nRun, uint3 vCommand, ByteAddressBuffer frame, out uint nGroupCount, out bool bGroupFirst )
{
	uint nSlot = 0;
	nGroupCount = 0;
	bGroupFirst = false;
	bool bPending = bTake;
	uint nLane = WaveGetLaneIndex();

	uint3 vKey = g_nResidentMerge != 0 ? vCommand : uint3( nLane, 0, 0 );
	while ( WaveActiveAnyTrue( bPending ) )
	{
		uint nLeader = WaveActiveMin( bPending ? nLane : None );
		uint nLeaderRun = WaveReadLaneAt( nRun, nLeader );
		uint3 vLeaderKey = WaveReadLaneAt( vKey, nLeader );
		bool bMine = bPending && nRun == nLeaderRun && all( vKey == vLeaderKey );
		uint nCount = WaveActiveCountBits( bMine );
		uint nPrefix = WavePrefixCountBits( bMine );
		uint nBase = 0;
		if ( nLane == nLeader )
		{
			g_Frame.InterlockedAdd( nRuns + nLeaderRun * MultiDraw_Size + MultiDraw_Count, nCount, nBase );
			nBase += frame.Load( nRuns + nLeaderRun * MultiDraw_Size + MultiDraw_FirstSlot );
		}
		nBase = WaveReadLaneAt( nBase, nLeader );
		if ( bMine )
		{
			nSlot = nBase + nPrefix;
			nGroupCount = nCount;
			bGroupFirst = nPrefix == 0;
			bPending = false;
		}
	}
	return nSlot;
}

// Mesh plans with a single draw per batch share a placement across LODs. The map packs element, batch and
// prepass bit into one word. The batch's count word holds the byte offset of its placements and a writer bit.
static const uint PackedHeaderBytes = ResidentMeshHeader_Size + 16;
uint2 UnpackEntry( uint n )
{
	return uint2( ( n & 0x80000000u ) | ( ( n >> 16 ) & 0x7fffu ), n & 0xffffu );
}

// Expand the host tables into video memory. The first resident mesh in each batch copies its group header.
void ExpandEntry( uint n, out float3 vBoundsMin, out float3 vBoundsMax )
{
	vBoundsMin = 1e30;
	vBoundsMax = -1e30;
	if ( n >= g_nResidentEntries )
		return;

	uint nMapAt = g_nResidentExpandMap + n * ResidentCullEntry_Size;
	uint2 vMap = g_nResidentPacked != 0 ? UnpackEntry( g_Frame.Load( g_nResidentExpandMap + n * 4 ) )
		: uint2( g_Frame.Load( nMapAt + ResidentCullEntry_Batch ), g_Frame.Load( nMapAt + ResidentCullEntry_Element ) );
	uint nBatch = vMap.x & 0x7fffffffu;
	uint i = vMap.y;
	uint4 vBatch;
	uint4 vVisibility;
	LoadBatch( g_Frame, nBatch * BatchRecord_Size, vBatch, vVisibility );
	ByteAddressBuffer fragments = g_bindless_VertexBuffers[ g_nResidentFragments ];
	ByteAddressBuffer draws = g_bindless_VertexBuffers[ g_nResidentDraws ];

	if ( g_nResidentPacked != 0 )
	{
		uint nSource = ( vBatch.x + 1 + i ) * ResidentMeshRecord_Size;
		uint4 vLow = fragments.Load4( nSource );
		uint4 vHigh = fragments.Load4( nSource + 16 );
		vBoundsMin = asfloat( vLow.xyz ) - asfloat( vHigh.xyz );
		vBoundsMax = asfloat( vLow.xyz ) + asfloat( vHigh.xyz );
		if ( ( vBatch.y & 1 ) != 0 )
		{
			uint nDest = ( vBatch.y & ~1u ) + i * ResidentMeshRecord_Size;
			g_Frame.Store4( nDest, vLow );
			g_Frame.Store4( nDest + 16, vHigh );
		}
		if ( i == 0 )
		{
			uint nHeader = g_nResidentExpandHeaders + nBatch * PackedHeaderBytes;
			g_Frame.Store4( nHeader, fragments.Load4( vBatch.x * ResidentMeshHeader_Size ) );
			g_Frame.Store4( nHeader + 16, fragments.Load4( vBatch.x * ResidentMeshHeader_Size + 16 ) );
			g_Frame.Store3( nHeader + ResidentMeshHeader_Size, draws.Load3( vBatch.z * DrawRecord_Size + DrawRecord_FirstIndex ) );
		}
		return;
	}

	uint3 vCenter;
	uint3 vExtents;
	uint nTransform;
	uint nDrawRecord;
	uint nLast;
	if ( ( vVisibility.z & 8 ) != 0 )
	{
		// Resident mesh record (ResidentMeshRecord)
		uint nMeshAt = ( vBatch.x + 1 + i ) * ResidentMeshRecord_Size;
		vCenter = fragments.Load3( nMeshAt + ResidentMeshRecord_Center );
		vExtents = fragments.Load3( nMeshAt + ResidentMeshRecord_Extents );
		nTransform = fragments.Load( nMeshAt + ResidentMeshRecord_Transform );
		nDrawRecord = ( vBatch.z & 0x80000000u ) != 0 ? fragments.Load( ( vBatch.z & 0x7fffffffu ) * FragmentRecord_Size + i * 4 ) : vBatch.z;
		nLast = fragments.Load( nMeshAt + ResidentMeshRecord_LodScale );
		if ( i == 0 )
		{
			// Its group's header (ResidentMeshHeader), copied whole
			[unroll]
			for ( uint w = 0; w < ResidentMeshHeader_Size; w += 4 )
				g_Frame.Store( g_nResidentExpandHeaders + nBatch * ResidentMeshHeader_Size + w, fragments.Load( vBatch.x * ResidentMeshHeader_Size + w ) );
		}
	}
	else
	{
		// Fragment record (FragmentRecord): bit 31 of its instance word: it casts no shadow
		uint nFragmentAt = ( vBatch.x + i ) * FragmentRecord_Size;
		uint nInstance = fragments.Load( nFragmentAt + FragmentRecord_Instance );
		vCenter = fragments.Load3( nFragmentAt + FragmentRecord_Center );
		vExtents = fragments.Load3( nFragmentAt + FragmentRecord_Extents );
		nTransform = vBatch.z + ( nInstance & 0x7fffffffu );
		nDrawRecord = fragments.Load( nFragmentAt + FragmentRecord_Draw );
		nLast = nInstance >> 31;
	}

	// The draw record's first index, index count and base vertex
	uint nDrawAt = nDrawRecord * DrawRecord_Size;
	uint nAt = g_nResidentExpand + n * ResidentCullEntryRecord_Size;
	g_Frame.Store3( nAt + ResidentCullEntryRecord_Center, vCenter );
	g_Frame.Store( nAt + ResidentCullEntryRecord_Transform, nTransform );
	g_Frame.Store3( nAt + ResidentCullEntryRecord_Extents, vExtents );
	g_Frame.Store( nAt + ResidentCullEntryRecord_Draw, nDrawRecord );
	g_Frame.Store( nAt + ResidentCullEntryRecord_FirstIndex, draws.Load( nDrawAt + DrawRecord_FirstIndex ) );
	g_Frame.Store( nAt + ResidentCullEntryRecord_IndexCount, draws.Load( nDrawAt + DrawRecord_IndexCount ) );
	g_Frame.Store( nAt + ResidentCullEntryRecord_BaseVertex, draws.Load( nDrawAt + DrawRecord_BaseVertex ) );
	g_Frame.Store( nAt + ResidentCullEntryRecord_Last, nLast );
	vBoundsMin = asfloat( vCenter ) - asfloat( vExtents );
	vBoundsMax = asfloat( vCenter ) + asfloat( vExtents );
}

// Each group of 64 entries' bounds, written after its plan's entry records: min then max, 16 bytes each (the culls skip a group no
// view can see by them before reading its entries). Entries are expanded in the same groups the culls run in
static const uint GroupBoundsBytes = 32;
groupshared float3 g_vGroupMin[64];
groupshared float3 g_vGroupMax[64];

void Expand( uint nGroup, uint nThread )
{
	float3 vMin;
	float3 vMax;
	ExpandEntry( nGroup * 64 + nThread, vMin, vMax );
	g_vGroupMin[nThread] = vMin;
	g_vGroupMax[nThread] = vMax;
	GroupMemoryBarrierWithGroupSync();
	for ( uint nStride = 32; nStride > 0; nStride >>= 1 )
	{
		if ( nThread < nStride )
		{
			g_vGroupMin[nThread] = min( g_vGroupMin[nThread], g_vGroupMin[nThread + nStride] );
			g_vGroupMax[nThread] = max( g_vGroupMax[nThread], g_vGroupMax[nThread + nStride] );
		}
		GroupMemoryBarrierWithGroupSync();
	}

	// Widened a little: a group is skipped only when every view's plane clearly rejects it
	if ( nThread == 0 && nGroup * 64 < g_nResidentEntries )
	{
		float3 vLow = g_vGroupMin[0] - abs( g_vGroupMin[0] ) * 1e-5 - 1e-3;
		float3 vHigh = g_vGroupMax[0] + abs( g_vGroupMax[0] ) * 1e-5 + 1e-3;
		uint nBoundsAt = g_nResidentExpand + ( g_nResidentPacked != 0 ? 0 : g_nResidentEntries * ResidentCullEntryRecord_Size ) + nGroup * GroupBoundsBytes;
		g_Frame.Store4( nBoundsAt, uint4( asuint( vLow ), 0 ) );
		g_Frame.Store4( nBoundsAt + 16, uint4( asuint( vHigh ), 0 ) );
	}
}

// Compact commands in order after culling. Instance records stay in place because each command carries its first
// instance.
groupshared uint g_nSqueezeKeep[2];

void Squeeze( uint nGroup, uint nThread )
{
	if ( nGroup >= g_nResidentSqueezeRuns )
		return;

	uint2 vRun = g_Frame.Load2( g_nResidentSqueeze + nGroup * 8 );
	uint nFirst = g_Frame.Load( vRun.x + MultiDraw_FirstSlot );
	uint nCount = g_Frame.Load( vRun.x + MultiDraw_Count );
	uint nKept = 0;
	for ( uint nBlock = 0; nBlock < nCount; nBlock += 64 )
	{
		uint i = nBlock + nThread;
		uint4 vCommand = 0;
		uint nFirstInstance = 0;
		bool bKeep = false;
		if ( i < nCount )
		{
			uint nAt = vRun.y + ( nFirst + i ) * 20;
			vCommand = g_Frame.Load4( nAt );
			nFirstInstance = g_Frame.Load( nAt + 16 );
			bKeep = vCommand.y != 0;
		}

		// Use group indices, not wave lane order. The two words cover the whole block on any wave size.
		if ( nThread < 2 )
			g_nSqueezeKeep[nThread] = 0;
		GroupMemoryBarrierWithGroupSync();
		uint nBit = 1u << ( nThread & 31 );
		if ( bKeep )
			InterlockedOr( g_nSqueezeKeep[nThread >> 5], nBit );

		// Finish reading every command in the block before any lane overwrites an earlier slot.
		AllMemoryBarrierWithGroupSync();
		uint nLow = g_nSqueezeKeep[0];
		uint nHigh = g_nSqueezeKeep[1];
		uint nBefore = nThread < 32 ? countbits( nLow & ( nBit - 1 ) )
			: countbits( nLow ) + countbits( nHigh & ( nBit - 1 ) );
		uint nTotal = countbits( nLow ) + countbits( nHigh );

		uint nTo = nKept + nBefore;
		if ( bKeep && nTo != i )
		{
			uint nAt = vRun.y + ( nFirst + nTo ) * 20;
			g_Frame.Store4( nAt, vCommand );
			g_Frame.Store( nAt + 16, nFirstInstance );
		}

		// Only the flags are reused: a block writes below the next one's first command, which is where that block reads
		nKept += nTotal;
		GroupMemoryBarrierWithGroupSync();
	}

	// Only when it changes: with nothing dropped (an empty run passes no barrier) other lanes may still be reading the count
	if ( nThread == 0 && nKept != nCount )
		g_Frame.Store( vRun.x + MultiDraw_Count, nKept );
}

[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	// The groups in rows (BackendDevice.CullRowGroups): those past the work return in each mode
	uint nGroup = vGroupId.y * g_nResidentRowGroups + vGroupId.x;
	if ( g_nResidentExpand != 0 )
	{
		Expand( nGroup, nThread );
		return;
	}

	if ( g_nResidentSqueeze != 0 )
	{
		Squeeze( nGroup, nThread );
		return;
	}

	// What the CPU wrote (items, views, view records, multi-draws' first slots) is read through the frame's bindless slot,
	// which the shader never writes: the same words for the whole wave
	ByteAddressBuffer frame = g_bindless_VertexBuffers[ g_nResidentFrameSlot ];

	// Its item: the last whose first entry is at or before the group's. An item is one plan's batches and the views that
	// cull them; items start on a multiple of 64 threads, so a group reads one item
	uint nGroupEntry = nGroup * 64;
	uint nPossibleViews = 0xffffffffu;
	if ( g_nResidentGroups != 0 )
	{
		if ( nGroup >= g_nResidentGroupCount )
			return;
		uint2 vGroup = frame.Load2( g_nResidentGroups + nGroup * 8 );
		nGroupEntry = vGroup.x;
		nPossibleViews = vGroup.y;
	}
	uint nItem = 0;
	uint nHigh = g_nResidentItemCount > 0 ? g_nResidentItemCount - 1 : 0;
	while ( nItem < nHigh )
	{
		uint nMid = ( nItem + nHigh + 1 ) / 2;
		if ( frame.Load( g_nResidentItems + nMid * ResidentCullItem_Size + ResidentCullItem_FirstEntry ) <= nGroupEntry )
			nItem = nMid;
		else
			nHigh = nMid - 1;
	}

	// Item fields are the entry range, plan buffer and entry map offset, followed by the view range and offsets of
	// entry records and batch headers.
	uint nItemAt = g_nResidentItems + nItem * ResidentCullItem_Size;
	uint4 vItem = uint4( frame.Load( nItemAt + ResidentCullItem_FirstEntry ), frame.Load( nItemAt + ResidentCullItem_Entries ), frame.Load( nItemAt + ResidentCullItem_Records ), frame.Load( nItemAt + ResidentCullItem_EntryMap ) );
	uint4 vItemViews = uint4( frame.Load( nItemAt + ResidentCullItem_FirstView ), frame.Load( nItemAt + ResidentCullItem_Views ), frame.Load( nItemAt + ResidentCullItem_EntryRecords ), frame.Load( nItemAt + ResidentCullItem_Headers ) );
	// The header offset's high bit selects the shared layout for this item independently of other plans.
	bool bPacked = ( vItemViews.w & 0x80000000u ) != 0;
	vItemViews.w &= 0x7fffffffu;
	uint nLocal = nGroupEntry + nThread - vItem.x;
	bool bActive = g_nResidentItemCount > 0 && nGroupEntry + nThread < g_nResidentEntries && nLocal < vItem.y;

	uint nGroupViews = 0xffffffffu;
	// Reject the whole group before reading entry records if its expanded bounds miss every view.
	if ( bActive || ( g_nResidentItemCount > 0 && nGroupEntry < g_nResidentEntries && nGroupEntry - vItem.x < vItem.y ) )
	{
		ByteAddressBuffer boundsRecords = g_bindless_VertexBuffers[ vItem.z ];
		uint nBoundsAt = vItemViews.z + ( bPacked ? 0 : vItem.y * ResidentCullEntryRecord_Size ) + ( ( nGroupEntry - vItem.x ) / 64 ) * GroupBoundsBytes;
		float3 vGroupLow = asfloat( boundsRecords.Load3( nBoundsAt ) );
		float3 vGroupHigh = asfloat( boundsRecords.Load3( nBoundsAt + 16 ) );
		float3 vGroupCenter = ( vGroupLow + vGroupHigh ) * 0.5;
		float3 vGroupExtents = ( vGroupHigh - vGroupLow ) * 0.5;
		nGroupViews = 0;
		for ( uint nGroupView = 0; nGroupView < vItemViews.y; nGroupView++ )
		{
			uint nGroupViewAt = g_nResidentViews + ( vItemViews.x + nGroupView ) * ResidentCullView_Size;
			uint nGroupViewRecord = frame.Load( nGroupViewAt + ResidentCullView_View );
			bool bInside = true;
			[unroll]
			for ( uint nPlane = 0; nPlane < 6; nPlane++ )
				bInside = bInside && Inside( asfloat( frame.Load4( nGroupViewRecord + CullViewRecord_Planes + nPlane * CullViewRecord_PlanesStride ) ), vGroupCenter, vGroupExtents );
			if ( bInside || nGroupView >= 32 )
				nGroupViews |= 1u << ( nGroupView & 31 );
		}

		// Output ranges only have room for the views this group was counted in.
		nGroupViews &= nPossibleViews;
		if ( nGroupViews == 0 )
			return;
	}

	// The entry: its batch and its place in it
	ByteAddressBuffer records = g_bindless_VertexBuffers[ vItem.z ];
	uint nMapAt = vItem.w + nLocal * ResidentCullEntry_Size;
	uint2 vMap = 0;
	if ( bActive )
		vMap = bPacked ? UnpackEntry( records.Load( vItem.w + nLocal * 4 ) )
			: uint2( records.Load( nMapAt + ResidentCullEntry_Batch ), records.Load( nMapAt + ResidentCullEntry_Element ) );
	uint i = vMap.y;

	// Forward: whether the view's prepass draws ids for it (ResidentCullEntry.PrepassIds)
	bool bPrepassIds = ( vMap.x & 0x80000000u ) != 0;
	vMap.x &= 0x7fffffffu;

	// BatchRecord uses the same layout as borealis_gpu_driven_cull_cs. For resident meshes, bit 31 of the draw field
	// selects a per-mesh draw table.
	uint4 vBatch = 0;
	uint4 vVisibility = 0;
	if ( bActive )
		LoadBatch( records, vMap.x * BatchRecord_Size, vBatch, vVisibility );
	bool bMeshes = ( vVisibility.z & 8 ) != 0;
	// Resident meshes: bit 7 means the draw dithers its LOD cross-fades and distance fade (then below LOD 8)
	bool bBatchDithers = ( vVisibility.z & 0x88u ) == 0x88u;
	uint nBatchLod = ( vVisibility.z >> 4 ) & ( bBatchDithers ? 7u : 15u );
	uint nStride = ( vVisibility.z >> 8 ) & BatchStrideMask;

	// The entry's bounds, transform slot and draw, read once for every view from its entry record (written by the expand
	// dispatch), and a resident mesh batch's header
	float3 vCenter = 0;
	float3 vExtents = 0;
	float flLodScale = 0;
	uint4 vHeader0 = 0;
	uint4 vHeader1 = 0;
	bool bNoShadow = false;
	uint nTransform = 0;
	uint nDrawRecord = 0;
	uint4 vDraw = 0;
	if ( bActive )
	{
		if ( bPacked )
		{
			uint nMesh = ( vBatch.y & ~1u ) + i * ResidentMeshRecord_Size;
			vCenter = asfloat( records.Load3( nMesh + ResidentMeshRecord_Center ) );
			vExtents = asfloat( records.Load3( nMesh + ResidentMeshRecord_Extents ) );
			flLodScale = asfloat( records.Load( nMesh + ResidentMeshRecord_LodScale ) );
			nTransform = records.Load( nMesh + ResidentMeshRecord_Transform );
			nDrawRecord = vBatch.z;
			uint nHeader = vItemViews.w + vMap.x * PackedHeaderBytes;
			LoadMeshHeader( records, nHeader, vHeader0, vHeader1 );
			vDraw = uint4( records.Load3( nHeader + ResidentMeshHeader_Size ), 0 );
		}
		else
		{
			uint nAt = vItemViews.z + nLocal * ResidentCullEntryRecord_Size;
			vCenter = asfloat( records.Load3( nAt + ResidentCullEntryRecord_Center ) );
			nTransform = records.Load( nAt + ResidentCullEntryRecord_Transform );
			vExtents = asfloat( records.Load3( nAt + ResidentCullEntryRecord_Extents ) );
			nDrawRecord = records.Load( nAt + ResidentCullEntryRecord_Draw );
			vDraw = uint4( records.Load( nAt + ResidentCullEntryRecord_FirstIndex ), records.Load( nAt + ResidentCullEntryRecord_IndexCount ), records.Load( nAt + ResidentCullEntryRecord_BaseVertex ), 0 );
			uint nLast = records.Load( nAt + ResidentCullEntryRecord_Last );
			if ( bMeshes )
			{
				flLodScale = asfloat( nLast );
				LoadMeshHeader( records, vItemViews.w + vMap.x * ResidentMeshHeader_Size, vHeader0, vHeader1 );
			}
			else
			{
				bNoShadow = nLast != 0;
			}
		}
	}

	uint nFragment = vVisibility.x != None ? vVisibility.x + i : None;
	uint nVertexBase = vVisibility.w != None ? vVisibility.w + i * nStride : None;

	// A fragment's generated levels, or a resident mesh's of a model without LODs of its own, read once for every view
	uint nLevels = 0;
	float4 vLodErrors = 0;
	float2 vLodMore = 0;
	if ( bActive && ( !bMeshes || ( vHeader0.x & 0xff ) <= 1 ) )
		nLevels = LoadLevels( g_nResidentLodTable, g_nResidentLodCount, nDrawRecord, vLodErrors, vLodMore );

	// Each 32-byte ResidentCullView points to the CullViewRecord and output ranges. All lanes must reach the wave
	// operations for each active view, including lanes culled from that view.
	for ( uint v = 0; v < vItemViews.y; v++ )
	{
		// A view that reaches none of the group's bounds keeps none of its entries (the same for the whole group)
		if ( v < 32 && ( ( nGroupViews >> v ) & 1 ) == 0 )
			continue;
		uint nViewAt = g_nResidentViews + ( vItemViews.x + v ) * ResidentCullView_Size;
		uint4 vView = uint4( frame.Load( nViewAt + ResidentCullView_View ), frame.Load( nViewAt + ResidentCullView_Instances ), frame.Load( nViewAt + ResidentCullView_Commands ), frame.Load( nViewAt + ResidentCullView_Runs ) );
		uint4 vViewOut = uint4( frame.Load( nViewAt + ResidentCullView_FirstInstance ), frame.Load( nViewAt + ResidentCullView_FragmentWords ), frame.Load( nViewAt + ResidentCullView_Listed ), frame.Load( nViewAt + ResidentCullView_Flags ) );
		uint4 vViewFlags = uint4( frame.Load( vView.x + CullViewRecord_Flags ), frame.Load( vView.x + CullViewRecord_KeepsSmallMeshes ), frame.Load( vView.x + CullViewRecord_SettledStamp ), frame.Load( vView.x + CullViewRecord_RestlessStamp ) );
		bool bKept = bActive && !( ( vViewFlags.x & 1 ) != 0 && bNoShadow );

		// A resident filter: the casters it keeps by when each last moved, whose words the batch record's sixth word finds
		uint nFilter = ( vViewFlags.x >> 1 ) & 3;
		if ( bKept && nFilter != 0 && vVisibility.y != None )
			bKept = TakesMoved( nFilter, records.Load( vVisibility.y + i * 4 ), vViewFlags.z, vViewFlags.w );

		float4 vPlanes[6];
		[unroll]
		for ( uint p = 0; p < 6; p++ )
			vPlanes[p] = asfloat( frame.Load4( vView.x + CullViewRecord_Planes + p * CullViewRecord_PlanesStride ) );
		float4 vCamera = asfloat( frame.Load4( vView.x + CullViewRecord_CameraAndThreshold ) );
		bKept = bKept && BoundsKept( vPlanes, vCamera, !bMeshes || ( vViewFlags.y & 1 ) == 0, vCenter, vExtents );

		// A sun shadow view's receiver mask (sbox/receiver_mask.slangh): a caster whose shadow reaches no receiver of its map
		uint2 vReceivers = uint2( frame.Load( vView.x + CullViewRecord_ReceiverMask ), frame.Load( vView.x + CullViewRecord_ReceiverMaskAt ) );
		bool bMaskCulled = false;
		if ( bKept && vReceivers.x != None )
		{
			bKept = ReceiverMaskKeeps( g_bindless_VertexBuffers[ vReceivers.x ], vReceivers.y, vCenter, vExtents );
			bMaskCulled = !bKept;
		}
		uint nMaskCulled = WaveActiveSum( bMaskCulled ? vDraw.y / 3 : 0u );
		if ( nMaskCulled != 0 && ( vViewFlags.x & 16 ) != 0 && WaveIsFirstLane() )
			CountMaskCulled( nMaskCulled );

		// No lane in this wave can contribute a draw, an LOD update or a counter for this view.
		if ( !WaveActiveAnyTrue( bKept ) )
			continue;

		// A resident mesh is kept only in the batch of its LOD in this view; fading in the view that owns LOD fades (flag
		// 64), in its old LOD's too for a while, both dithered, its instance record's transform word carrying how
		uint nViewTransform = nTransform;
		if ( bKept && bMeshes )
		{
			float4 vLodCamera = asfloat( frame.Load4( vView.x + CullViewRecord_LodCamera ) );
			float flLodWidth = asfloat( frame.Load( vView.x + CullViewRecord_LodWidth ) );
			bool bLodTexels = frame.Load( vView.x + CullViewRecord_LodTexels ) != 0;
			uint nFade;
			bKept = MeshLodKept( vHeader0, vHeader1, vCenter, flLodScale, vLodCamera, flLodWidth, bLodTexels, ( vViewFlags.x & 64 ) != 0, nTransform, nBatchLod, bBatchDithers, g_nResidentLodFadeNow, g_nResidentLodFadeTicks, nFade );
			bKept = bKept && MeshFadeKept( MeshFadeShare( vHeader0, vHeader1, vCenter, vLodCamera ), bBatchDithers, nFade );
			nViewTransform |= nFade << 24;
		}

		// A fragment's generated level in this view (LodMode and LodUnits): its draw record and range from here on
		uint nViewDraw = nDrawRecord;
		uint2 vViewRange = vDraw.xy;
		if ( bKept && nLevels > 0 )
		{
			uint nLevel = PickLod( frame.Load( vView.x + CullViewRecord_LodMode ), asfloat( frame.Load( vView.x + CullViewRecord_LodUnits ) ), asfloat( frame.Load3( vView.x + CullViewRecord_LodCamera ) ), vCenter, vExtents, nLevels, vLodErrors, vLodMore, nFragment );
			if ( nLevel > 0 )
				nViewDraw = LevelDraw( g_nResidentLodTable, nDrawRecord, nLevel, vViewRange );
		}

		// A prepass's fragment forward didn't see last frame waits for the second phase (two-phase Hi-Z occlusion)
		if ( bKept )
		{
			if ( HiZDeferred( vViewFlags, vVisibility, vCenter, vExtents, nViewTransform, nViewDraw, uint3( vViewRange, vDraw.z ), nVertexBase, nFragment, vBatch.w, ( vViewOut.w & 4 ) != 0, g_nResidentMeshletRuns, false ) )
				bKept = false;
		}

		// Counted for the draw counters (view flag 16), but not a mesh draw's instances (the CPU counts those): a wave's
		// survivors in one atomic, and a batch once, by its word after the view record (set by its first survivor)
		bool bCounted = bKept && ( vViewFlags.x & 16 ) != 0 && ( vVisibility.z & 4 ) == 0;
		uint nNewBatch = 0;
		if ( bCounted )
		{
			uint nSeenAt = vView.x + CullViewRecord_Size + vMap.x * 4;
			if ( g_Frame.Load( nSeenAt ) == 0 )
			{
				uint nSeen;
				g_Frame.InterlockedOr( nSeenAt, 1, nSeen );
				nNewBatch = nSeen == 0 ? 1 : 0;
			}
		}

		uint nWaveBatches = WaveActiveSum( nNewBatch );
		uint nWaveSurvivors = WaveActiveCountBits( bCounted );
		uint nWaveTriangles = WaveActiveSum( bCounted ? vViewRange.y / 3 : 0 );
		if ( nWaveSurvivors > 0 && WaveIsFirstLane() )
			CountSurvivors( vViewFlags.x, nWaveBatches, nWaveSurvivors, nWaveTriangles );

		// Forward compaction needs IDs from this frame's prepass. Use the plan's prepass-ID flag when available,
		// otherwise check the stamp from the earlier dispatch.
		bool bListed = bKept && ( vVisibility.z & 2 ) != 0 && nVertexBase != None;
		if ( bListed && ( vViewOut.w & 1 ) != 0 )
			bListed = bPrepassIds;
		else if ( bListed && nFragment != None )
			bListed = g_Stamps.Load( nFragment * 4 ) == g_nResidentFrame;
		else
			bListed = false;

		// List ID fragments with meshlets for borealis_meshlet_cull_cs and stamp them for forward compaction. Only
		// aggregate fragments use this list in a depth prepass.
		bool bMeshlets = bKept && !bListed && ( vViewOut.w & 4 ) != 0 && ( vVisibility.z & 1 ) != 0 && ( vVisibility.z & BatchWhole ) == 0 && ( ( vViewFlags.x & 1 ) != 0 || ( vVisibility.z & 12 ) == 0 ) && g_nResidentMeshletRuns != None
			&& g_bindless_VertexBuffers[ g_nResidentMeshletRuns ].Load( nViewDraw * MeshletRun_Size + MeshletRun_Count ) - 1 < 4096u;

		// In a bucket drawn with task and mesh shaders (the sixth word's top bit), it takes a slot of the bucket's task run
		// instead, a task group of borealis_meshlet_ids each
		bool bTask = bMeshlets && ( vVisibility.y & TaskRun ) != 0;
		bMeshlets = bMeshlets && !bTask;

		uint nAt = WaveAppend( bListed || bMeshlets, vViewOut.z );
		if ( bListed || bMeshlets )
		{
			uint nListed = vViewOut.z + ListedArguments_Size + nAt * ListedFragment_Size;
			g_Frame.Store( nListed + ListedFragment_Transform, nViewTransform );
			g_Frame.Store( nListed + ListedFragment_Draw, nViewDraw );
			g_Frame.Store( nListed + ListedFragment_VertexBase, bMeshlets ? ( nFragment != None ? nVertexBase : None ) : nVertexBase + vDraw.z );
			g_Frame.Store( nListed + ListedFragment_Run, vBatch.w );
			g_Frame.Store( nListed + ListedFragment_CompactRun, vVisibility.y );

			// Zeroed, and the visibility fragment forward's compaction checks
			g_Frame.Store( nListed + ListedFragment_Reserved0, 0 );
			g_Frame.Store( nListed + ListedFragment_Reserved1, 0 );
			g_Frame.Store( nListed + ListedFragment_Fragment, nFragment );
		}

		if ( ( bMeshlets || bTask ) && nFragment != None && ( vViewOut.w & 2 ) != 0 )
			g_Stamps.Store( nFragment * 4, g_nResidentFrame );

		// The next slot of its multi-draw (or task run) in this view: drawn lanes with the same command share one, instanced
		bool bDrawn = bKept && !bListed && !bMeshlets && !bTask;
		uint nSlot = WaveTakeSlot( bTask, vView.w, vVisibility.y & ~TaskRun, frame );
		uint nGroupCount;
		bool bGroupFirst;
		uint nDrawSlot = WaveTakeDrawSlot( bDrawn, vView.w, vBatch.w, uint3( vViewRange, vDraw.z ), frame, nGroupCount, bGroupFirst );
		if ( bTask )
		{
			g_Frame.Store( vView.y + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nViewTransform );
			g_Frame.Store( vView.y + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nViewDraw );
			g_Frame.Store( vViewOut.y + ( vViewOut.x + nSlot ) * 4, nFragment != None ? nVertexBase : None );
			g_Frame.Store( vView.z + nSlot * 20, nFragment );
		}

		if ( bDrawn )
		{
			nSlot = nDrawSlot;
			g_Frame.Store( vView.y + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nViewTransform );
			g_Frame.Store( vView.y + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nViewDraw );

			// The group's command, from its first slot; an empty one in each of its other slots
			uint nCommand = vView.z + nSlot * 20;
			g_Frame.Store( nCommand, bGroupFirst ? vViewRange.y : 0 );
			g_Frame.Store( nCommand + 4, bGroupFirst ? nGroupCount : 0 );
			g_Frame.Store( nCommand + 8, vViewRange.x );
			g_Frame.Store( nCommand + 12, vDraw.z );
			g_Frame.Store( nCommand + 16, vViewOut.x + nSlot );

			// The prepass's ids: this instance's fragment, and its stamp for forward this frame where forward reads it
			if ( ( vVisibility.z & 1 ) != 0 && nVertexBase != None )
			{
				g_Frame.Store( vViewOut.y + ( vViewOut.x + nSlot ) * 4, nVertexBase );
				if ( ( vViewOut.w & 2 ) != 0 && nFragment != None )
					g_Stamps.Store( nFragment * 4, g_nResidentFrame );
			}
		}
	}
}

