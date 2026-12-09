// postprocess_standard_dof: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: Description = "Depth of Field";
// HEADER: DevShader = true;

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/post/shared.slangh"

struct VertexInput
{
    float3 vPositionOs : POSITION  < Semantic( PosXyz ); >;
    float2 vTexCoord   : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PixelInput
{
    float2 vTexCoord        : TEXCOORD0;
    float4 vPositionPs      : SV_Position;
};

#include "sbox/post/dof.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
    PixelInput o;
    o.vPositionPs = float4( i.vPositionOs.xy, 0.0f, 1.0f );
    o.vTexCoord = i.vTexCoord;
    return o;
}

RenderState( DepthWriteEnable, false );
// MainPs tests the receiving sample's view-space depth. In an oblique view
// the projected focus cutoff varies across the screen.
RenderState( DepthEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, INV_SRC_ALPHA );

Texture2D<float4> Layer < Attribute("Final"); >;
// A draw that samples its own colour target receives a resolved snapshot on Borealis.
Texture2D<float4> Frame < Attribute("Color"); >;
Texture2D<float4> SmallLayer < Attribute("SmallLayer"); >;
SamplerState BilinearClamp < Filter(BILINEAR); AddressU(CLAMP); AddressV(CLAMP); >;

#if !D_MSAA
float4 SmallDisc( int2 pixel, bool back )
{
    uint2 size;
    GetDepthSampleCount( size );
    int2 last = int2( size ) - 1;
    float radiusScale = RequestedBlurPixels() * 2.0f;
    float3 color = 0;
    float total = 0;
    [loop] for ( int y = -1; y <= 1; ++y )
    [unroll] for ( int x = -1; x <= 1; ++x )
    {
        if ( x == 0 && y == 0 )
            continue;

        int2 p = clamp( pixel + int2( x, y ), int2( 0 ), last );
        float distance = length( float2( x, y ) );
        float radius = SignedCoc( GetDepthLinear( p, 0 ) ) * radiusScale;
        float weight = SmallDiscWeight( back ? radius : -radius, distance );

        float3 rgb = Frame.Load( int3( p, 0 ) ).rgb;
        color += SanitizeSourceColor( rgb ) * weight;
        total += weight;
    }
    // The blend unit supplies the original centre pixel.
    return float4( color, total ) / ( 1.0f + total );
}

#endif

Texture2D<float4> Covered < Attribute("CoveredLayer"); >;
Texture2D<float4> Uncovered < Attribute("LayerGuide"); >;

// Fill only samples that the full-resolution depth says belong to the near surface.
// Doing this at half resolution leaves the sharp MSAA silhouette underneath the blur.
float3 BackgroundFill( float2 uv, float radius, float3 fallback )
{
    uint width, height;
    Covered.GetDimensions( width, height );
    float2 offset = radius / float2( width, height );
    float4 sum = 0;
    [loop] for ( int ring = 1; ring <= 2; ++ring )
    [unroll] for ( int i = 0; i < 8; ++i )
    {
        float angle = ( i + 0.5f * ring ) * 0.78539816f;
        float2 p = uv + float2( cos( angle ), sin( angle ) ) * offset * ( 0.5f * ring );
        float visibility = 1.0f - Covered.SampleLevel( BilinearClamp, p, 0 ).a;
        float3 rgb = Uncovered.SampleLevel( BilinearClamp, p, 0 ).rgb;
        sum += float4( rgb, visibility );
    }
    return sum.a > 1e-4f ? sum.rgb / sum.a : fallback;
}

struct FragmentInput
{
    float2 vTexCoord : TEXCOORD0;
    float4 vPositionPs : SV_Position;
    #if D_MSAA
        uint sampleIndex : SV_SampleIndex;
    #endif
};

[shader( "pixel" )] float4 MainPs( FragmentInput i ) : SV_Target0
{
    DynamicCombo( D_MSAA, 0..1, Sys( All ) );
    DynamicCombo( D_DOF_TYPE, 0..1, Sys( PC ) );
    DynamicCombo( D_DEBUG_COC, 0..1, Sys( PC ) );

    #if D_DOF_TYPE == 0
        const bool back = true;
    #else
        const bool back = false;
    #endif

    uint sampleIndex = 0;
    #if D_MSAA
        sampleIndex = i.sampleIndex;
    #endif
    int2 pixel = int2( i.vPositionPs.xy );
    float coc = SignedCoc( GetDepthLinear( pixel, sampleIndex ) );
    float localCoc = back ? saturate( coc ) : saturate( -coc );
    #if D_DEBUG_COC
        return float4( localCoc.xxx, back || localCoc > 0.0f ? 1.0f : 0.0f );
    #endif

    float radius = localCoc * RequestedBlurPixels() * 2.0f;
    #if D_DOF_TYPE == 0
        if ( radius <= 1.0f )
            discard;
    #endif

    float4 layer = Layer.Sample( BilinearClamp, i.vTexCoord );
    float smallOpacity = smoothstep( 1.0f, 2.0f, radius );
    float large = back ? LayerCoverage( radius * 0.5f ) : smoothstep( 1.5f, 3.5f, radius );

    #if D_DOF_TYPE == 0
        // Half-resolution validity normalizes the colour. Full-resolution depth determines opacity.
        layer = layer.a > 1e-6f ? float4( layer.rgb / layer.a, 1.0f ) * large : 0;
    #else
        float fill = large * ( 1.0f - layer.a );
        if ( fill > 0.001f )
        {
            float3 fallback = layer.a > 1e-5f ? layer.rgb / layer.a : Frame.Load( int3( pixel, 0 ) ).rgb;
            layer.rgb += BackgroundFill( i.vTexCoord, radius * 0.5f, fallback ) * fill;
            layer.a += fill;
        }
    #endif

    // Blend the full-resolution small disc underneath the half-resolution layer. Fixed-function blending
    // keeps the original MSAA sample wherever neither blur contributes.
    float small = smallOpacity * ( 1.0f - large ) * ( 1.0f - layer.a );
    if ( small > 0.0f )
    {
        #if D_MSAA
            layer += SmallLayer.Load( int3( pixel, 0 ) ) * small;
        #else
            layer += SmallDisc( pixel, back ) * small;
        #endif
    }

    return float4( layer.rgb / max( layer.a, 1e-6f ), saturate( layer.a ) );
}
