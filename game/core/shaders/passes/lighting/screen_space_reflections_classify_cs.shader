// screen_space_reflections_classify_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Roughness::Sample reads roughness and validity from the previous opaque target for tile classification.
// HEADER: DevShader = true;
// HEADER: Description = "";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"
#include "sbox/view.slangh"

// Whether the opaque pass's normals target (common/classes/ForwardNormals.hlsl) is multisampled, as the view
DynamicCombo( D_MSAA_NORMALS, 0..1, Sys( PC ) );

#include "sbox/math.slangh"
#include "sbox/classes/forward_normals.slangh"

    static const uint TILE_COORD_MASK = 0xFFFFu;
    static const uint TILE_COORD_SHIFT = 16u;

    float RoughnessCutoff < Attribute( "RoughnessCutoff" ); Default( 0.5 ); >;

	// Scale factor between full-res screen and SSR buffers: 1 = full, 2 = half, 4 = quarter
	float ScaleInv 	< Attribute("ScaleInv"); Default(1); >;

    struct IndirectDispatchArguments
    {
        uint x;
        uint y;
        uint z;
    };

    RWTexture2D<uint> 							ClassifiedTilesRW 		< Attribute("ClassifiedTilesRW"); >;
    RWStructuredBuffer<IndirectDispatchArguments> DispatchArgsRW 	< Attribute("IntersectDispatchArgsRW"); >;
    RWTexture2D<float4>                         OutRadiance 		< Attribute("OutRadiance"); >;
    // The upscale's low-res guide and the full-res mip it fills (the trace's own mip at full res)
    RWTexture2D<float4>                         OutGuide 			< Attribute("OutGuide"); >;
    RWTexture2D<float4>                         OutFull 			< Attribute("OutFull"); >;

    uint PackTileCoord( uint2 tileCoord )
    {
        return (tileCoord.x & TILE_COORD_MASK) | ((tileCoord.y & TILE_COORD_MASK) << TILE_COORD_SHIFT);
    }

    groupshared uint groupHasReflection;

    // Clear unclassified texels here. The trace and upscale dispatches only visit classified tiles.
    void Pass_Reflections_ClassifyTiles( int2 vDispatch, int2 vGroupThread, uint2 vGroupCoord )
    {
        if ( vGroupThread.x == 0 && vGroupThread.y == 0 )
        {
            groupHasReflection = 0;
        }

        GroupMemoryBarrierWithGroupSync();

        uint radianceWidth, radianceHeight;
        OutRadiance.GetDimensions( radianceWidth, radianceHeight );
        bool inside = all( uint2( vDispatch ) < uint2( radianceWidth, radianceHeight ) );
        bool reflects = false;
        if ( inside )
        {
            // Same representative full-res pixel as the intersect pass; the sky needs no roughness
            int2 vPixel = min( vDispatch * (int)ScaleInv + (int)ScaleInv / 2, int2( g_vViewportSize ) - 1 );
            reflects = Depth::GetNormalized( vPixel ) > 0.0001f && Roughness::Sample( vPixel ) < RoughnessCutoff;
        }
        // Each wave's first lane may set it at once: atomically, as plain stores from several waves race
        if ( WaveActiveAnyTrue( reflects ) && WaveIsFirstLane() )
            InterlockedOr( groupHasReflection, 1u );

        GroupMemoryBarrierWithGroupSync();

        bool classified = groupHasReflection != 0u;
        int scale = (int)ScaleInv;
        if ( inside && !classified )
        {
            // At full resolution the trace is the result. Otherwise the upscale skips zero-depth guides
            // and the mip generator overwrites the trace, so its unclassified radiance needs no clear.
            if ( scale == 1 )
                OutRadiance[vDispatch] = 0;
            else
                OutGuide[vDispatch] = 0;
        }

        // The full-res texels this one stands for, unless the upscale writes them; the last row and column also take any
        // the low-res size dropped, which no tile reaches
        if ( scale > 1 )
        {
            uint fullWidth, fullHeight;
            OutFull.GetDimensions( fullWidth, fullHeight );
            int2 last = int2( fullWidth, fullHeight );
            int2 covered = int2( radianceWidth, radianceHeight ) * scale;
            // Walk the tile in 8x8 blocks so adjacent lanes write adjacent texels.
            int2 origin = int2( vGroupCoord ) * 8 * scale;
            int2 end = origin + 8 * scale;
            int2 hi = select( end >= covered, last, min( end, last ) );
            if ( !classified || any( hi > covered ) )
            {
                for ( int y = origin.y + vGroupThread.y; y < hi.y; y += 8 )
                    for ( int x = origin.x + vGroupThread.x; x < hi.x; x += 8 )
                        if ( !classified || x >= covered.x || y >= covered.y )
                            OutFull[int2( x, y )] = 0;
            }
        }

        if ( vGroupThread.x != 0 || vGroupThread.y != 0 || !classified )
            return;

        uint writeIndex;
        InterlockedAdd( DispatchArgsRW[0].x, 1u, writeIndex );

        // Bilateral upscale dispatches groupsPerTile groups per classified tile
        uint groupsPerAxis = max( 1u, (uint)round( ScaleInv ) );
        uint groupsPerTile = groupsPerAxis * groupsPerAxis;
        InterlockedAdd( DispatchArgsRW[1].x, groupsPerTile );

        uint width, height;
        ClassifiedTilesRW.GetDimensions( width, height );
        if ( writeIndex >= width * height )
            return;
        ClassifiedTilesRW[uint2( writeIndex % width, writeIndex / width )] = PackTileCoord( vGroupCoord );
    }

    [numthreads(8, 8, 1)]
    [shader( "compute" )] void MainCs( uint2 dispatchThreadID : SV_DispatchThreadID,
                 uint2 groupThreadID    : SV_GroupThreadID,
                 uint2 groupID          : SV_GroupID )
    {
        Pass_Reflections_ClassifyTiles( dispatchThreadID, groupThreadID, groupID );
    }

