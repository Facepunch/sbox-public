// morph_composite: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Composite morph texture";

#include "sbox/pass.slangh"

Mode( Default );
DynamicCombo( D_COMPOSITETYPE, 0..1, Sys( ALL ) );

#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/math.slangh"
#include "sbox/classes/bindless.slangh"

struct VS_INPUT
{
	float4 vPositionWeights			: POSITION < Semantic( None ); >;
	float4 vTexCoords				: TEXCOORD0 < Semantic( None ); >;
	float4 vOffsetsPositionSpeed	: TEXCOORD1 < Semantic( None ); >;
	float4 vRangesPositionSpeed		: TEXCOORD2 < Semantic( None ); >;
	uint nAtlasIndex				: TEXCOORD3 < Semantic( None ); >;
	#if ( D_COMPOSITETYPE == 1 )
		float4 vOffsetsNormalWrinkle : TEXCOORD4 < Semantic( None ); >;
		float4 vRangesNormalWrinkle	: TEXCOORD5 < Semantic( None ); >;
	#endif
};

struct PS_INPUT
{
	float4 vOffsetsPositionSpeed	: TEXCOORD1;
	float4 vRangesPositionSpeed		: TEXCOORD2;
	float2 vWeights					: TEXCOORD3;
	nointerpolation uint nAtlasIndex : TEXCOORD6;

	#if ( D_COMPOSITETYPE == 0 )
		float2 vTexCoords			: TEXCOORD0;
	#else
		float4 vTexCoords			: TEXCOORD0;
		float4 vOffsetsNormalWrinkle : TEXCOORD4;
		float4 vRangesNormalWrinkle	: TEXCOORD5;
	#endif

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } } // the pixel stage's name for it
};

#define VS_INPUT_POSITION_X	(i.vPositionWeights.x)
#define VS_INPUT_POSITION_Y	(i.vPositionWeights.y)
#define VS_WEIGHT			(i.vPositionWeights.z)
#define VS_DELAYED_WEIGHT	(i.vPositionWeights.w)

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;

	o.vPositionPs.xyzw = float4( VS_INPUT_POSITION_X, VS_INPUT_POSITION_Y, 1.0, 1.0 );
	o.vWeights.xy = float2( VS_WEIGHT, VS_DELAYED_WEIGHT );
	o.vOffsetsPositionSpeed.xyzw = i.vOffsetsPositionSpeed.xyzw;
	o.vRangesPositionSpeed.xyzw = i.vRangesPositionSpeed.xyzw;
	o.nAtlasIndex = i.nAtlasIndex;

	#if ( D_COMPOSITETYPE == 0 )
	{
		o.vTexCoords.xy = i.vTexCoords.xy;
	}
	#else
	{
		o.vTexCoords.xyzw = i.vTexCoords.xyzw;
		o.vOffsetsNormalWrinkle.xyzw = i.vOffsetsNormalWrinkle.xyzw;
		o.vRangesNormalWrinkle.xyzw = i.vRangesNormalWrinkle.xyzw;
	}
	#endif

	return o;
}


// A per-vertex bindless atlas index lets one draw composite multiple morph sets.

RenderState( ColorWriteEnable0, RGBA );
RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, ONE );
RenderState( SrcBlendAlpha, ONE );
RenderState( DstBlendAlpha, ONE );
RenderState( CullMode, NONE );

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

#define PS_TEXCOORD_POSITION_SPEED	i.vTexCoords.xy
#define PS_TEXCOORD_NORMAL_WRINKLE	i.vTexCoords.zw	
#define	PS_WEIGHT					i.vWeights.x
#define	PS_DELAYED_WEIGHT			i.vWeights.y
#define PS_POSITION					vPositionSpeed.xyz
#define PS_SPEED					vPositionSpeed.w

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	Texture2D tSourceMorphAtlas = Bindless::GetTexture2D( i.nAtlasIndex );
	float4 vPositionSpeed = tSourceMorphAtlas.Sample( g_sPointWrap, PS_TEXCOORD_POSITION_SPEED );
	vPositionSpeed.xyzw = ( vPositionSpeed.xyzw * i.vRangesPositionSpeed.xyzw ) + i.vOffsetsPositionSpeed.xyzw;
	float flFinalWeight = ( ( 1.0 - PS_SPEED ) * PS_WEIGHT ) + ( PS_SPEED * PS_DELAYED_WEIGHT );

	#if ( D_COMPOSITETYPE == 0 )
	{
		float3 vPosition = PS_POSITION;
		o.vColor.rgba = float4( PS_POSITION * flFinalWeight, 0.0 );
	}
	#else
	{
		float4 vNormalWrinkle = tSourceMorphAtlas.Sample( g_sPointWrap, PS_TEXCOORD_NORMAL_WRINKLE );
		vNormalWrinkle.xyzw = ( vNormalWrinkle.xyzw * i.vRangesNormalWrinkle.xyzw ) + i.vOffsetsNormalWrinkle.xyzw;
		o.vColor.rgba = vNormalWrinkle.xyzw * flFinalWeight;
	}
	#endif

	return o;
}

