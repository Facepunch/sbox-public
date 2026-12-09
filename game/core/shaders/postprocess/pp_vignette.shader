// pp_vignette: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: Description = "Vignette shader";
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

RenderState( BlendEnable, true );
RenderState( SrcBlend, ZERO );
RenderState( DstBlend, SRC_COLOR );
RenderState( BlendOp, ADD );

float4 VignetteColor     < Attribute("color");     Default4(0.0f, 0.0f, 0.0f, 1.0f); >;
float  VignetteIntensity < Attribute("intensity"); Default(1.0f); >;
float  VignetteFeather   < Attribute("smoothness");   Default(1.0f); >;
float  VignetteRoundness < Attribute("roundness"); Default(1.0f); >;
float2 VignetteCenter    < Attribute("center");    Default2(0.5f, 0.5f); >;

float ComputeVignetteAmount( float2 uv )
{
    float2 offset = abs(uv - VignetteCenter);

    // Wider than 16:9 shapes it as 16:9 does, stretched across the screen: a circle would darken the sides of an ultrawide
    float2 size = float2(min(g_vRenderTargetSize.x, g_vRenderTargetSize.y * 16.0 / 9.0), g_vRenderTargetSize.y);
    float2 aspect = size / length(size) * (length(float2(16.0, 9.0)) / 9.0);
    offset *= lerp(float2(1.0, 1.0), aspect, VignetteRoundness);

    float dist = length(offset) * (0.5 + VignetteIntensity);

    float vignette = smoothstep(0.0, 1.0, pow(saturate(dist), lerp(1.0, 6.0, 1.0 - VignetteFeather)));

    return vignette;
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
    float2 uv = i.vPositionSs.xy / g_vRenderTargetSize;
    float vignette = ComputeVignetteAmount(uv);

    return lerp(1.0f, VignetteColor, vignette * VignetteColor.a);
}

