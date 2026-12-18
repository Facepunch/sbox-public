// fsr1_rcas: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "FSR1 RCAS sharpening pass";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

float2 g_vFsrOutputSize < Attribute( "FsrOutputSize" ); >;

// The CPU maps user sharpness from 0..1 to FFX attenuation from 2..0.
float g_flFsrRcasAttenuation < Attribute( "FsrRcasAttenuation" ); Default( 0.2f ); >;

Texture2D<float4>	g_tFsrInput		< Attribute( "FsrInput" ); SrgbRead( false ); >;
RWTexture2D<float4>	g_tFsrOutput	< Attribute( "FsrOutput" ); >;

#define A_GPU 1
#define A_HLSL 1
#include "passes/frame/ffx/ffx_a.h"

#define FSR_RCAS_F 1
AF4 FsrRcasLoadF( ASU2 p ) { return g_tFsrInput.Load( int3( clamp( p, 0, int2( g_vFsrOutputSize ) - 1 ), 0 ) ); }
static float rcasScale;
void FsrRcasInputF( inout AF1 r, inout AF1 g, inout AF1 b )
{
	r = max( r, 0.0 ) * rcasScale;
	g = max( g, 0.0 ) * rcasScale;
	b = max( b, 0.0 ) * rcasScale;
}

#include "passes/frame/ffx/ffx_fsr1.h"

void FsrRcasFilter( int2 pos, AU4 con )
{
	if ( any( pos >= int2( g_vFsrOutputSize ) ) ) return;

	// Keep all five taps in the same linear range. Inverting a tone curve after sharpening
	// can turn an isolated white pixel into an arbitrarily bright HDR highlight.
	float3 peak = FsrRcasLoadF( pos ).rgb;
	peak = max( peak, FsrRcasLoadF( pos + int2( 0, -1 ) ).rgb );
	peak = max( peak, FsrRcasLoadF( pos + int2( -1, 0 ) ).rgb );
	peak = max( peak, FsrRcasLoadF( pos + int2( 1, 0 ) ).rgb );
	peak = max( peak, FsrRcasLoadF( pos + int2( 0, 1 ) ).rgb );
	float range = max( 1.0, max( peak.r, max( peak.g, peak.b ) ) );
	rcasScale = rcp( range );
	AF3 c;
	FsrRcasF( c.r, c.g, c.b, pos, con );
	c = saturate( c ) * range;
	g_tFsrOutput[ pos ] = float4( c, 1.0 );
}

[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vGroupThreadId : SV_GroupThreadID, uint3 vGroupId : SV_GroupID )
{
	AU4 con;
	FsrRcasCon( con, g_flFsrRcasAttenuation );

	AU2 gxy = ARmp8x8( vGroupThreadId.x ) + AU2( vGroupId.x << 4u, vGroupId.y << 4u );

	FsrRcasFilter( gxy,                 con );
	FsrRcasFilter( gxy + AU2( 8u, 0u ), con );
	FsrRcasFilter( gxy + AU2( 8u, 8u ), con );
	FsrRcasFilter( gxy + AU2( 0u, 8u ), con );
}

