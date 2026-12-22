// postprocess_standard_dof_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/post/shared.slangh"

// Classify full-resolution depth, prepare half-resolution lens layers, then gather across the aperture.
DynamicCombo(D_PASS, 0..4, Sys(All));
DynamicCombo(D_MSAA, 0..1, Sys(All));

#include "sbox/post/dof.slangh"
#include "sbox/post/dof_aperture.slangh"

SamplerState BilinearClamp      < Filter(BILINEAR); AddressU(CLAMP); AddressV(CLAMP); AddressW(CLAMP); >;

#if D_MSAA
Texture2DMS<float4> Color       < Attribute("Color"); >;
#else
Texture2D Color                 < Attribute("Color"); >;
#endif

// Prepare writes coverage-premultiplied RGB, plus uncovered RGB and the radius moment.
// Downsample builds their depth-aware mips. Gather writes the premultiplied lens layer.
RWTexture2D<float4> OutSmall < Attribute("OutSmall"); >;
RWStructuredBuffer<LensHighlight> HighlightsRW < Attribute("HighlightsRW"); >;
RWStructuredBuffer<uint> HighlightArgsRW < Attribute("HighlightArgsRW"); >;
int HighlightCapacity < Attribute("HighlightCapacity"); >;
RWTexture2D<float4> OutColor0   < Attribute("OutColor0"); >;
RWTexture2D<float4> OutColor1   < Attribute("OutColor1"); >;
RWTexture2D<float2> OutTile     < Attribute("OutTile"); >;

// Per-tile max CoC (x = back, y = front)
Texture2D<float2>   TileMaxSRV      < Attribute("TileMaxSRV"); >;
Texture2D<float2>   TileDilatedSRV  < Attribute("TileDilatedSRV"); >;

struct IndirectDispatchArguments
{
    uint x;
    uint y;
    uint z;
};

RWTexture2D<uint> TileListRW < Attribute("TileListRW"); >;
Texture2D<uint> TileList < Attribute("TileList"); >;
// Entry 0 dispatches the packed rows. Entry 1 holds the exact active tile count in x.
RWStructuredBuffer<IndirectDispatchArguments> DispatchArgsRW < Attribute("DispatchArgsRW"); >;
StructuredBuffer<IndirectDispatchArguments> DispatchArgs < Attribute("DispatchArgs"); >;

Texture2D CoveredLayer          < Attribute("CoveredLayer"); >;
Texture2D UncoveredLayer        < Attribute("LayerGuide"); >;

float2 Dimensions               < Attribute("Dimensions"); >;

Texture2D<float4> FarLayer < Attribute("FarLayer"); >;
bool HasFarLayer < Attribute("HasFarLayer"); >;

bool EnableBack                 < Attribute("EnableBack"); Default(1); >;
bool EnableFront                < Attribute("EnableFront"); Default(0); >;
bool IsFront                    < Attribute("IsFront"); Default(0); >;

#define PI 3.14159265359
#define TILE_SIZE 16

// Skip tiles with less than half a pixel of blur.
float CocThreshold() { return 0.5f / max( RequestedBlurPixels(), 0.5f ); }

// Both layers share the dispatch list. Reserve the high bit of each coordinate
// so a tile enqueued for one layer can skip the other.
static const uint BackTile = 0x8000u;
static const uint FrontTile = 0x80000000u;

// Pass 0 - Circle of confusion + downsample + per-tile max

float3 GetColor( uint2 screenPos, int sampleIndex )
{
    #if D_MSAA
        float3 color = Color.Load( screenPos, sampleIndex ).rgb;
    #else
        float3 color = Color.Load( int3( screenPos, 0 ) ).rgb;
    #endif

    return SanitizeSourceColor( color );
}

// The render target rounds down on odd dimensions. Include the extra row or column
// in the last footprint so a thin silhouette at the viewport edge still contributes.
uint2 FootprintSize( uint2 pixel, uint2 size )
{
    return select( pixel + 1u == uint2( Dimensions ), clamp( size - pixel * 2u, 1u, 3u ), uint2( 2u ) );
}

// Unroll up to the largest menu setting. Larger targets take another batch
// without making the driver compile a 16-sample loop for every MSAA view.
static const uint SampleBatch = 8;

groupshared uint g_nTileMaxBack;
groupshared uint g_nTileMaxFront;

