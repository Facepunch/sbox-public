// glass_scope: the USP's sight glass, a surface. glass.shader's refraction (the frame-buffer copy along the refracted ray,
// blurred by roughness and grazing angle, mixed into the emission by the environment reflection's share) with an
// iridescent tint, and the sight's dot: three layers of the RedDot texture read along the view ray at three depths behind
// the glass, so the dot holds still against the target as the weapon moves. F_RENDER_SIGHTS_ONLY draws the dot alone,
// unlit and alpha-blended, over whatever's behind (no frame-buffer copy). Draws in the translucent layer and writes depth
// as the .shader did; its shadows are its depth mode's dithered opacity (IShadowSurface).
import sbox.surface.v1;

[DepthWrite, Translucent, Features( FeatureSet.Common ), VertexLayout( VertexLayout.Common ), ShaderFlag( "translucent" ),
	ShaderFlagOf( "bWantsFBCopyTexture", "SightsOnly == 0" )]
public struct GlassScope : ISurface
{
	// The engine's, bound by attribute as the .shader's are
	[Engine( EngineResource.FrameBufferCopy )] Texture2D ScopeFrameBufferCopy;
	[Engine( EngineResource.BrdfLookup )] Texture2D ScopeBrdfLookup;
	[Sampler( Filter.Trilinear, Address.Mirror )] SamplerState ScopeTrilinearMirror;
	[Sampler( Filter.Trilinear, Address.Clamp )] SamplerState ScopeTrilinearClamp;
	[Sampler( Filter.Anisotropic, Address.Wrap )] SamplerState ScopeSightFiltering;

	[Group( "Glass" ), Feature, ParameterKey( "RenderSightsOnly" ), Blend( BlendMode.Alpha )] bool SightsOnly;

	// The common inputs: colour with translucency, normal with tint mask, roughness/metalness/occlusion/blend
	[Group( "Material", 10 ), Srgb, Opacity, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Group( "Material", 10 )] Texture2D Normal;
	[Group( "Material", 10 )] Rma Rma;
	[Group( "Material", 10, 90 ), Color] float3 TintColor = float3( 1, 1, 1 );

	// Blur and refraction
	[Group( "Glass", 10, 10 ), Range( 0, 1 )] float BlurAmount = 0;
	[Group( "Glass", 10, 20 ), Range( 1, 1.1 )] float RefractionStrength = 1.005;
	[Group( "Glass", 10, 30 ), Range( 0, 1000 )] float Iridescence = 600;
	[Group( "Glass", 10, 30 ), Range( 0, 10 )] float IridescenceScale = 1;
	[Group( "Glass", 10, 40 ), Color] float3 SightLightColor = float3( 1, 1, 1 );
	[Group( "Glass", 10, 50 ), Range( 0, 20 )] float SightDistanceScale = 1;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	// The sight dot: a layer per channel, each read at its own depth behind the glass
	[Input( Inputs.RedDot, "Sight Dot", 10, 10 ), InputKey( Inputs.RedDot, "RedDot" ), InputSpace( Inputs.RedDot, ColorSpace.Srgb ), Suffix( Inputs.RedDot, "_color" ), InputDefault( Inputs.RedDot, 0.0, 0.0, 0.0 ), Input( Inputs.RedDot2, "Sight Dot", 10, 10 ), InputKey( Inputs.RedDot2, "RedDot2" ), InputSpace( Inputs.RedDot2, ColorSpace.Srgb ), Suffix( Inputs.RedDot2, "_color" ), InputDefault( Inputs.RedDot2, 0.0, 0.0, 0.0 ),
		Input( Inputs.RedDot3, "Sight Dot", 10, 10 ), InputKey( Inputs.RedDot3, "RedDot3" ), InputSpace( Inputs.RedDot3, ColorSpace.Srgb ), Suffix( Inputs.RedDot3, "_color" ), InputDefault( Inputs.RedDot3, 0.0, 0.0, 0.0 ), Pack( TextureFormat.BC7 ), Channel( Mask.R, Inputs.RedDot, ColorSpace.Linear ), Channel( Mask.G, Inputs.RedDot2, ColorSpace.Linear ), Channel( Mask.B, Inputs.RedDot3, ColorSpace.Linear )] Texture2D RedDot;

	/// sbox/brdf.slangh's CalcBRDFReflectionFactor: the environment's reflected share from the BRDF lookup.
	static float3 ReflectionFactor( float nDotV, float roughness, float3 specular )
	{
		float2 terms = ScopeBrdfLookup.SampleLevel( ScopeTrilinearClamp, float2( nDotV, roughness ), 0.0 ).rg;
		terms *= terms;
		return specular * terms.x + terms.y;
	}

