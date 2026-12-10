// framecopy_mask_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Use reprojected blurred history where geometry occludes the glass. Copy or resolve the current frame elsewhere.
// HEADER: DevShader = true;
// HEADER: Description = "The frame buffer copy and its depth-aware mask with temporal reprojection, in one pass";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"
#include "sbox/math.slangh"

#include "sbox/classes/depth.slangh"
#include "sbox/classes/motion.slangh"

    Texture2D DepthMask < Attribute("RefractionDepthTexture"); > ;
    Texture2D Mip < Attribute("Mip"); > ; // Blurred frame history.

    RWTexture2D<float4> Output < Attribute("Output"); > ;

    // 1 copies a single sample; 2 resolves a variable number, and 3 resolves four samples without a dynamic loop.
    DynamicCombo( D_COPY, 1..3, Sys( ALL ) );
#if ( D_COPY != 1 )
    Texture2DMS<float4> Source < Attribute("MaskSource"); SrgbRead( false ); > ;
#if ( D_COPY == 2 )
    float SourceSamples < Attribute("MaskSamples"); > ;
#endif
#else
    Texture2D Source < Attribute("MaskSource"); SrgbRead( false ); > ;
#endif

    // The pixels this dispatch covers, in the viewport: x, y its first, z, w past its last (the readers' area)
    float4 Region < Attribute("MaskRegion"); > ;
    

    float GetDepthMask(int2 vDispatchId)
    {
        uint2 dims;
        DepthMask.GetDimensions( dims.x, dims.y );
        const uint2 baseCoord = uint2( (vDispatchId.xy + 0.5f) * g_vInvViewportSize * dims );

        float depth = DepthMask[baseCoord].x;

        return depth;
    }
    // Reproject using the refraction surface's depth.
    float2 ReprojectDepthMask(int2 vDispatchId, float maskDepth)
    {
        float flDepth = Depth::Normalize( maskDepth );

        float3 vRay = float3(vDispatchId * g_vInvViewportSize, flDepth);
        vRay.y = 1.0 - vRay.y;
        vRay.xy = 2.0f * vRay.xy - 1.0f;

        float4 vWorldPos = mul(g_matProjectionToWorld, float4(vRay, 1.0f));
        vWorldPos.xyz /= max(vWorldPos.w, 1e-10);

        const float3 prevFramePosSs = Motion::GetFromWorldPosition(vWorldPos.xyz + g_vCameraPositionWs.xyz);

        return ( prevFramePosSs.xy + 0.5f );
    }

    bool IsValidCoordinate(float2 vReadPos)
    {
        float2 vQuarterResolution = g_vViewportSize.xy;
        return vReadPos.x >= 0 && vReadPos.x < vQuarterResolution.x &&
               vReadPos.y >= 0 && vReadPos.y < vQuarterResolution.y;
    }

    [numthreads(16, 16, 1)]
    [shader( "compute" )] void MainCs(uint2 vThreadId: SV_DispatchThreadID)
    {
        const uint2 vDispatchId = vThreadId + (uint2)Region.xy;
        if( vDispatchId.x >= Region.z || vDispatchId.y >= Region.w )
            return;

        float sceneDepth = g_tDepthChain.Load(int3(vDispatchId.xy, 0)).g;

        float maskDepth = GetDepthMask( vDispatchId );
        
        // Only pixels where geometry is in front of the glass can use the reprojected history. Where nothing drew, the
        // mask holds its clear value of 0, which every other surface is in front of.
        [branch]
        if (maskDepth > 0.0f && maskDepth < sceneDepth)
        {
            float2 vReadPos = ReprojectDepthMask(vDispatchId, maskDepth);
            if (IsValidCoordinate(vReadPos))
            {
                Output[vDispatchId.xy] = clamp( Mip[vReadPos / 2], 0.0f, 4.0f );
                return;
            }
        }

        const int2 sourcePos = int2( vDispatchId.xy ) + int2( g_vViewportOffset );
#if ( D_COPY == 3 )
        // Keep the generic resolve's accumulation order even after unrolling.
        precise float4 sum = 0;
        [unroll]
        for ( int i = 0; i < 4; i++ )
            sum += Source.Load( sourcePos, i );
        Output[vDispatchId.xy] = sum / 4;
#elif ( D_COPY == 2 )
        const int samples = int( SourceSamples );
        float4 sum = 0;
        for ( int i = 0; i < samples; i++ )
            sum += Source.Load( sourcePos, i );
        Output[vDispatchId.xy] = sum / samples;
#else
        Output[vDispatchId.xy] = Source.Load( int3( sourcePos, 0 ) );
#endif

    }

