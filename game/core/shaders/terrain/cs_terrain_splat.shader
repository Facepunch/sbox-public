// cs_terrain_splat: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Paint terrain materials";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh" // Keep first in COMMON.

#include "sbox/view.slangh"

#include "sbox/terrain/splat_format.slangh"
#include "sbox/terrain/brush.slangh"

	RWTexture2D<uint> ControlMap < Attribute( "ControlMap" ); >;
	RWTexture2D<float> Heightmap < Attribute( "Heightmap" ); >;

	int PaintMaterial < Attribute( "PaintMaterial" ); >;

	// Only paint ground of these slopes (degrees) and heights (0 to 1). z is how far each side fades
	float3 PaintSlopes < Attribute( "PaintSlopes" ); >;
	float3 PaintHeights < Attribute( "PaintHeights" ); >;
	float SlopeScale < Attribute( "SlopeScale" ); >;	// Full height over a texel's width

	// 1 inside a range, fading to 0 outside it
	float Within( float value, float3 range )
	{
		float fade = max( range.z, 1e-5f );
		return saturate( ( value - range.x ) / fade + 1.0f ) * saturate( ( range.y - value ) / fade + 1.0f );
	}

	float Height( int x, int y )
	{
		return Heightmap.Load( int2( x, y ) - HeightsFirst ).x;
	}

	float GroundWeight( int2 texel )
	{
		int2 low = max( texel - 1, int2( 0, 0 ) ), high = min( texel + 1, int2( MapSize, MapSize ) - 1 );
		float2 rise = float2( Height( high.x, texel.y ) - Height( low.x, texel.y ), Height( texel.x, high.y ) - Height( texel.x, low.y ) )
			/ float2( max( high - low, int2( 1, 1 ) ) );

		return Within( degrees( atan( length( rise ) * SlopeScale ) ), PaintSlopes ) * Within( Height( texel.x, texel.y ), PaintHeights );
	}

	void Paint( inout CompactTerrainMaterial material, float brushValue )
	{
		float brushAmount = saturate( abs( brushValue ) );
		if ( brushAmount < 0.001 ) return;

		uint paintMaterialId = (uint)PaintMaterial;
		float baseWeight = 1.0 - material.GetNormalizedBlend();
		float overlayWeight = material.GetNormalizedBlend();
		float targetWeight = brushValue > 0.0 ? 1.0 : 0.0;

		if ( material.BaseTextureId == paintMaterialId )
		{
			baseWeight = lerp( baseWeight, targetWeight, brushAmount );
			overlayWeight = 1.0 - baseWeight;
		}
		else if ( material.OverlayTextureId == paintMaterialId )
		{
			overlayWeight = lerp( overlayWeight, targetWeight, brushAmount );
			baseWeight = 1.0 - overlayWeight;
		}
		else if ( brushValue > 0.0 )
		{
			if ( baseWeight <= overlayWeight )
			{
				material.BaseTextureId = paintMaterialId;
				baseWeight = brushAmount;
				overlayWeight = 1.0 - baseWeight;
			}
			else
			{
				material.OverlayTextureId = paintMaterialId;
				overlayWeight = brushAmount;
				baseWeight = 1.0 - overlayWeight;
			}
		}
		else
		{
			return;
		}

		if ( overlayWeight > baseWeight )
		{
			uint oldBaseTextureId = material.BaseTextureId;
			material.BaseTextureId = material.OverlayTextureId;
			material.OverlayTextureId = oldBaseTextureId;
			overlayWeight = baseWeight;
		}

		material.BlendFactor = uint( saturate( overlayWeight ) * 255.0 + 0.5 );
	}

	[numthreads( 16, 16, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		int2 texel;
		if ( !TerrainBrush_Texel( vThreadId.xy, texel ) ) return;

		CompactTerrainMaterial material = CompactTerrainMaterial::Decode( ControlMap.Load( texel - ControlFirst ) );
		float ground = GroundWeight( texel );
		for ( int i = 0; i < TerrainBrush_Count(); i++ )
			Paint( material, TerrainBrush_Weight( texel, i ) * ground );

		ControlMap[texel - ControlFirst] = material.Encode();
    }
