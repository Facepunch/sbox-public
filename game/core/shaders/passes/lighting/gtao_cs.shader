// gtao_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/view.slangh"
#include "sbox/post/shared.slangh"

#include "sbox/classes/depth.slangh"

#include "passes/lighting/XeGTAO.h"
#include "sbox/thirdparty/xe_gtao.slangh"

    // AoToFullRes selects the source pixels for the normal cache and mip-zero depth.
    // DenoiseSpatial reads both at AO coordinates.

    // With normals from the visibility ids (Borealis.Vulkan, -ids-normals): the normal of each pixel's triangle, found from the
    // prepass's ids, with w 1 where the pixel has one (docs/reference/borealis-gpu-driven.md, "Normals from the ids")
    Texture2D<float4>   g_tIdsNormals   < Attribute("BorealisIdsNormals"); SrgbRead( false ); >;
    int                 g_nIdsNormals   < Attribute("BorealisIdsNormalsOn"); Default(0); >;

    // Choose the nearer neighbour on each axis when reconstructing a geometric normal from depth to avoid crossing
    // silhouettes.
    float3 NormalFromNeighbours( int2 screenPos, int2 limit, float3 c, float3 l, float3 r, float3 u, float3 d )
    {
        const bool left = screenPos.x == limit.x || ( screenPos.x > 0 && dot( c - l, c - l ) < dot( r - c, r - c ) );
        const bool up = screenPos.y == limit.y || ( screenPos.y > 0 && dot( c - u, c - u ) < dot( d - c, d - c ) );
        const float3 n = cross( left ? c - l : r - c, up ? c - u : d - c );
        return -n * rsqrt( max( dot( n, n ), 1e-20 ) );
    }

    float3 ReconstructNormal( int2 screenPos )
    {
        const int2 limit = int2( g_vViewportSize.xy ) - 1;
        screenPos = clamp( screenPos, int2( 0, 0 ), limit );

        if ( g_nIdsNormals != 0 )
        {
            const float4 fromIds = g_tIdsNormals.Load( int3( screenPos, 0 ) );
            if ( fromIds.w > 0 )
                return fromIds.xyz;
        }

        const float3 c = Depth::GetWorldPosition( screenPos );
        const float3 l = Depth::GetWorldPosition( max( screenPos - int2( 1, 0 ), 0 ) );
        const float3 r = Depth::GetWorldPosition( min( screenPos + int2( 1, 0 ), limit ) );
        const float3 u = Depth::GetWorldPosition( max( screenPos - int2( 0, 1 ), 0 ) );
        const float3 d = Depth::GetWorldPosition( min( screenPos + int2( 0, 1 ), limit ) );
        return NormalFromNeighbours( screenPos, limit, c, l, r, u, d );
    }

    // Four adjacent normals share their neighbours' depths. Outputs run left to right, then top to bottom from the even
    // pixel p0.
    void ReconstructNormalsQuad( int2 p0, out float3 n0, out float3 n1, out float3 n2, out float3 n3 )
    {
        const int2 limit = int2( g_vViewportSize.xy ) - 1;
        const int x0 = max( p0.x - 1, 0 ), x1 = min( p0.x, limit.x ), x2 = min( p0.x + 1, limit.x ), x3 = min( p0.x + 2, limit.x );
        const int y0 = max( p0.y - 1, 0 ), y1 = min( p0.y, limit.y ), y2 = min( p0.y + 1, limit.y ), y3 = min( p0.y + 2, limit.y );

        const float3 p10 = Depth::GetWorldPosition( int2( x1, y0 ) );
        const float3 p20 = Depth::GetWorldPosition( int2( x2, y0 ) );
        const float3 p01 = Depth::GetWorldPosition( int2( x0, y1 ) );
        const float3 p11 = Depth::GetWorldPosition( int2( x1, y1 ) );
        const float3 p21 = Depth::GetWorldPosition( int2( x2, y1 ) );
        const float3 p31 = Depth::GetWorldPosition( int2( x3, y1 ) );
        const float3 p02 = Depth::GetWorldPosition( int2( x0, y2 ) );
        const float3 p12 = Depth::GetWorldPosition( int2( x1, y2 ) );
        const float3 p22 = Depth::GetWorldPosition( int2( x2, y2 ) );
        const float3 p32 = Depth::GetWorldPosition( int2( x3, y2 ) );
        const float3 p13 = Depth::GetWorldPosition( int2( x1, y3 ) );
        const float3 p23 = Depth::GetWorldPosition( int2( x2, y3 ) );

        n0 = NormalFromNeighbours( int2( x1, y1 ), limit, p11, p01, p21, p10, p12 );
        n1 = NormalFromNeighbours( int2( x2, y1 ), limit, p21, p11, p31, p20, p22 );
        n2 = NormalFromNeighbours( int2( x1, y2 ), limit, p12, p02, p22, p11, p13 );
        n3 = NormalFromNeighbours( int2( x2, y2 ), limit, p22, p12, p32, p21, p23 );
    }

    // Cache each AO texel's geometric normal for the main pass, denoiser and upsampler.
    Texture2D<float4>   g_tAONormals    < Attribute("AONormals"); SrgbRead( false ); >;
    RWTexture2D<float4> g_outAONormals  < Attribute("OutAONormals"); >;

    cbuffer GTAOConstants
    {
        GTAOConstants g_GTAOConsts;
    };

    // Divisor of the full viewport dimensions used to allocate the AO targets.
    int g_nResolutionScale < Attribute("ResolutionScale"); Default(1); >;

    Texture2D g_tBlueNoise < Attribute("BlueNoise"); >;

    // r_ao_reference: slice count for a full-resolution ground truth, 0 for the real thing
    int g_nReferenceSlices < Attribute("ReferenceSlices"); Default(0); >;

    // The five outputs are storage views of g_srcWorkingDepth's view-space depth mips.
