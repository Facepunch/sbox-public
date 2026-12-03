import sbox.surface.v1;



[Features( FeatureSet.None ), Subsurface( SubsurfaceModel.Preintegrated ), Transmissive, AmbientOcclusionColorBleed, TwoLobeSpecular, VertexLayout( VertexLayout.Sbox ),
	ShaderFlag( "SupportsMappingDimensions" ), ShaderFlagIf( "translucent", "UseTranslucent" ), ShaderFlagIf( "alphatest", "UseAlphaTest" ), ShaderFlag( "transmissive" ),
	AttributeExpression( "DoNotCastShadows", "DoNotCastShadows" )]
public struct Skin : ISurface
{
	// Combined masks wrap. The tint lookup and projected face occlusion clamp.
	[Sampler( Filter.Trilinear, Address.Wrap )] SamplerState g_SkinTrilinearWrap;
	[Sampler( Filter.Trilinear, Address.Clamp )] SamplerState g_SkinTrilinearClamp;
	// The dresser sets tint and age per renderer.
	[Attribute( "skin_tint" )] float g_flSkinTintAttribute = 0.5;
	[Attribute( "skin_age" )] float g_flSkinAgeAttribute = 0.5;
	[Attribute( "EyeOcclusionViewProj" )] float4x4 g_matSkinFaceOcclusionWorldToTexture;

	[Group( "Shadows" ), Feature( "F_DO_NOT_CAST_SHADOWS" )] bool DoNotCastShadows;
	[Group( "Translucent" ), Feature( "F_ALPHA_TEST" ), AlphaTest] bool UseAlphaTest;
	[Group( "Translucent" ), Feature( "F_TRANSLUCENT" ), Options( "Opaque | Translucent" ), Blend( BlendMode.Alpha )] bool UseTranslucent;
	[Group( "Per-Instance Tint Mask" ), Feature( "F_TINT_MASK" )] bool UseTintMask;
	[Group( "Skin" ), Feature( "F_USE_PER_VERTEX_CURVATURE" )] bool PerVertexCurvature;   // Retained for material compatibility.
	[Group( "Skin" ), Feature( "F_USE_BENT_NORMALS" )] bool UseBentNormals;
	[Group( "Skin" ), Feature( "F_USE_FACE_OCCLUSION_TEXTURE" )] bool UseFaceOcclusion;
	[Group( "Skin" ), Feature( "F_SSS_MASK" )] bool UseSssMask;
	[Group( "Skin" ), Feature( "F_AGE_TEXTURE" ), Rule( "Allow1( UseAlphaTest, UseTranslucent, UseTintMask, UseSssMask )", "Translucent, Alpha Test, Tint Mask, and Sss Mask are not compatible" )] bool UseAgeTexture;
	[Group( "Animation" ), Feature( "F_WRINKLE" )] bool Wrinkle;   // Retained for material compatibility.

	// The preintegrated scattering's lookup (the material's diffuse falloff)
	[Srgb( false ), Input( Inputs.DiffuseFalloff, "Lookup Textures" ), InputSpace( Inputs.DiffuseFalloff, ColorSpace.Srgb ), Suffix( Inputs.DiffuseFalloff, "_diffusewarp" ), InputDefault( Inputs.DiffuseFalloff, 0.5, 0.5, 0.5 ), InputFile( Inputs.DiffuseFalloff, "materials/default/default_skin_diffusewarp.tga" ), Pack( TextureFormat.RGBA8888 ), Channel( Mask.RGB, Inputs.DiffuseFalloff )] Texture2D DiffuseFalloff;

	[ShowIf( "UseAgeTexture != 0" ), Input( Inputs.AgeNormal, "Age" ), InputOrder( Inputs.AgeNormal, 10 ), Process( Inputs.AgeNormal, ImageOp.NormalizeNormals ), Suffix( Inputs.AgeNormal, "_normal" ), InputDefault( Inputs.AgeNormal, 0.5, 0.5, 1.0 ), Channel( Mask.RGBA, ChannelOp.HemiOctIsoRoughness, Inputs.AgeNormal, Inputs.Roughness )] Texture2D AgeNormal;
	[ShowIf( "UseAgeTexture != 0" ), Input( Inputs.AgeColor, "Color" ), InputDefault( Inputs.AgeColor, 0.86, 0.67, 0.62 ), Pack( TextureFormat.DXT1 ), Channel( Mask.RGB, Inputs.AgeColor )] Texture2D AgeColor;

