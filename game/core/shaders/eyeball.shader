// eyeball: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = false;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "Eyeballs";
// HEADER: Version = 22;

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );
Mode( ToolsShadingComplexity, "tools_shading_complexity.shader" );

Feature( F_SPECULAR_CUBE_MAP, 0..2( 0 = "None", 1 = "In-game Cube Map", 2 = "Artist Cube Map" ), "Specular" );

Feature( F_SELF_ILLUM, 0..1, "Self Illum" );

// The material editor's view of the shader (docs/reference/borealis-standalone-modules.md, "Material editor")
#if MATERIAL_INPUTS
float2 g_vTexCoordScale < Default2( 1, 1 ); Range2( 0, 0, 100, 100 ); UiGroup( "Texture Coordinates,80/10" ); >;
float2 g_vTexCoordOffset < Default2( 0, 0 ); Range2( -1, -1, 1, 1 ); UiGroup( "Texture Coordinates/20" ); >;
float2 g_vTexCoordScrollSpeed < Default2( 0, 0 ); Range2( -10, -10, 10, 10 ); UiGroup( "Texture Coordinates/30" ); >;
float3 g_vColorTint < UiType( Color ); Default3( 1, 1, 1 ); UiGroup( "Color,10/20" ); >;
float g_flModelTintAmount < Default( 1 ); Range( 0, 1 ); UiGroup( "Color,10/30" ); >;
float g_flFadeExponent < Default( 1 ); Range( 1, 16 ); UiGroup( "Fade,400/10" ); >;
float2 g_vReflectanceRange < Default2( 0, 1 ); Range2( 0, 0, 1, 1 ); UiGroup( "Lighting,30/Reflectance/20" ); >;
float g_flCorneaScleraBumpStrength < Default( 1 ); Range( 0, 2 ); UiGroup( "Normal" ); >;
float g_flIrisBumpStrength < Default( 1 ); Range( 0, 2 ); UiGroup( "Iris,30" ); >;
float g_flParallaxStrength < Default( 0.05 ); Range( 0, 0.2 ); UiGroup( "Iris,30" ); >;
float2 g_vIrisAutoexposureRange < Default2( 0, 0 ); Range2( 0, 0, 1, 1 ); UiGroup( "Iris,30" ); >;
float g_flScleraDiffuseWrap < Default( 0.3 ); Range( 0, 1 ); UiGroup( "Normal/21" ); >;
float g_flScleraDiffuseExponent < Default( 1.5 ); Range( 1, 2 ); UiGroup( "Normal/22" ); >;
float g_flOcclusionWidth < Default( 3 ); Range( 0.1, 5 ); UiGroup( "Occlusion/20" ); >;
float g_flOcclusionStrength < Default( 0.75 ); Range( 0, 1 ); UiGroup( "Occlusion/30" ); >;
bool g_bFogEnabled < Default( 1 ); UiGroup( "Fog,300" ); >;
float3 g_vSelfIllumTint < UiType( Color ); Default3( 1, 1, 1 ); UiGroup( "Self Illum" ); ActiveIf( F_SELF_ILLUM != 0 ); >;
float g_flSelfIllumBrightness < Default( 0 ); Range( -10, 10 ); UiGroup( "Self Illum" ); ActiveIf( F_SELF_ILLUM != 0 ); >;
float g_flSelfIllumAlbedoFactor < Default( 1 ); Range( 0, 1 ); UiGroup( "Self Illum" ); ActiveIf( F_SELF_ILLUM != 0 ); >;
BoolAttribute( NeedsLightProbe, true );
#endif

#define S_SUBSURFACE_SCATTERING SUBSURFACE_SCATTERING_WRAP
#define S_SPECULAR 1

#include "sbox/system.slangh" // Keep first in COMMON.
#include "sbox/shading.slangh"

struct VS_INPUT
{
	#include "sbox/standard_vertex_input.slangh"
};

struct PS_INPUT
{
	#include "sbox/standard_pixel_input.slangh"
	
	float2 vOcclusionUV : TEXCOORD15;
};

