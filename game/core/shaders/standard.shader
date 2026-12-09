// ShaderAliases maps complex, simple and generic materials here. Packing selects their texture layouts and
// shading conventions.
import sbox.surface.v1;

[Features( FeatureSet.Sbox ), VertexLayout( VertexLayout.Standard ), StreamWhen( Stream.SecondaryUv, SecondaryUv ), StreamWhen( Stream.VertexPaintTint, PaintVertexColors ), ShaderFlag( "NeedsLightProbe" )]
public struct Standard : ISurface
{
	// Occlusion, metalness, self-illumination and transmission use complex.shader's trilinear wrap sampler.
	[Sampler( Filter.Trilinear, Address.Wrap )] SamplerState g_StandardTrilinear;
	// Generic materials use the native default sampler for every texture.
	[Sampler( Filter.Anisotropic, Address.Wrap )] SamplerState g_StandardDefault;

	// Compiled texture packing: 0 complex, 1 simple, 2 generic.
	[Source( "Shader: complex simple generic" ), Range( 0, 2 )] int Packing;

	[Group( "Translucent" ), Feature( "F_ALPHA_TEST" ), AlphaTest] bool UseAlphaTest;
	[Group( "Translucent" ), Feature( "F_TRANSLUCENT" ), Blend( BlendMode.Alpha )] bool UseTranslucent;
	[Group( "Translucent" ), Feature( "F_ADDITIVE_BLEND" ), Blend( BlendMode.Additive )] bool UseAdditiveBlend;
	[Group( "Color" ), Feature( "F_TINT_MASK" )] bool UseTintMask;
	// Anisotropic gloss stores U and V roughness in their own texture and only the normal in the normal map's RG
	[Group( "PBR" ), Feature( "F_ANISOTROPIC_GLOSS" )] bool UseAnisotropicGloss;
	[Group( "Normal" ), Feature( "F_SCALE_NORMAL_MAP" )] bool UseNormalMapScale;
	[Group( "PBR" ), Feature( "F_SELF_ILLUM" )] bool UseSelfIllum;
	[Group( "Detail Texture" ), Feature( "F_DETAIL_TEXTURE" ), Options( "None | Mod2X | Overlay | Normals | Overlay and Normals" ), Range( 0, 4 )] int DetailMode;
	[Group( "PBR" ), Feature( "F_METALNESS_TEXTURE" )] bool UseMetalnessTexture;
	// Streams the mesh's second uv set, which the detail texture, its mask, occlusion, tint mask and self-illumination can read
	[Group( "Secondary UV" ), Feature( "F_SECONDARY_UV" )] bool SecondaryUv;
	[Group( "PBR" ), Feature( "F_TRANSMISSIVE_BACKFACE_NDOTL" )] bool UseBackfaceTransmission;
	[Group( "Rendering" ), Feature( "F_RENDER_BACKFACES" ), TwoSided] bool RenderBackfaces;

	// Complex and simple materials always enable specular.
	[Source( "F_AMBIENT_OCCLUSION_TEXTURE" )] bool UseAmbientOcclusionTexture;
	[Source( "F_SPECULAR" )] bool UseSpecular;
	[Source( "F_UNLIT" ), Specialize] bool UseUnlit;

	// Retain these fields for material compatibility.
	[Source( "F_PARALLAX_OCCLUSION" ), Range( 0, 0 )] int ParallaxOcclusion;
	[Source( "F_RETRO_REFLECTIVE" ), Range( 0, 0 )] int RetroReflective;
	[Source( "F_CLOTH_SHADING" ), Range( 0, 0 )] int ClothShading;
	[Source( "F_USE_BENT_NORMALS" ), Range( 0, 0 )] int BentNormals;
	[Source( "F_ENABLE_NORMAL_SELF_SHADOW" ), Range( 0, 0 )] int NormalSelfShadow;
	[Source( "F_DIFFUSE_WRAP" ), Range( 0, 0 )] int DiffuseWrap;
	[Source( "F_WRINKLE" ), Range( 0, 0 )] int Wrinkle;
	[Source( "F_PAINT_VERTEX_COLORS" ), Range( 0, 0 )] int PaintVertexColors;