	// Colour (its alpha is the transmissive mask)
	[Opacity, Input( Inputs.Color, "Color" ), InputDefault( Inputs.Color, 0.86, 0.67, 0.62 ), Input( Inputs.TransmissiveMask, "Transmission" ), Suffix( Inputs.TransmissiveMask, "_trans" ), InputDefault( Inputs.TransmissiveMask, 1.0, 1.0, 1.0 ),
		Channel( Mask.RGB, Inputs.Color ), Channel( Mask.A, Inputs.TransmissiveMask ), TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Input( Inputs.TintLookup, "Tinting" ), InputOrder( Inputs.TintLookup, 3 ), InputSpace( Inputs.TintLookup, ColorSpace.Linear ), InputDefault( Inputs.TintLookup, 1.0, 1.0, 1.0 ), Pack( TextureFormat.DXT1 ), Channel( Mask.RGB, Inputs.TintLookup, ColorSpace.Srgb )] Texture2D TintLookup;
	[Group( "Color" ), Color] float3 ColorTint = float3( 1, 1, 1 );
	[Group( "Color" ), Range( 0, 1 )] float ModelTintAmount = 1;
	[Group( "Tinting" ), Order( 0 )] bool OverrideTinting;
	[Group( "Tinting" ), Order( 1 ), Range( 0, 1 ), ShowIf( "UseTintMask != 0" )] float SkinTint = 0.5;
	[Group( "Tinting" ), Order( 2 ), Range( 0, 1 )] float SkinAge = 0.5;

	[Input( Inputs.Normal, "Normal" ), InputOrder( Inputs.Normal, 10 ), Input( Inputs.Roughness, "Roughness", 23, 10 ), Process( Inputs.Roughness, ImageOp.Inverse ), InputDefault( Inputs.Roughness, 0.5, 0.5, 0.5 ), Channel( Mask.RGBA, ChannelOp.HemiOctIsoRoughness, Inputs.Normal, Inputs.Roughness )] Texture2D Normal;
	[ShowIf( "UseBentNormals != 0" ), Input( Inputs.BentNormal, "Normal" ), InputOrder( Inputs.BentNormal, 20 ), Process( Inputs.BentNormal, ImageOp.NormalizeNormals ), Suffix( Inputs.BentNormal, "_bentnormal" ), InputDefault( Inputs.BentNormal, 0.5, 0.5, 1.0 ), Pack( TextureFormat.ATI2N ), Channel( Mask.RG, ChannelOp.HemiOctIsoRoughness, Inputs.BentNormal )] Texture2D BentNormal;
	[Group( "Normal" ), Order( 30 ), Range( 0, 4 )] float DiffuseNormalBlur = 0.5;
	[Group( "Roughness", 23, 9 ), Range( 0, 3 )] float RoughnessScale = 1;
	[Group( "Specular" ), Range( 0, 1 )] float SecondSpecularLobeRatio = 0.15;
	[Group( "Specular" ), Range( 0, 1 )] float SecondSpecularLobeGlossiness = 0.5;
	[Group( "Curvature" ), Range( 0, 3 )] float CurvatureScale = 1;
	[Group( "Lookup Textures" ), Color] float3 AmbientNormalSoftness = float3( 1, 0.3, 0 );   // Retained for material compatibility.