#if ( D_PASS == 0)
    RWTexture2D<float>           g_outWorkingDepthMIP0   < Attribute("WorkingDepthMIP0"); > ;
    RWTexture2D<float>           g_outWorkingDepthMIP1   < Attribute("WorkingDepthMIP1"); > ;
    RWTexture2D<float>           g_outWorkingDepthMIP2   < Attribute("WorkingDepthMIP2"); > ;
    RWTexture2D<float>           g_outWorkingDepthMIP3   < Attribute("WorkingDepthMIP3"); > ;
    RWTexture2D<float>           g_outWorkingDepthMIP4   < Attribute("WorkingDepthMIP4"); > ;
#endif

    // Viewspace depth with MIPs at AO resolution, from the first pass
    Texture2D<float>             g_srcWorkingDepth       < Attribute("WorkingDepth"); > ;

    // Main pass outputs, at AO resolution
    RWTexture2D<float>           g_outAOZ                < Attribute("OutAOZ"); >;              // visibility

    // Denoise and upsample inputs, at AO resolution
    Texture2D<float>             g_tAOZ                  < Attribute("AOZ"); >;

    // Denoise output, visibility
    RWTexture2D<float>           g_outDenoised           < Attribute("OutDenoised"); >;
    int                          g_nSpatialStep          < Attribute("SpatialStep"); Default(1); >;
    int                          g_nSpatialSteps         < Attribute("SpatialSteps"); Default(1); >;     // 2: steps s and 2s in one dispatch

    // Upsample output, full resolution
    RWTexture2D<float>           g_outFullResAO          < Attribute("FullResAO"); > ;

    SamplerState                PointClamp               < Filter( POINT ); AddressU( CLAMP ); AddressV( CLAMP ); AddressW( CLAMP ); >;

    enum GTAOPasses
    {
        ViewDepthChain,
        MainPass,
        DenoiseSpatial,
        BilateralUpsample,
        ReconstructNormals
    };

    DynamicCombo( D_PASS, 0..4, Sys( All ) );
    DynamicCombo( D_QUALITY, 0..3, Sys( All ) );  // 3 is r_ao_reference

    // Match RenderTarget.ScaleDownSize with integer division. Approximate float reciprocals can round an exact quotient
    // down by one texel.
    float2 AoViewportSize()
    {
        return (float2)max( uint2( 1, 1 ), uint2( g_vViewportSize.xy ) / (uint)max( g_nResolutionScale, 1 ) );
    }

    // Compute per-viewport GTAO constants from the cbuffer base + engine globals.
    // CommandList API doesn't expose per-viewport parameter changes so we derive them here.
    GTAOConstants GetConstants()
    {
        GTAOConstants consts = g_GTAOConsts;

        float2 aoViewport = AoViewportSize();
        consts.ViewportSize = aoViewport;
        consts.ViewportPixelSize = 1.0f / aoViewport;

        float depthLinearizeMul = ( g_flFarPlane * g_flNearPlane ) / ( g_flFarPlane - g_flNearPlane );
        float depthLinearizeAdd = g_flFarPlane / ( g_flFarPlane - g_flNearPlane );
        consts.DepthUnpackConsts = float2( depthLinearizeMul, depthLinearizeAdd );

        consts.CameraTanHalfFOV = float2( 1.0f / g_matViewToProjection[0][0], 1.0f / g_matViewToProjection[1][1] );

        consts.NDCToViewMul = float2( consts.CameraTanHalfFOV.x * 2.0f, consts.CameraTanHalfFOV.y * -2.0f );
        consts.NDCToViewAdd = float2( consts.CameraTanHalfFOV.x * -1.0f, consts.CameraTanHalfFOV.y * 1.0f );
        consts.NDCToViewMul_x_PixelSize = float2( consts.NDCToViewMul.x * consts.ViewportPixelSize.x, consts.NDCToViewMul.y * consts.ViewportPixelSize.y );

        return consts;
    }

    // Integer arithmetic maps each AO texel centre to its representative full-resolution texel without rounding into a
    // neighbour.
    int2 AoToFullRes( int2 aoPos )
    {
        const int2 viewport = int2( g_vViewportSize.xy );
        const int2 ao = int2( AoViewportSize() );
        const int2 fullResPos = ( ( 2 * max( aoPos, int2( 0, 0 ) ) + 1 ) * viewport - ao ) / ( 2 * ao );
        return clamp( fullResPos, int2( 0, 0 ), viewport - 1 );
    }

    // Where AO texel p sits in full resolution pixels: the center of the texel AoToFullRes picks
    float2 AoToFullResCenter( int2 aoPos )
    {
        return (float2)AoToFullRes( aoPos ) + 0.5;
    }

    // Bit trick log2: piecewise linear between powers of two, under 0.09 off. Plenty to pick a depth MIP with.
    float FastLog2( float x )
    {
        return (float)asint( x ) * ( 1.0 / 8388608.0 ) - 127.0;
    }

    // A world-space normal in GTAO's view space
    lpfloat3 ToViewNormal( float3 normal )
    {
        lpfloat3 viewnormal = (lpfloat3)Vector3WsToVs( normal );
        viewnormal.z = -viewnormal.z;
        return viewnormal;
    }

    // The world-space normal of AO texel p's full resolution pixel
    float3 LoadCoarseNormal( int2 aoPos )
    {
        return normalize( 2.0f * g_tAONormals.Load( int3( aoPos, 0 ) ).xyz - 1.0f );
    }

    // Mip 0 stores the linearised depth of each AoToFullRes texel. Higher mips follow XeGTAO_PrefilterDepths16x16.

    float LoadViewDepth( int2 fullResPos, GTAOConstants consts )
    {
        bool oblique = any( g_matProjectionToView[2].xy != 0.0f ) || any( g_matProjectionToView[3].xy != 0.0f );
        if ( !oblique )
            return XeGTAO_ClampDepth( XeGTAO_ScreenSpaceToViewSpaceDepth( Depth::Get( fullResPos ), consts ) );

        // Oblique world geometry can reach the depth range normally reserved for viewmodels.
        float depth = g_tDepthChain.Load( int3( fullResPos, 0 ) ).r;
        float z = Depth::Linearize( Depth::Normalize( depth ), fullResPos + g_flPixelCenter );
        return XeGTAO_ClampDepth( depth > g_flViewportMinZ && z > 0 ? z : g_flFarPlane );
    }

    // The prefilter's groups run past the edges of its MIPs; a write past the end of a storage image isn't safe everywhere
    void StoreDepth( RWTexture2D<float> target, uint2 pos, float depth )
    {
        uint2 size;
        target.GetDimensions( size.x, size.y );
        if ( all( pos < size ) )
            target[pos] = depth;
    }

    void PrefilterDepths( uint2 dispatchThreadID, uint2 groupThreadID, GTAOConstants consts,
                          RWTexture2D<float> outDepth0, RWTexture2D<float> outDepth1, RWTexture2D<float> outDepth2, RWTexture2D<float> outDepth3, RWTexture2D<float> outDepth4 )
    {
        // MIP 0: this thread's 2x2 AO texels
        const uint2 baseCoord = dispatchThreadID;
        const int2 pixCoord = int2( baseCoord * 2 );
        const float depth0 = LoadViewDepth( AoToFullRes( pixCoord + int2( 0, 0 ) ), consts );
        const float depth1 = LoadViewDepth( AoToFullRes( pixCoord + int2( 1, 0 ) ), consts );
        const float depth2 = LoadViewDepth( AoToFullRes( pixCoord + int2( 0, 1 ) ), consts );
        const float depth3 = LoadViewDepth( AoToFullRes( pixCoord + int2( 1, 1 ) ), consts );
        StoreDepth( outDepth0, pixCoord + uint2( 0, 0 ), depth0 );
        StoreDepth( outDepth0, pixCoord + uint2( 1, 0 ), depth1 );
        StoreDepth( outDepth0, pixCoord + uint2( 0, 1 ), depth2 );
        StoreDepth( outDepth0, pixCoord + uint2( 1, 1 ), depth3 );

        lpfloat dm1 = XeGTAO_DepthMIPFilter( depth0, depth1, depth2, depth3, consts );
        StoreDepth( outDepth1, baseCoord, dm1 );
        g_scratchDepths[ groupThreadID.x ][ groupThreadID.y ] = dm1;

        GroupMemoryBarrierWithGroupSync();

        [branch]
        if ( all( ( groupThreadID.xy % 2.xx ) == 0 ) )
        {
            lpfloat inTL = g_scratchDepths[groupThreadID.x+0][groupThreadID.y+0];
            lpfloat inTR = g_scratchDepths[groupThreadID.x+1][groupThreadID.y+0];
            lpfloat inBL = g_scratchDepths[groupThreadID.x+0][groupThreadID.y+1];
            lpfloat inBR = g_scratchDepths[groupThreadID.x+1][groupThreadID.y+1];

            lpfloat dm2 = XeGTAO_DepthMIPFilter( inTL, inTR, inBL, inBR, consts );
            StoreDepth( outDepth2, baseCoord / 2, dm2 );
            g_scratchDepths[ groupThreadID.x ][ groupThreadID.y ] = dm2;
        }

        GroupMemoryBarrierWithGroupSync();

        [branch]
        if ( all( ( groupThreadID.xy % 4.xx ) == 0 ) )
        {
            lpfloat inTL = g_scratchDepths[groupThreadID.x+0][groupThreadID.y+0];
            lpfloat inTR = g_scratchDepths[groupThreadID.x+2][groupThreadID.y+0];
            lpfloat inBL = g_scratchDepths[groupThreadID.x+0][groupThreadID.y+2];
            lpfloat inBR = g_scratchDepths[groupThreadID.x+2][groupThreadID.y+2];

            lpfloat dm3 = XeGTAO_DepthMIPFilter( inTL, inTR, inBL, inBR, consts );
            StoreDepth( outDepth3, baseCoord / 4, dm3 );
            g_scratchDepths[ groupThreadID.x ][ groupThreadID.y ] = dm3;
        }

        GroupMemoryBarrierWithGroupSync();

        [branch]
        if ( all( ( groupThreadID.xy % 8.xx ) == 0 ) )
        {
            lpfloat inTL = g_scratchDepths[groupThreadID.x+0][groupThreadID.y+0];
            lpfloat inTR = g_scratchDepths[groupThreadID.x+4][groupThreadID.y+0];
            lpfloat inBL = g_scratchDepths[groupThreadID.x+0][groupThreadID.y+4];
            lpfloat inBR = g_scratchDepths[groupThreadID.x+4][groupThreadID.y+4];

            StoreDepth( outDepth4, baseCoord / 8, XeGTAO_DepthMIPFilter( inTL, inTR, inBL, inBR, consts ) );
        }
    }

    // GTAO main pass ("Practical Real-Time Strategies for Accurate Indirect Occlusion", Jimenez et al. 2016, Algorithm 1),
    // after XeGTAO_MainPass. Issue each slice's depth fetches together and rotate its direction between slices.

