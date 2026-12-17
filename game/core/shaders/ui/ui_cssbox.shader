// ui_cssbox: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Version = 1;

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

#include "sbox/ui/features.slangh"

#include "sbox/ui/common.slangh"
#include "sbox/classes/bindless.slangh"

#include "sbox/ui/vertex.slangh"  

#include "sbox/ui/pixel.slangh"
#include "sbox/ui/rounded_rect.slangh"


bool HasBorder <Default( 0 ); Attribute( "HasBorder" );>;
bool HasBorderImageFill <Default(  0 ); Attribute( "HasBorderImageFill" );>;
float4 CornerRadius < Attribute( "BorderRadius" ); >;	// horizontal radii ( top-left, top-right, bottom-left, bottom-right )
float4 CornerRadiusV < Attribute( "BorderRadiusV" ); >;	// vertical radii, same order
float BoxBloat < Default( 0.0 ); Attribute( "BoxBloat" ); >;	// Padding in pixels for edge antialiasing.
float4 BorderWidth < UiGroup( "Border" ); Attribute( "BorderSize" ); >;	// left, top, right, bottom
float4 BorderImageSlice < UiGroup( "Border" ); Attribute( "BorderImageSlice"); >;
float4 BorderColorL < UiType( Color ); Default4( 0.0, 0.0, 0.0, 1.0 ); UiGroup( "Border,10/Colors,10/1" ); Attribute( "BorderColorL" ); >;
float4 BorderColorT < UiType( Color ); Default4( 0.0, 0.0, 0.0, 1.0 ); UiGroup( "Border,10/Colors,10/2" ); Attribute( "BorderColorT" ); >;
float4 BorderColorR < UiType( Color ); Default4( 0.0, 0.0, 0.0, 1.0 ); UiGroup( "Border,10/Colors,10/3" ); Attribute( "BorderColorR" ); >;
float4 BorderColorB < UiType( Color ); Default4( 0.0, 0.0, 0.0, 1.0 ); UiGroup( "Border,10/Colors,10/4" ); Attribute( "BorderColorB" ); >;

float4 BgPos < Default4( 0.0, 0.0, 500.0, 100.0 ); Attribute( "BgPos" ); >;
float4 BgTint < Default4( 1.0, 1.0, 1.0, 1.0 ); Attribute( "BgTint" ); >;

int BgRepeat <Attribute( "BgRepeat" );>;
float BgAngle < Default( 0.0 ); Attribute( "BgAngle" ); >;

Texture2D g_tBorderImage 	< Attribute( "BorderImageTexture" ); Default( 1.0 ); >;

int SamplerIndex < Attribute( "SamplerIndex" ); >;
int ClampSamplerIndex < Attribute( "ClampSamplerIndex" ); >;

Texture2D g_tColor 	< Attribute( "Texture" ); SrgbRead( false ); >;

float4 BorderImageTint < Default4( 1.0, 1.0, 1.0, 1.0 ); Attribute( "BorderImageTint" ); >;

float4 g_vTextureDim < Source( TextureDim ); SourceArg( g_tColor ); >;
float4 g_vInvTextureDim < Source( InvTextureDim ); SourceArg( g_tColor ); >;
float4 g_vViewport < Source( Viewport ); >;

RenderState( ColorWriteEnable0, RGBA );
RenderState( FillMode, SOLID );

RenderState( CullMode, NONE );

RenderState( DepthWriteEnable, false );

float2 RotateTexCoord( float2 vTexCoord, float angle, float2 offset = 0.5 )
{
	float2x2 m = float2x2( cos(angle), -sin(angle), sin(angle), cos(angle) );
	return mul( m, vTexCoord - offset ) + offset;
}

// CSS padding-box corners become square if either inner radius reaches zero.
float PaddingBoxSdf( float2 p )
{
	float2 innerSize = max( BoxSize - float2( BorderWidth.x + BorderWidth.z, BorderWidth.y + BorderWidth.w ), 0.0 );
	float2 innerCentre = float2( BorderWidth.x - BorderWidth.z, BorderWidth.y - BorderWidth.w ) * 0.5;

	float4 innerH = CornerRadius - BorderWidth.xzxz;
	float4 innerV = CornerRadiusV - BorderWidth.yyww;
	float4 keep = step( 0.0001, innerH ) * step( 0.0001, innerV );

	return RoundedRectSdf( p - innerCentre, innerSize * 0.5, innerH * keep, innerV * keep );
}

