import sbox.surface.v1;
import eyeball.eyeball_surface_layers;

[Hide, Features( FeatureSet.None ), VertexLayout( VertexLayout.None ), Subsurface( SubsurfaceModel.Wrap )]
public struct Eyeball : ISurface
{
	[Group( "Features" ), Source( "F_SELF_ILLUM" )] bool UseSelfIllum;

	// Colour (its alpha is the iris's reflectance)
	[Group( "Color" )] Texture2D Color;
	[Group( "Color" )] float3 ColorTint = float3( 1, 1, 1 );
	[Group( "Lighting" ), Range( 0, 1 )] float2 ReflectanceRange = float2( 0, 1 );

	[Group( "Normal" )] Texture2D Normal;
	[Group( "Normal" ), Range( 0, 2 )] float CorneaScleraBumpStrength = 1;
	[Group( "Normal" ), Range( 0, 1 )] float ScleraDiffuseWrap = 0.3;
	[Group( "Normal" ), Range( 1, 2 )] float ScleraDiffuseExponent = 1.5;

	[Group( "Iris" )] Texture2D IrisMask;
	[Group( "Iris" )] Texture2D Iris;
	[Group( "Iris" ), Range( 0, 2 )] float IrisBumpStrength = 1;
	[Group( "Iris" ), Range( 0, 0.2 )] float ParallaxStrength = 0.05;
	[Group( "Iris" ), Range( 0, 1 )] float2 IrisAutoexposureRange = float2( 0, 0 );

	[Group( "Occlusion" )] Texture2D Occlusion;
	[Group( "Occlusion" ), Range( 0.1, 5 )] float OcclusionWidth = 3;
	[Group( "Occlusion" ), Range( 0, 1 )] float OcclusionStrength = 0.75;

	[Group( "Self Illum" ), Srgb] Texture2D SelfIllumMask;
	[Group( "Self Illum" )] float3 SelfIllumTint = float3( 1, 1, 1 );
	[Group( "Self Illum" ), Range( -10, 10 )] float SelfIllumBrightness = 0;
	[Group( "Self Illum" ), Range( 0, 1 )] float SelfIllumAlbedoFactor = 1;

	/// vr_common.fxc's DecodeHemiOctahedronNormal with the tools' y flip, scaled by a bump strength as eyeball.shader does.
	static float3 Bumped( float2 hemiOctahedron, float strength )
	{
		float2 d = float2( hemiOctahedron.x + hemiOctahedron.y - 1.00392163, hemiOctahedron.x - hemiOctahedron.y );
		float3 n = normalize( float3( d, 1.0 - abs( d.x ) - abs( d.y ) ) );
		n.y = -n.y;
		n.xy *= strength;
		n.z = 1.0;
		return normalize( n );
	}

	EyeballLayers Layers( SurfaceInput i )
	{
		float2 uv = i.Uv;

		float3 corneaTs = Bumped( i.Sample( Normal, uv ).ag, CorneaScleraBumpStrength );
		float irisMask = i.Sample( IrisMask, uv ).r;
		float2 lowExposureUv = uv - ( corneaTs.xy * irisMask * IrisAutoexposureRange.x );
		float2 highExposureUv = uv + ( corneaTs.xy * irisMask * IrisAutoexposureRange.y );
		float2 exposureUv = lerp( highExposureUv, lowExposureUv, saturate( i.ToneMapScale * 0.4 ) );
		float parallaxMask = i.Sample( IrisMask, exposureUv ).r;
		float3 cameraToPosition = -i.View;
		float2 viewTs = float2( dot( cameraToPosition, i.TangentU ), dot( cameraToPosition, i.TangentV ) );
		float2 shiftedUv = exposureUv + viewTs * parallaxMask * ParallaxStrength;

		float4 iris = i.Sample( Iris, shiftedUv );
		float4 color = i.Sample( Color, shiftedUv );
		float3 albedo = color.rgb * SrgbGammaToLinear( ColorTint ) * i.VertexTint.rgb;

		EyeballLayers l;
		l.Surface = SurfaceOutput.For( i );
		l.Surface.Normal = i.ToWorld( corneaTs );
		l.Surface.Roughness = 0.05;
		l.Surface.Albedo = albedo;
		l.Surface.Metalness = 0;
		l.Surface.Opacity = i.VertexTint.a;
		l.IrisNormal = i.ToWorld( Bumped( iris.ag, IrisBumpStrength ) );
		l.IrisRoughness = iris.rb;
		l.IrisMask = irisMask;
		l.IrisReflectance = color.a * ( max( ReflectanceRange.x, ReflectanceRange.y ) - ReflectanceRange.x ) + ReflectanceRange.x;

		// The object's eye-occlusion projection is affine, so evaluating it per pixel matches vertex
		// interpolation.
		float2 occlusionUv = mul( g_matEyeballOcclusionWorldToTexture, float4( i.Position, 1.0 ) ).xy * float2( 0.5, -0.5 ) + float2( 0.5, 0.5 );
		float occlusion = i.Sample( Occlusion, occlusionUv, g_EyeballAnisoClamp ).r;
		l.Occlusion = pow( occlusion, OcclusionWidth ) * OcclusionStrength + ( 1.0 - OcclusionStrength );

		if ( UseSelfIllum )
		{
			float3 tint = pow( 2, SelfIllumBrightness ).xxx * SrgbGammaToLinear( SelfIllumTint );
			l.Surface.Emission = i.Sample( SelfIllumMask, uv ).rgb * tint * lerp( float3( 1, 1, 1 ), albedo, SelfIllumAlbedoFactor );
		}

		return l;
	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		o = Layers( i ).Surface;
	}

	public float3 ShadeLayers<L : ILayerLighting>( SurfaceInput i, L lighting, inout SurfaceOutput o )
	{
		EyeballLayers l = Layers( i );
		o = l.Surface;

		// Offset the sclera lighting sample a tenth of a world unit along the geometric normal.
		LightLayer cornea = {};
		cornea.Normal = o.Normal;
		cornea.DiffuseNormal = i.Normal;
		cornea.Roughness = float2( 0.05, 0.05 );
		cornea.SpecularColor = float3( 0.04, 0.04, 0.04 );
		cornea.DiffuseWrap = ScleraDiffuseWrap;
		cornea.DiffuseWrapExponent = ScleraDiffuseExponent;
		cornea.Offset = 0.1 * i.Normal;
		LayerLight light = lighting.Light( cornea );

		// Iris diffuse replaces sclera diffuse under the mask. Both layers contribute specular.
		[branch]
		if ( l.IrisMask > 0.0 )
		{
			LightLayer iris = cornea;
			iris.Normal = l.IrisNormal;
			iris.Roughness = l.IrisRoughness;
			iris.SpecularColor = l.IrisReflectance.xxx;
			iris.DiffuseWrap = 0.0;
			iris.DiffuseWrapExponent = 1.0;
			LayerLight irisLight = lighting.Light( iris );
			light.Diffuse = lerp( light.Diffuse, irisLight.Diffuse, l.IrisMask );
			light.IndirectDiffuse = lerp( light.IndirectDiffuse, irisLight.IndirectDiffuse, l.IrisMask );
			light.Specular += irisLight.Specular * l.IrisMask;
			light.IndirectSpecular += irisLight.IndirectSpecular * l.IrisMask;
		}

		float3 color = ( light.Diffuse + light.IndirectDiffuse ) * o.Albedo;
		color += o.Emission;
		color += light.Specular;
		color += light.IndirectSpecular;
		color *= l.Occlusion;
		return color;
	}
}