void CircleOfConfusionPass( uint2 vDispatch, uint2 vGroup, uint nGroupIndex )
{
    uint2 tileExtent;
    OutTile.GetDimensions( tileExtent.x, tileExtent.y );
    if ( any( vGroup >= tileExtent ) )
        return;

    if ( nGroupIndex == 0 )
    {
        g_nTileMaxBack = 0;
        g_nTileMaxFront = 0;
    }

    GroupMemoryBarrierWithGroupSync();

    if ( all( vDispatch < uint2( Dimensions ) ) )
    {
        uint2 size;
        uint samples = GetDepthSampleCount( size );
        uint2 footprint = FootprintSize( vDispatch, size );
        float backCoc = 0;
        float frontCoc = 0;
        for ( uint y = 0; y < footprint.y; ++y )
        for ( uint x = 0; x < footprint.x; ++x )
        for ( uint first = 0; first < samples; first += SampleBatch )
        [unroll] for ( uint j = first; j < first + SampleBatch; ++j )
        {
            if ( j >= samples )
                break;

            uint2 p = min( 2 * vDispatch + uint2( x, y ), size - 1 );
            float coc = SignedCoc( GetDepthLinear( p, j ) );
            backCoc = max( backCoc, coc );
            frontCoc = max( frontCoc, -coc );
        }

        // Positive floats compare correctly as uints
        InterlockedMax( g_nTileMaxBack, asuint( backCoc ) );
        InterlockedMax( g_nTileMaxFront, asuint( frontCoc ) );
    }

    GroupMemoryBarrierWithGroupSync();

    if ( nGroupIndex == 0 )
    {
        OutTile[vGroup] = float2( asfloat( g_nTileMaxBack ), asfloat( g_nTileMaxFront ) );
    }
}

// Pass 1 - Tile classification
// Dispatch out to twice the blur reach so every tile the blur samples contains fresh data.

void ClassifyPass( uint2 vTile )
{
    uint2 vTileGrid;
    TileMaxSRV.GetDimensions( vTileGrid.x, vTileGrid.y );

    if ( any( vTile >= vTileGrid ) )
        return;

    if ( all( vTile == 0 ) )
        DispatchArgsRW[0].x = vTileGrid.x;

    float flMaxBlur = RequestedBlurPixels() * ApertureExtent();
    int nRange = (int)ceil( ( 2.0f * flMaxBlur ) / TILE_SIZE ) + 1;

    // A saturated local disc already sets the maximum possible budget for its layer.
    float2 local = TileMaxSRV.Load( int3( vTile, 0 ) );
    if ( ( !EnableBack || local.x >= 1.0f ) && ( !EnableFront || local.y >= 1.0f ) )
        nRange = 0;

    float2 vBudget = 0;     // Maximum CoC that reaches this tile.
    float2 vPadded = 0;     // Maximum CoC within twice the blur reach.

    int2 lo = max( -nRange, -int2( vTile ) );
    int2 hi = min( nRange, int2( vTileGrid - vTile ) - 1 );
    for ( int y = lo.y; y <= hi.y; y++ )
    for ( int x = lo.x; x <= hi.x; x++ )
    {
        int2 vNeighbor = int2( vTile ) + int2( x, y );

        float2 vCoc = TileMaxSRV.Load( int3( vNeighbor, 0 ) ).rg;

        // Closest distance between the two tile rectangles, with a texel for bilinear taps.
        float flDist = length( max( abs( float2( x, y ) ) - 1.0f, 0.0f ) ) * TILE_SIZE;
        float2 vReach = vCoc * flMaxBlur + 1.0f;

        vBudget = max( vBudget, vCoc * ( step( flDist, vReach ) ) );
        vPadded = max( vPadded, vCoc * ( step( flDist, 2.0f * vReach ) ) );
    }

    OutTile[vTile] = vBudget;

    float flThreshold = CocThreshold();
    if ( ( EnableBack && vPadded.x > flThreshold ) || ( EnableFront && vPadded.y > flThreshold ) )
    {
        // The far layer only needs local sources. Near fill also reads uncovered
        // background outside the silhouette, so retain its full padded reach.
        uint nPacked = vTile.x | ( vTile.y << 16u );
        if ( local.x > 0.0f ) nPacked |= BackTile;
        if ( vPadded.y > 0.0f ) nPacked |= FrontTile;
        uint index;
        InterlockedAdd( DispatchArgsRW[1].x, 1u, index );
        uint2 slot = uint2( index % vTileGrid.x, index / vTileGrid.x );
        TileListRW[slot] = nPacked;
        if ( slot.x == 0 )
            InterlockedAdd( DispatchArgsRW[0].y, 1u );
    }
}