// CSS joins the outer and inner box corners. The two nearest sides have equal proportional depth along that line.
float4 BorderSideColor( float2 pos )
{
	float4 has = step( 0.0001, BorderWidth );
	float4 depth = float4( pos.x, pos.y, BoxSize.x - pos.x, BoxSize.y - pos.y ) / max( BorderWidth, 0.0001 );
	depth = depth * has + ( 1.0 - has ) * 1e9;

	float4 c1 = BorderColorL, c2 = BorderColorT;
	float d1 = depth.x, d2 = depth.y;
	if ( d2 < d1 ) { c1 = BorderColorT; c2 = BorderColorL; d1 = depth.y; d2 = depth.x; }
	if ( depth.z < d1 ) { c2 = c1; d2 = d1; c1 = BorderColorR; d1 = depth.z; } else if ( depth.z < d2 ) { c2 = BorderColorR; d2 = depth.z; }
	if ( depth.w < d1 ) { c2 = c1; d2 = d1; c1 = BorderColorB; d1 = depth.w; } else if ( depth.w < d2 ) { c2 = BorderColorB; d2 = depth.w; }

	float diff = d2 - d1;
	float t = saturate( 0.5 - diff / max( fwidth( diff ), 0.0001 ) );
	return lerp( c1, c2, t );
}

float4 AlphaBlend( float4 src, float4 dest )
{
	float4 result;
	result.a = src.a + (1 - src.a) * dest.a;
	result.rgb = ( src.a * src.rgb + (1 - src.a) * dest.a * dest.rgb ) / max( result.a, 0.0001 );
	return result;
}

