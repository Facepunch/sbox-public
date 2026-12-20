// borealis_meshlet_cull_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md). Its
// reflection is what the backend's constants struct is checked against.
// HEADER: DevShader = true;
// HEADER: Description = "Borealis meshlet culling: a group per fragment a depth prepass listed tests its meshlets against the view and draws those that can reach a sample from compacted indices.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"
#include "sbox/record_offsets.slangh"
#include "sbox/transform.slangh"
#include "sbox/meshlet.slangh"
#include "sbox/hiz.slangh"

#ifndef BINDLESS_VERTEX_BUFFERS_DECLARED
#define BINDLESS_VERTEX_BUFFERS_DECLARED
ByteAddressBuffer g_bindless_VertexBuffers[] EXTERNAL_DESC_SET( t, g_globalLateBoundBindlessSet, 17 );
#endif

// The sort pass's variant (g_nMeshletPass 3): its groupshared keys would cost the test pass its occupancy
DynamicCombo( D_SORT, 0..1, Sys( ALL ) );

// Each prepass index buffer starts with its allocation cursor. Per-fragment stamps give forward compaction the frame,
// retained range and count, with None for whole draws.
RWByteAddressBuffer g_Frame < Attribute( "BorealisCullFrame" ); >;
RWByteAddressBuffer g_Compacted < Attribute( "BorealisMeshletCompacted" ); >;
RWByteAddressBuffer g_Compacted16 < Attribute( "BorealisMeshletCompacted16" ); >;
RWByteAddressBuffer g_MeshletStamps < Attribute( "BorealisMeshletStamps" ); >;
RWByteAddressBuffer g_MeshletJobs < Attribute( "BorealisMeshletJobs" ); >;

// A two-phase Hi-Z prepass's second phase: the view's Hi-Z (sbox/hiz.slangh), which its meshlets are culled against too
ByteAddressBuffer g_HiZ < Attribute( "BorealisHiZ" ); >;

// Constants: the float members are g_n-named too, as the backend's checker reads one prefix
cbuffer BorealisMeshletCull_t
{
	uint g_nMeshletListed;			// byte offset of the listed fragments: dispatch arguments, then 32 bytes each
	uint g_nMeshletInstances;		// byte offset of the instance records
	uint g_nMeshletCommands;		// byte offset of the commands
	uint g_nMeshletFirstInstance;	// the first instance record's index in g_Frame
	uint g_nMeshletRuns;			// byte offset of the multi-draws: first command slot and count each
	uint g_nMeshletDraws;			// bindless slot of the draw table
	uint g_nMeshletRunTable;		// bindless slot of the meshlet runs, 16 bytes per draw record
	uint g_nMeshletCapacity;		// indices g_Compacted and g_Compacted16 hold
	uint g_nMeshletFragmentWords;	// g_Frame byte offset of instance 0's fragment word for the ids (wraps), or None
	uint g_nMeshletSamples;			// the depth target's samples: 1 or 4 cull meshlets between samples, others don't
	uint g_nMeshletPass;			// 0: test and place (a group per listed fragment), 1: copy (a group per job), 2: test and place for a shadow view, 3: sort (D_SORT, a group per multi-draw)
	uint g_nMeshletFrame;			// this frame's stamp
	float4 g_nMeshletViewport;		// width and height in pixels, the copy jobs a call may take, and the copy dispatch's groups a row
	float4 g_nMeshletClipX;			// world to clip: x, y, z, w = dot( row, float4( world, 1 ) ), y before the vertex shaders negate it
	float4 g_nMeshletClipY;
	float4 g_nMeshletClipZ;
	float4 g_nMeshletClipW;
	uint g_nMeshletHiZWidth;		// a second phase's Hi-Z: level 0's size and its levels (0: no Hi-Z test)
	uint g_nMeshletHiZHeight;
	uint g_nMeshletHiZLevels;
	uint g_nMeshletHiZCounts;		// byte offset of the second phase's HiZCandidates in g_Frame, whose occluded indices the culled meshlets' join
	float4 g_nMeshletHiZDepth;		// the depth range the view draws into (its minimum and maximum), which the Hi-Z holds
	float4 g_nMeshletLod;			// cluster LOD levels' cut: the LOD camera, and the scale making an error at a distance one of the view's limits (negative: -scale, regardless of distance, a texel view's; 0: full detail)
};

