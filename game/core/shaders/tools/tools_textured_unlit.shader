// tools_textured_unlit: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Unlit Textured";

#include "sbox/pass.slangh"

Mode( ToolsUtil );

Feature( F_TRANSLUCENT, 0..1, "Translucent" );
StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/shading.slangh"
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionOs			: POSITION < Semantic( PosXyz ); >;
	float3 vNormalOs			: NORMAL < Semantic( Normal ); >;
	float2 vTexCoord			: TEXCOORD0 < Semantic( LowPrecisionUv ); >;

	uint nInstanceTransformID	: TEXCOORD13 < Semantic( InstanceTransformUv ); >;
};

struct PS_INPUT
{
	float3 vNormalWs			: TEXCOORD0;

	float2 vTextureCoords		: TEXCOORD1;

	float4 vPositionPs : SV_Position;
};

#include "sbox/instancing.slangh"

[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i )
{
	PS_INPUT o;

	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );

	float3 vPositionWs = mul( matObjectToWorld, float4( i.vPositionOs.xyz, 1.0 ) );
	o.vPositionPs.xyzw = Position3WsToPs( vPositionWs.xyz );

	o.vNormalWs.xyz = normalize( mul( matObjectToWorld, float4( i.vNormalOs.xyz, 0.0 ) ) );
	
	o.vTextureCoords.xy = i.vTexCoord.xy;

	return o;
}

Texture2D g_tColor < Attribute( "ColorTexture" ); SrgbRead( false ); Filter( MIN_MAG_MIP_LINEAR ); >;

// Write stencil value 1 for covered fragments that pass the tests.
RenderState( StencilEnable, true );
RenderState( StencilPassOp, REPLACE );
RenderState( StencilRef, 1 );
RenderState( CullMode, NONE );

#if ( S_TRANSLUCENT )
	RenderState( DepthWriteEnable, false );
	RenderState( BlendEnable, true );
	RenderState( SrcBlend, SRC_ALPHA );
	RenderState( DstBlend, INV_SRC_ALPHA );
#endif

//RenderState( DepthEnable, false );
//RenderState( ColorWriteEnable0, RGBA );
//RenderState( DepthWriteEnable, true );

#if ( S_TRANSLUCENT )
	BoolAttribute( translucent, true );
#endif

#if ( S_TRANSLUCENT )
	float g_flOpacityScale < Default( 1.0 ); Range( 0.0, 1.0 ); UiGroup( "Translucent" ); Attribute( "g_flOpacityScale" ); >;
#endif

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	float4 tex = g_tColor.Sample( g_sTrilinearWrap, i.vTextureCoords.xy );
	o.vColor.rgb = tex.rgb;

	#if ( S_TRANSLUCENT )
	{
		o.vColor.a = tex.a * g_flOpacityScale;
	}
	#else
	{
		o.vColor.a = 1.0;
	}
	#endif

	return o;
}

