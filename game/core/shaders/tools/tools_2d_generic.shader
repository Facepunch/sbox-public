// tools_2d_generic: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Screenspace, per-vertex color, (optionally) textured";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float4 vPositionPs			: POSITION < Semantic( PosXyz ); >;
	float4 vColor				: COLOR0 < Semantic( Color ); >;
	float2 vUVs					: TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PS_INPUT
{
	float4 vColor				: COLOR0;
	float2 vUVs					: TEXCOORD0;
	
	float4 vPositionPs : SV_Position;
};

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;
	
	o.vPositionPs = i.vPositionPs;
	o.vColor = i.vColor;
	o.vUVs = i.vUVs;

	return o;
}

RenderState( DepthWriteEnable, false );
RenderState( DepthEnable, false );
RenderState( BlendEnable, true );
RenderState( CullMode, NONE );

Texture2D g_tColorTexture < Attribute( "ColorTexture" ); SrgbRead( true ); >;

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;
	
	o.vColor = i.vColor * g_tColorTexture.Sample( g_sTrilinearClamp, i.vUVs );
	
	return o;
}