static const uint None = 0xffffffffu;

// Meshlets a group takes of a fragment at a time: a whole run (MeshletStore.MaxRunMeshlets), so every fragment is one chunk
// and stamped for forward's compaction, which a cluster LOD level needs (forward would otherwise draw its full detail)
static const uint ChunkMeshlets = 4096;

uint LoadIndex( ByteAddressBuffer page, uint nIndex, bool b32 )
{
	if ( b32 )
		return page.Load( nIndex * 4 );

	uint nWord = page.Load( ( nIndex * 2 ) & ~3u );
	return ( nIndex & 1 ) != 0 ? nWord >> 16 : nWord & 0xffff;
}

uint TakeSlot( uint nRun )
{
	uint nIndex;
	g_Frame.InterlockedAdd( g_nMeshletRuns + nRun * MultiDraw_Size + MultiDraw_Count, 1, nIndex );
	return g_Frame.Load( g_nMeshletRuns + nRun * MultiDraw_Size + MultiDraw_FirstSlot ) + nIndex;
}

// An instance record and its command, and the ids' fragment word
void WriteDraw( uint nSlot, uint nTransform, uint nDraw, uint nVertexBase, uint nIndexCount, uint nFirstIndex, uint nBaseVertex )
{
	g_Frame.Store( g_nMeshletInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, nTransform );
	g_Frame.Store( g_nMeshletInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, nDraw );

	uint nCommand = g_nMeshletCommands + nSlot * 20;
	g_Frame.Store( nCommand, nIndexCount );
	g_Frame.Store( nCommand + 4, 1 );
	g_Frame.Store( nCommand + 8, nFirstIndex );
	g_Frame.Store( nCommand + 12, nBaseVertex );
	g_Frame.Store( nCommand + 16, g_nMeshletFirstInstance + nSlot );

	if ( g_nMeshletFragmentWords != None && nVertexBase != None )
		g_Frame.Store( g_nMeshletFragmentWords + ( g_nMeshletFirstInstance + nSlot ) * 4, nVertexBase );
}

// The view the meshlets are culled against
MeshletView View()
{
	MeshletView view;
	view.vClipX = g_nMeshletClipX;
	view.vClipY = g_nMeshletClipY;
	view.vClipZ = g_nMeshletClipZ;
	view.vClipW = g_nMeshletClipW;
	view.vViewport = g_nMeshletViewport.xy;
	view.nSamples = g_nMeshletSamples;
	return view;
}

// Test the box's nearest viewport depth against the farthest Hi-Z samples covering its screen rectangle. Boxes crossing
// the near plane pass.
float LoadHiZ( uint nOffset, uint2 vSize, uint2 vTexel )
{
	vTexel = min( vTexel, vSize - 1 );
	return asfloat( g_HiZ.Load( ( nOffset + vTexel.y * vSize.x + vTexel.x ) * 4 ) );
}

bool MeshletHidden( MeshletView view, float3 vCenter, float3 vExtents, float3x4 mTransform )
{
	float4 vC = MeshletClip( view, mul( mTransform, float4( vCenter, 1 ) ), 1 );
	float4 vA0 = MeshletClip( view, float3( mTransform[0][0], mTransform[1][0], mTransform[2][0] ) * vExtents.x, 0 );
	float4 vA1 = MeshletClip( view, float3( mTransform[0][1], mTransform[1][1], mTransform[2][1] ) * vExtents.y, 0 );
	float4 vA2 = MeshletClip( view, float3( mTransform[0][2], mTransform[1][2], mTransform[2][2] ) * vExtents.z, 0 );

	float flNear = 0;
	float2 vMin = 1e30;
	float2 vMax = -1e30;
	// Loop over corners to limit live registers.
	[loop]
	for ( uint k = 0; k < 8; k++ )
	{
		float4 v = vC + ( ( k & 1 ) != 0 ? vA0 : -vA0 ) + ( ( k & 2 ) != 0 ? vA1 : -vA1 ) + ( ( k & 4 ) != 0 ? vA2 : -vA2 );
		if ( !( v.w > 1e-4 ) )
			return false;

		flNear = max( flNear, v.z / v.w );
		float2 vPixel = float2( v.x / v.w * 0.5 + 0.5, 0.5 - v.y / v.w * 0.5 ) * view.vViewport;
		vMin = min( vMin, vPixel );
		vMax = max( vMax, vPixel );
	}

	if ( flNear >= 1 )
		return false;
	flNear = g_nMeshletHiZDepth.x + flNear * ( g_nMeshletHiZDepth.y - g_nMeshletHiZDepth.x );

	vMin = max( vMin, 0 );
	vMax = min( vMax, view.vViewport - 1 );
	if ( any( vMin > vMax ) )
		return false;

	uint2 vSize = uint2( g_nMeshletHiZWidth, g_nMeshletHiZHeight );
	uint2 a, b;
	uint nLevel = HiZLevelOf( vMin, vMax, g_nMeshletHiZLevels, a, b );
	uint2 vLevelSize = HiZLevelSize( vSize, nLevel );
	uint nOffset = HiZLevelOffset( vSize, nLevel );
	float flFar = min( min( LoadHiZ( nOffset, vLevelSize, a ), LoadHiZ( nOffset, vLevelSize, uint2( b.x, a.y ) ) ),
		min( LoadHiZ( nOffset, vLevelSize, uint2( a.x, b.y ) ), LoadHiZ( nOffset, vLevelSize, b ) ) );
	return flNear < flFar;
}

