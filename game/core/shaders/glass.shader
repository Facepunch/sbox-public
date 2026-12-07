// All glass qualities draw in the translucent layer and write depth. Refractive glass replaces the captured
// background, while layered glass uses premultiplied transmission.
import sbox.surface.v1;

[DepthWrite, Translucent, AttributeExpression( "DoNotCastShadows", "F_DO_NOT_CAST_SHADOWS" ),
	ShaderFlag( "SupportsMappingDimensions" ), AttributeExpression( "renderbackfaces", "RenderBackfaces" ), ShaderFlag( "translucent" ),
	ShaderFlagOf( "bWantsFBCopyTexture", "Quality != 1" )]
public struct Glass : ISurface
{
	[Engine( EngineResource.FrameBufferCopy )] Texture2D GlassFrameBufferCopy;
	[Engine( EngineResource.BrdfLookup )] Texture2D GlassBrdfLookup;
	[Sampler( Filter.Trilinear, Address.Mirror )] SamplerState GlassTrilinearMirror;
	[Sampler( Filter.Trilinear, Address.Clamp )] SamplerState GlassTrilinearClamp;

	static const int GlassRefractive = 0;
	static const int GlassSimple = 1;
	static const int GlassLayered = 2;

	/// common/BRDF.hlsl's CalcBRDFReflectionFactor: the environment's reflected share from the BRDF lookup.
	static float3 ReflectionFactor( float nDotV, float roughness, float3 specular )
	{
		float2 terms = GlassBrdfLookup.SampleLevel( GlassTrilinearClamp, float2( nDotV, roughness ), 0.0 ).rg;
		terms *= terms;
		return specular * terms.x + terms.y;
	}

	[Group( "Glass" ), Feature( "F_GLASS_QUALITY" ), Options( "Default Glass ( Refractive, Tinted ) | Simple Glass ( Faster To Render ) | Layered Glass ( Multi-Layer Compositing )" ), Range( 0, 2 ), BlendMap( BlendMode.Opaque, BlendMode.Alpha, BlendMode.Premultiplied )] int Quality;
	[Group( "Glass" ), Feature( "F_OVERLAY_LAYER" )] bool OverlayLayer;
	[Group( "Features" ), Feature( "F_RENDER_BACKFACES" ), TwoSided] bool RenderBackfaces;

	// The common inputs: colour with translucency, normal with tint mask, roughness/metalness/occlusion/blend
	[Group( "Material", 10 ), Opacity, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Group( "Material", 10 )] Texture2D Normal;
	[Group( "Material", 10 )] Rma Rma;
	[Group( "Material", 10, 90 ), Source( "g_flTintColor" ), Color] float3 TintColor = float3( 1, 1, 1 );

	[Group( "Glass", 10, 10 ), Range( 0, 1 ), ShowIf( "Quality != 1" )] float BlurAmount = 0;
	[Group( "Glass", 10, 20 ), Range( 1, 1.1 )] float RefractionStrength = 1.005;
	[Group( "Glass", 10, 30 ), Source( "AlbedoAbsorption" ), Range( 0, 1 ), ShowIf( "Quality != 1" )] float AlbedoAbsorption = 0;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	[Group( "MaterialB", 10 ), When( "OverlayLayer" )] Texture2D ColorB;
	[Group( "MaterialB", 10 ), When( "OverlayLayer" ), Pack( TextureFormat.DXT5 ), Channel( Mask.RGB, Inputs.NormalB ), Channel( Mask.A, Inputs.TintMaskB )] Texture2D NormalB;
	[Group( "MaterialB", 10 ), When( "OverlayLayer" )] Rma RmaB;
	[Group( "MaterialB", 10, 90 ), Source( "g_flTintColorB" ), Color, ShowIf( "OverlayLayer != 0" )] float3 TintColorB = float3( 1, 1, 1 );

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		// The engine turns a back face's normal to the viewer before mapping
		o = SurfaceOutput.FromCommonInputs( i, Color, Normal, Rma, TintColor );

