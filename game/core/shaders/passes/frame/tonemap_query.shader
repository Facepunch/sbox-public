// tonemap_query: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_30 || IS_SM_40 || IS_SM_50 );
// HEADER: Description = "Compares the luminance against a constant value and returns all 1's when greater";
 

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float2 vPositionPs	: POSITION < Semantic( PosXyz ); >;
	float2 vTexCoord	: TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PS_INPUT
{
	float2 vTexCoord : TEXCOORD0;

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } } // the pixel stage's name for it
};

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;

	o.vPositionPs.xyzw = float4( i.vPositionPs.xy, 0.0, 1.0 );
	o.vTexCoord.xy = i.vTexCoord.xy;
	return o;
}


#if ( D_MSAA_COLOR_BUFFER )
	Texture2DMS< float > g_tTex < Attribute( "ColorBuffer" ); SrgbRead( true ); > ;
#else
	Texture2D g_tTex < Attribute( "ColorBuffer" ); SrgbRead( true ); > ;
#endif

RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( CullMode, NONE );
RenderState( ColorWriteEnable0, false );

float g_flLuminanceMin < Attribute( "LuminanceMin" ); Default( 0.0 ); >;
float g_flLuminanceMax < Attribute( "LuminanceMax" ); Default( 0.0 ); >;
float g_flUseAlphaChannel < Attribute( "UseAlphaForAutoExposure" ); Default( 0.0 ); >;
// The native MSAA query replicates the red sample across channels. Meter red from the resolved colour to match.
float g_flMeterRed < Attribute( "MeterRedAsMultisampled" ); Default( 0.0 ); >;
float3 g_vTonemapMaskColor < Default3( -1.0, -1.0, -1.0 ); >;

// Counts are the only output; there is no colour attachment in Borealis's query scope.
[shader( "pixel" )] void MainPs( PS_INPUT i )
{
	DynamicCombo( D_TONEMAP_MASK_COLOR, 0..1, Sys( ALL ) );
	DynamicCombo( D_TONEMAP_LOG_LUM, 0..1, Sys( ALL ) );
	DynamicCombo( D_MSAA_COLOR_BUFFER, 0..1, Sys( SM >= 50 ) );

	float4 cColor;
	#if ( D_MSAA_COLOR_BUFFER )
	{
		cColor = g_tTex.Load( i.vPositionSs.xy, 0 );
	}
	#else
	{
		cColor = g_tTex.SampleLevel( g_sPointWrap, i.vTexCoord.xy, 0.0 );
	}
	#endif
	// Ignore the asset browser's clear colour when metering.
	#if ( D_TONEMAP_MASK_COLOR )
	{
		if ( dot( abs( cColor.rgb - SrgbGammaToLinear( g_vTonemapMaskColor.rgb ) ), float3( 1.0, 1.0, 1.0 ) ) < 0.001 )
		{
			clip( -1.0 );
		}
	}
	#endif

	// Formula for calculating luminance based on NTSC standard
	float3 tmpv = float3( 0.2125, 0.7154, 0.0721 );
	if ( g_flMeterRed > 0.0 ) cColor = cColor.rrrr;
	float flLuminance = dot( cColor.rgb, tmpv.rgb );
	flLuminance = lerp( flLuminance, cColor.a, g_flUseAlphaChannel );

	#if ( D_TONEMAP_LOG_LUM )
	{
		// Skip samples whose metered luminance is zero after the alpha blend.
		if ( flLuminance == 0.0f )
		{
			clip( -1.0 );
		}
		flLuminance = max( 0.0001, flLuminance );	// Keep log2 finite.
		flLuminance = log2( flLuminance );			// Matches MathF.Log2 in AutoExposure.cs.
	}
	#endif

	float flInRange = step( g_flLuminanceMin, flLuminance ) * step( flLuminance, g_flLuminanceMax );

	clip( flInRange - 1.0 );
}

