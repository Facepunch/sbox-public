// cs_terrain_sculpt: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Sculpt terrain heights and holes";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // Keep first in COMMON.

#include "sbox/view.slangh"
#include "sbox/procedural.slangh"

#include "sbox/terrain/splat_format.slangh"
#include "sbox/terrain/brush.slangh"

    DynamicCombo( D_SCULPT_MODE, 0..7, Sys( ALL ) );
#define MODE_RAISE_LOWER    0
#define MODE_FLATTEN        1
#define MODE_SMOOTH         2
#define MODE_HOLE           3
#define MODE_NOISE          4
#define MODE_RAMP           5
#define MODE_ERODE          6
#define MODE_COPY           7

    RWTexture2D<float> Heightmap < Attribute( "Heightmap" ); >;
    RWTexture2D<uint> ControlMap < Attribute( "ControlMap" ); >;

    // The heights before this dispatch, for what reads its neighbours. MODE_COPY fills the region and a texel around it
    Texture2D<float> HeightsBefore < Attribute( "HeightsBefore" ); >;
    RWTexture2D<float> HeightsCopy < Attribute( "HeightsCopy" ); >;
    int2 BeforeFirst < Attribute( "BeforeFirst" ); >;

    // Flatten: the plane it flattens to, as a height at a point and the change a texel
    float TargetHeight < Attribute( "TargetHeight" ); >;
    float2 PlaneOrigin < Attribute( "PlaneOrigin" ); >;
    float2 PlaneGradient < Attribute( "PlaneGradient" ); >;

    // Ramp: xy where it starts and ends, z the heights there
    float3 RampStart < Attribute( "RampStart" ); >;
    float3 RampEnd < Attribute( "RampEnd" ); >;
    float RampFalloff < Attribute( "RampFalloff" ); >;  // How much of its half width blends into the ground

    // Erode: the steepest rise a texel that holds
    float RestingRise < Attribute( "RestingRise" ); >;

    float HeightBefore( int2 texel )
    {
        return HeightsBefore.Load( int3( clamp( texel, int2( 0, 0 ), int2( MapSize, MapSize ) - 1 ) - BeforeFirst, 0 ) ).x;
    }

	[numthreads( 16, 16, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
        int2 texel;
        if ( !TerrainBrush_Texel( vThreadId.xy, texel ) ) return;

        int2 at = texel - HeightsFirst;
        if ( D_SCULPT_MODE == MODE_COPY )
        {
            HeightsCopy[texel - BeforeFirst] = Heightmap.Load( at ).x;
        }

        if ( D_SCULPT_MODE == MODE_RAISE_LOWER )
        {
            float height = Heightmap.Load( at ).x;
            for ( int i = 0; i < TerrainBrush_Count(); i++ )
                height = saturate( height + TerrainBrush_Weight( texel, i ) * 0.001f );

            Heightmap[at] = height;
        }

        if ( D_SCULPT_MODE == MODE_FLATTEN )
        {
            float target = saturate( TargetHeight + dot( float2( texel ) + 0.5f - PlaneOrigin, PlaneGradient ) );
            float height = Heightmap.Load( at ).x;
            for ( int i = 0; i < TerrainBrush_Count(); i++ )
                height = lerp( height, target, saturate( TerrainBrush_Weight( texel, i ) ) );

            Heightmap[at] = height;
        }

        if ( D_SCULPT_MODE == MODE_NOISE )
        {
            float amount = 0.0f;
            for ( int i = 0; i < TerrainBrush_Count(); i++ )
                amount += TerrainBrush_Weight( texel, i );

            Heightmap[at] = Heightmap.Load( at ).x + ( FuzzyNoise( float2( texel ) ) * 2.0f - 1.0f ) * amount * 0.00005f;
        }

        if ( D_SCULPT_MODE == MODE_HOLE )
        {
            CompactTerrainMaterial material = CompactTerrainMaterial::Decode( ControlMap.Load( texel - ControlFirst ) );
            for ( int i = 0; i < TerrainBrush_Count(); i++ )
            {
                float weight = TerrainBrush_Weight( texel, i );
                if ( abs( weight ) > 0.1f ) material.IsHole = weight > 0.0f;
            }

            ControlMap[texel - ControlFirst] = material.Encode();
        }

        if ( D_SCULPT_MODE == MODE_RAMP )
        {
            float2 along = RampEnd.xy - RampStart.xy;
            float2 position = float2( texel ) + 0.5f;
            float t = saturate( dot( position - RampStart.xy, along ) / max( dot( along, along ), 1e-6f ) );
            float across = distance( position, RampStart.xy + along * t ) / ( Diameter * 0.5f );
            float weight = 1.0f - smoothstep( 1.0f - max( RampFalloff, 0.001f ), 1.0f, across );

            Heightmap[at] = lerp( Heightmap.Load( at ).x, lerp( RampStart.z, RampEnd.z, t ), weight * FillStrength );
        }

        if ( D_SCULPT_MODE == MODE_SMOOTH || D_SCULPT_MODE == MODE_ERODE )
        {
            float weight = TerrainBrush_TotalWeight( texel );
            if ( D_SCULPT_MODE == MODE_SMOOTH && weight <= 0.0f ) return;

            float height = HeightBefore( texel );
            float change = 0.0f;

            for ( int y = -1; y <= 1; y++ )
            {
                for ( int x = -1; x <= 1; x++ )
                {
                    if ( x == 0 && y == 0 ) continue;

                    int2 neighbour = texel + int2( x, y );
                    float rise = HeightBefore( neighbour ) - height;

                    if ( D_SCULPT_MODE == MODE_SMOOTH )
                    {
                        change += rise * weight / 9.0f;
                        continue;
                    }

                    // Ground steeper than it can rest slides down. Both texels weigh the pair the same, so what one loses
                    // the other gains
                    float pair = ( weight + TerrainBrush_TotalWeight( neighbour ) ) * 0.5f;
                    float loose = max( abs( rise ) - RestingRise * length( float2( x, y ) ), 0.0f );
                    change += sign( rise ) * loose * pair * 0.125f;
                }
            }

            Heightmap[at] = height + change;
        }
    }