#define GTAO_MAX_STEPS 8

    // A depth sample's horizon cosine, faded to the low horizon with distance; XeGTAO's thickness heuristic stretches z
    // before the falloff, so samples behind the center fall off sooner
    float SampleHorizonCos( float2 uv, float sampleZ, float3 pixCenterPos, float3 viewVec, float lowHorizonCos, float thinK, float falloffMul, float falloffAdd, GTAOConstants consts )
    {
        const float3 sampleDelta = float3( ( consts.NDCToViewMul * uv + consts.NDCToViewAdd ) * sampleZ, sampleZ ) - pixCenterPos;
        const float sampleDistSq = dot( sampleDelta, sampleDelta );
        const float shc = dot( sampleDelta, viewVec ) * rsqrt( sampleDistSq );
        const float weight = saturate( XeGTAO_FastSqrt( sampleDistSq + thinK * sampleDelta.z * sampleDelta.z ) * falloffMul + falloffAdd );
        return lerp( lowHorizonCos, shc, weight );
    }

    float GTAO_Visibility( int2 aoPos, int2 fullResPos, float viewspaceZ, float3 viewspaceNormal, float2 localNoise,
                           int sliceCount, const int stepsPerSlice, GTAOConstants consts )
    {
        float2 fullResPixelSize = 1.0 / g_vViewportSize.xy;
        float2 centerUV = ( (float2)fullResPos + 0.5 ) * fullResPixelSize;

        // Bias the centre towards the camera to allow for depth-buffer precision.
        viewspaceZ *= 0.99920;

        const float3 pixCenterPos = float3( ( consts.NDCToViewMul * centerUV + consts.NDCToViewAdd ) * viewspaceZ, viewspaceZ );
        const float3 viewVec = normalize( -pixCenterPos );

        const float effectRadius = consts.EffectRadius * consts.RadiusMultiplier;
        const float falloffRange = consts.EffectFalloffRange * effectRadius;
        const float falloffFrom = effectRadius * ( 1 - consts.EffectFalloffRange );
        const float falloffMul = -1.0 / falloffRange;
        const float falloffAdd = falloffFrom / falloffRange + 1.0;

        // XeGTAO's thickness heuristic stretches z before the falloff: |(x, y, z * (1 + t))|
        const float thinK = ( 1 + consts.ThinOccluderCompensation ) * ( 1 + consts.ThinOccluderCompensation ) - 1;

        // Screen space radius in AO pixels
        const float pixelViewspaceSize = viewspaceZ * consts.NDCToViewMul_x_PixelSize.x;
        const float screenspaceRadius = effectRadius / pixelViewspaceSize;

        float visibility = saturate( ( 10 - screenspaceRadius ) / 100 ) * 0.5;

        const float pixelTooCloseThreshold = 1.0;
        [branch]
        if ( screenspaceRadius < pixelTooCloseThreshold )
            return 1;

        // the min distance to start sampling from to avoid sampling from the center pixel
        const float minS = pixelTooCloseThreshold / screenspaceRadius;

        // log2 of a sample's pixel distance is log2( s ) + log2( radius ); the MIP offset folds in here once
        const float mipBias = FastLog2( screenspaceRadius ) - consts.DepthMIPSamplingOffset;

        // An AO pixel, in UV. Offsets are snapped to whole AO pixels as XeGTAO snaps them.
        const float2 aoPixelSize = consts.ViewportPixelSize;

        // Depth is fetched from the middle of this AO texel. centerUV is the full resolution texel's, which at an odd
        // viewport size drifts onto the edge between two AO texels, and there a point sample picks either
        const float2 fetchUV = ( (float2)aoPos + 0.5 ) * aoPixelSize;

        // Slice directions: phi_k = ( k + noise ) * PI / sliceCount, rotated from one to the next
        float stepAngle = XE_GTAO_PI / sliceCount;
        float2 stepRotation = float2( cos( stepAngle ), sin( stepAngle ) );
        float2 direction;
        sincos( localNoise.x * stepAngle, direction.y, direction.x );

        const float NdotV = dot( viewspaceNormal, viewVec );

        [loop]
        for ( int slice = 0; slice < sliceCount; slice++ )
        {
            // lines 5-8 from the paper
            const float3 directionVec = float3( direction, 0 );
            const float2 omega = float2( direction.x, -direction.y ) * screenspaceRadius;

            // line 9: the slice direction projected into the plane facing the view
            const float3 orthoDirectionVec = directionVec - dot( directionVec, viewVec ) * viewVec;

            // line 10: orthogonal to the slice; cross( orthoDirectionVec, viewVec ) is the same as with directionVec
            const float3 axisVec = normalize( cross( directionVec, viewVec ) );

            // line 11-14: the normal projected into the slice, its length and the cosine of its angle n to the view
            const float3 projectedNormalVec = viewspaceNormal - axisVec * dot( viewspaceNormal, axisVec );
            const float projectedNormalVecLengthSq = dot( projectedNormalVec, projectedNormalVec );
            const float projectedNormalVecRcpLength = rsqrt( projectedNormalVecLengthSq );
            float projectedNormalVecLength = projectedNormalVecLengthSq * projectedNormalVecRcpLength;

            // dot( projectedNormalVec, viewVec ) is dot( viewspaceNormal, viewVec ): viewVec is in the slice plane
            const float cosN = saturate( NdotV * projectedNormalVecRcpLength );
            const float signN = dot( orthoDirectionVec, projectedNormalVec ) < 0 ? -1.0 : 1.0;
            const float sinN = signN * sqrt( saturate( 1 - cosN * cosN ) );

            // the lower weight targets cos( n + PI/2 ) and cos( n - PI/2 )
            const float lowHorizonCos0 = -sinN;
            const float lowHorizonCos1 = sinN;

            float horizonCos0 = lowHorizonCos0;
            float horizonCos1 = lowHorizonCos1;

            if ( D_QUALITY == 3 )
            {
                // Reference: every pixel along the slice out to the radius (at most 256), from MIP 0
                const float2 pixelDirection = float2( direction.x, -direction.y );
                const float pixelStep = max( 1.0, screenspaceRadius / 256 );

                [loop]
                for ( float d = pixelStep; d <= screenspaceRadius; d += pixelStep )
                {
                    const float2 uvOffset = round( d * pixelDirection ) * aoPixelSize;
                    const float z0 = g_srcWorkingDepth.SampleLevel( PointClamp, fetchUV + uvOffset, 0 ).x;
                    const float z1 = g_srcWorkingDepth.SampleLevel( PointClamp, fetchUV - uvOffset, 0 ).x;
                    horizonCos0 = max( horizonCos0, SampleHorizonCos( centerUV + uvOffset, z0, pixCenterPos, viewVec, lowHorizonCos0, thinK, falloffMul, falloffAdd, consts ) );
                    horizonCos1 = max( horizonCos1, SampleHorizonCos( centerUV - uvOffset, z1, pixCenterPos, viewVec, lowHorizonCos1, thinK, falloffMul, falloffAdd, consts ) );
                }
            }
            else
            {
                // Issue the slice's independent depth fetches together.
                float2 sampleUV[GTAO_MAX_STEPS];
                float sampleZ0[GTAO_MAX_STEPS];
                float sampleZ1[GTAO_MAX_STEPS];

                [unroll]
                for ( int step = 0; step < stepsPerSlice; step++ )
                {
                    // R1 sequence (http://extremelearning.com.au/unreasonable-effectiveness-of-quasirandom-sequences/)
                    const float stepBaseNoise = float( slice + step * stepsPerSlice ) * 0.6180339887498948482;
                    const float stepNoise = frac( localNoise.y + stepBaseNoise );

                    // approx line 20 from the paper, with added noise, squared for more samples close in
                    float s = ( step + stepNoise ) / stepsPerSlice;
                    s = s * s;

                    s += minS;

                    // point sampling with the MIP picked by distance: linear filtering would blend depths across edges. From the
                    // step's middle, a constant once unrolled, rather than the jittered distance
                    const float stepMiddle = ( step + 0.5 ) / stepsPerSlice;
                    const float mipLevel = clamp( 2 * log2( stepMiddle ) + mipBias, 0, XE_GTAO_DEPTH_MIP_LEVELS );

                    sampleUV[step] = round( s * omega ) * aoPixelSize;
                    sampleZ0[step] = g_srcWorkingDepth.SampleLevel( PointClamp, fetchUV + sampleUV[step], mipLevel ).x;
                    sampleZ1[step] = g_srcWorkingDepth.SampleLevel( PointClamp, fetchUV - sampleUV[step], mipLevel ).x;
                }

                // Horizon update (approximately lines 23 and 24 of the paper).
                [unroll]
                for ( int step = 0; step < stepsPerSlice; step++ )
                {
                    horizonCos0 = max( horizonCos0, SampleHorizonCos( centerUV + sampleUV[step], sampleZ0[step], pixCenterPos, viewVec, lowHorizonCos0, thinK, falloffMul, falloffAdd, consts ) );
                    horizonCos1 = max( horizonCos1, SampleHorizonCos( centerUV - sampleUV[step], sampleZ1[step], pixCenterPos, viewVec, lowHorizonCos1, thinK, falloffMul, falloffAdd, consts ) );
                }
            }

            // XeGTAO's fudge against slight overdarkening on high slopes
            projectedNormalVecLength = lerp( projectedNormalVecLength, 1, 0.05 );

            // line ~27: h0 = -acos( horizonCos1 ), h1 = acos( horizonCos0 ), and the arc integrals
            //   iarc( h ) = ( cos( n ) + 2 h sin( n ) - cos( 2h - n ) ) / 4
            // with cos( 2h - n ) = cos( 2h ) cos( n ) + sin( 2h ) sin( n ), cos( 2h ) = 2 cos²h - 1 and sin( 2h ) = 2 sin h cos h
            const float h0 = -XeGTAO_FastACos( horizonCos1 );
            const float h1 = XeGTAO_FastACos( horizonCos0 );
            const float sinH0 = -sqrt( saturate( 1 - horizonCos1 * horizonCos1 ) );
            const float sinH1 = sqrt( saturate( 1 - horizonCos0 * horizonCos0 ) );
            const float cos2H0MinusN = ( 2 * horizonCos1 * horizonCos1 - 1 ) * cosN + 2 * sinH0 * horizonCos1 * sinN;
            const float cos2H1MinusN = ( 2 * horizonCos0 * horizonCos0 - 1 ) * cosN + 2 * sinH1 * horizonCos0 * sinN;
            const float iarc0 = ( cosN + 2 * h0 * sinN - cos2H0MinusN ) * 0.25;
            const float iarc1 = ( cosN + 2 * h1 * sinN - cos2H1MinusN ) * 0.25;
            visibility += projectedNormalVecLength * ( iarc0 + iarc1 );

            direction = float2( direction.x * stepRotation.x - direction.y * stepRotation.y, direction.x * stepRotation.y + direction.y * stepRotation.x );
        }

        visibility /= sliceCount;
        visibility = pow( visibility, consts.FinalValuePower );

        // Keep a visible pixel's AO above zero and clamp the small-radius fade to one.
        return clamp( visibility, 0.03, 1.0 );
    }

    // Inside both the viewport and the target written: a write past the end of a storage image isn't safe everywhere
    bool InBounds( uint2 pos, float2 viewport, uint2 target )
    {
        return all( pos < (uint2)viewport ) && all( pos < target );
    }

    // The dilated 3x3 filter rejects neighbours across depth and normal discontinuities. A two-step dispatch stages
    // enough border for both dilations.