	// Masks: r inside of the mouth, g occlusion, a opacity, tint mask or scattering mask
	[Input( Inputs.InsideMouth, "Face Occlusion" ), Suffix( Inputs.InsideMouth, "_mask" ), InputDefault( Inputs.InsideMouth, 0.0, 0.0, 0.0 ), InputFile( Inputs.InsideMouth, "materials/default/default_black_mask.tga" ),
		Input( Inputs.AmbientOcclusion, "Ambient Occlusion", 40, 10 ), InputDefault( Inputs.AmbientOcclusion, 1.0, 1.0, 1.0 ), Input( Inputs.Translucency, "Translucent", 15 ),
		Input( Inputs.TintMask, "Color" ), Suffix( Inputs.TintMask, "_mask" ), InputDefault( Inputs.TintMask, 1.0, 1.0, 1.0 ), Input( Inputs.SssMask, "Color" ), Suffix( Inputs.SssMask, "_mask" ), InputDefault( Inputs.SssMask, 1.0, 1.0, 1.0 ),
		PackWhen( TextureFormat.DXT5, UseAlphaTest ), Channel( Mask.R, ChannelOp.Box3, Inputs.InsideMouth ), Channel( Mask.G, ChannelOp.Box3, Inputs.AmbientOcclusion ), Channel( Mask.A, ChannelOp.PreserveCoverage, Inputs.Translucency ),
		PackWhen( TextureFormat.DXT5, UseTranslucent ), Channel( Mask.R, ChannelOp.Box3, Inputs.InsideMouth ), Channel( Mask.G, ChannelOp.Box3, Inputs.AmbientOcclusion ), Channel( Mask.A, Inputs.Translucency ),
		PackWhen( TextureFormat.DXT5, UseTintMask ), Channel( Mask.R, ChannelOp.Box3, Inputs.InsideMouth ), Channel( Mask.G, ChannelOp.Box3, Inputs.AmbientOcclusion ), Channel( Mask.A, Inputs.TintMask ),
		PackWhen( TextureFormat.DXT5, UseSssMask ), Channel( Mask.R, ChannelOp.Box3, Inputs.InsideMouth ), Channel( Mask.G, ChannelOp.Box3, Inputs.AmbientOcclusion ), Channel( Mask.A, Inputs.SssMask ),
		Pack( TextureFormat.DXT5 ), Channel( Mask.R, ChannelOp.Box3, Inputs.InsideMouth ), Channel( Mask.G, ChannelOp.Box3, Inputs.AmbientOcclusion )] Texture2D CombinedMasks;

	float3 AmbientOcclusionColorBleed = float3( 0.4, 0.15, 0.13 );
	[Group( "Ambient Occlusion" ), Order( 20 ), Range( 0, 1 )] float AmbientOcclusionDirectDiffuse = 1;
	[Group( "Ambient Occlusion" ), Order( 30 ), Range( 0, 1 )] float AmbientOcclusionDirectSpecular = 1;

	[Group( "Transmission" ), Color] float3 TransmissionColor = float3( 0.75, 0.23, 0.012 );
	[Group( "Transmission" ), Range( 0, 4 )] float TransmissionFalloff = 0.8;

	[When( "UseFaceOcclusion" ), Input( Inputs.Occlusion, "Face Occlusion" ), InputOrder( Inputs.Occlusion, 10 ), Pack( TextureFormat.DXT1 ), Channel( Mask.RGB, Inputs.Occlusion )] Texture2D Occlusion;
	[Group( "Face Occlusion" ), Range( 0, 1 )] float MouthInteriorBrightnessScale = 1;
	[Group( "Face Occlusion" ), Order( 20 ), Range( 0.1, 5 ), ShowIf( "UseFaceOcclusion != 0" )] float OcclusionWidth = 3;
	[Group( "Face Occlusion" ), Order( 30 ), Range( 0, 1 ), ShowIf( "UseFaceOcclusion != 0" )] float OcclusionStrength = 0.75;

