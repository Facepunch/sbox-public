// debugoverlay_wireframe: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Wireframe for tools";

#include "sbox/pass.slangh"

Mode( Default );

Feature( F_NO_ZTEST, 0..1 );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionOs			: POSITION < Semantic( PosXyz ); >;
	float3 vNormalOs			: NORMAL < Semantic( OptionallyCompressedTangentFrame ); >;
	float3 vFirstLineVertPosWs	: TEXCOORD0 < Semantic( uvw ); >;
	float4 vColor				: COLOR0 < Semantic( Color ); >;

	uint nInstanceTransformID : TEXCOORD13 < Semantic( InstanceTransformUv ); >;
};

struct PS_INPUT
{
	float3 vNormalWs			: TEXCOORD0;
	float4 vColor				: COLOR0;

	// Used for dashed/dotted lines
	float4 vFirstLineVertPosPs	: TANGENT0;
	float4 vThisVertPosPs		: TEXCOORD3;

	float3 vPositionWs		: TEXCOORD2;
	
	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

#include "sbox/instancing.slangh"


#define VS_OUTPUT PS_INPUT

float4 SnapToScreenPixels( float4 vPositionPs )
{
	float sx = (vPositionPs.x / vPositionPs.w) / g_vInvViewportSize.x;
	float sy = (vPositionPs.y / vPositionPs.w) / g_vInvViewportSize.y;

	// The 0.01 bias keeps rounding error from snapping the two sides of a line to different pixels.
	sx = floor( sx + 0.01 ) + g_flPixelCenter;
	sy = floor( sy + 0.01 ) + g_flPixelCenter;

	vPositionPs.x = sx * g_vInvViewportSize.x * vPositionPs.w;
	vPositionPs.y = sy * g_vInvViewportSize.y * vPositionPs.w;

	return vPositionPs;
}

[shader( "vertex" )] VS_OUTPUT MainVs( VS_INPUT i )
{
	DynamicCombo( D_DEPTH_BIAS, 0..1, Sys( ALL ) );
	DynamicCombo( D_SNAP_TO_SCREEN_PIXELS, 0..1, Sys( ALL ) );

	VS_OUTPUT o;
	
	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );
	float3 vPositionWs = mul( matObjectToWorld, float4( i.vPositionOs.xyz, 1.0 ) );

	float3 vNormalWs = normalize( mul( matObjectToWorld, float4( i.vNormalOs.xyz, 0.0 ) ) );

	o.vPositionPs.xyzw = Position3WsToPs( vPositionWs.xyz );
	
	#if ( D_SNAP_TO_SCREEN_PIXELS )
		o.vPositionPs = SnapToScreenPixels( o.vPositionPs );
	#endif

	o.vFirstLineVertPosPs = Position3WsToPs( i.vFirstLineVertPosWs );		
	o.vThisVertPosPs = o.vPositionPs;

	o.vNormalWs.xyz = vNormalWs.xyz;

	#if ( D_DEPTH_BIAS )
	{
		// Slope-scaled bias can pull wireframes in front of occluders.
		float flProjDepth = saturate( o.vPositionPs.z / o.vPositionPs.w );
		float flFacingBias = lerp( 0.005, 0.000001, flProjDepth );
		o.vPositionPs.z -= flFacingBias * o.vPositionPs.w;
	}
	#endif

	o.vColor = i.vColor;

	o.vPositionWs.xyz = vPositionWs.xyz;

	return o;
}

#include "sbox/encoding.slangh"

#include "sbox/irradiance_probe.slangh"

// This is so wireframe shows up when there are no lights.
float3 g_vAlbedo < UiType( Color ); Default3( .5, .5, .5 ); UiGroup( "Albedo" ); >;

RenderState( FillMode, WIREFRAME );

// Write stencil value 1 for covered fragments that pass the tests.
RenderState( StencilEnable, true );
RenderState( StencilPassOp, REPLACE );
RenderState( StencilRef, 1 );

RenderState( CullMode, NONE );

#if ( S_MODE_DEFERRED_GATHER )
	RenderState( DepthWriteEnable, false );
#endif

#if ( D_NO_ZTEST || S_NO_ZTEST )
	RenderState( DepthEnable, false );
#else
	RenderState( DepthEnable, true );
	#if ( S_MODE_DEFERRED_GATHER == 0 )
		RenderState( DepthWriteEnable, true );
	#endif
#endif

float g_flPhongExp < Default( 0.1 ); Range( 0.1, 256.0 ); >;
float g_flPhongBoost < Default( 0.1 ); Range( 0.0, 256.0 ); >;
float g_flAlphaTestReference < Default ( 0.3 ); Range( 0.01, 0.99 ); >;

// Pattern values are 0 for solid, 1 for dashed and 2 for dotted.
float g_flPatternType < Attribute( "PatternType" );  Default( 0.0 ); >;

struct PS_OUTPUT
{
	float4 vColor												: SV_Target0;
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
	vScreenPos1.x = v1.x / v1.w / g_vInvViewportSize.x;
	vScreenPos1.y = v1.y / v1.w / g_vInvViewportSize.y;

	float2 vScreenPos2;
	vScreenPos2.x = v2.x / v2.w / g_vInvViewportSize.x;
	vScreenPos2.y = v2.y / v2.w / g_vInvViewportSize.y;

	float dist = length( vScreenPos2 - vScreenPos1 );

	if ( flGapDist != 0.0 )
	{
		return fmod( dist, flGapDist * 2.0 ) > flGapDist;
	}
	return false;
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	DynamicCombo( D_NO_ZTEST, 0..1, Sys( ALL ) );
	StaticCombo( S_NO_ZTEST, F_NO_ZTEST, Sys( ALL ) );

	float4 vAlbedo;
	vAlbedo.rgba = i.vColor;

	float3 vNormalWs = normalize( i.vNormalWs.xyz );

	// The packed [0, 1] range represents specular exponents from 1 to 150.
	float flSpecExp = g_flPhongExp;
	flSpecExp = ( flSpecExp - 1.0 ) / 149.0;

	if ( RejectDottedLinePixel( i ) )
	{
		clip( -1.0 );
	}

	PS_OUTPUT o;

	o.vColor = vAlbedo;

	return o;
}