#define DENOISE_GROUP 16
#define DENOISE_TILE ( DENOISE_GROUP + 2 * 4 )

    groupshared float  g_denoiseAO[2][DENOISE_TILE * DENOISE_TILE];
    groupshared float4 g_denoiseNormalZ[DENOISE_TILE * DENOISE_TILE];       // normal, view depth

    float DenoiseTap( int centerIndex, int stepWidth, int source )
    {
        const float4 center = g_denoiseNormalZ[centerIndex];
        const float depthScale = 1.0 / max( abs( center.w ) * ( 0.01 * stepWidth ), 0.01 );

        float sum = g_denoiseAO[source][centerIndex] * 4.0;
        float sumW = 4.0;

        [unroll]
        for ( int y = -1; y <= 1; y++ )
        {
            [unroll]
            for ( int x = -1; x <= 1; x++ )
            {
                if ( x == 0 && y == 0 )
                    continue;

                const int index = centerIndex + ( y * DENOISE_TILE + x ) * stepWidth;
                const float4 tap = g_denoiseNormalZ[index];

                const float depthW = exp2( -abs( tap.w - center.w ) * depthScale );

                // dot^24 by squaring
                const float nDot = saturate( dot( tap.xyz, center.xyz ) );
                const float n2 = nDot * nDot;
                const float n4 = n2 * n2;
                const float n8 = n4 * n4;

                const float w = ( x == 0 ? 2.0 : 1.0 ) * ( y == 0 ? 2.0 : 1.0 ) * depthW * n8 * n8 * n8;
                sum += g_denoiseAO[source][index] * w;
                sumW += w;
            }
        }

        return sum / sumW;
    }

    float SpatialDenoise( int2 aoPos, uint2 groupThreadId, GTAOConstants consts )
    {
        const int2 aoMax = int2( consts.ViewportSize ) - 1;
        const int stepWidth = clamp( g_nSpatialStep, 1, 4 );
        const bool twoSteps = g_nSpatialSteps > 1 && stepWidth <= 1;
        const int reach = twoSteps ? 3 * stepWidth : stepWidth;
        const int tileSize = DENOISE_GROUP + 2 * reach;
        const int2 tileOrigin = aoPos - int2( groupThreadId ) - reach;
        const uint thread = groupThreadId.y * DENOISE_GROUP + groupThreadId.x;

        for ( uint i = thread; i < (uint)( tileSize * tileSize ); i += DENOISE_GROUP * DENOISE_GROUP )
        {
            const int2 tilePos = int2( i % tileSize, i / tileSize );
            const int2 p = clamp( tileOrigin + tilePos, int2( 0, 0 ), aoMax );
            const int index = tilePos.y * DENOISE_TILE + tilePos.x;
            g_denoiseAO[0][index] = g_tAOZ.Load( int3( p, 0 ) );
            g_denoiseNormalZ[index] = float4( LoadCoarseNormal( p ), g_srcWorkingDepth.Load( int3( p, 0 ) ) );
        }

        GroupMemoryBarrierWithGroupSync();

        int source = 0;
        int step = stepWidth;

        if ( twoSteps )
        {
            // The first step over the group's texels and what the second step reaches around them
            const int from = reach - 2 * stepWidth;
            const int size = DENOISE_GROUP + 4 * stepWidth;
            for ( uint j = thread; j < (uint)( size * size ); j += DENOISE_GROUP * DENOISE_GROUP )
            {
                const int index = ( from + (int)( j / size ) ) * DENOISE_TILE + from + (int)( j % size );
                g_denoiseAO[1][index] = DenoiseTap( index, stepWidth, 0 );
            }

            GroupMemoryBarrierWithGroupSync();
            source = 1;
            step = 2 * stepWidth;
        }

        const int centerIndex = ( (int)groupThreadId.y + reach ) * DENOISE_TILE + (int)groupThreadId.x + reach;
        return DenoiseTap( centerIndex, step, source );
    }

    // The 2x2 coarse texels around a full resolution pixel: where they sit, their visibility, view depth and normals
    struct CoarseTaps
    {
        float2 Center0;
        float2 Center1;
        float4 AO;
        float4 Z;
        float3 N0, N1, N2, N3;
    };

    CoarseTaps LoadCoarseTaps( int2 fullResPixel, GTAOConstants consts )
    {
        const int2 aoMax = int2( consts.ViewportSize ) - 1;

        // Use integer coordinates for the gather footprint at exact pixel boundaries. Compute bilinear weights from the
        // actual tap centres, which depend on the resolution scale.
        const int2 viewport = int2( g_vViewportSize.xy );
        const int2 aoBase = clamp( ( 2 * ( fullResPixel + 1 ) * ( aoMax + 1 ) - viewport ) / ( 2 * viewport ), int2( 0, 0 ), max( aoMax - 1, int2( 0, 0 ) ) );

        CoarseTaps taps;
        taps.Center0 = AoToFullResCenter( aoBase );
        taps.Center1 = AoToFullResCenter( aoBase + 1 );

        float2 textureSize;
        g_tAOZ.GetDimensions( textureSize.x, textureSize.y );
        const float2 gatherUV = ( (float2)aoBase + 1.0 ) / textureSize;

        // Gathers return ( 0, 1 ), ( 1, 1 ), ( 1, 0 ), ( 0, 0 ); swizzled to ( 0, 0 ), ( 1, 0 ), ( 0, 1 ), ( 1, 1 )
        taps.AO = g_tAOZ.GatherRed( PointClamp, gatherUV ).wzxy;
        taps.Z = g_srcWorkingDepth.GatherRed( PointClamp, gatherUV ).wzxy;

        taps.N0 = LoadCoarseNormal( aoBase );
        taps.N1 = LoadCoarseNormal( min( aoBase + int2( 1, 0 ), aoMax ) );
        taps.N2 = LoadCoarseNormal( min( aoBase + int2( 0, 1 ), aoMax ) );
        taps.N3 = LoadCoarseNormal( min( aoBase + int2( 1, 1 ), aoMax ) );
        return taps;
    }

    float BilateralUpsampleAO( int2 fullResPixel, float3 hiN, CoarseTaps taps, GTAOConstants consts )
    {
        const float2 f = saturate( ( (float2)fullResPixel + 0.5 - taps.Center0 ) / max( taps.Center1 - taps.Center0, 1.0 ) );
        const float4 bilinear = float4( ( 1 - f.x ) * ( 1 - f.y ), f.x * ( 1 - f.y ), ( 1 - f.x ) * f.y, f.x * f.y );

        const float hiZ = LoadViewDepth( fullResPixel, consts );
        const float3 n = ToViewNormal( hiN );

        // A view position is ( A z, z ) with A linear in the pixel, so its distance along n is z ( A . n.xy + n.z ). The
        // taps are an AO pixel apart, which moves A by NDCToViewMul_x_PixelSize
        const float2 hiA = consts.NDCToViewMul * ( ( (float2)fullResPixel + 0.5 ) / g_vViewportSize.xy ) + consts.NDCToViewAdd;
        const float2 baseA = consts.NDCToViewMul * ( taps.Center0 / g_vViewportSize.xy ) + consts.NDCToViewAdd;
        const float2 stepK = consts.NDCToViewMul_x_PixelSize * n.xy;
        const float baseK = dot( baseA, n.xy ) + n.z;
        const float4 tapK = baseK + float4( 0, stepK.x, stepK.y, stepK.x + stepK.y );
        const float4 planeDistance = abs( taps.Z * tapK - hiZ * ( dot( hiA, n.xy ) + n.z ) );

        // A crease has no depth step and the tolerance grows with the AO scale, so the taps' own normals keep faces
        // apart as in the denoiser (dot^24)
        const float4 nDot = saturate( float4( dot( taps.N0, hiN ), dot( taps.N1, hiN ), dot( taps.N2, hiN ), dot( taps.N3, hiN ) ) );
        const float4 n2 = nDot * nDot;
        const float4 n4 = n2 * n2;
        const float4 n8 = n4 * n4;

        // Tolerance scaled to a coarse texel's footprint at this depth
        const float planeScale = 1.0 / max( hiZ * consts.NDCToViewMul_x_PixelSize.x * 0.5, 1e-4 );
        const float4 w = ( bilinear + 1e-3 ) * exp2( -planeDistance * planeScale ) * n8 * n8 * n8;
        const float sumW = dot( w, 1 );

        // Every coarse texel is on another surface (thin features): take the closest rather than smear
        if ( sumW > 1e-4 )
            return dot( w, taps.AO ) / sumW;

        const float2 nearest01 = planeDistance.x < planeDistance.y ? float2( planeDistance.x, taps.AO.x ) : float2( planeDistance.y, taps.AO.y );
        const float2 nearest23 = planeDistance.z < planeDistance.w ? float2( planeDistance.z, taps.AO.z ) : float2( planeDistance.w, taps.AO.w );
        return nearest01.x < nearest23.x ? nearest01.y : nearest23.y;
    }

    // At exactly twice the AO resolution, the four output pixels share their coarse taps and depth neighbours when
    // normals come from depth.
    void BilateralUpsampleQuad( int2 p0, uint2 target, GTAOConstants consts )
    {
        const int2 offsets[4] = { int2( 0, 0 ), int2( 1, 0 ), int2( 0, 1 ), int2( 1, 1 ) };

        [branch]
        if ( all( AoViewportSize() * 2 == g_vViewportSize.xy ) && g_nIdsNormals == 0 )
        {
            // Reconstruct normals before loading the taps and process pixels in sequence to limit live registers.
            float3 n[4];
            ReconstructNormalsQuad( p0, n[0], n[1], n[2], n[3] );
            const CoarseTaps taps = LoadCoarseTaps( p0, consts );

            [loop]
            for ( int i = 0; i < 4; i++ )
            {
                const int2 p = p0 + offsets[i];
                if ( InBounds( uint2( p ), g_vViewportSize.xy, target ) )
                    g_outFullResAO[p] = BilateralUpsampleAO( p, n[i], taps, consts );
            }
        }
        else
        {
            [unroll]
            for ( int i = 0; i < 4; i++ )
            {
                const int2 p = p0 + offsets[i];
                if ( InBounds( uint2( p ), g_vViewportSize.xy, target ) )
                    g_outFullResAO[p] = BilateralUpsampleAO( p, ReconstructNormal( p ), LoadCoarseTaps( p, consts ), consts );
            }
        }
    }

