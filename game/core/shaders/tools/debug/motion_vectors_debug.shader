// motion_vectors_debug: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Sampling the cached motion vectors avoids depending on the debug overlay's depth binding.
// HEADER: DevShader = true;
// HEADER: Description = "Visualize cached motion vectors";

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Default );

#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/shading.slangh"

struct VS_INPUT
{
	float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
	float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct VS_OUTPUT
{
	float4 vPositionPs : SV_Position;
	float2 vTexCoord : TEXCOORD0;
};

[shader( "vertex" )] VS_OUTPUT MainVs( VS_INPUT i )
{
	VS_OUTPUT o;
	o.vPositionPs = float4( i.vPositionOs.xyz, 1.0 );
	o.vTexCoord = i.vTexCoord;
	return o;
}


RenderState( DepthWriteEnable, false );
RenderState( DepthEnable, false );

Texture2D g_tMotionVectors < Attribute( "MotionVectors" ); SrgbRead( false ); >;

// Motion in pixels at full display intensity.
float g_flDebugScale < Attribute( "MotionVectorsDebugScale" ); Default( 16.0 ); >;

float3 HueToRgb( float h )
{
	float r = abs( h * 6.0 - 3.0 ) - 1.0;
	float g = 2.0 - abs( h * 6.0 - 2.0 );
	float b = 2.0 - abs( h * 6.0 - 4.0 );
	return saturate( float3( r, g, b ) );
}

[shader( "pixel" )] float4 MainPs( float4 vPositionSs : SV_Position, float2 vTexCoord : TEXCOORD0 ) : SV_Target0
{
	float2 mv = g_tMotionVectors.Load( int3( int2( vPositionSs.xy ), 0 ) ).rg;
	float fMag = length( mv );
	float fHue = ( atan2( mv.y, mv.x ) / 6.2831853 ) + 0.5;
	float fSat = saturate( fMag / max( g_flDebugScale, 0.0001 ) );
	return float4( HueToRgb( fHue ) * fSat, 1.0 );
}

