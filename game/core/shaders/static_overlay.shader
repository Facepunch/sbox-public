// Mod2x, multiply and mod-then-add overlays fade toward their neutral blend colour after lighting.
import sbox.surface.v1;

[NoDepthWrite, DepthBias( 250, 0.5 ), Features( FeatureSet.Sbox ), VertexLayout( VertexLayout.Standard ),
	ShaderFlagIf( "NeedsLightProbe", "Lit" ), ShaderFlag( "SupportsLightmapping" ), ShaderFlag( "PerVertexLighting" ),
	ShaderFlag( "AllowPerDrawCulling" ), ShaderFlag( "overlay" ), ShaderFlagIf( "NoZPrepass", "BlendMode == 2" )]
public struct StaticOverlay : ISurface
{
	// static_overlay.shader's g_sTrilinearWrap, for occlusion and self-illumination (the rest use g_sAniso)
	[Sampler( Filter.Trilinear, Address.Wrap )] SamplerState g_OverlayTrilinear;

	[Group( "Lit" ), Feature( "F_LIT" )] bool Lit;
	[Group( "Blend Mode" ), Feature( "F_BLEND_MODE" ), Options( "Opaque | Translucent | Alpha Test | Mod2x | Additive | Multiply | ModThenAdd" ), Range( 0, 6 ),
		BlendMap( BlendMode.Opaque, BlendMode.Alpha, BlendMode.Opaque, BlendMode.Mod2x, BlendMode.Additive, BlendMode.Multiply, BlendMode.ModulateAdd ), AlphaTestMap( false, false, true )]
	int BlendMode;

	// Mod2x reads the colour texture in linear space.
	[Opacity] Texture2D Color;
	[Source( "g_tColor" )] Texture2D ColorLinear;
	[Group( "Color", 10, 20 ), Color] float3 ColorTint = float3( 1, 1, 1 );
	[Group( "Color", 10, 30 ), Range( 0, 1 )] float ModelTintAmount = 1;
	[Group( "Fade", 400, 10 ), Range( 1, 16 )] float FadeExponent = 1;

	[Group( "Texture Coordinates", 80, 10 ), Range( 0, 100 )] float2 TexCoordScale = float2( 1, 1 );
	[Group( "Texture Coordinates" ), Order( 20 ), Range( -1, 1 )] float2 TexCoordOffset;
	[Group( "Texture Coordinates" ), Order( 30 ), Range( -10, 10 )] float2 TexCoordScrollSpeed;

	Texture2D Normal;
	[Group( "Roughness" ), Range( 0, 2 )] float RoughnessScaleFactor = 1;
	[Group( "Metalness", 27, 20 ), Range( 0, 1 )] float Metalness;   // Retained for material compatibility.

	Texture2D AmbientOcclusion;
	[Range( 0, 1 )] float AmbientOcclusionDirectDiffuse;
	[Range( 0, 1 )] float AmbientOcclusionDirectSpecular;

	[Group( "Translucent" ), Range( 0.01, 0.99 ), ShowIf( "BlendMode == 2" )] float AlphaTestReference = 0.5;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "BlendMode == 2" )] float AntiAliasedEdgeStrength = 1;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "BlendMode != 0 && BlendMode != 2" )] float OpacityScale = 1;

	[Group( "Fog", 300 )] bool FogEnabled = true;

	[Srgb] Texture2D SelfIllumMask;
	[Group( "Self Illum" ), Order( 20 ), Color, ShowIf( "BlendMode == 6" )] float3 SelfIllumTint = float3( 1, 1, 1 );
	[Group( "Self Illum" ), Range( -10, 10 ), ShowIf( "BlendMode == 6" )] float SelfIllumBrightness;
	[Group( "Self Illum" ), Order( 30 ), Range( 0, 16 ), ShowIf( "BlendMode == 6" )] float SelfIllumScale = 1;
	[Group( "Self Illum" ), Order( 35 ), ShowIf( "BlendMode == 6" )] float2 SelfIllumOffset;
	[Group( "Self Illum" ), Order( 40 ), Range( -10, 10 ), ShowIf( "BlendMode == 6" )] float2 SelfIllumScrollSpeed;
	[Group( "Self Illum" ), Order( 50 ), Range( 0, 1 ), ShowIf( "BlendMode == 6" )] float SelfIllumAlbedoFactor = 1;

	/// vr_common.fxc's DecodeHemiOctahedronNormal: a tangent-space normal from a hemi-octahedral texel's rg.
	static float3 HemiOctahedron( float2 rg )
	{
		float2 d = float2( rg.x + rg.y - 1.00392163, rg.x - rg.y );
		return normalize( float3( d, 1.0 - abs( d.x ) - abs( d.y ) ) );
	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		// The vertex stage's work (vr_shared_standard_vs_code.fxc): uv scale, offset and scroll; object tint and fade
		float2 uv = i.Uv * TexCoordScale + TexCoordOffset + TexCoordScrollSpeed * i.Time;
		float3 tint = lerp( float3( 1, 1, 1 ), i.VertexTint.rgb, ModelTintAmount ) * SrgbGammaToLinear( ColorTint );
		float fade = pow( i.VertexTint.a, FadeExponent );
		bool alphaTest = BlendMode == 2;
		bool translucent = BlendMode == 1 || BlendMode >= 3;

		float4 color = BlendMode == 3 ? i.Sample( ColorLinear, uv ) : i.Sample( Color, uv );

		o.Opacity = alphaTest ? color.a * fade : translucent ? fade * color.a * OpacityScale : fade;
		o.AlphaTestReference = AlphaTestReference;
		o.AntiAliasedEdgeStrength = AntiAliasedEdgeStrength;
		o.OpacityUvScale = TexCoordScale;

		float3 albedo = color.rgb * tint;

		if ( BlendMode == 6 )
		{
			float2 selfIllumUv = SelfIllumOffset + uv + frac( i.Time * SelfIllumScrollSpeed );
			float3 scaled = pow( 2.0, SelfIllumBrightness ).xxx * saturate( SelfIllumScale ) * SrgbGammaToLinear( SelfIllumTint );
			float3 emission = i.Sample( SelfIllumMask, selfIllumUv, g_OverlayTrilinear ).rgb * scaled;
			o.Emission = lerp( emission, emission * albedo, SelfIllumAlbedoFactor );
		}

		o.AmbientOcclusion = i.Sample( AmbientOcclusion, uv, g_OverlayTrilinear ).r;
		o.AmbientOcclusionDirectDiffuse = AmbientOcclusionDirectDiffuse;
		o.AmbientOcclusionDirectSpecular = AmbientOcclusionDirectSpecular;

		// Normal and roughness: hemi-octahedral normal in rg, roughness in b
		float4 normal = i.Sample( Normal, uv );
		o.Roughness = pow( normal.b, RoughnessScaleFactor );
		o.Normal = TransformNormal( HemiOctahedron( normal.rg ), i.Normal, i.TangentU, i.TangentV );

		o.Metalness = 0;
		o.SpecularScale = 0;
		o.Specular = false;
		o.Albedo = albedo;
		o.Unlit = !Lit;
		o.Additive = BlendMode == 4 || BlendMode == 6;
		o.Fog = FogEnabled;
		o.OverlayMode = BlendMode == 3 || BlendMode == 5 || BlendMode == 6 ? BlendMode : 0;
	}
}
