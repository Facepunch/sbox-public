// borealis_shadow_receivers_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Borealis receiver masks: marks the cells of each sun shadow view's mask that the depth prepass's samples can read the map at.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/record_offsets.slangh"

DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );

#if ( D_MSAA )
Texture2DMS<float> ReceiverDepth < Attribute( "ReceiverDepth" ); >;
#else
Texture2D<float> ReceiverDepth < Attribute( "ReceiverDepth" ); >;
#endif

// The masks (ShadowReceiverMasks.cs): their headers and the bits the CPU marked, uploaded before this dispatch
RWByteAddressBuffer ReceiverMasks < Attribute( "ReceiverMasks" ); >;

// Clip x and y (y up) and the depth as the target holds it to world, homogeneous: a row each of the transform
float4 ReceiverRow0 < Attribute( "ReceiverRow0" ); >;
float4 ReceiverRow1 < Attribute( "ReceiverRow1" ); >;
float4 ReceiverRow2 < Attribute( "ReceiverRow2" ); >;
float4 ReceiverRow3 < Attribute( "ReceiverRow3" ); >;
// The viewport's width and height, the depth below which a sample is no surface of this world (the sky, the 3D skybox), and how many masks
float4 ReceiverViewport < Attribute( "ReceiverViewport" ); >;
// The camera's position, and a pixel's world size per unit of distance from it
float4 ReceiverCamera < Attribute( "ReceiverCamera" ); >;
// Split-screen views read from their viewport origin in the depth target.
float4 ReceiverOrigin < Attribute( "ReceiverOrigin" ); >;

// Byte offsets need the offsets of the header in a ByteAddressBuffer read as one
#define ReceiverMaskCells 64u
#define ReceiverMaskRowWords ( ReceiverMaskCells / 32u )
#define ReceiverMaskWords ( ReceiverMaskCells * ReceiverMaskRowWords )
#define ReceiverMaskBytes ( ReceiverMaskHeader_Size + ReceiverMaskWords * 4u )
#define ReceiverMaxMasks 8u

// The bits of cells x0 to x1 in a row's word
uint ReceiverWordBitsCs( uint nX0, uint nX1, uint nWord )
{
	int a = max( (int)nX0 - (int)( nWord * 32u ), 0 );
	int b = min( (int)nX1 - (int)( nWord * 32u ), 31 );
	if ( b < a )
		return 0;
	uint nHigh = b == 31 ? 0xffffffffu : ( ( 1u << (uint)( b + 1 ) ) - 1u );
	return nHigh & ~( ( 1u << (uint)a ) - 1u );
}

// A group's marks, every mask's bits, flushed once; the masks' headers, read once; the tile's depth range
groupshared uint g_Marks[ReceiverMaxMasks * ReceiverMaskWords];
groupshared float4 g_Headers[ReceiverMaxMasks * 5];
groupshared uint g_Near, g_Far, g_Points;

#define MaxSamples 8

// A tile whose depths' view distances are within this ratio is marked whole, from the corners of its slice of the view
#define SmoothRatio 2.0