	[Group( "Translucent" ), Range( 0.01, 0.99 ), ShowIf( "UseAlphaTest != 0" )] float AlphaTestReference = 0.5;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "UseAlphaTest != 0" )] float AntiAliasedEdgeStrength = 1;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "UseTranslucent != 0" )] float OpacityScale = 1;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	/// vr_common.fxc's DecodeHemiOctahedronNormal, with the tools' y flip skin.shader makes.
	static float3 HemiOctahedron( float2 rg )
	{
		float2 d = float2( rg.x + rg.y - 1.00392163, rg.x - rg.y );
		float3 n = normalize( float3( d, 1.0 - abs( d.x ) - abs( d.y ) ) );
		n.y = -n.y;
		return n;
	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float3 tint = lerp( float3( 1, 1, 1 ), i.VertexTint.rgb, ModelTintAmount ) * SrgbGammaToLinear( ColorTint );
		float age = OverrideTinting ? SkinAge : g_flSkinAgeAttribute;

		float4 masks = i.Sample( CombinedMasks, i.Uv, g_SkinTrilinearWrap );
		float3 tintLookup = i.Sample( TintLookup, float2( OverrideTinting ? SkinTint : g_flSkinTintAttribute, age ), g_SkinTrilinearClamp ).rgb;
		float4 color = i.Sample( Color, i.Uv );

		// Scattering and bent diffuse normals use a blurred normal sample.
		float diffuseMip = max( i.MipLevel( Normal ), DiffuseNormalBlur );
		float4 normal = i.Sample( Normal, i.Uv );
		float4 diffuseNormal = i.SampleLevel( Normal, i.Uv, diffuseMip );
		if ( UseAgeTexture )
		{
			normal.rg = lerp( normal.rg, i.Sample( AgeNormal, i.Uv ).rg, age );
			color.rgb = lerp( color.rgb, i.Sample( AgeColor, i.Uv ).rgb, age );
		}

		o.Normal = i.ToWorld( HemiOctahedron( normal.rg ) );
		o.SssNormal = i.ToWorld( HemiOctahedron( diffuseNormal.rg ) );
		if ( UseBentNormals )
		{
			o.UseBentNormals = true;
			o.BentNormal = i.ToWorld( HemiOctahedron( i.Sample( BentNormal, i.Uv ).rg ) );
			o.BentDiffuseNormal = o.SssNormal;
		}

		o.SssCurvatureScale = CurvatureScale;
		o.SssFalloff = DiffuseFalloff;
		if ( UseSssMask )
		{
			o.SssMask = masks.a;
			o.SssNormal = normalize( lerp( o.Normal, o.SssNormal, masks.a ) );
		}

		o.Opacity = i.VertexTint.a;
		if ( UseTranslucent ) o.Opacity *= OpacityScale * masks.a;
		if ( UseAlphaTest ) o.Opacity *= masks.a;
		o.AlphaTestReference = AlphaTestReference;
		o.AntiAliasedEdgeStrength = AntiAliasedEdgeStrength;

		o.Albedo = UseTintMask ? lerp( color.rgb, color.rgb * tint * tintLookup, masks.a ) : color.rgb * tint;
		o.Metalness = 0;

		o.Roughness = saturate( normal.b * RoughnessScale );
		o.SecondLobeRoughness = 1.0 - SecondSpecularLobeGlossiness;
		o.TwoLobeSpecularRatio = SecondSpecularLobeRatio;

		// Occlusion, bleeding colour where the skin scatters
		o.AmbientOcclusion = masks.g;
		o.AmbientOcclusionColorBleed = lerp( float3( 1, 1, 1 ), float3( 1, 1, 1 ) - SrgbGammaToLinear( AmbientOcclusionColorBleed ), o.SssMask );
		o.AmbientOcclusionDirectDiffuse = AmbientOcclusionDirectDiffuse;
		o.AmbientOcclusionDirectSpecular = AmbientOcclusionDirectSpecular;

		// Transmission through thin parts, by the colour's alpha
		o.Transmission = color.aaa * SrgbGammaToLinear( TransmissionColor );
		o.TransmissiveFalloff = TransmissionFalloff.xxx;

		// The face-occlusion projection is affine, so per-pixel projection matches vertex interpolation.
		float lighting = MouthInteriorBrightnessScale;
		if ( UseFaceOcclusion )
		{
			float2 occlusionUv = mul( g_matSkinFaceOcclusionWorldToTexture, float4( i.Position, 1.0 ) ).xy * float2( 0.5, -0.5 ) + float2( 0.5, 0.5 );
			float occlusion = i.Sample( Occlusion, occlusionUv, g_SkinTrilinearClamp ).r;
			lighting *= pow( occlusion, OcclusionWidth ) * OcclusionStrength + ( 1.0 - OcclusionStrength );
		}

		lighting = lerp( 1.0, lighting, masks.r );
		o.Transmission *= lighting;
		o.AmbientOcclusion *= lighting;
	}
}
