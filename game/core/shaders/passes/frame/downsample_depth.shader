// downsample_depth: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 );
// HEADER: Description = "Downsample/resolve depth buffer";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionSs : POSITION < Semantic( PosXyz ); >;
};

struct PS_INPUT
{
	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } } // the pixel stage's name for it
};

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;
	o.vPositionPs.xyzw = float4( i.vPositionSs, 1.0 );
	return o;
}


int	g_nDownsampleRatio < Attribute( "g_nDownsampleRatio" ); >; // 1 = resolve, 2 = half-res, 4 = quarter res, etc
float4 SrcViewportOffset < Attribute( "SrcViewportOffset" ); >; // Offset from the source viewport


#if ( D_NON_MSAA_DEPTH == 0 )
	Texture2DMS< float > g_tDepth < Attribute( "DepthBuffer" ); SrgbRead( false ); >;
#else
	Texture2D g_tDepth < Attribute( "DepthBuffer" ); SrgbRead( false ); >;
#endif

RenderState( ColorWriteEnable0, false );
RenderState( DepthEnable, true );
RenderState( DepthWriteEnable, true );
RenderState( DepthFunc, ALWAYS );
RenderState( BlendEnable, false );

struct PS_OUTPUT
{
	float flDepth : SV_Depth;
};

float FetchDepth( int2 vTexCoord )
{
	#if ( D_NON_MSAA_DEPTH == 0 )
		return Tex2DMS( g_tDepth, vTexCoord, 0+0 ).r;
	#else
		return g_tDepth.Load( int3( vTexCoord, 0 ) ).r;
	#endif
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	DynamicCombo( D_MINMAX_CHECKER_2X2, 0..1, Sys( ALL ) );
	DynamicCombo( D_NON_MSAA_DEPTH, 0..1, Sys( ALL ) );

	PS_OUTPUT o;
	int2 vDestPixel = int2( i.vPositionSs.xy );
	int2 vSrcPixelUpperLeft = ( vDestPixel.xy * g_nDownsampleRatio.xx ) + int2( SrcViewportOffset.xy );

	#if ( D_MINMAX_CHECKER_2X2 )
	{
		float4 v4Depths;

		v4Depths.w = FetchDepth( vSrcPixelUpperLeft.xy + int2( 0, 0 ) );
		v4Depths.z = FetchDepth( vSrcPixelUpperLeft.xy + int2( 1, 0 ) );
		v4Depths.y = FetchDepth( vSrcPixelUpperLeft.xy + int2( 1, 1 ) );
		v4Depths.x = FetchDepth( vSrcPixelUpperLeft.xy + int2( 0, 1 ) );

		// The checkerboard alternates the minimum depth with the largest of x, y and min( z, w ).
		float flMinDepth = min( min( v4Depths.x, v4Depths.y ), min( v4Depths.z, v4Depths.w ) );
		float flMaxDepth = max( max( v4Depths.x, v4Depths.y ), min( v4Depths.z, v4Depths.w ) );
		o.flDepth = ( ( ( vDestPixel.x + vDestPixel.y ) & 1 ) == 1 ) ? flMinDepth : flMaxDepth;
	}
	#else
	{
		o.flDepth = FetchDepth( vSrcPixelUpperLeft.xy );
	}
	#endif

	return o;
}