// A cluster LOD level (draw record flag 4, Borealis.Backend.Lods.LodStore.ClusterLevelFlag): its run's records are followed by
// as many LOD records (MeshletLodRecord, 32 bytes): its group's sphere centre, radius and error (halves, radius low), then the
// same of the group it was simplified from (error 0: the mesh's own triangles). A cluster is in the view's cut when its
// group's error projects over the limit and its refined group's doesn't; a group is encoded once, so the clusters on both
// sides of its choice compute the same projection and the cut has no cracks or overlaps.
static const uint ClusterLevelFlag = 4;
static const uint LodRecord_Group = 0;
static const uint LodRecord_GroupRadiusError = 12;
static const uint LodRecord_Refined = 16;
static const uint LodRecord_RefinedRadiusError = 28;

// A group's error in the view's limits (1: at the limit), its sphere under the instance's transform of largest scale flScale
float ClusterError( float3 vCenter, uint nRadiusError, float3x4 mTransform, float flScale )
{
	float2 v = f16tof32( uint2( nRadiusError & 0xffffu, nRadiusError >> 16 ) );
	if ( !( v.y > 0 ) )
		return 0;

	float flLod = g_nMeshletLod.w;
	if ( flLod < 0 )
		return v.y * flScale * -flLod;

	float3 vWorld = mul( mTransform, float4( vCenter, 1 ) );
	float flDistance = max( length( vWorld - g_nMeshletLod.xyz ) - v.x * flScale, 1e-4 );
	return v.y * flScale * flLod / flDistance;
}

bool ClusterInCut( ByteAddressBuffer meshlets, uint nAt, float3x4 mTransform, float flScale )
{
	uint nRefined = meshlets.Load( nAt + LodRecord_RefinedRadiusError );

	// Full detail: the mesh's own clusters
	if ( g_nMeshletLod.w == 0 )
		return ( nRefined >> 16 ) == 0;

	float3 vGroup = asfloat( meshlets.Load3( nAt + LodRecord_Group ) );
	float3 vRefined = asfloat( meshlets.Load3( nAt + LodRecord_Refined ) );
	return ClusterError( vGroup, meshlets.Load( nAt + LodRecord_GroupRadiusError ), mTransform, flScale ) > 1
		&& ClusterError( vRefined, nRefined, mTransform, flScale ) <= 1;
}

