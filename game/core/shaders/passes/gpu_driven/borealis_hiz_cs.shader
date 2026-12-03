// borealis_hiz_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md). Its
// reflection is what the backend's constants struct is checked against; it draws only with -hiz-occlusion.
// HEADER: DevShader = true;
// HEADER: Description = "Borealis two-phase Hi-Z occlusion: builds a prepass's Hi-Z from the depth its first phase drew and culls the second phase's fragments against it.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"
#include "sbox/record_offsets.slangh"
#include "sbox/hiz.slangh"

// 1: the Hi-Z from the depth (D_MSAA: multisampled); 0: the second phase's cull
DynamicCombo( D_HIZ_DEPTH, 0..1, Sys( ALL ) );
DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );

// The depth (passes from it only; the others bind the placeholder)
#if D_MSAA
	Texture2DMS<float> g_tDepth < Attribute( "BorealisHiZDepth" ); >;
#else
	Texture2D<float> g_tDepth < Attribute( "BorealisHiZDepth" ); >;
#endif

// The Hi-Z (BackendDevice.VisibilityView.HiZ): its levels one after another, a float per texel, then the build's count of
// its groups done. The build's last group reads what the others wrote
#if D_HIZ_DEPTH
	globallycoherent RWByteAddressBuffer g_HiZ < Attribute( "BorealisHiZ" ); >;
#else
	RWByteAddressBuffer g_HiZ < Attribute( "BorealisHiZ" ); >;
#endif

// The second phase: the call's region (candidates in; instance records, commands, multi-draw counts, fragment words and
// listed fragments out), the view's fragment stamps and meshlet stamps
RWByteAddressBuffer g_Frame < Attribute( "BorealisCullFrame" ); >;
RWByteAddressBuffer g_Stamps < Attribute( "BorealisCullStamps" ); >;
RWByteAddressBuffer g_MeshletStamps < Attribute( "BorealisMeshletStamps" ); >;

// Constants: the float members are g_n-named too, as the backend's checker reads one prefix
cbuffer BorealisHiZ_t
{
	uint g_nHiZPass;			// 0: the build, from the depth, 2: the second phase's cull
	uint g_nHiZWidth;			// level 0's size: a texel per 4x4 pixels
	uint g_nHiZHeight;
	uint g_nHiZLevels;
	uint g_nHiZSource;			// unused
	uint g_nHiZDepthWidth;		// pass 0: the depth target's size and samples
	uint g_nHiZDepthHeight;
	uint g_nHiZSamples;
	uint g_nHiZCandidates;		// pass 2: byte offset of the candidates: groups, 1, 1, count, occluded, then from byte 32 64 bytes each
	uint g_nHiZRuns;			// byte offset of the second phase's multi-draws: each first slot is past the first phase's slots
	uint g_nHiZListed;			// byte offset of the first phase's listed fragments (for the meshlet pass), or 0
	uint g_nHiZListed2;			// byte offset of the second phase's: dispatch arguments and the byte offset of its first entry
	uint g_nHiZInstances;		// byte offset of the instance records
	uint g_nHiZCommands;		// byte offset of the commands
	uint g_nHiZFirstInstance;	// the first instance record's index in g_Frame
	uint g_nHiZFragmentWords;	// g_Frame byte offset of instance 0's fragment word for the ids (wraps)
	uint g_nHiZFrame;			// this frame's stamp
	uint g_nHiZFlags;			// 1: test against the Hi-Z (else every candidate draws), 2: write meshlet stamps
	uint g_nHiZGroups;			// pass 0: its groups
	uint g_nHiZCounter;			// pass 0: byte offset in g_HiZ of its count of groups done
	float4 g_nHiZViewport;		// width and height in pixels, and the depth range the view draws into (its minimum and maximum)
	float4 g_nHiZClipX;			// world to clip: x, y, z, w = dot( row, float4( world, 1 ) ), y before the vertex shaders negate it
	float4 g_nHiZClipY;
	float4 g_nHiZClipZ;
	float4 g_nHiZClipW;
};

static const uint None = 0xffffffffu;

// A level's size and its first texel in g_HiZ
uint2 LevelSize( uint nLevel )
{
	return HiZLevelSize( uint2( g_nHiZWidth, g_nHiZHeight ), nLevel );
}

