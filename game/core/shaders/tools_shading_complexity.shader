// tools_shading_complexity: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "VR Depth Only - Used as a Mode Fallback";

#include "sbox/pass.slangh"

Mode( ToolsShadingComplexity );

Feature( F_RENDER_BACKFACES, 0..1, "Rendering" );
Feature( F_TRANSLUCENT, 0..1, "Translucent" );

#include "sbox/system.slangh" // Keep first in COMMON.
#include "sbox/shading.slangh" 

struct VS_INPUT
{
	#include "sbox/vertex_input.slangh"
};

struct PS_INPUT
{
	#include "sbox/pixel_input.slangh"
};

#include "sbox/vertex_processing.slangh"


float2 g_vTexCoordScale < Default2( 1.0, 1.0 ); Range2( 0.0, 0.0, 100.0, 100.0 ); UiGroup( "Texture Coordinates,80/10" ); > ;
float2 g_vTexCoordOffset < Default2( 0.0, 0.0 ); Range2( -1.0, -1.0, 1.0, 1.0 ); UiGroup( "Texture Coordinates/20" ); >;
float2 g_vTexCoordScrollSpeed < Default2( 0.0, 0.0 ); Range2( -10.0, -10.0, 10.0, 10.0 ); UiGroup( "Texture Coordinates/30" ); > ;

[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i )
{
	DynamicCombo( D_CS_VERTEX_ANIMATION, 0..1, Sys( PC ) );

	PS_INPUT o = VS_CommonProcessing( i );

	o.vVertexColor.rgb *= g_vWireframeColor.rgb;

	return VS_CommonProcessing_Post( o );
}


RenderState( ColorWriteEnable0, RGBA );
RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, ONE );
RenderState( DepthEnable,  true );
RenderState( DepthWriteEnable, ( F_TRANSLUCENT ) ? false : true );

#if S_RENDER_BACKFACES
	RenderState( CullMode, NONE );
#else
	RenderState( CullMode, BACK );
#endif

float4 g_vShadingComplexity < Source( ShadingComplexity ); >;

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

#if ( D_QUAD_OVERDRAW )
	#include "sbox/quad_overdraw.slangh"
#else
	[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
	{
		DynamicCombo( D_QUAD_OVERDRAW, 0..1, Sys( ALL ) );

		PS_OUTPUT o;

		o.vColor.rgba = g_vShadingComplexity.rgba;

		return o;
	}
#endif 