// The clusters of a cluster LOD level an instance's cut can take: its run's depth table follows its LOD records (a header
// record, then 16 bytes a DAG depth; Borealis.Backend.Meshlets.ClusterLevel.DepthTable). Over the mesh's sphere, a depth
// whose smallest own error projects over the limit even at the far side, or whose largest parent error projects under it
// even at the near side (both spheres' radii taken off), has no cluster in the cut. The depths are in order: the first and
// one past the last cluster of those that may.
uint2 ClusterRange( ByteAddressBuffer meshlets, uint nTableAt, float3x4 mTransform, float flScale )
{
	float flLod = g_nMeshletLod.w;
	float4 vSphere = asfloat( meshlets.Load4( nTableAt ) );
	uint nDepths = meshlets.Load( nTableAt + 16 );
	float flWidest = asfloat( meshlets.Load( nTableAt + 20 ) );
	float flDistance = flLod > 0 ? length( mul( mTransform, float4( vSphere.xyz, 1 ) ) - g_nMeshletLod.xyz ) : 0;
	float flNear = max( flDistance - ( vSphere.w + flWidest ) * flScale, 1e-4 );
	float flFar = max( flDistance + vSphere.w * flScale, 1e-4 );
	float flUnit = flScale * abs( flLod );

	uint2 vRange = uint2( None, 0 );
	for ( uint d = 0; d < min( nDepths, 64u ); d++ )
	{
		uint4 vDepth = meshlets.Load4( nTableAt + 32 + d * 16 );
		float flOwn = asfloat( vDepth.z ), flParent = asfloat( vDepth.w );
		bool bMay = vDepth.y > 0;
		if ( flLod == 0 )
			bMay = bMay && flOwn == 0;
		else if ( flLod < 0 )
			bMay = bMay && flOwn * flUnit <= 1.001 && flParent * flUnit > 0.999;
		else
			bMay = bMay && flOwn * flUnit / flFar <= 1.001 && flParent * flUnit / flNear > 0.999;
		if ( bMay )
			vRange = uint2( min( vRange.x, vDepth.x ), max( vRange.y, vDepth.x + vDepth.y ) );
	}
	return vRange.x < vRange.y ? vRange : uint2( 0, 0 );
}

// The kept meshlets of the chunk a group is on: first triangle << 8 | triangles
groupshared uint gs_Kept[ChunkMeshlets];
groupshared uint gs_Hidden;
groupshared uint gs_Count;
groupshared uint gs_Triangles;
groupshared uint gs_Padded;
groupshared uint gs_At;
groupshared uint gs_Jobs;
groupshared uint gs_Hole;
groupshared uint gs_Lo;		// a cluster level's kept triangles: the lowest kept, and one past the highest
groupshared uint gs_Hi;
groupshared uint gs_Scan[64];

// Below this share of a fragment's triangles culled, copying the rest costs more than drawing them: it draws whole
static const float WholeKept = 0.7;

// Each copy job names a destination, source, index count and page slot with bit 31 selecting 32-bit indices. The header
// counts requested jobs but dispatches only those that fit. 16-bit jobs pad odd triangle counts to whole words.
void Copy( uint nJob, uint nThread )
{
	if ( nJob >= min( g_MeshletJobs.Load( 0 ), uint( g_nMeshletViewport.z ) ) )
		return;

	uint4 vJob = g_MeshletJobs.Load4( 16 + nJob * 16 );

	// A meshlet's triangles at most (255, padded), what it writes within the compacted buffer (a 16-bit one's odd triangle
	// count padded with a triangle, as the test pass reserved it): anything else isn't a job this call wrote
	bool b32 = ( vJob.w & 0x80000000u ) != 0;
	uint nWritten = b32 ? vJob.z : vJob.z + ( ( vJob.z / 3 ) & 1 ) * 3;
	if ( vJob.z > 768 || vJob.x >= g_nMeshletCapacity || nWritten > g_nMeshletCapacity - vJob.x )
		return;
	ByteAddressBuffer page = g_bindless_VertexBuffers[ vJob.w & 0x7fffffffu ];
	if ( b32 )
	{
		for ( uint i = nThread; i < vJob.z; i += 64 )
			g_Compacted.Store( ( vJob.x + i ) * 4, LoadIndex( page, vJob.y + i, true ) );
		return;
	}

	uint nPadded = nWritten;
	for ( uint w = nThread; w * 2 < nPadded; w += 64 )
	{
		// Aligned source pairs are already packed. Only unaligned pairs and the last padded word need unpacking.
		uint i = w * 2;
		uint nPair;
		if ( ( vJob.y & 1 ) == 0 && i + 1 < vJob.z )
			nPair = page.Load( ( vJob.y + i ) * 2 );
		else
		{
			uint i0 = min( i, vJob.z - 1 );
			uint i1 = min( i + 1, vJob.z - 1 );
			nPair = LoadIndex( page, vJob.y + i0, false ) | LoadIndex( page, vJob.y + i1, false ) << 16;
		}
		g_Compacted16.Store( ( vJob.x / 2 + w ) * 4, nPair );
	}
}