uint LevelOffset( uint nLevel )
{
	return HiZLevelOffset( uint2( g_nHiZWidth, g_nHiZHeight ), nLevel );
}

float LoadHiZ( uint nOffset, uint2 vSize, uint2 vTexel )
{
	vTexel = min( vTexel, vSize - 1 );
	return asfloat( g_HiZ.Load( ( nOffset + vTexel.y * vSize.x + vTexel.x ) * 4 ) );
}

// Each group reduces its reverse-Z depths through level 3. The last group builds the remaining levels after all level-3
// writes are visible.
groupshared float gs_Depth[256];
groupshared uint gs_Last;

void Build( uint2 vGroup, uint2 vThread, uint nThread )
{
	float flFar = 1;
	uint2 vLast = uint2( g_nHiZDepthWidth, g_nHiZDepthHeight ) - 1;
	[unroll]
	for ( uint p = 0; p < 4; p++ )
	{
		int2 vPixel = int2( min( ( vGroup * 16 + vThread ) * 2 + uint2( p & 1, p >> 1 ), vLast ) );
		#if D_MSAA
			[unroll]
			for ( uint s = 0; s < 8; s++ )
			{
				if ( s < g_nHiZSamples )
					flFar = min( flFar, g_tDepth.Load( vPixel, s ) );
			}
		#else
			flFar = min( flFar, g_tDepth.Load( int3( vPixel, 0 ) ) );
		#endif
	}

	gs_Depth[nThread] = flFar;
	GroupMemoryBarrierWithGroupSync();

	for ( uint k = 1; k < 5 && k <= g_nHiZLevels; k++ )
	{
		uint nSide = 16u >> k;
		bool bActive = all( vThread < nSide );
		float flLevel = 1;
		if ( bActive )
		{
			// The level before's 2x2 texels, at stride 16 in group memory
			uint nAt = vThread.y * 2 * 16 + vThread.x * 2;
			flLevel = min( min( gs_Depth[nAt], gs_Depth[nAt + 1] ), min( gs_Depth[nAt + 16], gs_Depth[nAt + 17] ) );
		}
		GroupMemoryBarrierWithGroupSync();

		if ( bActive )
		{
			gs_Depth[vThread.y * 16 + vThread.x] = flLevel;
			uint2 vAt = vGroup * nSide + vThread;
			uint2 vLevelSize = LevelSize( k - 1 );
			if ( all( vAt < vLevelSize ) )
				g_HiZ.Store( ( LevelOffset( k - 1 ) + vAt.y * vLevelSize.x + vAt.x ) * 4, asuint( flLevel ) );
		}
		GroupMemoryBarrierWithGroupSync();
	}

	if ( g_nHiZLevels <= 4 )
		return;

	// Level 3 written where every group sees it, then counted: the last group goes on
	DeviceMemoryBarrierWithGroupSync();
	if ( nThread == 0 )
	{
		uint nBefore;
		g_HiZ.InterlockedAdd( g_nHiZCounter, 1, nBefore );
		gs_Last = nBefore + 1 == g_nHiZGroups ? 1 : 0;
		if ( gs_Last != 0 )
			g_HiZ.Store( g_nHiZCounter, 0 ); // for the next build (another list's, or next frame's)
	}
	GroupMemoryBarrierWithGroupSync();
	if ( gs_Last == 0 )
		return;

	for ( uint nLevel = 4; nLevel < g_nHiZLevels; nLevel++ )
	{
		uint2 vSourceSize = LevelSize( nLevel - 1 );
		uint nSource = LevelOffset( nLevel - 1 );
		uint2 vLevelSize = LevelSize( nLevel );
		uint nLevelOffset = LevelOffset( nLevel );
		for ( uint t = nThread; t < vLevelSize.x * vLevelSize.y; t += 256 )
		{
			uint2 vAt = uint2( t % vLevelSize.x, t / vLevelSize.x );
			float flLevel = min( min( LoadHiZ( nSource, vSourceSize, vAt * 2 ), LoadHiZ( nSource, vSourceSize, vAt * 2 + uint2( 1, 0 ) ) ),
				min( LoadHiZ( nSource, vSourceSize, vAt * 2 + uint2( 0, 1 ) ), LoadHiZ( nSource, vSourceSize, vAt * 2 + uint2( 1, 1 ) ) ) );
			g_HiZ.Store( ( nLevelOffset + t ) * 4, asuint( flLevel ) );
		}
		DeviceMemoryBarrierWithGroupSync();
	}
}

