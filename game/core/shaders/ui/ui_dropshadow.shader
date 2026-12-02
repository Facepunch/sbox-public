// ui_dropshadow: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Version = 1;

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/ui/features.slangh"

#include "sbox/ui/common.slangh"

#include "sbox/ui/vertex.slangh"  

#include "sbox/ui/pixel.slangh"
#include "sbox/ui/blur.slangh"

float4 g_vViewport < Source( Viewport ); >; 

Texture2D g_tColor < Attribute( "Texture" ); SrgbRead( true ); Default( 1.0 ); >;
float4 g_vInvTextureDim < Source( InvTextureDim ); SourceArg( g_tColor ); >;

float2 FilterDropShadowOffset < UiType( Slider ); Default2( 0.0f, 0.0f ); Attribute( "FilterDropShadowOffset" ); >;
float FilterDropShadowBlur < UiType( Slider ); Default( 0.0f ); Attribute( "FilterDropShadowBlur" ); >;
float4 FilterDropShadowColor < UiType( Color ); Default4( 0.0f, 0.0f, 0.0f, 1.0f ); Attribute( "FilterDropShadowColor" ); >;

// UV extent of the content in the rounded-up layer target, measured from the top left.
float2 LayerUVScale < Default2( 1.0f, 1.0f ); Attribute( "LayerUVScale" ); >;

RenderState( ColorWriteEnable0, RGBA );
RenderState( FillMode, SOLID );

RenderState( CullMode, NONE );

RenderState( DepthWriteEnable, false );

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	UI_CommonProcessing_Pre( i );

	// CSS drop-shadow blur is the Gaussian standard deviation. Layer padding covers the offset and blur extent.
	float2 vShadowUv = i.vTexCoord.xy * LayerUVScale - FilterDropShadowOffset * g_vInvTextureDim.xy;
	float4 vShadowColor = FilterDropShadowColor;
	vShadowColor.rgb = SrgbGammaToLinear( vShadowColor.rgb );
	vShadowColor.a *= GaussianBlurTexture( g_tColor, g_sTrilinearBorder, vShadowUv, FilterDropShadowBlur, g_vInvTextureDim.xy ).a;

	o.vColor = vShadowColor;
	
	return UI_CommonProcessing_Post( i, o );
}