#if D_SORT
// Bin commands by clip w - z for front-to-back depth rendering, using the completed copy-job buffer as scratch.
// SortCommands keeps keys, bins and depth range within 32 KiB of shared memory.
static const uint SortCommands = 7680;
static const uint SortThreads = 512;
static const uint SortBins = 256;
groupshared uint gs_Key[SortCommands];
groupshared uint gs_Bins[SortBins];
groupshared uint gs_Low;
groupshared uint gs_High;

void SortRun( uint nRun, uint nThread )
{
	uint nRunAt = g_nMeshletRuns + nRun * MultiDraw_Size;
	uint nFirst = g_Frame.Load( nRunAt + MultiDraw_FirstSlot );
	uint nCount = g_Frame.Load( nRunAt + MultiDraw_Count );
	if ( nCount < 2 || nCount > SortCommands || ( nFirst + nCount ) * 20 > uint( g_nMeshletViewport.z ) * 16 )
		return;

	if ( nThread < SortBins )
		gs_Bins[nThread] = 0;
	if ( nThread == 0 )
	{
		gs_Low = None;
		gs_High = 0;
	}
	GroupMemoryBarrierWithGroupSync();

	// Each command copied out, its depth as an ordered uint (None: empty, drawn last), and the run's range
	for ( uint i = nThread; i < nCount; i += SortThreads )
	{
		uint nAt = g_nMeshletCommands + ( nFirst + i ) * 20;
		uint4 vCommand = g_Frame.Load4( nAt );
		uint nFirstInstance = g_Frame.Load( nAt + 16 );
		g_MeshletJobs.Store4( 16 + ( nFirst + i ) * 20, vCommand );
		g_MeshletJobs.Store( 16 + ( nFirst + i ) * 20 + 16, nFirstInstance );

		uint nKey = None;
		if ( vCommand.x != 0 && vCommand.y != 0 )
		{
			uint nTransform = g_Frame.Load( g_nMeshletInstances + ( nFirstInstance - g_nMeshletFirstInstance ) * InstanceRecord_Size + InstanceRecord_Transform );
			float3x4 mTransform = g_TransformData[nTransform & 0xffffffu].transform;
			float4 vOrigin = float4( mTransform[0][3], mTransform[1][3], mTransform[2][3], 1 );
			nKey = asuint( dot( g_nMeshletClipW, vOrigin ) - dot( g_nMeshletClipZ, vOrigin ) );
			nKey = min( ( nKey & 0x80000000u ) != 0 ? ~nKey : nKey | 0x80000000u, None - 1 );
			InterlockedMin( gs_Low, nKey );
			InterlockedMax( gs_High, nKey );
		}
		gs_Key[i] = nKey;
	}
	GroupMemoryBarrierWithGroupSync();

	uint nLow = gs_Low;
	if ( nLow > gs_High )
		return;

	float flScale = float( SortBins ) / ( float( gs_High - nLow ) + 1.0 );
	for ( uint i = nThread; i < nCount; i += SortThreads )
	{
		uint nKey = gs_Key[i];
		uint nBin = nKey == None ? SortBins - 1 : min( uint( float( nKey - nLow ) * flScale ), SortBins - 1 );
		gs_Key[i] = nBin;
		InterlockedAdd( gs_Bins[nBin], 1 );
	}
	GroupMemoryBarrierWithGroupSync();

	// Where each bin starts: an exclusive scan of the counts
	uint nOwn = nThread < SortBins ? gs_Bins[nThread] : 0;
	for ( uint d = 1; d < SortBins; d <<= 1 )
	{
		uint nAdd = nThread < SortBins && nThread >= d ? gs_Bins[nThread - d] : 0;
		GroupMemoryBarrierWithGroupSync();
		if ( nThread < SortBins )
			gs_Bins[nThread] += nAdd;
		GroupMemoryBarrierWithGroupSync();
	}
	if ( nThread < SortBins )
		gs_Bins[nThread] -= nOwn;

	// And every command copied out before any is written back
	AllMemoryBarrierWithGroupSync();
	for ( uint i = nThread; i < nCount; i += SortThreads )
	{
		uint nTo;
		InterlockedAdd( gs_Bins[gs_Key[i]], 1, nTo );
		uint nFromAt = 16 + ( nFirst + i ) * 20;
		uint nAt = g_nMeshletCommands + ( nFirst + nTo ) * 20;
		g_Frame.Store4( nAt, g_MeshletJobs.Load4( nFromAt ) );
		g_Frame.Store( nAt + 16, g_MeshletJobs.Load( nFromAt + 16 ) );
	}
}

