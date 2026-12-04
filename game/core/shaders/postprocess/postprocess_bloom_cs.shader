// postprocess_bloom_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Bloom downsample/upsample compute";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/post/shared.slangh"
#include "sbox/post/bloom.slangh"

    // 0 = Prefilter (sanitize + soft threshold + exposure-scaled karis average), 1 = Downsample, 2 = Upsample (scatter blend)
    DynamicCombo( D_STAGE, 0..2, Sys( ALL ) );

SamplerState BilinearClamp < Filter(BILINEAR); AddressU(CLAMP); AddressV(CLAMP); >;

Texture2D InputTexture < Attribute("InputTexture"); >;
Texture2D QuarterResEffectsBloomInputTexture < Attribute( "QuarterResEffectsBloomInputTexture" ); >;

RWTexture2D<float4> BloomOut < Attribute("BloomOut"); >;

float Scatter < Attribute("Scatter"); Default(0.7f); >;

float3 Fetch( float2 uv, float2 texel, float2 offset )
{
    return InputTexture.SampleLevel( BilinearClamp, uv + offset * texel, 0 ).rgb;
}

// 13-tap downsample (Jimenez, SIGGRAPH 2014) - offsets in input texels
//  a . b . c
//  . j . k .
//  d . e . f
//  . l . m .
//  g . h . i
void Fetch13( float2 uv, float2 texel,
    out float3 a, out float3 b, out float3 c, out float3 d, out float3 e, out float3 f,
    out float3 g, out float3 h, out float3 i, out float3 j, out float3 k, out float3 l, out float3 m )
{
    a = Fetch( uv, texel, float2( -2, -2 ) );
    b = Fetch( uv, texel, float2(  0, -2 ) );
    c = Fetch( uv, texel, float2(  2, -2 ) );
    d = Fetch( uv, texel, float2( -2,  0 ) );
    e = Fetch( uv, texel, float2(  0,  0 ) );
    f = Fetch( uv, texel, float2(  2,  0 ) );
    g = Fetch( uv, texel, float2( -2,  2 ) );
    h = Fetch( uv, texel, float2(  0,  2 ) );
    i = Fetch( uv, texel, float2(  2,  2 ) );
    j = Fetch( uv, texel, float2( -1, -1 ) );
    k = Fetch( uv, texel, float2(  1, -1 ) );
    l = Fetch( uv, texel, float2( -1,  1 ) );
    m = Fetch( uv, texel, float2(  1,  1 ) );
}

float3 Downsample13( float2 uv, float2 texel )
{
    float3 a, b, c, d, e, f, g, h, i, j, k, l, m;
    Fetch13( uv, texel, a, b, c, d, e, f, g, h, i, j, k, l, m );

    float3 color = ( j + k + l + m ) * 0.125;
    color += ( a + c + g + i ) * 0.03125;
    color += ( b + d + f + h ) * 0.0625;
    color += e * 0.125;
    return color;
}

float3 FetchThresholded( float2 uv, float2 texel, float2 offset, float exposure, float3 thresholdParams )
{
    return SoftThreshold( Fetch( uv, texel, offset ), exposure, thresholdParams );
}

