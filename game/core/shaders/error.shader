// error: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================
//
// ########     ###    ##    ##  ######   ######## ########  ####          ########     ###    ##    ##  ######   ######## ########  ####
// ##     ##   ## ##   ###   ## ##    ##  ##       ##     ## ####          ##     ##   ## ##   ###   ## ##    ##  ##       ##     ## ####
// ##     ##  ##   ##  ####  ## ##        ##       ##     ## ####          ##     ##  ##   ##  ####  ## ##        ##       ##     ## ####
// ##     ## ##     ## ## ## ## ##   #### ######   ########   ##           ##     ## ##     ## ## ## ## ##   #### ######   ########   ##
// ##     ## ######### ##  #### ##    ##  ##       ##   ##                 ##     ## ######### ##  #### ##    ##  ##       ##   ##
// ##     ## ##     ## ##   ### ##    ##  ##       ##    ##  ####          ##     ## ##     ## ##   ### ##    ##  ##       ##    ##  ####
// ########  ##     ## ##    ##  ######   ######## ##     ## ####          ########  ##     ## ##    ##  ######   ######## ##     ## ####
//
// ___  ____    _  _ ____ ___    _ _  _ ____ _    _  _ ___  ____    ____ _  _ _   _    ____ _ _    ____ ____    _ _  _    ___ _  _ _ ____
// |  \ |  |    |\ | |  |  |     | |\ | |    |    |  | |  \ |___    |__| |\ |  \_/     |___ | |    |___ [__     | |\ |     |  |__| | [__
// |__/ |__|    | \| |__|  |     | | \| |___ |___ |__| |__/ |___    |  | | \|   |      |    | |___ |___ ___]    | | \|     |  |  | | ___]
//
//            ____ _  _ ____ ___  ____ ____    ____ _  _ ____ ____ ___  ___    ____ _   _ ____ ___ ____ _  _  ____ _  _ ____   /
//            [__  |__| |__| |  \ |___ |__/    |___  \/  |    |___ |__]  |     [__   \_/  [__   |  |___ |\/|  |___  \/  |     /
//            ___] |  | |  | |__/ |___ |  \    |___ _/\_ |___ |___ |     |     ___]   |   ___]  |  |___ |  | .|    _/\_ |___ .
//
//=============================================================================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "Error shader (that supports multiview instancing)";

#include "sbox/pass.slangh"

Mode( Default );
Mode( Depth, S_MODE_DEPTH );

// Keep dependencies minimal so the error material can draw when other shaders fail.
#include "sbox/system.slangh"

struct VS_INPUT
{
	float3 vPositionOs		: POSITION < Semantic( PosXyz ); >;

	uint nInstanceTransformID : TEXCOORD13 < Semantic( InstanceTransformUv ); >;
};

struct PS_INPUT
{
	float3 vPosition				: POSITION;

	float4 vOutputPositionPs : SV_Position;
};

#include "sbox/instancing.slangh" // Required for instanced object transforms.

PS_INPUT ErrorVertex( VS_INPUT i )
{
	// Keep draws with a missing material in their GPU-driven buckets.
	GpuDrivenVariant( 1 );

	PS_INPUT o;

	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );

	float3 vPositionWs = mul( matObjectToWorld, float4( i.vPositionOs.xyz, 1.0 ) );

	o.vOutputPositionPs.xyzw = Position3WsToPs( vPositionWs.xyz );
	o.vPosition = vPositionWs;

	return o;
}

#if ( BOREALIS_GPU_DRIVEN )
#include "sbox/gpu_driven.slangh"

struct GpuDrivenOutput
{
	nointerpolation uint nDraw : BOREALIS_DRAW;
	nointerpolation uint2 vIds : BOREALIS_VERTEX;
	PS_INPUT o;
};

[shader( "vertex" )] GpuDrivenOutput MainVs( uint nVertex : SV_VulkanVertexID, uint nInstance : SV_VulkanInstanceID )
{
	uint2 vInstance = BorealisGpuDrivenInstance( nInstance );
	uint4 vDraw = BorealisGpuDrivenDraw( vInstance.y );

	VS_INPUT i = (VS_INPUT)0;
	i.vPositionOs = asfloat( BorealisGpuDrivenFetch( vDraw.x, 0, nVertex, true ).xyz );	// POSITION
	i.nInstanceTransformID = vInstance.x;

	GpuDrivenOutput o;
	o.o = ErrorVertex( i );
	o.nDraw = vInstance.y;
	o.vIds = BorealisGpuDrivenIds( nInstance, nVertex );
	return o;
}
#else
[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i ) { return ErrorVertex( i ); }
#endif


#if ( BOREALIS_GPU_DRIVEN )
// GPU-driven stages read time from the view set.
#include "sbox/gpu_driven.slangh"
#else
// MUST MATCH DESCRIPTOR SETS IN COMMON.FXC
ExternalDescriptorSet g_globalLateBoundBindlessSet Slot 1;
ExternalDescriptorSet g_viewSet Slot 2;

float g_flTime < Attribute( "Time" ); Default( 0.0 ); >;
#endif

struct PS_OUTPUT
{
	float4 vColor0 : SV_Target0;
	float4 vColor1 : SV_Target1;
	float4 vColor2 : SV_Target2;
	float4 vColor3 : SV_Target3;
};

PS_OUTPUT ErrorPixel( PS_INPUT i )
{
	GpuDrivenVariant( 1 );

	PS_OUTPUT o;
	
	const float checkerPattern = frac( 0.5 * ( floor( i.vPosition.x * 0.5 ) + floor( i.vPosition.y * 0.5 ) + floor( i.vPosition.z * 0.5 ) ) );
	const float flRed = lerp(0.1, ( 0.5 * sin( g_flTime * 6.0 ) + 0.5 ), 2.0 * checkerPattern );
	
	o.vColor0 = float4( flRed, 0.0, 0.0, 1.0 );
	o.vColor1 = o.vColor2 = o.vColor3 = float4( 0.0, 0.0, 0.0, 0.0 );

	return o;
}

#if ( BOREALIS_GPU_DRIVEN && S_MODE_DEPTH )
// The visibility prepass reads IDs from target 1.
struct GpuDrivenDepthOutput
{
	float4 vColor0 : SV_Target0;
	uint2 vId : SV_Target1;
};

[shader( "pixel" )] GpuDrivenDepthOutput MainPs( nointerpolation uint nDraw : BOREALIS_DRAW, nointerpolation uint2 vIds : BOREALIS_VERTEX, PS_INPUT i )
{
	GpuDrivenDepthOutput o;
	o.vColor0 = ErrorPixel( i ).vColor0;
	o.vId = uint2( vIds.x + 1, vIds.y );
	return o;
}
#elif ( BOREALIS_GPU_DRIVEN )
[shader( "pixel" )] PS_OUTPUT MainPs( nointerpolation uint nDraw : BOREALIS_DRAW, nointerpolation uint2 vIds : BOREALIS_VERTEX, PS_INPUT i ) { return ErrorPixel( i ); }
#else
[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i ) { return ErrorPixel( i ); }
#endif

