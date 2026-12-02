// ui_borderwrap: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Version = 1;

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/ui/features.slangh"

#include "sbox/ui/common.slangh"

#include "sbox/ui/vertex.slangh"  

#include "sbox/ui/pixel.slangh"  

float4 g_vViewport < Source( Viewport ); >; 

Texture2D g_tColor < Attribute( "Texture" ); SrgbRead( true ); Default( 1.0 ); >;
float4 g_vInvTextureDim < Source( InvTextureDim ); SourceArg( g_tColor ); >;

float4 FilterBorderWrapColor< UiType( Color ); Default4( 1.0f, 1.0f, 1.0f, 1.0f ); Attribute( "FilterBorderWrapColor" ); >;
float FilterBorderWrapWidth< UiType( Slider ); Default( 0.0f ); Attribute( "FilterBorderWrapWidth" ); >;

// UV extent of the content in the rounded-up layer target, measured from the top left.
float2 LayerUVScale < Default2( 1.0f, 1.0f ); Attribute( "LayerUVScale" ); >;

RenderState( ColorWriteEnable0, RGBA );
RenderState( FillMode, SOLID );

RenderState( CullMode, NONE );

RenderState( DepthWriteEnable, false );

float SampleAlpha( float2 uv )
{
	return g_tColor.Sample( g_sTrilinearBorder, uv ).a;
}

float GetBorder( float2 uv )
{
	float2 pixelSize = g_vInvTextureDim.xy * FilterBorderWrapWidth;

	float Pi = M_PI * 2;
	float Directions = 32.0;

	float alpha = 0.0f;

	for ( float d = 0.0; d < Pi; d += Pi / Directions )
	{
		float2 off = float2( cos( d ), sin( d ) ) * pixelSize;
		alpha += SampleAlpha( uv + off );
	}

	alpha /= M_PI;

	return alpha;
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	PS_OUTPUT o;

	UI_CommonProcessing_Pre( i );

	// The layer is padded by at least the border width, so the quad and the layer line up one to one
	float edge = GetBorder( i.vTexCoord.xy * LayerUVScale );

	float4 colorTransparent = FilterBorderWrapColor;
	colorTransparent.a = 0;
	o.vColor = lerp( colorTransparent, FilterBorderWrapColor, edge );

	o.vColor.a = saturate( o.vColor.a * 2.0f - 1.0f );
	
	return UI_CommonProcessing_Post( i, o );
}

