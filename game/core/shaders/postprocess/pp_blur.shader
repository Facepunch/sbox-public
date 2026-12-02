// pp_blur: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/post/shared.slangh"

struct VertexInput
{
    float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
    float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PixelInput
{
    float2 vTexCoord : TEXCOORD0;

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
    PixelInput o;
    
    o.vPositionPs = float4(i.vPositionOs.xy, 0.0f, 1.0f);
    o.vTexCoord = i.vTexCoord;
    return o;
}


#include "sbox/post/common.slangh"
#include "sbox/post/functions.slangh"
#include "sbox/procedural.slangh"

Texture2D g_tColorBuffer < Attribute( "ColorBuffer" ); SrgbRead( true ); >;

float flBlurSize< Attribute("size"); Default(1.0f); >;

float4 FetchSceneColorBlur( float2 vScreenUv, float blurSize )
{
    const int   Quality = 4;
    return g_tColorBuffer.SampleLevel( g_sTrilinearMirror, vScreenUv.xy, blurSize * Quality );
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
    float2 vScreenUv = ( i.vPositionSs.xy - g_vViewportOffset ) * g_vInvViewportSize;

    return FetchSceneColorBlur( vScreenUv, flBlurSize * 2 );
}