// Test deferred candidates at the finest mip covering the rectangle in at most 2x2 texels. Candidates crossing the near
// plane pass.
bool Occluded( float3 vCenter, float3 vExtents )
{
	float flNear = 0;
	float2 vMin = 1e30;
	float2 vMax = -1e30;
	[unroll]
	for ( uint k = 0; k < 8; k++ )
	{
		float4 v = float4( vCenter + vExtents * float3( ( k & 1 ) != 0 ? 1 : -1, ( k & 2 ) != 0 ? 1 : -1, ( k & 4 ) != 0 ? 1 : -1 ), 1 );
		float4 vClip = float4( dot( g_nHiZClipX, v ), dot( g_nHiZClipY, v ), dot( g_nHiZClipZ, v ), dot( g_nHiZClipW, v ) );
		if ( !( vClip.w > 1e-4 ) )
			return false;

		flNear = max( flNear, vClip.z / vClip.w );
		float2 vPixel = float2( vClip.x / vClip.w * 0.5 + 0.5, 0.5 - vClip.y / vClip.w * 0.5 ) * g_nHiZViewport.xy;
		vMin = min( vMin, vPixel );
		vMax = max( vMax, vPixel );
	}

	// Reverse depth: the near plane is z = w. The depth the Hi-Z holds is in the viewport's depth range (the world's leaves
	// room for the skybox's)
	if ( flNear >= 1 )
		return false;
	flNear = g_nHiZViewport.z + flNear * ( g_nHiZViewport.w - g_nHiZViewport.z );

	vMin = max( vMin, 0 );
	vMax = min( vMax, g_nHiZViewport.xy - 1 );
	if ( any( vMin > vMax ) )
		return false;

	uint2 a, b;
	uint nLevel = HiZLevelOf( vMin, vMax, g_nHiZLevels, a, b );
	uint2 vSize = LevelSize( nLevel );
	uint nOffset = LevelOffset( nLevel );
	float flFar = min( min( LoadHiZ( nOffset, vSize, a ), LoadHiZ( nOffset, vSize, uint2( b.x, a.y ) ) ),
		min( LoadHiZ( nOffset, vSize, uint2( a.x, b.y ) ), LoadHiZ( nOffset, vSize, b ) ) );
	return flNear < flFar;
}

uint TakeSlot( uint nRun )
{
	uint nIndex;
	g_Frame.InterlockedAdd( g_nHiZRuns + nRun * MultiDraw_Size + MultiDraw_Count, 1, nIndex );
	return g_Frame.Load( g_nHiZRuns + nRun * MultiDraw_Size + MultiDraw_FirstSlot ) + nIndex;
}