// Mark mask m's cells that a world box (centre, half size; plus the pixel's reach) can read it at
void MarkBox( uint m, float3 vCenter, float3 vExtents, float flPixel )
{
	float4 vMargin = g_Headers[m * 5 + 4];
	if ( vMargin.y == 0 )
		return;

	// Only where the map is read: within the cascade's selection sphere or the one before it
	float4 vSphere0 = g_Headers[m * 5 + 2];
	float4 vSphere1 = g_Headers[m * 5 + 3];
	float flRadius = length( vExtents ) + flPixel;
	bool bIn0 = vSphere0.w < 0 || distance( vCenter, vSphere0.xyz ) <= vSphere0.w + flRadius;
	bool bIn1 = vSphere1.w < 0 || distance( vCenter, vSphere1.xyz ) <= vSphere1.w + flRadius;
	if ( !bIn0 && !bIn1 )
		return;

	float4 vRowX = g_Headers[m * 5];
	float4 vRowY = g_Headers[m * 5 + 1];
	float2 vClip = float2( dot( vRowX.xyz, vCenter ) + vRowX.w, dot( vRowY.xyz, vCenter ) + vRowY.w );
	float2 vReach = vMargin.x + float2( dot( abs( vRowX.xyz ), vExtents ), dot( abs( vRowY.xyz ), vExtents ) ) + flPixel * float2( length( vRowX.xyz ), length( vRowY.xyz ) );
	float2 vLo = vClip - vReach;
	float2 vHi = vClip + vReach;
	if ( vHi.x < -1.0 || vHi.y < -1.0 || vLo.x > 1.0 || vLo.y > 1.0 || !all( isfinite( vLo ) ) || !all( isfinite( vHi ) ) )
		return;
	uint2 vCell0 = min( uint2( saturate( vLo * 0.5 + 0.5 ) * ReceiverMaskCells ), ReceiverMaskCells - 1 );
	uint2 vCell1 = min( uint2( saturate( vHi * 0.5 + 0.5 ) * ReceiverMaskCells ), ReceiverMaskCells - 1 );
	uint nBits0 = ReceiverWordBitsCs( vCell0.x, vCell1.x, 0 );
	uint nBits1 = ReceiverWordBitsCs( vCell0.x, vCell1.x, 1 );
	for ( uint y = vCell0.y; y <= vCell1.y; y++ )
	{
		uint nRow = m * ReceiverMaskWords + y * ReceiverMaskRowWords;
		uint nOld;
		if ( nBits0 != 0 ) InterlockedOr( g_Marks[nRow], nBits0, nOld );
		if ( nBits1 != 0 ) InterlockedOr( g_Marks[nRow + 1], nBits1, nOld );
	}
}

float3 WorldAt( float2 vClipXY, float flDepth )
{
	float4 vClip = float4( vClipXY, flDepth, 1.0 );
	float4 vWorld = float4( dot( ReceiverRow0, vClip ), dot( ReceiverRow1, vClip ), dot( ReceiverRow2, vClip ), dot( ReceiverRow3, vClip ) );
	return vWorld.xyz / vWorld.w;
}

float2 ClipOf( float2 vPixel )
{
	return float2( vPixel.x / ReceiverViewport.x * 2.0 - 1.0, 1.0 - vPixel.y / ReceiverViewport.y * 2.0 );
}