[numthreads( SortThreads, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	SortRun( vGroupId.x, nThread );
}
#else

// If a chunk cannot reserve space, it emits the whole fragment. This fallback stamps only single-chunk fragments
// with a valid fragment ID.
[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint nThread : SV_GroupIndex )
{
	if ( g_nMeshletPass == 1 )
	{
		Copy( vGroupId.y * uint( g_nMeshletViewport.w ) + vGroupId.x, nThread );
		return;
	}

	// The listed arguments' fourth word: where the entries start past the arguments (a Hi-Z prepass's second phase lists
	// after its first's, borealis_hiz_cs)
	uint nEntry = g_nMeshletListed + ListedArguments_Size + g_Frame.Load( g_nMeshletListed + ListedArguments_Entries ) + vGroupId.x * ListedFragment_Size;
	uint nDrawRecord = g_Frame.Load( nEntry + ListedFragment_Draw );
	ByteAddressBuffer runs = g_bindless_VertexBuffers[ g_nMeshletRunTable ];
	uint nRunAt = nDrawRecord * MeshletRun_Size;
	uint4 vRun = uint4( runs.Load( nRunAt + MeshletRun_Page ), runs.Load( nRunAt + MeshletRun_First ), runs.Load( nRunAt + MeshletRun_Count ), runs.Load( nRunAt + MeshletRun_Global ) );
	uint nMeshlets = min( vRun.z, 4 * ChunkMeshlets );
	bool bOneChunk = nMeshlets <= ChunkMeshlets;
	ByteAddressBuffer meshlets = g_bindless_VertexBuffers[ vRun.x ];
	uint nTransform = g_Frame.Load( nEntry + ListedFragment_Transform );
	float3x4 mTransform = g_TransformData[ nTransform & 0xffffffu ].transform; // the top byte is a LOD fade's, kept in the records it writes
	uint nVertexBase = g_Frame.Load( nEntry + ListedFragment_VertexBase );
	uint nFragment = g_Frame.Load( nEntry + ListedFragment_Fragment );
	ByteAddressBuffer draws = g_bindless_VertexBuffers[ g_nMeshletDraws ];
	uint nDrawAt = nDrawRecord * DrawRecord_Size;
	uint4 vDraw = uint4( draws.Load( nDrawAt + DrawRecord_FirstIndex ), draws.Load( nDrawAt + DrawRecord_IndexCount ), draws.Load( nDrawAt + DrawRecord_BaseVertex ), draws.Load( nDrawAt + DrawRecord_IndexPage ) );
	uint nDrawFlags = draws.Load( nDrawAt + DrawRecord_Flags );
	bool b32 = ( nDrawFlags & 2 ) != 0;
	bool bCluster = ( nDrawFlags & ClusterLevelFlag ) != 0;
	float flScale = sqrt( max( max( dot( mTransform._m00_m10_m20, mTransform._m00_m10_m20 ), dot( mTransform._m01_m11_m21, mTransform._m01_m11_m21 ) ), dot( mTransform._m02_m12_m22, mTransform._m02_m12_m22 ) ) );
	uint nPage = vDraw.w | ( b32 ? 0x80000000u : 0 );
	bool bWhole = false;
	MeshletView view = View();
	bool bShadow = g_nMeshletPass == 2;
	bool bHiZ = g_nMeshletHiZLevels != 0 && g_nMeshletPass == 0;

	// A cluster LOD level's instance tests only the clusters its cut can take
	uint2 vClusters = bCluster && bOneChunk ? ClusterRange( meshlets, ( vRun.y + 2 * vRun.z ) * MeshletRecord_Size, mTransform, flScale ) : uint2( 0, nMeshlets );

	for ( uint nChunk = 0; nChunk < nMeshlets && !bWhole; nChunk += ChunkMeshlets )
	{
		uint nChunkMeshlets = min( nMeshlets - nChunk, ChunkMeshlets );
		if ( nThread == 0 )
		{
			gs_Count = 0;
			gs_Triangles = 0;
			gs_Padded = 0;
			gs_Hole = None;
			gs_Hidden = 0;
			gs_Lo = None;
			gs_Hi = 0;
		}
		GroupMemoryBarrierWithGroupSync();

		// Each meshlet tested once; a kept one joins the list (a 16-bit one's triangles padded to an even count). In a second
		// phase, one behind the Hi-Z is counted with the occluded instead
		for ( uint m = max( vClusters.x, nChunk ) - nChunk + nThread; m < min( nChunkMeshlets, vClusters.y - nChunk ); m += 64 )
		{
			uint nAt = ( vRun.y + nChunk + m ) * MeshletRecord_Size;
			uint4 r0 = uint4( meshlets.Load3( nAt + MeshletRecord_Center ), meshlets.Load( nAt + MeshletRecord_FirstTriangle ) );
			uint4 r1 = uint4( meshlets.Load3( nAt + MeshletRecord_Extents ), meshlets.Load( nAt + MeshletRecord_TriangleCount ) );
			bool bOutside = ( bCluster && !ClusterInCut( meshlets, ( vRun.y + vRun.z + nChunk + m ) * MeshletRecord_Size, mTransform, flScale ) )
				|| MeshletOutside( view, asfloat( r0.xyz ), asfloat( r1.xyz ), mTransform, bShadow );
			if ( !bOutside && bHiZ && MeshletHidden( view, asfloat( r0.xyz ), asfloat( r1.xyz ), mTransform ) )
				InterlockedAdd( gs_Hidden, r1.w );
			else if ( !bOutside )
			{
				uint nSlot;
				InterlockedAdd( gs_Count, 1, nSlot );
				gs_Kept[nSlot] = r0.w << 8 | ( r1.w & 0xff );
				InterlockedAdd( gs_Triangles, r1.w );
				InterlockedAdd( gs_Padded, b32 ? r1.w : r1.w + ( r1.w & 1 ) );
				if ( bCluster )
				{
					InterlockedMin( gs_Lo, r0.w );
					InterlockedMax( gs_Hi, r0.w + r1.w );
				}
			}
		}

		GroupMemoryBarrierWithGroupSync();
		if ( bHiZ && nThread == 0 && gs_Hidden != 0 )
		{
			uint nBefore;
			g_Frame.InterlockedAdd( g_nMeshletHiZCounts + HiZCandidates_OccludedIndices, gs_Hidden * 3, nBefore );
		}
		uint nKeptMeshlets = gs_Count;
		uint nKept = gs_Triangles;
		uint nPadded = gs_Padded;
		if ( nKept == 0 )
		{
			if ( bOneChunk && nThread == 0 && nFragment != None )
				g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, None, 0, 0 ) );
			GroupMemoryBarrierWithGroupSync();
			continue;
		}

		// A cluster level's cut whose clusters are one run of its indices (a far copy's few coarse ones, often one): drawn
		// where they are, with no copy, its stamp (kind 3) giving forward's compaction that range of the page to scan
		if ( bCluster && bOneChunk && gs_Hi - gs_Lo == nKept )
		{
			if ( nThread == 0 )
			{
				WriteDraw( TakeSlot( g_Frame.Load( nEntry + ListedFragment_Run ) ), nTransform, nDrawRecord, nVertexBase, nKept * 3, vDraw.x + gs_Lo * 3, vDraw.z );
				if ( nFragment != None )
					g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, vDraw.x + gs_Lo * 3, nKept, 3 ) );
			}
			GroupMemoryBarrierWithGroupSync();
			continue;
		}

		if ( nThread == 0 )
		{
			// Room for its kept triangles and a copy job per kept meshlet; else whole
			uint nStart = None;
			uint nJobs = None;
			if ( !bOneChunk || float( nKept ) < WholeKept * float( vDraw.y / 3 ) )
			{
				g_MeshletJobs.InterlockedAdd( 0, nKeptMeshlets, nJobs );
				if ( nJobs + nKeptMeshlets > uint( g_nMeshletViewport.z ) )
				{
					// Clear reserved slots after an allocation failure because the copy dispatch still visits them.
					gs_Hole = nJobs;
					nJobs = None;
				}
				else
				{
					// The copy dispatch covers the jobs up to the furthest that fit, a row of groups at a time
					uint nEnd = nJobs + nKeptMeshlets;
					uint nWidth = uint( g_nMeshletViewport.w );
					uint nBefore;
					g_MeshletJobs.InterlockedMax( 4, min( nEnd, nWidth ), nBefore );
					g_MeshletJobs.InterlockedMax( 8, ( nEnd + nWidth - 1 ) / nWidth, nBefore );

					// A buffer made this frame starts its cursor wherever: whole draws until its first clear
					if ( b32 )
						g_Compacted.InterlockedAdd( 0, nPadded * 3, nStart );
					else
						g_Compacted16.InterlockedAdd( 0, nPadded * 3, nStart );
					if ( nStart < 4 || nStart >= g_nMeshletCapacity || nPadded * 3 > g_nMeshletCapacity - nStart )
						nStart = None;
				}
			}

			gs_At = nStart;
			gs_Jobs = nJobs;
			if ( nStart != None )
			{
				// The bucket's compacted multi-draws: 32-bit, then 16-bit
				WriteDraw( TakeSlot( g_Frame.Load( nEntry + ListedFragment_CompactRun ) + ( b32 ? 0 : 1 ) ), nTransform, nDrawRecord, nVertexBase, nPadded * 3, nStart, vDraw.z );
				if ( bOneChunk && nFragment != None )
					g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, nStart, nPadded, b32 ? 0 : 1 ) );
			}
			else
			{
				// Whole, once a fragment: a chunk without room ends its fragment's chunks
				WriteDraw( TakeSlot( g_Frame.Load( nEntry + ListedFragment_Run ) ), nTransform, nDrawRecord, nVertexBase, vDraw.y, vDraw.x, vDraw.z );
				if ( bOneChunk && nFragment != None )
					g_MeshletStamps.Store4( nFragment * 16, uint4( g_nMeshletFrame, None, vDraw.y / 3, 0 ) );
			}
		}

		GroupMemoryBarrierWithGroupSync();
		uint nAt = gs_At;
		uint nJobs = gs_Jobs;
		uint nHole = gs_Hole;
		for ( uint k = nThread; nHole != None && k < nKeptMeshlets && nHole + k < uint( g_nMeshletViewport.z ); k += 64 )
			g_MeshletJobs.Store4( 16 + ( nHole + k ) * 16, uint4( 0, 0, 0, 0 ) );
		if ( nAt == None )
		{
			// Jobs it took but has no room for copy nothing; its earlier chunks' kept meshlets are drawn twice, which the
			// depth test makes harmless
			for ( uint k = nThread; nJobs != None && k < nKeptMeshlets; k += 64 )
				g_MeshletJobs.Store4( 16 + ( nJobs + k ) * 16, uint4( 0, 0, 0, 0 ) );
			bWhole = true;
			GroupMemoryBarrierWithGroupSync();
			continue;
		}

		// Each kept meshlet's job: where its triangles go among the kept ones' (an exclusive scan of their padded counts)
		uint nRunning = 0;
		for ( uint c = 0; c < nKeptMeshlets; c += 64 )
		{
			uint nKeptAt = c + nThread < nKeptMeshlets ? gs_Kept[c + nThread] : 0;
			uint nTriangles = nKeptAt & 0xff;
			uint nValue = b32 ? nTriangles : nTriangles + ( nTriangles & 1 );
			gs_Scan[nThread] = nValue;
			GroupMemoryBarrierWithGroupSync();
			[unroll]
			for ( uint d = 1; d < 64; d <<= 1 )
			{
				uint nAdd = nThread >= d ? gs_Scan[nThread - d] : 0;
				GroupMemoryBarrierWithGroupSync();
				gs_Scan[nThread] += nAdd;
				GroupMemoryBarrierWithGroupSync();
			}

			if ( c + nThread < nKeptMeshlets )
			{
				uint nStartAt = nRunning + gs_Scan[nThread] - nValue;
				g_MeshletJobs.Store4( 16 + ( nJobs + c + nThread ) * 16, uint4( nAt + nStartAt * 3, vDraw.x + ( nKeptAt >> 8 ) * 3, nTriangles * 3, nPage ) );
			}

			nRunning += gs_Scan[63];
			GroupMemoryBarrierWithGroupSync();
		}
	}
}
#endif // D_SORT