bool GetLayerPixel( uint2 group, uint2 thread, out uint2 pixel, out uint2 tile )
{
    uint width, height;
    TileList.GetDimensions( width, height );
    if ( group.y * width + group.x >= DispatchArgs[1].x )
    {
        pixel = tile = 0;
        return false;
    }

    uint packed = TileList.Load( int3( group, 0 ) );
    tile = uint2( packed, packed >> 16u ) & 0x7FFFu;
    pixel = tile * TILE_SIZE + thread;
    #if D_PASS == 2
        if ( ( packed & ( IsFront ? FrontTile : BackTile ) ) == 0 )
            return false;
    #endif
    return all( pixel < uint2( Dimensions ) );
}

int RingLimit()
{
    return StepScale <= 1.0f ? 7 : ( StepScale <= 2.0f ? 5 : 3 );
}

// At the transition to blur, filter each source sample with its own depth.
float4 GatherSmallDisc( uint2 pixel, uint2 size, uint samples )
{
    float4 sum = 0;
    for ( int y = -1; y <= 1; ++y )
    for ( int x = -1; x <= 1; ++x )
    {
        if ( x == 0 && y == 0 )
            continue;
        uint2 p = uint2( clamp( int2( pixel ) + int2( x, y ), int2( 0 ), int2( size ) - 1 ) );
        float distance = length( float2( x, y ) );
        for ( uint j = 0; j < samples; ++j )
        {
            float radius = SignedCoc( GetDepthLinear( p, j ) ) * RequestedBlurPixels() * 2.0f;
            radius = IsFront ? -radius : radius;
            float weight = SmallDiscWeight( radius, distance );
            sum += float4( GetColor( p, j ), 1 ) * weight;
        }
    }
    return sum / ( samples + sum.a );
}

// Compare the brightest covered sample with its surroundings. A continuous bright
// surface (including the sky) should keep its ordinary blur and brightness.
float HighlightIsolation( uint2 pixel, uint sampleIndex, uint2 size, float radius, float peak )
{
    int stride = clamp( int( round( 2.0f * radius ) ), 3, 12 );
    const int2 axes[] = { int2(-1,0), int2(1,0), int2(0,-1), int2(0,1) };
    float surround = 0;
    for ( int i = 0; i < 4; ++i )
    {
        uint2 p = uint2( clamp( int2( pixel ) + stride * axes[i], int2(0), int2(size) - 1 ) );
        float3 rgb = GetColor( p, sampleIndex );
        surround = max( surround, max( rgb.r, max( rgb.g, rgb.b ) ) );
    }
    return smoothstep( 0.25f, 0.8f, ( peak - surround ) / peak );
}

// Move isolated HDR peaks into the sprite list. Any source beyond the list
// budget keeps its energy in the gather.
void ExtractHighlight( uint2 pixel, float radius, float fraction, inout float4 covered )
{
    if ( fraction <= 0 )
        return;
    // Bound raster work as well as the number of sprites. A screen full of tiny
    // emissives with large discs otherwise costs much more than the gather.
    uint fillCost = uint( ceil( 4.0f * radius * radius * ApertureExtent() * ApertureExtent() ) );
    uint limit = uint( Dimensions.x * Dimensions.y * 2.0f );
    uint used = HighlightArgsRW[5];
    for ( ;; )
    {
        if ( used + fillCost > limit )
            return;
        uint observed;
        InterlockedCompareExchange( HighlightArgsRW[5], used, used + fillCost, observed );
        if ( observed == used )
            break;
        used = observed;
    }
    uint slot;
    InterlockedAdd( HighlightArgsRW[4], 1u, slot );
    if ( slot >= (uint)HighlightCapacity )
        return;
    LensHighlight highlight;
    highlight.positionRadius = float4( float2(pixel) + 0.5f, radius, 0 );
    highlight.energy = float4( covered.rgb * fraction, 0 );
    HighlightsRW[slot] = highlight;
    InterlockedAdd( HighlightArgsRW[1], 1u );
    covered.rgb -= highlight.energy.rgb;
}

