// ui: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "Used to draw UI elements";

#include "sbox/pass.slangh"

Mode( Default );

// Keep the common inputs limited to system.slangh.
#include "sbox/system.slangh"

struct VS_INPUT
{
	float2 vPositionSs			: POSITION < Semantic( PosXyz ); >;
	float4 vColor				: COLOR0 < Semantic( Color ); >;
	float2 vTexCoord			: TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PS_INPUT
{
	float4 vColor				: COLOR0;
	float2 vTexCoord			: TEXCOORD0;

	float4 vPositionPs : SV_Position;
};

#include "sbox/math.slangh"
#include "sbox/shading.slangh"
#include "sbox/lighting.slangh"

	float4 g_vViewport < Source( Viewport ); >;

	BoolAttribute( ui, true );
 	BoolAttribute( ScreenSpaceVertices, true );

	[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i )
	{
		PS_INPUT o;

		float4 vViewport = g_vViewport;
		float2 vPositionSs = i.vPositionSs;

		o.vPositionPs.xy = 2.0 * ( vPositionSs.xy - vViewport.xy ) / ( vViewport.zw ) - float2( 1.0, 1.0 );
		o.vPositionPs.y *= -1.0;
		o.vPositionPs.z = 1.0;
		o.vPositionPs.w = 1.0;

		o.vColor.rgb = SrgbGammaToLinear( i.vColor.rgb );
		o.vColor.a = i.vColor.a;

		o.vTexCoord.xy = i.vTexCoord.xy;

		return o;
	}

Texture2D g_tColor < Attribute( "VguiTexture" ); SrgbRead( true ); >;

RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, INV_SRC_ALPHA );

RenderState( ColorWriteEnable0, RGBA );
RenderState( FillMode, SOLID );

RenderState( CullMode, NONE );

RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	float4 vColor = g_tColor.Sample( g_sPointClamp, i.vTexCoord.xy );

	o.vColor = i.vColor.rgba * vColor.rgba;
	return o;
}

