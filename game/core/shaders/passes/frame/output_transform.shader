// output_transform: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Moves a window's frame between colour encodings while it presents in HDR (BorealisVulkanWindow.Hdr).

// HEADER: DevShader = true;
// HEADER: Description = "Output transform";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionSs : POSITION < Semantic( PosXyz ); >;
};

struct PS_INPUT
{
	float4 vPositionPs : SV_Position;
};

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;
	o.vPositionPs = float4( i.vPositionSs, 1.0 );
	return o;
}

RenderState( ColorWriteEnable0, RGBA );
RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, false );

// HdrTransform in BorealisVulkanWindow.Hdr.cs
#define TRANSFORM_DECODE 0
#define TRANSFORM_ENCODE 1
#define TRANSFORM_SCRGB 2
#define TRANSFORM_HDR10 3
#define TRANSFORM_SDR 4

Texture2D g_tSource < Attribute( "OutputSource" ); SrgbRead( false ); >;
int g_nTransform < Attribute( "OutputTransform" ); Default( 0 ); >;

// Standard white in nits, and how many times brighter than it the display goes
float g_flPaperWhite < Attribute( "HdrPaperWhite" ); Default( 80.0 ); >;
float g_flHeadroom < Attribute( "HdrHeadroom" ); Default( 1.0 ); >;

float3 Rec709ToRec2020( float3 c )
{
	return float3(
		dot( c, float3( 0.627404, 0.329283, 0.043313 ) ),
		dot( c, float3( 0.069097, 0.919540, 0.011362 ) ),
		dot( c, float3( 0.016391, 0.088013, 0.895595 ) ) );
}

// SMPTE ST 2084, from nits
float3 EncodePq( float3 vNits )
{
	float3 y = pow( saturate( vNits / 10000.0 ), 0.1593017578125 );
	return pow( ( 0.8359375 + 18.8515625 * y ) / ( 1.0 + 18.6875 * y ), 78.84375 );
}

[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0
{
	float4 vSource = g_tSource.Load( int3( int2( i.vPositionPs.xy ), 0 ) );

	if ( g_nTransform == TRANSFORM_ENCODE ) return float4( SrgbLinearToGamma( vSource.rgb ), vSource.a );

	float3 vLinear = SrgbGammaToLinear( vSource.rgb );
	if ( g_nTransform == TRANSFORM_DECODE ) return float4( vLinear, vSource.a );

	if ( g_nTransform == TRANSFORM_SDR )
	{
		// Scaled back to white by the brightest channel, which keeps a highlight's hue
		float flPeak = max( vLinear.r, max( vLinear.g, vLinear.b ) );
		return float4( flPeak > 1.0 ? SrgbLinearToGamma( vLinear / flPeak ) : vSource.rgb, vSource.a );
	}

	float3 vNits = clamp( vLinear, 0.0, g_flHeadroom ) * g_flPaperWhite;
	return float4( g_nTransform == TRANSFORM_HDR10 ? EncodePq( Rec709ToRec2020( vNits ) ) : vNits / 80.0, 1.0 );
}
