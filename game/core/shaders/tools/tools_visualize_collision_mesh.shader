// tools_visualize_collision_mesh: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "Debug shader to visualize collision meshes";

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );
Mode( Depth );
Mode( ToolsUtil );

Feature( F_DEPTH_TEST, 0..1 );
Feature( F_WIREFRAME, 0..1 );
StaticCombo( S_WIREFRAME, F_WIREFRAME, Sys( ALL ) );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"
#include "sbox/shading.slangh"

struct VS_INPUT
{
	float3 vPositionOs		: POSITION < Semantic( PosXyz ); >;
	float4 vNormalOs		: NORMAL < Semantic( OptionallyCompressedTangentFrame ); >;
	float4 vColor			: COLOR0 < Semantic( Color ); >;

	uint nInstanceTransformID : TEXCOORD13 < Semantic( InstanceTransformUv ); >;
};

struct PS_INPUT
{
	float4 vVertexColor : COLOR0;
	float3 vNormalWs	: TEXCOORD0;

	float4 vPositionPs : SV_Position;
};

#include "sbox/instancing.slangh"
#include "sbox/vertex_decompress.slangh"
#include "sbox/lighting.slangh"

float4 g_vColor < Default4( 1.0, 1.0, 1.0, 1.0 ); Attribute( "Color" ); >;
float4 g_vWireframeTransparencyModulation < Default4( 1.0, 0.0, 1.0, 0.0 ); Attribute( "WireframeTransparencyModulation" ); >;

#define VS_OUTPUT PS_INPUT

[shader( "vertex" )] VS_OUTPUT MainVs( VS_INPUT i )
{
	VS_OUTPUT o;

	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );

	float3 vPositionWs = mul( matObjectToWorld, float4( i.vPositionOs.xyz, 1.0 ) );

	o.vPositionPs.xyzw = Position3WsToPs(  vPositionWs.xyz );

	float4 vInputTangentUOs_flTangentVSign = float4( 0.0, 0.0, 1.0, 1.0 );

	float3 vNormalWs = normalize( mul( matObjectToWorld, float4( i.vNormalOs.xyz, 0.0 ) ) );

	o.vNormalWs.xyz = vNormalWs.xyz;

	#if ( S_WIREFRAME )
	o.vVertexColor = i.vColor * g_vColor;
	#else
	// tetrahedron lighting
	o.vVertexColor.rgb = i.vColor.rgb * g_vColor.rgb * 
		( saturate( float3(
			saturate( dot( vNormalWs, float3( 1.0,  1.0,  1.0) ) ) + saturate( dot( vNormalWs, float3(-1.0, 1.0, -1.0) ) ),
			saturate( dot( vNormalWs, float3(-1.0, -1.0,  1.0) ) ) + saturate( dot( vNormalWs, float3(-1.0, 1.0, -1.0) ) ),
			saturate( dot( vNormalWs, float3( 1.0, -1.0, -1.0) ) )
		) * 0.015 ) + 0.9 );

	float rayHeadOn = dot( CalculatePositionToCameraDirWs( vPositionWs.xyz ), vNormalWs.xyz );
	float flFresnel = saturate( ( ( rayHeadOn < 0.0 ) ? 0.25 : 1.0 ) * pow( 1 - abs( rayHeadOn ), ( rayHeadOn < 0.0 ) ? 4.0 : 2.0 ) + pow( saturate( rayHeadOn ), 8.0 ) ) ;
	o.vVertexColor.a = i.vColor.a * flFresnel * g_vColor.a;
	#endif

	return o;
}

RenderState( CullMode, NONE );

#if ( S_DEPTH_TEST )
	RenderState( DepthEnable, true );
	RenderState( DepthWriteEnable, true );
#else
	RenderState( DepthEnable, false );
	RenderState( DepthWriteEnable, false );
#endif

RenderState( DepthFunc, GREATER_EQUAL );
RenderState( ColorWriteEnable0, RGBA );
#if ( S_WIREFRAME )
RenderState( FillMode, WIREFRAME );
#endif
RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, INV_SRC_ALPHA );
BoolAttribute( translucent, true );

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	StaticCombo( S_DEPTH_TEST, F_DEPTH_TEST, Sys( ALL ) );

	PS_OUTPUT o;
	o.vColor = float4( i.vVertexColor.rgba );
	return o;
}

