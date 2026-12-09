// depthaware_mask_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Compute Shader for depth-aware masking with temporal reprojection";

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
[shader( "compute" )] void MainCs(uint2 vDispatchId: SV_DispatchThreadID)
{
    if( vDispatchId.x >= g_vViewportSize.x || vDispatchId.y >= g_vViewportSize.y )
        return;

    float sceneDepth = g_tDepthChain.Load(int3(vDispatchId.xy, 0)).g;

    float maskDepth = GetDepthMask( vDispatchId );

    // Use blurred history where geometry occludes the refraction surface. Where nothing drew, the mask holds its clear
    // value of 0, which every other surface is in front of.
    [branch]
    if (maskDepth > 0.0f && maskDepth < sceneDepth)
    {
        float2 vReadPos = ReprojectDepthMask(vDispatchId, maskDepth);
        if (IsValidCoordinate(vReadPos))
        {
            float4 sourceColor = Mip[vReadPos / 2];

            const int2 vWritePos = vDispatchId.xy;
            Output[vWritePos] = clamp( sourceColor, 0.0f, 4.0f );
        }
    }
}