// Reduce a footprint around its dominant covered sample. Preserve projected
// coverage when different surfaces meet so coarse levels cannot grow silhouettes.
void DownsampleLayer( uint2 pixel )
{
    uint2 size, destSize;
    CoveredLayer.GetDimensions( size.x, size.y );
    OutColor0.GetDimensions( destSize.x, destSize.y );
    if ( any( pixel >= destSize ) )
        return;
    uint2 begin = 2 * pixel;
    uint2 end = select( pixel + 1 == destSize, size, min( begin + 2, size ) );
    if ( all( end - begin == 2 ) )
    {
        float4 colors[4], guides[4];
        float reference = 0.0f, best = -1.0f;
        [unroll] for ( uint i = 0; i < 4; ++i )
        {
            int3 p = int3( begin + uint2( i & 1, i >> 1 ), 0 );
            colors[i] = CoveredLayer.Load( p );
            guides[i] = UncoveredLayer.Load( p );
            if ( colors[i].a > best )
            {
                reference = guides[i].a / max( colors[i].a, 1e-5f );
                best = colors[i].a;
            }
        }
        float4 color = 0, guide = 0;
        [unroll] for ( uint i = 0; i < 4; ++i )
        {
            float r = guides[i].a / max( colors[i].a, 1e-5f );
            float w = saturate( 1.0f - abs( r - reference ) / max( 1.0f, 0.25f * reference ) );
            color += colors[i] * w;
            guide += guides[i] * w;
        }
        OutColor0[pixel] = color * 0.25f;
        OutColor1[pixel] = guide * 0.25f;
        return;
    }
    float reference = 0, bestCoverage = -1;
    for ( uint y = begin.y; y < end.y; ++y )
    for ( uint x = begin.x; x < end.x; ++x )
    {
        int3 p = int3( x, y, 0 );
        float coverage = CoveredLayer.Load( p ).a;
        if ( coverage > bestCoverage )
        {
            reference = UncoveredLayer.Load( p ).a / max( coverage, 1e-5f );
            bestCoverage = coverage;
        }
    }
    float4 color = 0, guide = 0;
    for ( uint y = begin.y; y < end.y; ++y )
    for ( uint x = begin.x; x < end.x; ++x )
    {
        int3 p = int3( x, y, 0 );
        float4 c = CoveredLayer.Load( p );
        float4 g = UncoveredLayer.Load( p );
        float r = g.a / max( c.a, 1e-5f );
        float w = saturate( 1.0f - abs( r - reference ) / max( 1.0f, 0.25f * reference ) );
        color += c * w;
        guide += g * w;
    }
    float invCount = rcp( float( (end.x-begin.x) * (end.y-begin.y) ) );
    OutColor0[pixel] = color * invCount;
    OutColor1[pixel] = guide * invCount;
}

// Store radiance and radius premultiplied by coverage so bilinear taps at silhouettes
// interpolate actual samples of the layer. Uncovered radiance provides the near layer's background fill.
void PrepareLayer( uint2 group, uint2 thread )
{
    uint2 pixel, tile;
    if ( !GetLayerPixel( group, thread, pixel, tile ) )
        return;

    uint2 size;
    uint samples = GetDepthSampleCount( size );
    uint2 footprint = FootprintSize( pixel, size );
    float4 far = 0;
    if ( IsFront && HasFarLayer )
        far = FarLayer.Load( int3( pixel, 0 ) );
    float4 covered = 0;
    float4 other = 0;
    float peak = 0;
    uint2 peakPixel = 2 * pixel;
    uint peakSample = 0;

    for ( uint y = 0; y < footprint.y; ++y )
    for ( uint x = 0; x < footprint.x; ++x )
    {
        uint2 p = min( pixel * 2 + uint2( x, y ), size - 1 );
        bool small = false;
        for ( uint first = 0; first < samples; first += SampleBatch )
        [unroll] for ( uint j = first; j < first + SampleBatch; ++j )
        {
            if ( j >= samples )
                break;

            float coc = SignedCoc( GetDepthLinear( p, j ) );
            float3 rgb = GetColor( p, j );
            float radius = ( IsFront ? -coc : coc ) * RequestedBlurPixels();
            float coverage = LayerCoverage( radius );
            float sourcePeak = max( rgb.r, max( rgb.g, rgb.b ) );
            float coveredPeak = sourcePeak * coverage;
            if ( coveredPeak > peak )
            {
                peak = coveredPeak;
                peakPixel = p;
                peakSample = j;
            }
            covered += float4( rgb, 1.0f ) * coverage;
            if ( IsFront )
            {
                // Reconstruct visible background from each original sample's own depth.
                float farCoverage = LayerCoverage( max( -radius, 0.0f ) ) * far.a;
                other.rgb += lerp( rgb, far.rgb, farCoverage ) * ( 1.0f - coverage );
            }
            other.a += max( radius, 0.0f ) * coverage;
            small = small || ( radius > 0.5f && radius < ( IsFront ? 1.75f : 1.25f ) );
        }
        #if D_MSAA
            if ( small )
                OutSmall[p] = GatherSmallDisc( p, size, samples );
        #endif
    }
    float invCount = rcp( float( footprint.x * footprint.y * samples ) );
    covered *= invCount;
    other *= invCount;

    float radius = other.a / max( covered.a, 1e-5f );
    // Exposure selects which HDR peaks are worth scattering. Both paths use the source radiance.
    float white = g_flToneMapScalarLinear > 0.0f ? rcp( g_flToneMapScalarLinear ) : 1.0f;
    float fraction = smoothstep( white, 2.5f * white, peak ) * smoothstep( 1.25f, 3.0f, radius );
    if ( fraction > 0.0f )
        fraction *= HighlightIsolation( peakPixel, peakSample, size, radius, peak );
    ExtractHighlight( pixel, radius, fraction, covered );
    OutColor0[pixel] = covered;
    OutColor1[pixel] = other;
}

