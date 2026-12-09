// debug_wireframe_2d: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "Simple, no frills screenspace wireframe with per-vertex colors";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float4 vPositionPs : POSITION < Semantic( PosXyz ); >;
	float4 vColor : COLOR0 < Semantic( Color ); >;
	float4 vFirstLineVertPosPs : TEXCOORD1 < Semantic( uvw ); >;
};

struct PS_INPUT
{
	float4 vColor				: COLOR0;
	
	float4 vFirstLineVertPosPs	: TANGENT0;
	float4 vThisVertPosPs		: TEXCOORD3;

	float4 vPositionPs : SV_Position;
};

#include "sbox/shading.slangh"
#include "sbox/lighting.slangh"

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;
	
	o.vPositionPs = i.vPositionPs;
	o.vColor = i.vColor;

	o.vFirstLineVertPosPs = i.vFirstLineVertPosPs;
	o.vThisVertPosPs = i.vPositionPs;
	
	return o;
}

RenderState( DepthWriteEnable, false );
RenderState( DepthEnable, false );

// Pattern values are 0 for solid, 1 for dashed and 2 for dotted.
float g_flPatternType < Attribute( "PatternType" );  Default( 0.0 ); >;

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

bool RejectDottedLinePixel( PS_INPUT i )
{
	float flGapDist = 0;
	if ( g_flPatternType == 1 ) // dashed
	{
		flGapDist = 16.0;
	}
	else if ( g_flPatternType == 2 ) // dotted
	{
		flGapDist = 3.0;
	}

	float4 v1 = i.vFirstLineVertPosPs;
	float4 v2 = i.vThisVertPosPs;

	float2 vScreenPos1;
	vScreenPos1.xy = ( v1.xy / v1.w ) / g_vInvViewportSize.xy;
		
	float2 vScreenPos2;
	vScreenPos2.xy = ( v2.xy / v1.w ) / g_vInvViewportSize.xy;
		
	float dist = length( vScreenPos2 - vScreenPos1 );
	if ( flGapDist != 0 )
	{
		return fmod( dist, flGapDist * 2.0 ) > flGapDist;
	}
	return false;
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	o.vColor = i.vColor;

	if ( RejectDottedLinePixel( i ) )
	{
		clip( -1.0 );
	}
	
	return o;
}

