// tools_selection_overlay: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Selection overlay";

#include "sbox/pass.slangh"

Mode( Default );

Feature( F_NO_CULLING, 0..1 );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/shading.slangh"
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionOs			: POSITION < Semantic( PosXyz ); >;
	float4 vColor				: COLOR0 < Semantic( Color ); >;

	uint nInstanceTransformID : TEXCOORD13 < Semantic( InstanceTransformUv ); >;
};

struct PS_INPUT
{
	float4 vColor				: COLOR0;
	float4 vThisVertPosPs		: TEXCOORD3;

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

#include "sbox/instancing.slangh"

float4 g_vOverrideColor < UiType( Color ); Default4( 0.0, 0.0, 0.0, 0.0 ); UiGroup( "OverrideColor" ); Attribute( "g_vOverrideColor" ); >;
float g_OverrideColorFactor< Default( 0.0 ); Range( 0, 1 ); UiGroup( "OverrideColor" ); Attribute( "g_OverrideColorFactor" ); >;

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;

	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );
	float3 vPositionWs = mul( matObjectToWorld, float4( i.vPositionOs.xyz, 1.0 ) );

	o.vPositionPs.xyzw = Position3WsToPs( vPositionWs.xyz );

	o.vThisVertPosPs = o.vPositionPs;

	o.vColor.rgb = lerp( SrgbGammaToLinear( i.vColor.rgb ), SrgbGammaToLinear( g_vOverrideColor.rgb ), g_OverrideColorFactor );
	o.vColor.a = lerp( i.vColor.a, g_vOverrideColor.a, g_OverrideColorFactor );

	return o;
}

// Write stencil value 1 for covered fragments that pass the tests.
RenderState( StencilEnable, true );
RenderState( StencilPassOp, REPLACE );
RenderState( StencilRef, 1 );

RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, INV_SRC_ALPHA );
		
RenderState( SlopeScaleDepthBias, 0.5 );
RenderState( DepthBiasClamp, 0.0005 );

RenderState( CullMode, F_NO_CULLING ? NONE : BACK );

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

bool RejectStipplePixel( PS_INPUT i )
{
	float xCoord = ( i.vPositionSs.x - 0.5 );
	float yCoord = ( i.vPositionSs.y - 0.5 );

	int yOffset = int( fmod( yCoord, 2.0 ) );
	float a = fmod( xCoord + yOffset, 2.0 );
	return ( a < 1.0 );
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	if ( !RejectStipplePixel( i ) )
	{
		clip( -1.0 );
	}

	PS_OUTPUT o;
	o.vColor = i.vColor;
	
	return o;
}