#include "sbox/standard_vertex_processing.slangh"

float4x4 g_vEyeOcclusionViewProj < Attribute("EyeOcclusionViewProj"); >;

[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i )
{
	PS_INPUT o = VS_SharedStandardProcessing( i );
	
	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );

	float3 vPositionWs = mul( matObjectToWorld, float4( i.vPositionOs.xyz, 1.0 ) );

	float4 vOcclusionCs = mul( g_vEyeOcclusionViewProj, float4( vPositionWs.xyz, 1 ) );
	o.vOcclusionUV.xy = ( vOcclusionCs.xy ) * float2( 0.5, -0.5 ) + float2( 0.5, 0.5 );

	return VS_CommonProcessing_Post( o );
}


#include "sbox/final_combiner.slangh"
#include "sbox/classes/fog.slangh"

#pragma warning( disable : 4121 ) // X4121: gradient operations in divergent flow control.


CreateInputTexture2D( TextureReflectance, Linear, 8, "", "_refl", "Lighting,30/Reflectance,10/10", Default3( 0.1, 0.1, 0.1 ) );
float2 g_vReflectanceRange < Default2( 0.0, 1.0 ); Range2( 0.0, 0.0, 1.0, 1.0 ); UiGroup( "Lighting,30/Reflectance/20" ); > ;

float3 g_vColorTint < UiType( Color ); Default3( 1.0, 1.0, 1.0 ); UiGroup( "Color,10/20" ); >;
CreateInputTexture2D( TextureColor, Srgb, 8, "", "_color", "Color/10", Default3( 1.0, 1.0, 1.0 ) );
CreateInputTexture2D( TextureTranslucency, Linear, 8, "", "_trans", "Translucent,15", Default3( 1.0, 1.0, 1.0 ) );

Texture2D g_tColor < Channel( RGB, Box( TextureColor ), Srgb );
							  Channel( A, Box( TextureReflectance ), Linear );
							  OutputFormat( BC7 ); SrgbRead( true ); >;