	/// A thin film's colour at the view's angle, k its thickness in nanometres.
	static float3 GetIridescence( float3 cameraDir, float3 normal, float k )
	{
		const float3 c1 = float3( 3.54585104, 2.93225262, 2.41593945 );
		const float3 x1 = float3( 0.69549072, 0.49228336, 0.27699880 );
		const float3 y1 = float3( 0.02312639, 0.15225084, 0.52607955 );

		const float3 c2 = float3( 3.90307140, 3.21182957, 3.96587128 );
		const float3 x2 = float3( 0.11748627, 0.86755042, 0.66077860 );
		const float3 y2 = float3( 0.84897130, 0.88445281, 0.73949448 );

		float3 color = 0;
		float nDotV = dot( normal, cameraDir );

		[unroll]
		for ( int n = 1; n <= 8; n++ )
		{
			float wavelength = abs( nDotV ) * k / float( n );
			float x = saturate( ( wavelength - 400.0f ) / 300.0f );

			float3 col1 = saturate( 1 - ( c1 * ( x - x1 ) ) * ( c1 * ( x - x1 ) ) - y1 );
			float3 col2 = saturate( 1 - ( c2 * ( x - x2 ) ) * ( c2 * ( x - x2 ) ) - y2 );

			color += col1 + col2;
		}

		return color;
	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		o = SurfaceOutput.FromCommonInputs( i, Color, Normal, Rma, TintColor );
		o.Metalness = 0; // Glass is always non-metallic

		float3 ray = normalize( i.PositionFromOrigin );
		float nDotV = saturate( dot( -o.Normal, ray ) );
		float3 environment = ReflectionFactor( nDotV, o.Roughness, 0.04 );

		// Where the refracted ray meets the scene behind, on screen
		float3 behind = i.ScenePosition - i.Camera;
		float distanceVs = distance( i.PositionFromOrigin, behind );
		float3 refracted = i.PositionFromOrigin + refract( ray, o.Normal, 1.0 / RefractionStrength ) * distanceVs;
		float4 projected = mul( i.WorldToProjection, float4( refracted, 0 ) );
		float2 screen = projected.xy / projected.w * 0.5 + 0.5;
		screen.y = 1.0 - screen.y;

		float3 albedoTint = o.Albedo + GetIridescence( ray, o.Normal, Iridescence ) * IridescenceScale * o.Albedo;

		// Colour and blur: isotropic, by roughness and the grazing angle, through the copy's mips
		float amount = BlurAmount * o.Roughness * ( 1.0 - ( 1.0 / distanceVs ) );
		amount /= nDotV;
		float4 refraction = SightsOnly ? 0 : ScopeFrameBufferCopy.SampleLevel( ScopeTrilinearMirror, screen * i.FrameBufferUvScale, sqrt( amount ) * 7 );

		o.Emission = lerp( refraction.xyz, 0.0f, environment );
		o.Emission *= albedoTint;
		o.Albedo = 0;

		// Sight dot: each layer offset along the view ray's projection on the glass's tangents
		float3 lightColor = SightLightColor * 20.0f;
		float projectA = -SightDistanceScale / dot( ray, o.Normal );
		float2 along = float2( dot( ray, i.TangentU ), dot( ray, i.TangentV ) );
		float lod = sqrt( amount ) * 7;
		float dot1 = RedDot.SampleLevel( ScopeSightFiltering, saturate( i.Uv + ( projectA * 0.5 ) * along ), lod ).r;
		dot1 += RedDot.SampleLevel( ScopeSightFiltering, saturate( i.Uv + ( projectA * 1.1 ) * along ), lod ).g;
		dot1 += RedDot.SampleLevel( ScopeSightFiltering, saturate( i.Uv + ( projectA * 1.2 ) * along ), lod ).b;
		float4 dotColor = float4( dot1 * lightColor * albedoTint, dot1 );
		o.Emission = lerp( o.Emission, dotColor.rgb, dotColor.a );

		// The dot alone: unlit, its colour and coverage handed to Composite as they are
		if ( SightsOnly )
		{
			o.Unlit = true;
			o.Emission = dotColor.rgb;
			o.Opacity = dotColor.a;
		}

	}

	// The dot alone replaces the lit colour, as the .shader returned it
	public float4 Composite( float4 shaded, SurfaceOutput m, SurfaceInput i )
	{
		if ( SightsOnly ) return float4( m.Emission, m.Opacity );
		return shaded;
	}

	// Depth and shadows, as the .shader's depth mode: the environment reflection at the view's angle (the geometric
	// normal's), made more opaque by roughness, refraction and albedo
	public float ShadowOpacity( SurfaceInput i )
	{
		SurfaceOutput m = SurfaceOutput.FromCommonInputs( i, Color, Normal, Rma, TintColor );
		float facing = dot( -i.Normal, i.CameraDirection );
		float opacity = ReflectionFactor( facing, m.Roughness, 0.04 ).x;
		opacity = pow( opacity, 1.0f / 2.0f );
		opacity = lerp( opacity, 0.75f, sqrt( m.Roughness ) );
		opacity = lerp( opacity, 1.0 - facing, ( RefractionStrength - 1.0f ) * 5.0f );
		return lerp( 1.0f, opacity + 0.04f, length( m.Albedo ) );
	}
}