[numthreads( 16, 16, 1 )]
[shader( "compute" )] void MainCs( uint3 vThread : SV_DispatchThreadID, uint3 vGroup : SV_GroupID, uint nIndex : SV_GroupIndex )
{
	uint nMasks = min( (uint)ReceiverViewport.w, ReceiverMaxMasks );
	for ( uint i = nIndex; i < nMasks * ReceiverMaskWords; i += 256 )
		g_Marks[i] = 0;
	if ( nIndex < nMasks * 5 )
	{
		uint nAt = ( nIndex / 5 ) * ReceiverMaskBytes;
		uint nPart = nIndex % 5;
		g_Headers[nIndex] = nPart < 4 ? asfloat( ReceiverMasks.Load4( nAt + nPart * 16 ) ) : float4( asfloat( ReceiverMasks.Load( nAt + ReceiverMaskHeader_Margin ) ), ReceiverMasks.Load( nAt + ReceiverMaskHeader_Culls ) != 0 ? 1.0 : 0.0, 0, 0 );
	}
	if ( nIndex == 0 )
	{
		g_Near = 0;
		g_Far = 0x7f7fffffu;
		g_Points = 0;
	}
	GroupMemoryBarrierWithGroupSync();

	// The pixel's samples' depths, the nearest and farthest of those that are surfaces of this world (reverse-Z: larger is nearer)
	bool bInside = vThread.x < (uint)ReceiverViewport.x && vThread.y < (uint)ReceiverViewport.y;
#if ( D_MSAA )
	uint nWidth, nHeight, nSamples;
	ReceiverDepth.GetDimensions( nWidth, nHeight, nSamples );
	nSamples = min( nSamples, MaxSamples );
#else
	uint nSamples = 1;
#endif
	float vDepths[MaxSamples];
	float flNear = 0;
	float flFar = 3.0e38;
	[unroll]
	for ( uint s = 0; s < MaxSamples; s++ )
	{
#if ( D_MSAA )
		vDepths[s] = bInside && s < nSamples ? ReceiverDepth.Load( int2( vThread.xy ) + int2( ReceiverOrigin.xy ), s ) : 0;
#else
		vDepths[s] = bInside && s == 0 ? ReceiverDepth.Load( int3( int2( vThread.xy ) + int2( ReceiverOrigin.xy ), 0 ) ) : 0;
#endif
		if ( vDepths[s] > ReceiverViewport.z )
		{
			flNear = max( flNear, vDepths[s] );
			flFar = min( flFar, vDepths[s] );
		}
	}
	bool bAny = flNear > 0;
	uint nOld;
	if ( bAny )
	{
		InterlockedMax( g_Near, asuint( flNear ), nOld );
		InterlockedMin( g_Far, asuint( flFar ), nOld );
		InterlockedAdd( g_Points, 1, nOld );
	}
	GroupMemoryBarrierWithGroupSync();

	// A smooth tile: the corners of its slice of the view between its nearest and farthest depths hold every receiver in it
	float flTileNear = asfloat( g_Near );
	float flTileFar = asfloat( g_Far );
	bool bTileAny = g_Points > 0;
	float2 vTile0 = ClipOf( float2( vGroup.xy * 16 ) );
	float2 vTile1 = ClipOf( float2( min( vGroup.xy * 16 + 16, uint2( ReceiverViewport.xy ) ) ) );
	float3 vNearCenter = WorldAt( ( vTile0 + vTile1 ) * 0.5, flTileNear );
	float3 vFarCenter = WorldAt( ( vTile0 + vTile1 ) * 0.5, flTileFar );
	float flNearDistance = distance( vNearCenter, ReceiverCamera.xyz );
	float flFarDistance = distance( vFarCenter, ReceiverCamera.xyz );
	bool bSmooth = bTileAny && flFarDistance <= flNearDistance * SmoothRatio;
	if ( bTileAny && bSmooth )
	{
		if ( nIndex == 0 )
		{
			float3 vLo = 3.0e38;
			float3 vHi = -3.0e38;
			[unroll]
			for ( uint c = 0; c < 8; c++ )
			{
				float2 vXY = float2( ( c & 1 ) != 0 ? vTile1.x : vTile0.x, ( c & 2 ) != 0 ? vTile1.y : vTile0.y );
				float3 vCorner = WorldAt( vXY, ( c & 4 ) != 0 ? flTileFar : flTileNear );
				vLo = min( vLo, vCorner );
				vHi = max( vHi, vCorner );
			}
			float flPixel = flFarDistance * ReceiverCamera.w;
			for ( uint m = 0; m < nMasks; m++ )
				MarkBox( m, ( vLo + vHi ) * 0.5, ( vHi - vLo ) * 0.5, flPixel );
		}
	}
	else if ( bAny )
	{
		// Else this pixel's slice the same way where it's smooth, or each of its samples on its own, a point each
		float2 vClipXY = ClipOf( float2( vThread.xy ) + 0.5 );
		float3 vNear = WorldAt( vClipXY, flNear );
		float3 vFar = WorldAt( vClipXY, flFar );
		float flPixelNear = distance( vNear, ReceiverCamera.xyz );
		float flPixelFar = distance( vFar, ReceiverCamera.xyz );
		if ( flPixelFar <= flPixelNear * SmoothRatio && all( isfinite( vNear ) ) && all( isfinite( vFar ) ) )
		{
			float flPixel = flPixelFar * ReceiverCamera.w;
			for ( uint m = 0; m < nMasks; m++ )
				MarkBox( m, ( vNear + vFar ) * 0.5, abs( vFar - vNear ) * 0.5, flPixel );
		}
		else for ( uint s = 0; s < nSamples; s++ )
		{
			float flDepth = vDepths[s];
			if ( !( flDepth > ReceiverViewport.z ) )
				continue;
			float3 vPoint = WorldAt( vClipXY, flDepth );
			if ( !all( isfinite( vPoint ) ) )
				continue;
			float flPixel = distance( vPoint, ReceiverCamera.xyz ) * ReceiverCamera.w;
			for ( uint m = 0; m < nMasks; m++ )
				MarkBox( m, vPoint, 0, flPixel );
		}
	}

	GroupMemoryBarrierWithGroupSync();
	for ( uint w = nIndex; w < nMasks * ReceiverMaskWords; w += 256 )
	{
		uint nBits = g_Marks[w];
		if ( nBits != 0 )
		{
			// Other groups can update this word concurrently. A plain load cannot check which bits are already set.
			uint nAt = ( w / ReceiverMaskWords ) * ReceiverMaskBytes + ReceiverMaskHeader_Size + ( w % ReceiverMaskWords ) * 4u;
			ReceiverMasks.InterlockedOr( nAt, nBits, nOld );
		}
	}
}
