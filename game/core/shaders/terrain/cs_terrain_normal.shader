// cs_terrain_normal: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Bake terrain geometric normal from the heightmap";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // Keep first in COMMON.

#include "sbox/view.slangh"

RWTexture2D<float>  Heightmap < Attribute( "Heightmap" ); >;   // R16, normalized height [0,1]
RWTexture2D<float2> OutputMap < Attribute( "OutputMap" ); >;   // RG = normal.xy * 0.5 + 0.5

float HeightScale   < Attribute( "HeightScale" ); >;   // world units for full [0,1] height
float UnitsPerTexel < Attribute( "UnitsPerTexel" ); >; // world units between texels

// The first texel to bake. The dispatch is the size of the region, so an edit bakes only its own.
int RegionX < Attribute( "RegionX" ); >;
int RegionY < Attribute( "RegionY" ); >;

[numthreads( 16, 16, 1 )]
[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
{
	uint w, h;
	Heightmap.GetDimensions( w, h );
	int2 last = int2( w, h ) - 1;

	int2 p = int2( vThreadId.xy ) + int2( RegionX, RegionY );
	if ( any( p > last ) )
		return;

	// The slope between the texels either side, or to the one there is at the map's edges
	int2 before = max( p - 1, 0 ), after = min( p + 1, last );
	float2 drop = float2(
		Heightmap.Load( int2( before.x, p.y ) ).x - Heightmap.Load( int2( after.x, p.y ) ).x,
		Heightmap.Load( int2( p.x, before.y ) ).x - Heightmap.Load( int2( p.x, after.y ) ).x );
	float2 apart = max( after - before, 1 ) * max( UnitsPerTexel, 1e-4f );

	float3 n = normalize( float3( drop * HeightScale / apart, 1 ) );

	OutputMap[p] = n.xy * 0.5f + 0.5f;
}