// Threshold each tap first so small bright highlights survive, then apply exposure-scaled
// Karis averaging per 2x2 quad to suppress fireflies consistently across exposure levels.
// Accumulates quad-by-quad to keep VGPR pressure low.
float3 Prefilter13( float2 uv, float2 texel, float exposure )
{
    float3 tp = BloomThresholdParams();

    float3 sum = 0.0;
    float wSum = 0.0;

    // Inner quad (disjoint from outer quads)
    float3 q0 = ( FetchThresholded( uv, texel, float2( -1, -1 ), exposure, tp )
                + FetchThresholded( uv, texel, float2(  1, -1 ), exposure, tp )
                + FetchThresholded( uv, texel, float2( -1,  1 ), exposure, tp )
                + FetchThresholded( uv, texel, float2(  1,  1 ), exposure, tp ) ) * 0.25;
    float w0 = 0.5 / ( 1.0 + Max3( q0 ) * exposure );
    sum += q0 * w0;
    wSum += w0;

    // Outer quads sharing center (e) and edge midpoints (b, d, f, h)
    float3 e = FetchThresholded( uv, texel, float2(  0,  0 ), exposure, tp );
    float3 b = FetchThresholded( uv, texel, float2(  0, -2 ), exposure, tp );
    float3 d = FetchThresholded( uv, texel, float2( -2,  0 ), exposure, tp );

    float3 q1 = ( FetchThresholded( uv, texel, float2( -2, -2 ), exposure, tp ) + b + d + e ) * 0.25;
    float w1 = 0.125 / ( 1.0 + Max3( q1 ) * exposure );
    sum += q1 * w1;
    wSum += w1;

    float3 f = FetchThresholded( uv, texel, float2(  2,  0 ), exposure, tp );
    float3 q2 = ( b + FetchThresholded( uv, texel, float2(  2, -2 ), exposure, tp ) + e + f ) * 0.25;
    float w2 = 0.125 / ( 1.0 + Max3( q2 ) * exposure );
    sum += q2 * w2;
    wSum += w2;

    float3 h = FetchThresholded( uv, texel, float2(  0,  2 ), exposure, tp );
    float3 q3 = ( d + e + FetchThresholded( uv, texel, float2( -2,  2 ), exposure, tp ) + h ) * 0.25;
    float w3 = 0.125 / ( 1.0 + Max3( q3 ) * exposure );
    sum += q3 * w3;
    wSum += w3;

    float3 q4 = ( e + f + h + FetchThresholded( uv, texel, float2(  2,  2 ), exposure, tp ) ) * 0.25;
    float w4 = 0.125 / ( 1.0 + Max3( q4 ) * exposure );
    sum += q4 * w4;
    wSum += w4;

    return sum / wSum;
}

// 3x3 tent filter - offsets in input (lower mip) texels
float3 UpsampleTent( float2 uv, float2 texel )
{
    float3 sum;
    sum  = Fetch( uv, texel, float2( -1, -1 ) );
    sum += Fetch( uv, texel, float2(  0, -1 ) ) * 2.0;
    sum += Fetch( uv, texel, float2(  1, -1 ) );
    sum += Fetch( uv, texel, float2( -1,  0 ) ) * 2.0;
    sum += Fetch( uv, texel, float2(  0,  0 ) ) * 4.0;
    sum += Fetch( uv, texel, float2(  1,  0 ) ) * 2.0;
    sum += Fetch( uv, texel, float2( -1,  1 ) );
    sum += Fetch( uv, texel, float2(  0,  1 ) ) * 2.0;
    sum += Fetch( uv, texel, float2(  1,  1 ) );
    return sum / 16.0;
}

[numthreads(8, 8, 1)]
[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
{
    uint2 dims;
    BloomOut.GetDimensions( dims.x, dims.y );
    if ( any( id.xy >= dims ) )
        return;

    float2 uv = ( id.xy + 0.5 ) / float2( dims );

    uint2 inDims;
    InputTexture.GetDimensions( inDims.x, inDims.y );
    float2 texel = 1.0 / float2( inDims );

    #if D_STAGE == 0
        float exposure = g_flToneMapScalarLinear > 0.0 ? g_flToneMapScalarLinear : 1.0;
        float3 color = Prefilter13( uv, texel, exposure );

        // Bloom-only objects are rendered in linear HDR, already meant to glow without threshold
        color += SanitizeColor( QuarterResEffectsBloomInputTexture.SampleLevel( BilinearClamp, uv, 0 ).rgb );

        BloomOut[id.xy] = float4( SanitizeColor( color ), 1 );
    #elif D_STAGE == 1
        BloomOut[id.xy] = float4( Downsample13( uv, texel ), 1 );
    #else
        float3 highMip = BloomOut[id.xy].rgb;
        float3 lowMip = UpsampleTent( uv, texel );
        BloomOut[id.xy] = float4( lerp( highMip, lowMip, Scatter ), 1 );
    #endif
}