CreateInputTexture2D( TextureNormal, Linear, 8, "NormalizeNormals", "_normal", "Normal,20", Default3( 0.5, 0.5, 1.0 ) );
Texture2D g_tNormal < Channel( RGBA, HemiOctNormal( TextureNormal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;

//CreateInputTexture2D( TextureHeight, Linear, 8, "", "_height", "Height", Default3( 0.0, 0.0, 0.0 ) );
//Texture2D g_tHeight < Channel( RGB, Box( TextureHeight ), Linear ); OutputFormat( DXT1 ); SrgbRead( false ); > ;

CreateInputTexture2D( TextureIrisMask, Linear, 8, "", "_mask", "Iris,30/Mask,10", Default3( 0.0, 0.0, 0.0 ) );
Texture2D g_tIrisMask < Channel( R, Box( TextureIrisMask ), Linear ); OutputFormat( ATI1N ); SrgbRead( false ); >;

CreateInputTexture2D( IrisNormal, Linear, 8, "NormalizeNormals", "_normal", "Iris,30/Normal", Default3( 0.5, 0.5, 1.0 ) );
CreateInputTexture2D( IrisRoughness, Linear, 8, "Inverse", "_rough", "Iris,30/Roughness", Default3( 0.1, 0.1, 0.1 ) );
Texture2D g_tIris < Channel( RGBA, HemiOctAnisoRoughness( IrisNormal, IrisRoughness ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); > ;

float g_flCorneaScleraBumpStrength < Default( 1.0 ); Range( 0.0, 2.0 ); UiGroup( "Normal" ); >;
float g_flIrisBumpStrength < Default( 1.0 ); Range( 0.0, 2.0 ); UiGroup( "Iris,30" ); >;
float g_flParallaxStrength < Default( 0.05 ); Range( 0.0, 0.2 ); UiGroup( "Iris,30" ); >;
float2 g_vIrisAutoexposureRange < Default2( 0.0, 0.0 ); Range2( 0.0, 0.0, 1.0, 1.0 ); UiGroup( "Iris,30" ); >;

float g_flScleraDiffuseWrap < Default( 0.3 ); Range( 0.0, 1.0 ); UiGroup( "Normal/21" ); >;
float g_flScleraDiffuseExponent < Default( 1.5 ); Range( 1.0, 2.0 ); UiGroup( "Normal/22" ); >;

CreateInputTexture2D( TextureSelfIllumMask, Srgb, 8, "", "_selfillum", "Self Illum,60", Default3( 0.0, 0.0, 0.0 ) );
Texture2D g_tSelfIllumMask < Channel( RGB, Box( TextureSelfIllumMask ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;

CreateInputTexture2D( TextureOcclusion, Linear, 8, "", "_color", "Occlusion/10", Default3( 1.0, 1.0, 1.0 ) );
Texture2D g_tOcclusion < Channel( RGB, Box( TextureOcclusion ), Linear ); OutputFormat( DXT1 ); SrgbRead( false ); >;

float g_flOcclusionWidth < Default( 3.0 ); Range( 0.1, 5.0 ); UiGroup( "Occlusion/20" ); >;
float g_flOcclusionStrength < Default( 0.75 ); Range( 0, 1 ); UiGroup( "Occlusion/30" ); >;

SamplerState g_sAnisoClamp <Filter( ANISOTROPIC ); MaxAniso( 8 ); AddressU( CLAMP ); AddressV( CLAMP ); >;

TextureAttribute( RepresentativeTexture, g_tColor );
BoolAttribute( SupportsMappingDimensions, true );

#if ( D_OPAQUE_FADE ) && ( !S_MODE_DEPTH )
	RenderState( AlphaToCoverageEnable, true );
#endif

#if ( S_SELF_ILLUM )
	float3 g_vSelfIllumTint < UiType( Color ); Default3( 1.0, 1.0, 1.0 ); UiGroup( "Self Illum" ); >;
	float g_flSelfIllumBrightness < Default( 0.0 ); Range( -10.0, 10.0 ); UiGroup( "Self Illum" ); >;
	float g_flSelfIllumAlbedoFactor < Default( 1.0 ); Range( 0.0, 1.0 ); UiGroup( "Self Illum" );  >;
#endif

float FetchReflectance( float2 vTextureCoords, float4 vColorTexel )
{
	float flReflectance = vColorTexel.a;
	float2 vReflectanceScaleAndBias = float2( max( g_vReflectanceRange.x, g_vReflectanceRange.y ) - g_vReflectanceRange.x, g_vReflectanceRange.x );
	flReflectance = ( flReflectance * vReflectanceScaleAndBias.x ) + vReflectanceScaleAndBias.y;
	return flReflectance;
}

struct PS_OUTPUT_EYE
{
	float4 vColor : SV_Target0;
};

#if !( S_MODE_DEPTH && !D_OPAQUE_FADE )
[shader( "pixel" )] PS_OUTPUT_EYE MainPs( PS_INPUT i )
{
	StaticCombo( S_SPECULAR_CUBE_MAP, F_SPECULAR_CUBE_MAP, Sys( ALL ) );
	StaticComboRule( Allow1( S_MODE_DEPTH, S_SPECULAR_CUBE_MAP ) );
	StaticCombo( S_SELF_ILLUM, F_SELF_ILLUM, Sys( ALL ) );
	StaticComboRule( Allow1( S_MODE_DEPTH, S_SELF_ILLUM ) );
	DynamicCombo( D_OPAQUE_FADE, 0..1, Sys( ALL ) );

	float3 vPositionWithOffsetWs = i.vPositionWithOffsetWs.xyz;
	float3 vPositionWs = i.vPositionWithOffsetWs.xyz + g_vHighPrecisionLightingOffsetWs.xyz;

	PS_OUTPUT_EYE o;
	
	float3 vCameraToPositionDirWs = CalculateCameraToPositionDirWs( vPositionWs.xyz );

	float3 vNormalWs = normalize( i.vNormalWs.xyz );

	float3 vTangentUWs = i.vTangentUWs.xyz;
	float3 vTangentVWs = i.vTangentVWs.xyz;

	float2 vTextureCoords = i.vTextureCoords.xy;

	float4 vCorneaScleraTexel = Tex2DS( g_tNormal, g_sAniso, vTextureCoords.xy );
	float3 vCorneaScleraNormalTs = DecodeHemiOctahedronNormal( vCorneaScleraTexel.ag );
	vCorneaScleraNormalTs.y = -vCorneaScleraNormalTs.y;
	vCorneaScleraNormalTs.xy *= g_flCorneaScleraBumpStrength;
	vCorneaScleraNormalTs.z = 1.0;
	vCorneaScleraNormalTs.xyz = normalize( vCorneaScleraNormalTs.xyz );

	float flIrisMask = Tex2DS( g_tIrisMask, g_sAniso, vTextureCoords.xy ).r;

	float2 vLowExposureUv = vTextureCoords.xy - ( vCorneaScleraNormalTs.xy * flIrisMask * g_vIrisAutoexposureRange.x );
	float2 vHighExposureUv = vTextureCoords.xy + ( vCorneaScleraNormalTs.xy * flIrisMask * g_vIrisAutoexposureRange.y );
	
	float2 vExposureUv = lerp( vHighExposureUv, vLowExposureUv, saturate( g_flToneMapScalarLinear * 0.4 ) );

	float flIrisParallaxMask = Tex2DS( g_tIrisMask, g_sAniso, vExposureUv.xy ).r;

	float3 vTangentViewVector = Vec3WsToTs( vCameraToPositionDirWs.xyz, vNormalWs.xyz, vTangentUWs.xyz, vTangentVWs.xyz );
	float2 vParallaxVector = ( ( vTangentViewVector.xy * flIrisParallaxMask * g_flParallaxStrength ));
	float2 vShiftedUv = vExposureUv.xy + vParallaxVector.xy;

	float3 vCorneaScleraNormalWs = Vec3TsToWsNormalized( vCorneaScleraNormalTs.xyz, vNormalWs.xyz, vTangentUWs.xyz, vTangentVWs.xyz );

	float3 vNormalTs = vCorneaScleraNormalTs;
	float4 vIrisNormalTs = Tex2DS( g_tIris, g_sAniso, vShiftedUv.xy );
	float3 vIrisNormalWs = float3( 0.0, 0.0, 1.0 );

	vNormalTs.xyz = DecodeHemiOctahedronNormal( vIrisNormalTs.ag );

	// The tools encode tangent-space Y pointing down.
	vNormalTs.y = -vNormalTs.y;
	vNormalTs.xy *= g_flIrisBumpStrength;
	vNormalTs.z = 1.0;
	vNormalTs.xyz = normalize( vNormalTs.xyz );

	vIrisNormalWs = Vec3TsToWsNormalized( vNormalTs.xyz, vNormalWs.xyz, vTangentUWs.xyz, vTangentVWs.xyz );

	float2 vCorneaScleraRoughness = float2( 0.05, 0.05 );
	float2 vIrisRoughness = vIrisNormalTs.rb;
	vCorneaScleraRoughness = AdjustRoughnessByGeometricNormal( vCorneaScleraRoughness.xy, vNormalWs.xyz );
	vIrisRoughness = AdjustRoughnessByGeometricNormal( vIrisRoughness.xy, vNormalWs.xyz );

	float4 vColorTexel = Tex2DS( g_tColor, g_sAniso, vShiftedUv.xy );
	float3 vAlbedo = vColorTexel.rgb * SrgbGammaToLinear( g_vColorTint.rgb ) * i.vVertexColor.rgb;

	#if ( S_MODE_DEPTH )
	{
		#if ( D_OPAQUE_FADE )
		{
			OpaqueFadeDepth( i.vVertexColor.a, i.vPositionSs.xy );
		}
		#endif

		PS_OUTPUT_EYE emptyOutput = {};
		return emptyOutput;
	}
	#else // Forward, ToolsVis
	{
		o.vColor.a = 1.0;

		float3 vIndirectDiffuse = float3( 0.0, 0.0, 0.0 );
		float3 vDiffuseNormalWs = vNormalWs.xyz;

		if ( ProbeLight::UsesProbes() )
		{
			float3 vIrradiance[6];
			SampleLightProbeVolume( vIrradiance, vPositionWs.xyz );
			vIndirectDiffuse.rgb = SampleIrradiance( vIrradiance, vDiffuseNormalWs.xyz );
		}

		float flCorneaScleraReflectance = 0.04;
		float flIrisReflectance = FetchReflectance( vTextureCoords.xy, vColorTexel.rgba );
		float flReflectance = lerp( flCorneaScleraReflectance, flIrisReflectance, flIrisMask );
		float flFresnelExponent = 5.0;

		FinalCombinerInput_t finalCombinerInput = PS_InitFinalCombiner();
		finalCombinerInput.vPositionWs =
			vPositionWs.xyz
			+ 0.1 * vNormalWs.xyz;
		finalCombinerInput.vPositionWithOffsetWs =
			vPositionWithOffsetWs.xyz
			+ 0.1 * vNormalWs.xyz;
		finalCombinerInput.vPositionSs = i.vPositionSs;
		finalCombinerInput.vNormalWs.xyz = vNormalWs.xyz;
		finalCombinerInput.vGeometricNormalWs = vNormalWs.xyz;
		finalCombinerInput.vTangentUWs.xyz = vTangentUWs.xyz;
		finalCombinerInput.vTangentVWs.xyz = vTangentVWs.xyz;
		finalCombinerInput.vRoughness.xy = vCorneaScleraRoughness.xy;
		finalCombinerInput.flFresnelExponent = flFresnelExponent;

		// Sample eye occlusion before lighting to shorten the sampler's live range.
		float flEyeOcclusion = Tex2DS( g_tOcclusion, g_sAnisoClamp, i.vOcclusionUV.xy ).r;
		flEyeOcclusion = pow( flEyeOcclusion, g_flOcclusionWidth ) * g_flOcclusionStrength + ( 1.0f - g_flOcclusionStrength );

		LightingTerms_t lightingTerms = InitLightingTerms();

		// Cornea/sclera lighting
		float4 vScleraDiffuseWrapParameters = float4( g_flScleraDiffuseWrap, g_flScleraDiffuseExponent, 1.0 / ( 1.0 + g_flScleraDiffuseWrap ), ( 1.0 + g_flScleraDiffuseExponent ) / ( 2.0 + 2.0 * g_flScleraDiffuseWrap ) );
		finalCombinerInput.vSSSWrapParameters = vScleraDiffuseWrapParameters.xyzw;
		finalCombinerInput.vNormalWs.xyz = vCorneaScleraNormalWs.xyz;
		finalCombinerInput.vSSSNormalWs.xyz = vNormalWs.xyz;
		finalCombinerInput.vRoughness.xy = vCorneaScleraRoughness.xy;
		finalCombinerInput.vSpecularColor = flCorneaScleraReflectance.xxx;
		ComputeDirectLighting( lightingTerms, finalCombinerInput );
		CalculateIndirectLighting( lightingTerms, finalCombinerInput );

		[branch] if ( flIrisMask > 0.0 )
		{
			// Iris lighting
			LightingTerms_t lightingTermsIris = InitLightingTerms();
			finalCombinerInput.vSSSWrapParameters = SUBSURFACE_SCATTERING_DEFAULT_WRAP_PARAMETERS;
			finalCombinerInput.vNormalWs.xyz = vIrisNormalWs.xyz;
			finalCombinerInput.vRoughness.xy = vIrisRoughness.xy;
			finalCombinerInput.vSpecularColor = flIrisReflectance.xxx;
			ComputeDirectLighting( lightingTermsIris, finalCombinerInput );
			CalculateIndirectLighting( lightingTermsIris, finalCombinerInput );

			lightingTerms.vDiffuse.rgb = lerp( lightingTerms.vDiffuse.rgb, lightingTermsIris.vDiffuse.rgb, flIrisMask );
			lightingTerms.vIndirectDiffuse.rgb = lerp( lightingTerms.vIndirectDiffuse.rgb, lightingTermsIris.vIndirectDiffuse.rgb, flIrisMask );
			lightingTerms.vSpecular.rgb += lightingTermsIris.vSpecular.rgb * flIrisMask;
			lightingTerms.vIndirectSpecular.rgb += lightingTermsIris.vIndirectSpecular.rgb * flIrisMask;
		}

		o.vColor.rgb = ( lightingTerms.vDiffuse.rgb + lightingTerms.vIndirectDiffuse.rgb ) * vAlbedo.rgb;

		#if ( S_SELF_ILLUM )
		{
			float3 vSelfIllumTintScaled = pow( 2, g_flSelfIllumBrightness ).xxx * SrgbGammaToLinear( g_vSelfIllumTint.xyz );
			o.vColor.rgb += Tex2DS( g_tSelfIllumMask, g_sAniso, vTextureCoords.xy ).rgb * vSelfIllumTintScaled.rgb * lerp( ( 1.0 ).xxx, vAlbedo.rgb, g_flSelfIllumAlbedoFactor );
		}
		#endif

		o.vColor.rgb += lightingTerms.vSpecular.rgb;
		o.vColor.rgb += lightingTerms.vIndirectSpecular.rgb; // Forward lighting applies Fresnel to indirect specular.
		
		o.vColor.rgb *= flEyeOcclusion;

		if( g_bFogEnabled )
		{
			o.vColor.rgb = Fog::Apply( vPositionWs.xyz, o.vColor.rgb );
		}

		o.vColor.rgb = ApplyVolumetricFog( o.vColor.rgb, vPositionWs.xyz, i.vPositionSs.xy );

		#if ( D_OPAQUE_FADE )
		{
			o.vColor.a = OpaqueFade( i.vVertexColor.a, i.vPositionSs.xyzw );
		}
		#endif

		if( ToolsVis::WantsToolsVis() )
		{
			ToolsVis toolVis = ToolsVis::Init( o.vColor.rgba, lightingTerms.vDiffuse.rgb, lightingTerms.vSpecular.rgb, lightingTerms.vIndirectDiffuse.rgb, lightingTerms.vIndirectSpecular.rgb, lightingTerms.vTransmissive.rgb );

			toolVis.HandleFullbright( o.vColor.rgba, vAlbedo.rgb, vPositionWs.xyz, vNormalWs.xyz );
			toolVis.HandleDiffuseLighting( o.vColor.rgba );
			toolVis.HandleSpecularLighting( o.vColor.rgba );
			toolVis.HandleTransmissiveLighting( o.vColor.rgba );
			toolVis.HandleLightingComplexity( o.vColor.rgba, finalCombinerInput.vPositionWs.xyz, finalCombinerInput.vPositionSs, finalCombinerInput.vNormalWs.xyz );

			toolVis.HandleAlbedo( o.vColor.rgba, vAlbedo.rgb );
			toolVis.HandleReflectivity( o.vColor.rgba, vAlbedo.rgb );
			toolVis.HandleRoughness( o.vColor.rgba, vCorneaScleraRoughness.xy );
			toolVis.HandleReflectance( o.vColor.rgba, flReflectance.xxx );

			toolVis.HandleNormalTs( o.vColor.rgba, vNormalTs.xyz );
			toolVis.HandleNormalWs( o.vColor.rgba, vNormalWs.xyz );
			toolVis.HandleTangentUWs( o.vColor.rgba, vTangentUWs.xyz );
			toolVis.HandleTangentVWs( o.vColor.rgba, vTangentVWs.xyz );

			toolVis.HandleGeometricRoughness( o.vColor.rgba, vNormalWs.xyz );
			toolVis.HandleEyeAndMouthMask( o.vColor.rgba, 1.0 );
		}
	}
	#endif
	return o;
}
#endif

