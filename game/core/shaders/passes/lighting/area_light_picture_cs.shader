// HEADER: DevShader = true;
// HEADER: Description = "Copies what an area light's surface shows, so it can have mips.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

Texture2D g_tPicture < Attribute( "Picture" ); SrgbRead( true ); >;
RWTexture2D<float4> g_tCopy < Attribute( "Copy" ); >;
SamplerState g_sPicture < Filter( LINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

// Taps each way, two texels to each: enough for a picture eight times the copy's size
#define TAPS 4

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
{
	uint2 vSize;
	g_tCopy.GetDimensions( vSize.x, vSize.y );
	if ( any( vThreadId.xy >= vSize ) )
		return;

	// Nothing comes from where it's see-through, and blurring mustn't bring its colour back
	float3 vLight = 0.0;
	for ( uint i = 0; i < TAPS * TAPS; i++ )
	{
		const float2 vTap = ( float2( i % TAPS, i / TAPS ) + 0.5 ) / TAPS;
		const float4 vSample = g_tPicture.SampleLevel( g_sPicture, ( float2( vThreadId.xy ) + vTap ) / float2( vSize ), 0.0 );
		vLight += vSample.rgb * vSample.a;
	}

	g_tCopy[vThreadId.xy] = float4( vLight / ( TAPS * TAPS ), 1.0 );
}
