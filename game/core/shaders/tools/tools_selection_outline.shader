// tools_selection_outline: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
//===================== Copyright (c) Valve Corporation. All Rights Reserved. ======================
//
//==================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Shader to draw the selection outline in hammer";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionSs : POSITION < Semantic( PosXyz ); >;
};

struct PS_INPUT
{
	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;

	o.vPositionPs.xyzw = float4( i.vPositionSs, 1.0 );

	return o;
}

Texture2D g_tInput < Attribute( "InputTexture" ); SrgbRead( false ); Filter( MIN_MAG_LINEAR_MIP_POINT ); >;

#if ( D_MSAA_MODE )
	CreateTexture2DMSArg( g_tDepth, 1 ) < Attribute( "DepthBuffer" ); SrgbRead( false ); Filter( MIN_MAG_MIP_POINT ); AddressU( CLAMP ); AddressV( CLAMP ); >;
#else
	Texture2D g_tDepth < Attribute( "DepthBuffer" ); SrgbRead( false ); Filter( MIN_MAG_MIP_POINT ); AddressU( CLAMP ); AddressV( CLAMP ); >;
#endif

RenderState( ColorWriteEnable0, RGBA );

RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( DepthFunc, ALWAYS );

RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, INV_SRC_ALPHA );

float4 g_vInvTexDim < Source( InvTextureDim ); SourceArg( g_tInput ); >;
float4 g_vOutlineColorA < Attribute( "OutlineColorA" ); Default4( 1.0, 1.0, 1.0, 1.0 ); >;
float4 g_vOccludedColorA < Attribute( "OccludedColorA" ); Default4( 1.0, 1.0, 1.0, 0.25 ); >;
float4 g_vOutlineColorB < Attribute( "OutlineColorB" ); Default4( 1.0, 1.0, 1.0, 1.0 ); >;
float4 g_vOccludedColorB < Attribute( "OccludedColorB" ); Default4( 1.0, 1.0, 1.0, 0.25 ); >;

// Projected depth normalized to the viewport's depth range.
float ProjectedDepthSample( float2 vScreenPos, int nMultiSampleIndex )
{					
	#if ( D_MSAA_MODE )
		float flDepthSample = Tex2DMS( g_tDepth, vScreenPos, nMultiSampleIndex ).x;
	#else
		float flDepthSample = g_tDepth.Load( int3( vScreenPos, 0 ) ).x;
	#endif

	return RemapValClamped( flDepthSample, g_flViewportMinZ, g_flViewportMaxZ, 0.0, 1.0 );
}

float LinearDepthSample( float2 vScreenPos, int nMultiSampleIndex )
{
	float flDepth = ProjectedDepthSample( vScreenPos, nMultiSampleIndex );
	float flLinearDepth = RemapValClamped( flDepth, g_flViewportMinZ, g_flViewportMaxZ, 0.0, 1.0 );
	return saturate( flLinearDepth );
}

float ComputeDepthDelta( float flCenterLinearDepth, float2 vScreenPos, float2 vOffset, int nMultiSampleIndex )
{
	float flLinearDepth = LinearDepthSample( vScreenPos + vOffset, nMultiSampleIndex );
	float flDepthDelta = flLinearDepth - flCenterLinearDepth;
	return flDepthDelta;
}

float DepthOutlineSample( float flCenterDepth, float2 vScreenPos, float2 vOffset, int nMultiSampleIndex )
{
	float flDeltaA = ComputeDepthDelta( flCenterDepth, vScreenPos,  vOffset, nMultiSampleIndex );
	float flDeltaB = ComputeDepthDelta( flCenterDepth, vScreenPos, -vOffset, nMultiSampleIndex );
			
	// Opposite samples cancel on planar slopes. The depth-scaled threshold suppresses faint creases.
	float flDepthRange = ( g_flFarPlane - g_flNearPlane );
	float flMaskSub = ( flDepthRange / 50000 ) * flCenterDepth;
	float flMaskMult = flDepthRange * flCenterDepth;

	return saturate( ( ( flDeltaA + flDeltaB ) / flCenterDepth - flMaskSub ) * flMaskMult - 0.1 );
}

float DepthOutlineSum( float2 vScreenPos, int nMultiSampleIndex )
{
	float flCenterDepth = LinearDepthSample( vScreenPos, nMultiSampleIndex );			
	float flSum = 0;
	flSum += DepthOutlineSample( flCenterDepth, vScreenPos, float2(  1,  0 ), nMultiSampleIndex );
	flSum += DepthOutlineSample( flCenterDepth, vScreenPos, float2(  0,  1 ), nMultiSampleIndex );
	flSum += DepthOutlineSample( flCenterDepth, vScreenPos, float2(  1,  1 ), nMultiSampleIndex );
	flSum += DepthOutlineSample( flCenterDepth, vScreenPos, float2( -1,  1 ), nMultiSampleIndex );

	return saturate( flSum * 0.25 );
}

