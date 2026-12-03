// ui_text: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Version = 1;

#include "sbox/pass.slangh"

Mode( Forward );

#include "sbox/ui/features.slangh"

#include "sbox/ui/common.slangh"

#include "sbox/ui/vertex.slangh"  

#include "sbox/ui/pixel.slangh"
#include "sbox/ui/text.slangh"
#include "sbox/classes/fog.slangh"

float g_FogStrength < Attribute( "g_FogStrength" ); >;

RenderState( ColorWriteEnable0, RGBA );
RenderState( FillMode, SOLID );

RenderState( CullMode, NONE );

RenderState( DepthWriteEnable, false );

#if ( D_BLENDMODE == 1 )
	// Multiplication changes the surface color without replacing its coverage.
	RenderState( SrcBlendAlpha, ZERO );
	RenderState( DstBlendAlpha, ONE );
#endif

// Apply fog before premultiplication so glyph coverage also scales fog radiance.
void ApplyTextFog( float3 worldPos, float2 screenPos, inout float4 color )
{
	#if ( D_BLENDMODE == 1 )
		color.rgb = lerp( float3( 1, 1, 1 ), color.rgb, saturate( Fog::ModulationTransmittance( worldPos, screenPos, g_FogStrength ) ) );
	#elif ( D_BLENDMODE == 2 )
		color.a *= Fog::Transmittance( worldPos, screenPos, g_FogStrength );
	#else
		color.rgb = Fog::Apply( worldPos, screenPos, color.rgb, g_FogStrength );
	#endif
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	UI_CommonProcessing_Pre( i );

	int2 size = int2( TextWidth, TextHeight );
	float2 p = i.vTexCoord.xy * size;
	float4 vColor = TextComposite( p, TextFootprint( p ), TextInstanceOffset, TextTileOffset, TextTilesX, size, 0 );
	vColor.rgb = SrgbGammaToLinear( vColor.rgb );

	o.vColor = vColor;
	o.vColor.a *= i.vColor.a;
	o = UI_CommonProcessing_Post( i, o, vColor.a );

	#if D_WORLDPANEL
		ApplyTextFog( i.vPositionWs.xyz, i.vPositionPs.xy, o.vColor );
	#endif

	#if ( D_BLENDMODE == 1 )
		// Multiply blending ignores source alpha, so encode glyph coverage in its multiplier.
		o.vColor.rgb = lerp( float3( 1, 1, 1 ), o.vColor.rgb, o.vColor.a );
	#elif ( D_BLENDMODE == 3 )
		o.vColor.rgb *= o.vColor.a;
	#endif

	return o;
}