float4 AddImageBorder( float2 texCoord )
{
	const float4 BorderImageWidth = BorderWidth; // Border widths in pixels, left, top, right, bottom.

	const float2 vBorderImageSize = TextureDimensions2D( g_tBorderImage, 0 );
	const float4 vBorderPixelSize = BorderImageSlice; // Left, Top, Right, Down
	const float4 vBorderPixelRatio = vBorderPixelSize / float4(vBorderImageSize.x,vBorderImageSize.y,vBorderImageSize.x,vBorderImageSize.y);

	const float2 vBoxTexCoord = texCoord * BoxSize;
	
	float2 uv = 0.0;

	if(  !HasBorderImageFill && 
		vBoxTexCoord.x > BorderImageWidth.x &&
		vBoxTexCoord.x < BoxSize.x - BorderImageWidth.z &&
		vBoxTexCoord.y > BorderImageWidth.y &&
		vBoxTexCoord.y < BoxSize.y - BorderImageWidth.w )
		return 0;

	//If PixelSize > ImageSize/2, it doesn't draw the side borders
	if( vBorderPixelSize.x < vBorderImageSize.x * 0.5)
	{
		if ( D_BORDER_IMAGE == 1 )
		{
			float2 vMiddleSize = 1.0 - (vBorderPixelRatio.xy + vBorderPixelRatio.zw);
			float2 vRepeatAmount = floor( ( BoxSize * vMiddleSize ) / BorderImageWidth.xy );
			uv.x = ( vBoxTexCoord.x - BorderImageWidth.x ) / ( BoxSize.x - ( BorderImageWidth.x + BorderImageWidth.z ) ) * vRepeatAmount.x;
			uv.x = fmod( uv.x, vMiddleSize.x );
			uv.x += vBorderPixelRatio.x;

			uv.y = ( vBoxTexCoord.y - BorderImageWidth.y ) / ( BoxSize.y - ( BorderImageWidth.y + BorderImageWidth.w ) ) * vRepeatAmount.y;
			uv.y = fmod( uv.y, vMiddleSize.y );
			uv.y += vBorderPixelRatio.y;
		}
		else
		{
			uv.x = ( vBoxTexCoord.x - BorderImageWidth.x ) / ( BoxSize.x - ( BorderImageWidth.x + BorderImageWidth.z ) );
			uv.x *= 1.0 - (vBorderPixelRatio.x + vBorderPixelRatio.z);
			uv.x += vBorderPixelRatio.x;

			uv.y = ( vBoxTexCoord.y - BorderImageWidth.y ) / ( BoxSize.y - ( BorderImageWidth.y + BorderImageWidth.w ) );
			uv.y *= 1.0 - (vBorderPixelRatio.y + vBorderPixelRatio.w);
			uv.y += vBorderPixelRatio.y;
		}
	}

	if( vBoxTexCoord.x < BorderImageWidth.x )
		uv.x = (vBoxTexCoord.x / BorderImageWidth.x) * vBorderPixelRatio.x; 

	else if( vBoxTexCoord.x > BoxSize.x - BorderImageWidth.z )
		uv.x = ( ( (vBoxTexCoord.x - ( BoxSize.x - BorderImageWidth.z) ) / BorderImageWidth.z) * vBorderPixelRatio.z ) + ( 1.0 - vBorderPixelRatio.z );

	if( vBoxTexCoord.y < BorderImageWidth.y )
		uv.y = (vBoxTexCoord.y / BorderImageWidth.y) * vBorderPixelRatio.y;

	else if( vBoxTexCoord.y > BoxSize.y - BorderImageWidth.w )
		uv.y = ( ( (vBoxTexCoord.y - ( BoxSize.y - BorderImageWidth.w) ) / BorderImageWidth.w) * vBorderPixelRatio.w ) + ( 1.0 - vBorderPixelRatio.w );

	float4 r = g_tBorderImage.Sample( Bindless::GetSampler( ClampSamplerIndex ), uv );
	r.xyz = SrgbGammaToLinear( r.xyz );
	return r;
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	DynamicCombo( D_BORDER_IMAGE, 0..2, Sys( PC ) ); // None = 0, Rounded = 1, Stretch = 2
	DynamicCombo( D_BACKGROUND_IMAGE, 0..1, Sys( PC ) );

	PS_OUTPUT o;

	float2 bgSize = BgPos.zw;
	float4 bgTint = BgTint.rgba;
	bgTint.rgb = SrgbGammaToLinear(bgTint.rgb);

	float4 borderImageTint = BorderImageTint.rgba;
	borderImageTint.rgb = SrgbGammaToLinear(borderImageTint.rgb);

	// Map the padded quad back to the box's 0..1 UV range.
	i.vTexCoord.xy = ( i.vTexCoord.xy - 0.5 ) * ( BoxSize + BoxBloat * 2.0 ) / max( BoxSize, 0.0001 ) + 0.5;

	// Pixels from the box centre
	float2 pos = ( i.vTexCoord.xy - 0.5 ) * BoxSize;
	float dOuter = RoundedRectSdf( pos, BoxSize * 0.5, CornerRadius, CornerRadiusV );

	float4 vBox = i.vColor.rgba;
	float4 vBoxBorder;

	UI_CommonProcessing_Pre( i );

	if ( D_BORDER_IMAGE )
	{
		vBoxBorder = AddImageBorder( i.vTexCoord.xy ) * borderImageTint;
	}
	else
	{
		if ( HasBorder )
		{
			vBoxBorder = BorderSideColor( i.vTexCoord.xy * BoxSize );
			vBoxBorder.xyz = SrgbGammaToLinear( vBoxBorder.xyz );
			vBoxBorder.a = saturate( vBoxBorder.a ) * BoxBorderCoverage( pos, BoxSize, CornerRadius, CornerRadiusV, BorderWidth, dOuter, PaddingBoxSdf( pos ) );
		}
		else
		{
			vBoxBorder = 0;
		}
	}

	if ( D_BACKGROUND_IMAGE == 1 )
	{
		float2 vOffset = BgPos.xy / bgSize;
		
		float2 vUV = -vOffset + ( ( i.vTexCoord.xy ) * ( BoxSize / bgSize ) );

		vUV = RotateTexCoord( vUV, BgAngle );

		float4 vImage;

		vImage = g_tColor.SampleBias( Bindless::GetSampler( SamplerIndex ), vUV, -1.5 );

		// NoRepeat (3) clips both axes.
		if ( BgRepeat != 0 && BgRepeat != 4 )
		{
			if ( BgRepeat != 1 )
			{
				if( vUV.x < 0 || vUV.x > 1 ) vImage = 0;
			}

			if ( BgRepeat != 2 )
			{
				if( vUV.y < 0 || vUV.y > 1 ) vImage = 0;
			}
		}
		
		#if ( D_BLENDMODE == 3 )
			// Premultiplied texture, premultiplied in sRGB space
			vImage = UIPremultipliedTexel( vImage );
			vImage.rgb *= bgTint.rgb;
			vImage *= bgTint.a;
		#else
			vImage.xyz = SrgbGammaToLinear( vImage.xyz );
			vImage *= bgTint;
		#endif

		// Normalize the image's contribution by the combined alpha to composite straight colors.
		float flOverAlpha = vImage.a + vBox.a * ( 1 - vImage.a );
		vBox.rgb = lerp( vBox.rgb, vImage.rgb, flOverAlpha > 0 ? vImage.a / flOverAlpha : 0 );
		vBox.a = flOverAlpha;
	}
	
	o.vColor = vBox;

	if ( D_BORDER_IMAGE == 1 || HasBorder == 1 )
	{
		o.vColor = AlphaBlend( vBoxBorder, o.vColor );
	}

	float edge = SdfCoverage( dOuter );
	o.vColor.a *= edge;

	// Premultiplied content already sits in the target's space, see ui/gamma.hlsl
	#if ( D_BLENDMODE == 3 )
		o.vColor = UI_ApplyLighting( i.vPositionPs, o.vColor );
		o.vColor = UI_ApplyClip( o.vColor, true );
		return o;
	#else
		return UI_CommonProcessing_Post( i, o, edge );
	#endif
}