#if D_PASS == 2 // DenoiseSpatial
    [numthreads( DENOISE_GROUP, DENOISE_GROUP, 1 )]
#else
    [numthreads( 8, 8, 1 )]
#endif
    [shader( "compute" )] void MainCs( uint2 vDispatchId : SV_DispatchThreadID, uint2 vGroupThreadID : SV_GroupThreadID )
    {
        GTAOConstants sGTAOConsts = GetConstants();

        if ( D_PASS == GTAOPasses::ReconstructNormals )
        {
            uint2 target;
            g_outAONormals.GetDimensions( target.x, target.y );
            if ( InBounds( vDispatchId, sGTAOConsts.ViewportSize, target ) )
                g_outAONormals[vDispatchId] = float4( ReconstructNormal( AoToFullRes( int2( vDispatchId ) ) ) * 0.5f + 0.5f, 1 );
        }
        else if ( D_PASS == GTAOPasses::ViewDepthChain )
        {
            #if ( D_PASS == 0 )
                PrefilterDepths( vDispatchId, vGroupThreadID, sGTAOConsts, g_outWorkingDepthMIP0, g_outWorkingDepthMIP1, g_outWorkingDepthMIP2, g_outWorkingDepthMIP3, g_outWorkingDepthMIP4 );
            #endif
        }
        else if ( D_PASS == GTAOPasses::MainPass )
        {
            uint2 target;
            g_outAOZ.GetDimensions( target.x, target.y );
            if ( !InBounds( vDispatchId, sGTAOConsts.ViewportSize, target ) )
                return;

            const int2 aoPos = int2( vDispatchId );
            const int2 fullResPos = AoToFullRes( aoPos );

            // Blue noise rotates the slices. Keeping the radial offset fixed per pixel reduces shimmer in motion.
            const float2 localNoise = g_tBlueNoise[ aoPos % 256 ].rg;

            const float viewspaceZ = g_srcWorkingDepth.Load( int3( aoPos, 0 ) );
            const float3 viewspaceNormal = ToViewNormal( LoadCoarseNormal( aoPos ) );

            // More steps per slice capture narrow occluders. More slice directions reduce rotation shimmer.
            float visibility;
            if ( D_QUALITY == 0 )       visibility = GTAO_Visibility( aoPos, fullResPos, viewspaceZ, viewspaceNormal, localNoise, 2, 6, sGTAOConsts );
            else if ( D_QUALITY == 1 )  visibility = GTAO_Visibility( aoPos, fullResPos, viewspaceZ, viewspaceNormal, localNoise, 3, 8, sGTAOConsts );
            else if ( D_QUALITY == 2 )  visibility = GTAO_Visibility( aoPos, fullResPos, viewspaceZ, viewspaceNormal, localNoise, 4, 8, sGTAOConsts );
            else                        visibility = GTAO_Visibility( aoPos, fullResPos, viewspaceZ, viewspaceNormal, localNoise, g_nReferenceSlices, 8, sGTAOConsts );

            g_outAOZ[aoPos] = visibility;
        }
        else if ( D_PASS == GTAOPasses::DenoiseSpatial )
        {
            // Every thread fills the tile, so none leaves before the barrier
            const float denoised = SpatialDenoise( int2( vDispatchId ), vGroupThreadID, sGTAOConsts );

            uint2 target;
            g_outDenoised.GetDimensions( target.x, target.y );
            if ( InBounds( vDispatchId, sGTAOConsts.ViewportSize, target ) )
                g_outDenoised[vDispatchId] = denoised;
        }
        else if ( D_PASS == GTAOPasses::BilateralUpsample )
        {
            uint2 target;
            g_outFullResAO.GetDimensions( target.x, target.y );

            // A thread for every 2x2 full resolution pixels
            BilateralUpsampleQuad( int2( vDispatchId ) * 2, target, sGTAOConsts );
        }
    }

