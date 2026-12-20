// copytexture: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: Description = "Copy texture";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/math.slangh"

struct VS_INPUT
{
	float3 vPositionSs : POSITION < Semantic( PosXyz ); >;
	float2 vTexCoords : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct PS_INPUT
{
	float2 vTexCoords				: TEXCOORD0;

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } } // the pixel stage's name for it
};

[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i )
{
	PS_INPUT o;

	o.vPositionPs.xyzw = float4( i.vPositionSs, 1.0 );
	o.vTexCoords.xy = i.vTexCoords.xy;
	return o;
}


// Moves the scene in and out of a gamma-space UI target on float render targets, see CManagedRenderPipeline::OnUIHook.
// 1: write the source sRGB-encoded with zero coverage. 2: decode the source back over the target where it has coverage.

// Composite over earlier cameras using premultiplied alpha when this camera preserves colour.

#if ( D_MSAA_COLOR )
	Texture2DMS< float4 > g_tCopyColor < Attribute( "CustomTexture1" ); SrgbRead( false ); >;
#elif !( D_MSAA )
	#if ( D_VOLUME_TEXTURE )
		Texture3D g_tCopyColor < Attribute( "CustomTexture1" ); SrgbRead( false ); >;
	#else
		Texture2D g_tCopyColor < Attribute( "CustomTexture1" ); SrgbRead( false ); >;
	#endif
#else
	Texture2DMS< float > g_tCopyColor < Attribute( "CustomTexture1" ); SrgbRead( false ); >;
#endif

RenderState( ColorWriteEnable0, RGBA );
RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );

#if ( D_SRGB_TRANSFER == 2 )
	// Alpha stores UI coverage over the destination.
	RenderState( BlendEnable, true );
	RenderState( SrcBlend, ONE );
	RenderState( DstBlend, ZERO );
	RenderState( SrcBlendAlpha, ONE );
	RenderState( DstBlendAlpha, INV_SRC_ALPHA );
#elif ( D_OVER )
	RenderState( BlendEnable, true );
	RenderState( SrcBlend, ONE );
	RenderState( DstBlend, INV_SRC_ALPHA );
	RenderState( SrcBlendAlpha, ONE );
	RenderState( DstBlendAlpha, INV_SRC_ALPHA );
#else
	RenderState( BlendEnable, false );
#endif

float4 g_vColorTint < Attribute( "ColorTint" ); Default4( 1.0, 1.0, 1.0, 1.0 ); >;
bool FlipX < Attribute( "FlipX" );>;
bool FlipY < Attribute( "FlipY" );>;

float g_flTexCoordW < Attribute( "VolumeSliceTexCoord" ); Default( 0.0f ); >;
float2 SrcViewportOffset < Attribute( "SrcViewportOffset" ); Default2( 0.0f, 0.0f ); >;
// The source rectangle a 2D copy reads across the viewport, in UV: scaled, then offset (a negative scale mirrors it)
float4 g_vSourceUvScaleBias < Attribute( "SourceUvScaleBias" ); Default4( 1.0f, 1.0f, 0.0f, 0.0f ); >;

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	DynamicCombo( D_VOLUME_TEXTURE, 0..1, Sys( ALL ) );
	DynamicCombo( D_CHANNEL_CHOICE, 0..1, Sys( ALL ) );
	DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );
	DynamicCombo( D_MSAA_COLOR, 0..1, Sys( ALL ) ); // A multisampled colour source, reads its first sample
	DynamicCombo( D_SRGB_TRANSFER, 0..3, Sys( ALL ) );
	DynamicCombo( D_OVER, 0..1, Sys( ALL ) );

	PS_OUTPUT o;

	float2 vScreenUv = CalculateViewportUv( i.vPositionSs.xy );

	if ( FlipX ) i.vTexCoords.x = 1 - i.vTexCoords.x;
	if ( FlipY ) i.vTexCoords.y = 1 - i.vTexCoords.y;

	float4 vColorOutput = 0;

	{
		#if ( D_MSAA_COLOR )
		{
			vColorOutput = g_tCopyColor.Load( int2( i.vPositionSs.xy + SrcViewportOffset ), 0 );
		}
		#elif !( D_MSAA )
		{
			#if ( D_VOLUME_TEXTURE )
			{
				vColorOutput.rgba = g_tCopyColor.Sample( g_sPointWrap, float3( i.vTexCoords.xy, g_flTexCoordW ).xyz );
			}
			#else
			{
				vColorOutput.rgba = g_tCopyColor.Sample( g_sPointWrap, i.vTexCoords.xy * g_vSourceUvScaleBias.xy + g_vSourceUvScaleBias.zw );
			}
			#endif
		}
		#else
		{
			float2 uv = (i.vPositionSs.xy + SrcViewportOffset).xy;

			if ( FlipX ) uv.x = 1 - uv.x;
			if ( FlipY ) uv.y = 1 - uv.y;

			// The Hi-Z MSAA blit reads sample zero at pixel coordinates.
			vColorOutput.rgba = g_tCopyColor.Load( uv, 0 );
		}
		#endif // D_MSAA

		#if ( D_SRGB_TRANSFER != 3 )
			vColorOutput.rgb *= g_vColorTint.rgb;
		#endif
	}

	#if ( D_SRGB_TRANSFER == 1 && D_OVER )
		// Encode straight colour before premultiplying so blending happens in the target's gamma space.
		float flCoverage = saturate( vColorOutput.a );
		vColorOutput.rgb = flCoverage > 0.0 ? SrgbLinearToGamma( vColorOutput.rgb / flCoverage ) * flCoverage : 0.0;
		vColorOutput.a = flCoverage;
	#elif ( D_SRGB_TRANSFER == 1 )
		vColorOutput = float4( SrgbLinearToGamma( vColorOutput.rgb ), 1.0 );
	#elif ( D_SRGB_TRANSFER == 2 )
		clip( vColorOutput.a > 0.0 ? 1.0 : -1.0 );
		vColorOutput.rgb = SrgbGammaToLinear( vColorOutput.rgb );
	#elif ( D_SRGB_TRANSFER == 3 )
		// An HDR window's present: its gamma-encoded colour, past 1.0 where the frame was, decoded and put at paper white in
		// scRGB (the tint: paper white over 80 nits)
		vColorOutput = float4( SrgbGammaToLinear( max( vColorOutput.rgb, 0.0 ) ) * g_vColorTint.rgb, 1.0 );
	#endif

	o.vColor.rgba = vColorOutput.rgba;
	return o;
}

