// cs_terrain_copy: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Copy edited terrain texels into tiles, or into another texture of the map";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // Keep first in COMMON.

#include "sbox/view.slangh"

// TerrainEdit (C#) sets all of this
	DynamicCombo( D_COPY, 0..2, Sys( ALL ) );
#define COPY_HEIGHTS 0
#define COPY_CONTROL 1
#define COPY_NORMALS 2

struct TerrainCopy
{
	int Level;		// 2^Level of the map's texels between samples
	int FirstX;		// The first sample, as this level counts them
	int FirstY;
	int ToX;		// Where it goes in the texture
	int ToY;
};

StructuredBuffer<TerrainCopy> Copies < Attribute( "Copies" ); >;
int2 CopySize < Attribute( "CopySize" ); >;	// Samples a side

int MapSize < Attribute( "MapSize" ); >;

// The part of the map the source has, and the texels to copy
int2 FromFirst < Attribute( "FromFirst" ); >;
int2 FromSize < Attribute( "FromSize" ); >;
int2 PartFirst < Attribute( "PartFirst" ); >;
int2 PartEnd < Attribute( "PartEnd" ); >;

float Spacing < Attribute( "Spacing" ); >;	// The distance between the map's texels over the terrain's height

Texture2D<float> FromHeights < Attribute( "FromHeights" ); >;
Texture2D<uint> FromControl < Attribute( "FromControl" ); >;
RWTexture2D<float> ToHeights < Attribute( "ToHeights" ); >;
RWTexture2D<uint> ToControl < Attribute( "ToControl" ); >;
RWTexture2D<float2> ToNormals < Attribute( "ToNormals" ); >;

float Height( int2 texel )
{
	return FromHeights.Load( int3( texel - FromFirst, 0 ) );
}

[numthreads( 16, 16, 1 )]
[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
{
	int2 index = int2( vThreadId.xy );
	if ( any( index >= CopySize ) ) return;

	// Samples past the map's edges are its last texels
	TerrainCopy copy = Copies[vThreadId.z];
	int step = 1 << copy.Level;
	int2 at = ( int2( copy.FirstX, copy.FirstY ) + index ) * step;
	int2 texel = min( at, MapSize - 1 );
	int2 to = int2( copy.ToX, copy.ToY ) + index;

	// A normal has a neighbour's height in it
	int reach = D_COPY == COPY_NORMALS ? step : 0;
	int2 fromEnd = FromFirst + FromSize;
	if ( any( texel < max( PartFirst - reach, FromFirst ) ) || any( texel >= min( PartEnd + reach, fromEnd ) ) ) return;

	if ( D_COPY == COPY_HEIGHTS )
	{
		ToHeights[to] = Height( texel );
	}

	if ( D_COPY == COPY_CONTROL )
	{
		ToControl[to] = FromControl.Load( int3( texel - FromFirst, 0 ) );
	}

	if ( D_COPY == COPY_NORMALS )
	{
		// As TerrainTiles.Normals (C#) has it, or from as far as the source goes
		int2 first = FromFirst, last = min( fromEnd, MapSize ) - 1;
		int2 before = clamp( at - step, first, last ), after = clamp( at + step, first, last );
		float2 drop = float2(
			Height( int2( before.x, texel.y ) ) - Height( int2( after.x, texel.y ) ),
			Height( int2( texel.x, before.y ) ) - Height( int2( texel.x, after.y ) ) );

		float3 normal = normalize( float3( drop / ( max( after - before, 1 ) * max( Spacing, 1e-6f ) ), 1 ) );
		ToNormals[to] = normal.xy * 0.5f + 0.5f;
	}
}