struct ApertureRing
{
    float4 radiance;     // Premultiplied RGB and projected coverage.
    float radiusMoment;  // Source radius weighted by the same coverage.
};

void AddTap( inout ApertureRing ring, float2 uv, float distance, float radius, float spacing, float areaWeight = 1.0f )
{
    float lod = clamp( log2( max( spacing, 1.0f ) ), 0.0f, 3.0f );
    float4 layer = CoveredLayer.SampleLevel( BilinearClamp, uv, lod );
    float radiusMoment = UncoveredLayer.SampleLevel( BilinearClamp, uv, lod ).a;
    float sourceRadius = radiusMoment / max( layer.a, 1e-5f );

    // Each source spreads its light over its own disc. Soften the reach test by the sampling footprint.
    float reach = saturate( ( sourceRadius - distance ) / spacing + 0.5f );
    float footprint = max( min( radius, sourceRadius ), spacing * 0.5f );
    float weight = reach / max( footprint * footprint, 0.25f );

    float4 tap = layer * ( weight * areaWeight );
    ring.radiance += tap;
    if ( !IsFront )
        ring.radiusMoment += sourceRadius * tap.a;
}

// Inner rings can contain discs from a closer background surface. Only its projected
// coverage obscures the outer rings. Equal-depth rings simply add together.
void MergeRing( inout ApertureRing outer, ApertureRing inner, float areaPerTap, float spacing )
{
    inner.radiance *= areaPerTap;
    inner.radiusMoment *= areaPerTap;
    if ( !IsFront && outer.radiance.a > 1e-6f && inner.radiance.a > 1e-6f )
    {
        float outerRadius = outer.radiusMoment / outer.radiance.a;
        float innerRadius = inner.radiusMoment / inner.radiance.a;
        float separation = smoothstep( 0.5f * spacing, 1.5f * spacing, outerRadius - innerRadius );
        float transmission = 1.0f - separation * saturate( inner.radiance.a );
        outer.radiance *= transmission;
        outer.radiusMoment *= transmission;
    }
    outer.radiance += inner.radiance;
    outer.radiusMoment += inner.radiusMoment;
}

ApertureRing SampleRing( float2 uv, int count, float distance, float radius, float spacing, float phase )
{
    float angle = 2.0f * PI / count;
    float2 turn = float2( cos( angle ), sin( angle ) );
    float2 direction = float2( cos( phase ), sin( phase ) );
    ApertureRing band = { float4( 0 ), 0.0f };

    for ( int i = 0; i < count; ++i )
    {
        float areaWeight;
        float2 offset = ApertureOffset( -direction, phase + i * angle + PI, uv, areaWeight );
        AddTap( band, uv - offset * distance * InvDimensions, distance, radius, spacing, areaWeight );
        direction = direction * turn.x + float2( -direction.y, direction.x ) * turn.y;
    }
    return band;
}