	[When( "DetailMode" ), ShowIf( "DetailMode == 1 || DetailMode == 2 || DetailMode == 4" ), Input( Inputs.Detail, "Detail Texture", 80, 10 ), Process( Inputs.Detail, ImageOp.Mod2XCenter ), Suffix( Inputs.Detail, "_detail" ), InputDefault( Inputs.Detail, 1.0, 1.0, 1.0, 1.0 ),
		Channel( Mask.RGB, Inputs.Detail )] Texture2D Detail;
	[When( "DetailMode" ), ShowIf( "DetailMode >= 3" ), Input( Inputs.NormalDetail, "Detail Texture", 80, 10 ), Process( Inputs.NormalDetail, ImageOp.NormalizeNormals ), Suffix( Inputs.NormalDetail, "_normal" ), InputDefault( Inputs.NormalDetail, 0.5, 0.5, 1.0 ),
		Pack( TextureFormat.ATI2N ), Channel( Mask.RG, ChannelOp.HemiOctIsoRoughness, Inputs.NormalDetail )] Texture2D NormalDetail;
	Texture2D DetailMask;
	[Group( "Detail Texture", 80, 20 ), Range( 0, 1 ), ShowIf( "DetailMode != 0" )] float DetailBlendFactor = 1;
	[Group( "Detail Texture", 80, 50 ), Range( 0, 1 ), ShowIf( "DetailMode != 0" )] float DetailBlendToFull;
	[Group( "Detail Texture", 80, 15 ), Range( 0, 1 ), ShowIf( "DetailMode >= 3" )] float DetailNormalStrength = 1;
	[Group( "Detail Texture", 80, 30 ), ShowIf( "DetailMode != 0" )] float2 DetailTexCoordScale = float2( 1, 1 );
	[Group( "Detail Texture", 80, 35 ), Range( 0, 360 ), ShowIf( "DetailMode != 0" )] float DetailTexCoordRotation;
	[Group( "Detail Texture", 80, 40 ), Range( -1, 1 ), ShowIf( "DetailMode != 0" )] float2 DetailTexCoordOffset;

	// Which textures read the second uv set where it's streamed; complex.shader's groups, verbatim
	[Group( "Detail Texture, 170" ), ShowIf( "SecondaryUv != 0 && DetailMode != 0" )] bool UseSecondaryUvForDetailTexture = true;
	[Group( "Detail Texture" ), Order( 180 ), ShowIf( "SecondaryUv != 0 && DetailMode != 0" )] bool UseSecondaryUvForDetailMask = true;
	[Group( "Ambient Occlusion" ), Order( 100 ), ShowIf( "SecondaryUv != 0" )] bool UseSecondaryUvForAmbientOcclusion = true;
	[Group( "Color" ), Order( 101 ), ShowIf( "SecondaryUv != 0 && UseTintMask != 0" )] bool UseSecondaryUvForTintMask;
	[Group( "Self Illum" ), Order( 100 ), ShowIf( "SecondaryUv != 0 && UseSelfIllum != 0" )] bool UseSecondaryUvForSelfIllum;

	[Opacity] Texture2D Color;
	Texture2D TintMask;
	[Group( "Color", 10, 20 ), Color] float3 ColorTint = float3( 1, 1, 1 );
	[Group( "Color", 10, 30 ), Range( 0, 1 )] float ModelTintAmount = 1;
	[Group( "Fade", 400, 10 ), Range( 1, 16 )] float FadeExponent = 1;

	[Group( "Texture Coordinates", 80, 10 ), Range( 0, 100 )] float2 TexCoordScale = float2( 1, 1 );
	[Group( "Texture Coordinates" ), Order( 20 ), Range( -1, 1 )] float2 TexCoordOffset;
	[Group( "Texture Coordinates" ), Order( 30 ), Range( -10, 10 )] float2 TexCoordScrollSpeed;

	// Normal and roughness: complex and simple pack a hemi-octahedral normal and roughness, generic a DXT5 normal
	Texture2D Normal;
	[Group( "Normal" ), Range( 0, 1 )] float NormalMapScaleFactor = 1;
	[Range( 0, 10 )] float BumpStrength = 1;
	// complex with anisotropic gloss: the roughness along u and v in rg (AnisoRoughness_RG), as its own BC5 texture
	Texture2D AnisoGloss;
	[Group( "Roughness" ), Range( 0, 2 )] float RoughnessScaleFactor = 1;

	[Group( "Metalness", 27, 20 ), Range( 0, 1 ), ShowIf( "UseMetalnessTexture == 0" )] float Metalness;
	[Source( "g_tMetalness" )] Texture2D MetalnessMap;