// Depth edges separate overlapping selected objects that share one mask. The visible mask excludes foreground
// occluders.
float2 DepthOutline( float2 vScreenPos, float4 vSelectionMask, float4 vInnerMask )
{
	float2 vDepthOutline = float2( 0.0, 0.0 );

	#if ( D_DEPTH_OUTLINE )
	{
		float flDepthOutline = 0.0;
		#if ( D_MSAA_MODE == 1 )
		{
			flDepthOutline += DepthOutlineSum( vScreenPos, 0 );
			flDepthOutline += DepthOutlineSum( vScreenPos, 1 );
			flDepthOutline = flDepthOutline * 0.5;
			vDepthOutline = flDepthOutline * vInnerMask.ga;

		}
		#elif ( D_MSAA_MODE == 2 )
		{
			flDepthOutline += DepthOutlineSum( vScreenPos, 0 );
			flDepthOutline += DepthOutlineSum( vScreenPos, 1 );
			flDepthOutline += DepthOutlineSum( vScreenPos, 2 );
			flDepthOutline += DepthOutlineSum( vScreenPos, 3 );
			flDepthOutline = flDepthOutline * 0.25;
			vDepthOutline = flDepthOutline * vInnerMask.ga;
		}
		#else
		{
			flDepthOutline = DepthOutlineSum( vScreenPos, 0 );								
			vDepthOutline = flDepthOutline * vSelectionMask.ga;
		}
		#endif
	}
	#endif

	return vDepthOutline;
}

float4 SampleSelectionMask( float2 vScreenPos, float2 vOffset )
{
	return g_tInput.Load( int3( vScreenPos + vOffset, 0 ) );
}

float4 SumNeighbors( float2 vScreenPos )
{
	float4 vSum = float4( 0.0, 0.0, 0.0, 0.0 );

	vSum += SampleSelectionMask( vScreenPos, float2(  0.0,  1.0 ) );
	vSum += SampleSelectionMask( vScreenPos, float2(  0.0, -1.0 ) );
	vSum += SampleSelectionMask( vScreenPos, float2(  1.0,  0.0 ) );
	vSum += SampleSelectionMask( vScreenPos, float2( -1.0,  0.0 ) );
	vSum += SampleSelectionMask( vScreenPos, float2( -1.0,  1.0 ) );		
	vSum += SampleSelectionMask( vScreenPos, float2( -1.0, -1.0 ) );
	vSum += SampleSelectionMask( vScreenPos, float2(  1.0,  1.0 ) );
	vSum += SampleSelectionMask( vScreenPos, float2(  1.0, -1.0 ) );
																		 
	return vSum;
}

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	DynamicCombo( D_DEPTH_OUTLINE, 0..1, Sys( SM >= 40 ) );
	DynamicCombo( D_MSAA_MODE, 0..2, Sys( SM >= 40 ) );
	DynamicComboRule( Requires1( D_MSAA_MODE, D_DEPTH_OUTLINE ) );

	PS_OUTPUT o;

	float2 vScreenPos = i.vPositionSs.xy;

	float4 vSelectionMask = SampleSelectionMask( vScreenPos, float2( 0.0, 0.0 ) );

	float4 vSelectionMaskSum = SumNeighbors( vScreenPos );
		
	// The outer mask reaches full strength at four neighbours. The inner mask needs all eight and the center.
	float4 vInnerMask = saturate( vSelectionMask * ( vSelectionMaskSum * 0.25 - 1.0 ) );

	float4 vOuterMask = saturate( vSelectionMaskSum * 0.25 );

	float2 vSelectionOutline = vOuterMask.rb * ( 1.0f - vInnerMask.rb );

	float2 vDepthOutline = DepthOutline( vScreenPos, vSelectionMask, vInnerMask );

	float2 vOutline = vSelectionOutline + vDepthOutline;

	float flFinalOpacity = max( vOutline.r, vOutline.g );

	clip( flFinalOpacity - 0.001 );

	// Green and alpha hold the depth-tested masks for sets A and B.
	float4 vColorA = lerp( g_vOccludedColorA, g_vOutlineColorA, vOuterMask.g );
	float4 vColorB = lerp( g_vOccludedColorB, g_vOutlineColorB, vOuterMask.a );

	float4 vFinalColor = lerp( vColorA, vColorB, vOutline.r > vOutline.g ? 0.0 : 1.0 );

	o.vColor = vFinalColor;
	o.vColor.a *= flFinalOpacity;

	return o;
}