void GatherAperture( uint2 group, uint2 thread )
{
    uint2 pixel, tile;
    if ( !GetLayerPixel( group, thread, pixel, tile ) )
        return;

    // A source disc covers both sides of its silhouette. Use the same search radius on
    // both sides, and decide reach from each source tap rather than the receiving depth.
    float2 budget = TileDilatedSRV.Load( int3( tile, 0 ) );
    float radius = ( IsFront ? budget.y : budget.x ) * RequestedBlurPixels();
    if ( radius < 0.5f )
    {
        OutColor0[pixel] = 0;
        return;
    }

    // Keep the aperture orientation fixed across frames: MSAA views have no temporal reconstruction.
    int rings = clamp( (int)ceil( radius / StepScale ), 1, RingLimit() );
    float spacing = radius / ( rings + 0.5f );
    float2 uv = ( float2( pixel ) + 0.5f ) * InvDimensions;
    float areaPerTap = radius * radius / ( 1.0f + 3.0f * rings * ( rings + 1 ) );
    ApertureRing aperture = { float4( 0 ), 0.0f };
    const float goldenAngle = 2.39996323f;
    // Neighbouring half-resolution pixels take complementary halves of each outer ring.
    // The bilinear composite blends them. Each retained tap represents twice the area.
    uint parity = ( pixel.x ^ pixel.y ) & 1;
    for ( int ring = rings; ring > 1; --ring )
    {
        int count = ring * 3;
        float phase = ring * goldenAngle + parity * ( PI / count );
        ApertureRing band = SampleRing( uv, count, spacing * ring, radius, spacing, phase );
        MergeRing( aperture, band, 2.0f * areaPerTap, spacing );
    }

    // Subdivide the central disc when the ordinary rings would miss small nearby sources.
    // The centre and first six taps retain their total area as the extra ring fades in.
    float split = smoothstep( 1.5f, 3.0f, spacing );
    float innerDistance = min( 1.0f, 0.5f * spacing );
    float innerEdge = 0.5f * innerDistance / ( 1.5f * spacing );
    float outerEdge = 0.5f * ( innerDistance + spacing ) / ( 1.5f * spacing );
    float centralArea = 7.0f * areaPerTap;
    float centerArea = lerp( areaPerTap, centralArea * innerEdge * innerEdge, split );
    float extraArea = centralArea * ( outerEdge * outerEdge - innerEdge * innerEdge ) * split / 6.0f;
    float firstRingArea = ( centralArea - centerArea ) / 6.0f - extraArea;
    ApertureRing first = SampleRing( uv, 6, spacing, radius, spacing, goldenAngle );
    MergeRing( aperture, first, firstRingArea, spacing );

    float centerSpacing = lerp( spacing, innerDistance, split );
    if ( split > 0.0f )
    {
        ApertureRing inner = SampleRing( uv, 6, innerDistance, radius, innerDistance, 0.0f );
        MergeRing( aperture, inner, extraArea, innerDistance );
    }
    ApertureRing center = { float4( 0 ), 0.0f };
    AddTap( center, uv, 0.0f, radius, centerSpacing );
    MergeRing( aperture, center, centerArea, centerSpacing );
    float4 sum = aperture.radiance;
    float3 color = min( sum.rgb / max( sum.a, 1e-6f ), HalfMax );
    if ( IsFront )
    {
        float opacity = saturate( sum.a );
        OutColor0[pixel] = float4( color * opacity, opacity );
    }
    else
    {
        // Only visible defocused samples can estimate the background behind a silhouette.
        OutColor0[pixel] = sum.a > 1e-6f ? float4( color, 1.0f ) : 0;
    }
}

#if ( D_PASS == 1 )
[numthreads(8, 8, 1)]
#else
[numthreads(TILE_SIZE, TILE_SIZE, 1)]
#endif
[shader( "compute" )] void MainCs( uint3 vDispatch : SV_DispatchThreadID, uint3 vGroupThread : SV_GroupThreadID, uint3 vGroup : SV_GroupID, uint nGroupIndex : SV_GroupIndex )
{
    #if ( D_PASS == 0 )
        CircleOfConfusionPass( vDispatch.xy, vGroup.xy, nGroupIndex );
    #elif ( D_PASS == 1 )
        ClassifyPass( vDispatch.xy );
    #elif ( D_PASS == 2 )
        PrepareLayer( vGroup.xy, vGroupThread.xy );
    #elif ( D_PASS == 4 )
        DownsampleLayer( vDispatch.xy );
    #elif ( D_PASS == 3 )
        GatherAperture( vGroup.xy, vGroupThread.xy );
    #endif
}