	// generic's specular: roughness from the anisotropic texture, metalness from the metalness/reflectance texture's red
	Texture2D Roughness;
	float2 GlossinessRange = float2( 0, 1 );
	Texture2D MetalnessReflectanceFresnel;
	float2 MetalnessRange = float2( 0, 1 );

	Texture2D AmbientOcclusion;
	[Group( "Ambient Occlusion" ), Order( 20 ), Range( 0, 1 )] float AmbientOcclusionDirectDiffuse;
	[Group( "Ambient Occlusion" ), Order( 30 ), Range( 0, 1 )] float AmbientOcclusionDirectSpecular;

	[Group( "Translucent" ), Range( 0.01, 0.99 ), ShowIf( "UseAlphaTest != 0" )] float AlphaTestReference = 0.5;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "UseAlphaTest != 0" )] float AntiAliasedEdgeStrength = 1;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "UseTranslucent != 0" )] float OpacityScale = 1;

	[Group( "Fog", 300 )] bool FogEnabled = true;

	// Self-illumination: complex reads its mask as sRGB colour, generic as a linear mask
	[Srgb] Texture2D SelfIllumMask;
	[Source( "g_tSelfIllumMask" )] Texture2D SelfIllumMaskLinear;
	[Group( "Self Illum" ), Order( 20 ), Color, ShowIf( "UseSelfIllum != 0" )] float3 SelfIllumTint = float3( 1, 1, 1 );
	[Group( "Self Illum" ), Range( -10, 10 ), ShowIf( "UseSelfIllum != 0" )] float SelfIllumBrightness;
	[Group( "Self Illum" ), Order( 30 ), Range( 0, 16 ), ShowIf( "UseSelfIllum != 0" )] float SelfIllumScale = 1;
	[Group( "Self Illum" ), Order( 35 ), ShowIf( "UseSelfIllum != 0" )] float2 SelfIllumOffset;
	[Group( "Self Illum" ), Order( 40 ), Range( -10, 10 ), ShowIf( "UseSelfIllum != 0" )] float2 SelfIllumScrollSpeed;
	[Group( "Self Illum" ), Order( 50 ), Range( 0, 1 ), ShowIf( "UseSelfIllum != 0" )] float SelfIllumAlbedoFactor = 1;

	[ShowIf( "UseBackfaceTransmission != 0" ), Input( Inputs.TransmissiveColor, "Transmission" ), Channel( Mask.RGB, Inputs.TransmissiveColor )] Texture2D TransmissiveColor;

	/// vr_detail_texture.fxc's CalculateDetailTextureCoordinates: the detail uv from the mesh's, scaled, rotated and offset.
	float2 DetailUv( float2 uv )
	{
		float a = DetailTexCoordRotation * 3.14159265359 / 180.0;
		float c = cos( a );
		float s = sin( a );
		float4 xform = DetailTexCoordScale.xxyy * float4( c, -s, s, c );
		float2 offset = -0.5 * DetailTexCoordScale * float2( c - s, s + c ) + DetailTexCoordOffset + 0.5;
		return float2( dot( xform.xy, uv ), dot( xform.zw, uv ) ) + offset;
	}

	/// vr_common.fxc's GetUVDefault1 and 2: the second uv set where it's streamed and the texture's control picks it, else the first.
	float2 UvOrSecondary( bool useSecondary, float2 first, float2 second )
	{
		return SecondaryUv && useSecondary ? second : first;
	}

	/// vr_common.fxc's DecodeHemiOctahedronNormal: a tangent-space normal from a hemi-octahedral texel's rg.
	static float3 HemiOctahedron( float2 rg )
	{
		float2 d = float2( rg.x + rg.y - 1.00392163, rg.x - rg.y );
		return normalize( float3( d, 1.0 - abs( d.x ) - abs( d.y ) ) );
	}

	/// vr_detail_texture.fxc's PhotoshopOverlay.
	static float3 Overlay( float3 albedo, float3 detail, float mask )
	{
		detail *= 1.992156862745098 * 0.5;
		float3 gamma = pow( albedo, 1.0 / 2.2 );
		float3 screen = 1.0 - 2.0 * ( ( 1.0 - gamma ) * ( 1.0 - detail ) );
		float3 multiply = 2.0 * gamma * detail;
		float3 overlay = lerp( screen, multiply, step( gamma, float3( 0.5, 0.5, 0.5 ) ) );
		return lerp( albedo, pow( overlay, 2.2 ), mask );
	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		if ( Packing == 2 )
		{
			Generic( i, o );
			return;
		}

		// The vertex stage's work (vr_shared_standard_vs_code.fxc): uv scale, offset and scroll; object tint and fade
		float2 uv = i.Uv * TexCoordScale + TexCoordOffset + TexCoordScrollSpeed * i.Time;
		float3 tint = lerp( float3( 1, 1, 1 ), i.VertexTint.rgb, ModelTintAmount ) * SrgbGammaToLinear( ColorTint );
		float fade = pow( i.VertexTint.a, FadeExponent );

		float4 color = i.Sample( Color, uv );

		o.Opacity = UseAlphaTest ? color.a * fade : fade;
		if ( UseTranslucent ) o.Opacity = fade * color.a * OpacityScale;
		o.Additive = UseAdditiveBlend;
		o.Fog = FogEnabled;
		o.AlphaTestReference = AlphaTestReference;
		o.AntiAliasedEdgeStrength = AntiAliasedEdgeStrength;
		o.OpacityUvScale = TexCoordScale;

		float3 albedo = color.rgb * tint;
		if ( UseTintMask ) albedo = lerp( color.rgb, color.rgb * tint, i.Sample( TintMask, UvOrSecondary( UseSecondaryUvForTintMask, uv, i.Uv2 ) ).r );

		if ( UseSelfIllum )
		{
			float2 selfIllumUv = SelfIllumOffset + UvOrSecondary( UseSecondaryUvForSelfIllum, uv, i.Uv2 ) + frac( i.Time * SelfIllumScrollSpeed );
			float3 scaled = pow( 2.0, SelfIllumBrightness ).xxx * saturate( SelfIllumScale ) * SrgbGammaToLinear( SelfIllumTint );
			float3 emission = i.Sample( SelfIllumMask, selfIllumUv, g_StandardTrilinear ).rgb * scaled;
			o.Emission = lerp( emission, emission * albedo, SelfIllumAlbedoFactor );
		}

		// Occlusion: its own texture; simple's is the colour's alpha unless that holds metalness
		if ( Packing == 1 && !UseMetalnessTexture ) o.AmbientOcclusion = color.a;
		else o.AmbientOcclusion = i.Sample( AmbientOcclusion, UvOrSecondary( UseSecondaryUvForAmbientOcclusion, uv, i.Uv2 ), g_StandardTrilinear ).r;

		// Simple materials use the combiner defaults for direct occlusion.
		if ( Packing == 0 )
		{
			o.AmbientOcclusionDirectDiffuse = AmbientOcclusionDirectDiffuse;
			o.AmbientOcclusionDirectSpecular = AmbientOcclusionDirectSpecular;
		}

		// Cloth takes precedence over textured metalness in complex materials. When alpha holds opacity,
		// metalness comes from the metalness texture's green channel.
		o.Metalness = Metalness;
		if ( UseMetalnessTexture && ClothShading == 0 ) o.Metalness = UseAlphaTest || UseTranslucent ? i.Sample( MetalnessMap, uv, g_StandardTrilinear ).g : color.a;

		float detailMask = 0;
		if ( DetailMode != 0 ) detailMask = max( i.Sample( DetailMask, UvOrSecondary( UseSecondaryUvForDetailMask, uv, i.Uv2 ) ).r, DetailBlendToFull ) * DetailBlendFactor;

		// Anisotropic gloss stores U and V roughness in AnisoGloss.rg. Isotropic lighting uses their mean.
		float4 normal = i.Sample( Normal, uv );
		float3 normalTs = HemiOctahedron( normal.rg );
		o.Roughness = pow( normal.b, RoughnessScaleFactor );
		if ( UseAnisotropicGloss )
		{
			float2 gloss = pow( i.Sample( AnisoGloss, uv ).rg, RoughnessScaleFactor );
			o.Roughness = 0.5 * ( gloss.x + gloss.y );
		}
		if ( UseNormalMapScale ) normalTs = normalize( lerp( float3( 0, 0, 1 ), normalTs, NormalMapScaleFactor ) );

		float2 detailUv = DetailUv( UvOrSecondary( UseSecondaryUvForDetailTexture, i.Uv, i.Uv2 ) );
		if ( DetailMode == 3 || DetailMode == 4 )
		{
			// vr_detail_texture.fxc's ApplyDetailNormal
			float3 detailTs = HemiOctahedron( i.Sample( NormalDetail, detailUv ).rg );
			detailTs = float3( 0, 0, 1 - DetailNormalStrength ) + DetailNormalStrength * detailTs;
			detailTs = lerp( float3( 0, 0, 1 ), detailTs, detailMask );
			normalTs *= detailTs.z;
			normalTs.xy += normalTs.z * detailTs.xy;
			normalTs = normalize( normalTs );
		}

		o.Normal = TransformNormal( normalTs, i.Normal, i.TangentU, i.TangentV );

		if ( DetailMode == 1 || DetailMode == 2 || DetailMode == 4 )
		{
			float3 detail = i.Sample( Detail, detailUv ).rgb;
			if ( DetailMode == 1 ) albedo *= lerp( float3( 1, 1, 1 ), 1.992156862745098 * detail, detailMask );
			else albedo = Overlay( albedo, detail, detailMask );
		}

		o.Albedo = albedo;

		// Back-face transmission: the transmissive colour by the vertex tint, lit from behind
		if ( UseBackfaceTransmission )
		{
			o.Transmission = i.Sample( TransmissiveColor, uv, g_StandardTrilinear ).rgb * tint;
			o.BackfaceTransmission = true;
		}

		o.Unlit = UseUnlit;
	}

	/// Generic materials sample every texture at the mesh UV with g_sDefault. Self-illumination removes the
	/// masked share of both diffuse and specular lighting.
	void Generic( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv, g_StandardDefault );
		float3 albedo = color.rgb;

		float tintMask = UseTintMask ? i.Sample( TintMask, i.Uv, g_StandardDefault ).g : 1.0;
		albedo = lerp( albedo, albedo * ColorTint * i.VertexTint.rgb, tintMask );

		// Generic DXT5 normals store X in alpha and Y in green. Compensate for the combiner's Y flip.
		float3 normalTs = ComputeNormalFromRGTexture( i.Sample( Normal, i.Uv, g_StandardDefault ).ag );
		normalTs.y = -normalTs.y;
		normalTs.xy *= BumpStrength;
		normalTs = normalize( normalTs );
		o.Normal = TransformNormal( normalTs, i.Normal, i.TangentU, i.TangentV );

		o.Roughness = 0;
		o.Metalness = 0;
		o.SpecularScale = 0;
		if ( UseSpecular )
		{
			float4 rough = i.Sample( Roughness, i.Uv, g_StandardDefault );
			float2 scaleBias = float2( max( 1.0 - GlossinessRange.x, 1.0 - GlossinessRange.y ) - ( 1.0 - GlossinessRange.y ), 1.0 - GlossinessRange.y );
			o.Roughness = min( 1.0, ( rough.b + rough.a ) * 0.5 * scaleBias.x + scaleBias.y + ( rough.r + rough.g ) * 0.5 );
			float metalness = i.Sample( MetalnessReflectanceFresnel, i.Uv, g_StandardDefault ).r;
			o.Metalness = metalness * ( max( MetalnessRange.x, MetalnessRange.y ) - MetalnessRange.x ) + MetalnessRange.x;
			o.SpecularScale = 1;
		}
		else
		{
			o.Specular = false;
		}

		// Generic alpha testing uses a hard coverage cut at the material cutoff.
		o.Opacity = i.VertexTint.a;
		if ( UseTranslucent ) o.Opacity *= color.a * OpacityScale;
		if ( UseAlphaTest ) o.Coverage = color.a < AlphaTestReference ? 0.0 : 1.0;
		o.Additive = UseAdditiveBlend;
		o.Fog = FogEnabled;

		// Self-illumination: the albedo lit by the mask (green), taken off the diffuse and specular colours there
		if ( UseSelfIllum )
		{
			float mask = i.Sample( SelfIllumMaskLinear, i.Uv, g_StandardDefault ).g;
			o.Emission = SelfIllumScale * SelfIllumTint * albedo * mask;
			o.DiffuseScale = 1.0 - mask;
			o.SpecularScale *= 1.0 - mask;
		}

		o.Unlit = UseUnlit;
		o.Albedo = albedo;
	}
}