		o.Metalness = 0;

		// Orthographic rays are parallel to camera forward.
		float3 ray = i.Orthographic ? i.CameraDirection : normalize( i.PositionFromOrigin );
		float nDotV = saturate( dot( -o.Normal, ray ) );
		float3 environment = ReflectionFactor( nDotV, o.Roughness, 0.04 );
		float3 albedo = o.Albedo;

		if ( Quality != GlassSimple )
		{
			float3 behind = i.ScenePosition - i.Camera;
			float distanceVs = distance( i.PositionFromOrigin, behind );
			float3 refracted = i.PositionFromOrigin + refract( ray, o.Normal, 1.0 / RefractionStrength ) * distanceVs;

			// Orthographic views and the 3D skybox sample the framebuffer at the pixel's own UV.
			float2 screen = i.ScreenUv;
			if ( !i.Orthographic && !i.Skybox )
			{
				float4 projected = mul( i.WorldToProjection, float4( refracted, 0 ) );
				screen = projected.xy / projected.w * 0.5 + 0.5;
				screen.y = 1.0 - screen.y;
			}

			float amount = BlurAmount * o.Roughness * ( 1.0 - ( 1.0 / distanceVs ) );
			amount /= nDotV;
			float4 refraction = GlassFrameBufferCopy.SampleLevel( GlassTrilinearMirror, screen * i.FrameBufferUvScale, sqrt( amount ) * 7 );

			o.Emission = lerp( refraction.xyz, 0.0, environment );
			o.Emission *= o.Albedo * ( 1.0 - o.Roughness * AlbedoAbsorption );
			o.Albedo *= o.Roughness * AlbedoAbsorption;

			// Leave the common transmission component to the premultiplied blend.
			if ( Quality == GlassLayered )
			{
				float3 transmission = saturate( ( 1.0 - environment ) * albedo * ( 1.0 - o.Roughness * AlbedoAbsorption ) );
				float common = min( transmission.x, min( transmission.y, transmission.z ) );
				o.Emission = refraction.xyz * max( transmission - common.xxx, 0.0 );
				o.Opacity = saturate( 1.0 - common );
			}
		}

		if ( OverlayLayer )
		{
			float4 color = i.Sample( ColorB, i.Uv );
			float4 normal = i.Sample( NormalB, i.Uv );
			float4 rma = i.Sample( RmaB, i.Uv );

			SurfaceOutput b = {};
			b.Albedo = color.rgb * TintColorB;
			b.Opacity = color.a;
			b.Metalness = rma.g;
			b.Roughness = rma.r;
			b.AmbientOcclusion = rma.b;
			b.Transmission = rma.a;
			b.TintMask = normal.a;
			b.Normal = i.NormalFromMap( normal.rgb );
			o = SurfaceOutput.LerpBase( o, b, b.Opacity );
		}

		// The combiner adds indirect diffuse per unit of transmission, which reads as a milky film on glass
		o.Transmission = 0;
		o.ScreenReflections = false;
	}

	// Shadow opacity uses the geometric normal for the view angle.
	public float ShadowOpacity( SurfaceInput i )
	{
		SurfaceOutput m = SurfaceOutput.FromCommonInputs( i, Color, Normal, Rma, TintColor );
		float facing = dot( -i.Normal, i.CameraDirection );
		float opacity = sqrt( ReflectionFactor( facing, m.Roughness, 0.04 ).x );
		opacity = lerp( opacity, 0.75, sqrt( m.Roughness ) );
		opacity = lerp( opacity, 1.0 - facing, ( RefractionStrength - 1.0 ) * 5.0 );
		return lerp( 1.0, opacity, length( m.Albedo ) * 0.5 + 0.5 );
	}

	// Refractive glass replaces the captured background.
	public float4 Composite( float4 shaded, SurfaceOutput m, SurfaceInput i )
	{
		if ( Quality == GlassRefractive ) shaded.a = 1.0;
		return shaded;
	}
}