// HiZCandidate packs bounds, draw and transform slots, index range, vertex bit and visibility runs. Flag 1 requests
// meshlet culling.
bool Cull( uint nCandidate, out uint nIndices )
{
	uint nAt = g_nHiZCandidates + HiZCandidates_Size + nCandidate * HiZCandidate_Size;
	uint4 c0 = uint4( g_Frame.Load3( nAt + HiZCandidate_Center ), g_Frame.Load( nAt + HiZCandidate_Transform ) );
	uint4 c1 = uint4( g_Frame.Load3( nAt + HiZCandidate_Extents ), g_Frame.Load( nAt + HiZCandidate_Draw ) );
	uint4 c2 = uint4( g_Frame.Load( nAt + HiZCandidate_FirstIndex ), g_Frame.Load( nAt + HiZCandidate_IndexCount ), g_Frame.Load( nAt + HiZCandidate_BaseVertex ), g_Frame.Load( nAt + HiZCandidate_VertexBase ) );
	uint4 c3 = uint4( g_Frame.Load( nAt + HiZCandidate_Fragment ), g_Frame.Load( nAt + HiZCandidate_Run ), g_Frame.Load( nAt + HiZCandidate_CompactRun ), g_Frame.Load( nAt + HiZCandidate_Meshlets ) );
	uint nFragment = c3.x;
	nIndices = c2.y;

	// Occluded: stamped all the same, so forward lists it and its compaction finds nothing (and, where the view's prepass
	// culls meshlets, no kept triangles to scan)
	g_Stamps.Store( nFragment * 4, g_nHiZFrame );
	if ( ( g_nHiZFlags & 1 ) != 0 && Occluded( asfloat( c0.xyz ), asfloat( c1.xyz ) ) )
	{
		if ( ( g_nHiZFlags & 2 ) != 0 )
			g_MeshletStamps.Store4( nFragment * 16, uint4( g_nHiZFrame, None, 0, 0 ) );
		return true;
	}

	if ( ( c3.w & 1 ) != 0 )
	{
		// Listed for the second meshlet pass after the first phase's entries: its arguments' fourth word is where they start
		uint nFirst = g_Frame.Load( g_nHiZListed + ListedArguments_GroupsX );
		uint nIndex;
		g_Frame.InterlockedAdd( g_nHiZListed2 + ListedArguments_GroupsX, 1, nIndex );
		g_Frame.Store( g_nHiZListed2 + ListedArguments_Entries, ( g_nHiZListed + ListedArguments_Size + nFirst * ListedFragment_Size ) - ( g_nHiZListed2 + ListedArguments_Size ) );
		uint nEntry = g_nHiZListed + ListedArguments_Size + ( nFirst + nIndex ) * ListedFragment_Size;
		g_Frame.Store( nEntry + ListedFragment_Transform, c0.w );
		g_Frame.Store( nEntry + ListedFragment_Draw, c1.w );
		g_Frame.Store( nEntry + ListedFragment_VertexBase, c2.w );
		g_Frame.Store( nEntry + ListedFragment_Run, c3.y );
		g_Frame.Store( nEntry + ListedFragment_CompactRun, c3.z );
		g_Frame.Store( nEntry + ListedFragment_Reserved0, 0 );
		g_Frame.Store( nEntry + ListedFragment_Reserved1, 0 );
		g_Frame.Store( nEntry + ListedFragment_Fragment, nFragment );
		return false;
	}

	uint nSlot = TakeSlot( c3.y );
	g_Frame.Store( g_nHiZInstances + nSlot * InstanceRecord_Size + InstanceRecord_Transform, c0.w );
	g_Frame.Store( g_nHiZInstances + nSlot * InstanceRecord_Size + InstanceRecord_Draw, c1.w );
	uint nCommand = g_nHiZCommands + nSlot * 20;
	g_Frame.Store4( nCommand, uint4( c2.y, 1, c2.x, c2.z ) );
	g_Frame.Store( nCommand + 16, g_nHiZFirstInstance + nSlot );
	g_Frame.Store( g_nHiZFragmentWords + ( g_nHiZFirstInstance + nSlot ) * 4, c2.w );
	return false;
}

void CullAndCount( uint nCandidate )
{
	uint nIndices = 0;
	bool bOccluded = false;
	if ( nCandidate < g_Frame.Load( g_nHiZCandidates + HiZCandidates_Count ) )
		bOccluded = Cull( nCandidate, nIndices );

	uint nOccluded = WaveActiveCountBits( bOccluded );
	uint nOccludedIndices = WaveActiveSum( bOccluded ? nIndices : 0 );
	uint nCandidateIndices = WaveActiveSum( nIndices );
	if ( WaveIsFirstLane() && nCandidateIndices != 0 )
	{
		uint nBefore;
		g_Frame.InterlockedAdd( g_nHiZCandidates + HiZCandidates_Occluded, nOccluded, nBefore );
		g_Frame.InterlockedAdd( g_nHiZCandidates + HiZCandidates_OccludedIndices, nOccludedIndices, nBefore );
		g_Frame.InterlockedAdd( g_nHiZCandidates + HiZCandidates_CandidateIndices, nCandidateIndices, nBefore );
	}
}

[numthreads( 16, 16, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupId : SV_GroupID, uint3 vThreadId : SV_GroupThreadID, uint nThread : SV_GroupIndex )
{
	if ( g_nHiZPass == 2 )
	{
		CullAndCount( vGroupId.x * 256 + nThread );
		return;
	}

	#if D_HIZ_DEPTH
		Build( vGroupId.xy, vThreadId.xy, nThread );
	#endif
}

