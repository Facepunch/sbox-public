// water_simple: a surface, the whole shader for Borealis.Vulkan (docs/reference/borealis-slang-materials.md).
import sbox.surface.v1;

[AttributeExpression( "DoNotCastShadows", "F_DO_NOT_CAST_SHADOWS" ), ShaderFlag( "SupportsMappingDimensions" ), AttributeExpression( "renderbackfaces", "F_RENDER_BACKFACES" )]
public struct WaterSimple : ISurface
{
	[Attribute( "RefractionTexture" ), Srgb] Texture2D g_RefractionTexture;
	[Attribute( "RefractionTexture" ), Srgb, Sampler( Filter.Trilinear, Address.Clamp )] SamplerState g_RefractionTexture_sampler;
	[Attribute( "ReflectionTexture" ), Srgb] Texture2D g_ReflectionTexture;
	[Attribute( "ReflectionTexture" ), Srgb, Sampler( Filter.Trilinear, Address.Clamp )] SamplerState g_ReflectionTexture_sampler;
	[Attribute( "HasRefractionTexture" )] bool g_bRefraction = false;
	[Attribute( "HasReflectionTexture" )] bool g_bReflection = false;

	[Group( "Material", 10 ), Opacity, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Group( "Material", 10 )] Texture2D Normal;
	[Group( "Material", 10 )] Rma Rma;
	[Group( "Material", 10, 90 ), Source( "g_flTintColor" ), Color] float3 TintColor = float3( 1, 1, 1 );
	[Range( 0.01f, 1.0f ), Group( "Refraction" ), Source( "RefractionNormalScale" )] float RefractionNormalScale = 0.5f;
	[Range( 0.0f, 1.0f ), Group( "Refraction" ), Source( "Translucency" )] float Translucency = 1.0f;
	[Range( 0.01f, 1.0f )] float RelectionNormalScale = 0.5f;
	[Range( 0.0f, 1 ), Group( "Water" ), Source( "Refraction" )] float Refraction = 1.0f;
	[Range( 0.0f, 1 ), Group( "Wave" ), Source( "BigWaveSize" )] float BigWaveSize = 0.5f;
	[Range( 0.0f, 256 ), Group( "Wave" ), Source( "BigWaveScale" )] float BigWaveScale = 100.0f;
	[Range( 0.0f, 10 ), Group( "Wave" ), Source( "BigWaveTime" )] float BigWaveTime = 1.0f;
	[Range( 0.0f, 2 ), Group( "Tweaks" ), Source( "NormalScale" )] float NormalScale = 0.5f;
	[Range( 0.01f, 1.0f ), Group( "Tweaks" ), Source( "g_fRoughness" )] float Roughness = 0.02f;
	[Range( 0.01f, 1.0f ), Group( "Tweaks" ), Source( "g_fMetalness" )] float Metalness = 0.85f;
	[Range( 0.01f, 1.0f ), Group( "Tweaks" ), Source( "g_fAmbientOcclusion" )] float AmbientOcclusion = 0.5f;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	SurfaceOutput GetWave( SurfaceInput ii, float waveTime, float waveScale, float scale )
	{

		SurfaceInput i = ii;



		float3 worldPos = i.Camera + ( i.Position - i.Camera );

		

		worldPos.x += sin( (worldPos.x / 12) + (i.Time * 16) ) * 0.1;

		worldPos.y += cos( (worldPos.y / 12) + (i.Time * 22) ) * 0.1;



		worldPos /= scale;



		worldPos.x += sin( (worldPos.x ) + (i.Time * waveTime) ) * waveScale;

		worldPos.y += cos( (worldPos.y ) + (i.Time * waveTime) ) * waveScale;



		i.Uv = worldPos.xy;



		SurfaceOutput m = SurfaceOutput.FromCommonInputs( i, Color, Normal, Rma, TintColor );



		return m;

	}

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{

		SurfaceOutput a = GetWave( i, BigWaveTime, BigWaveSize, BigWaveScale );

		SurfaceOutput b = GetWave( i, BigWaveTime, BigWaveSize, BigWaveScale * -1 );



		o = SurfaceOutput.LerpBase( a, b, 0.5 );



		float3 camdir = normalize( i.Camera - ( ( i.Position - i.Camera ) + i.Camera ) );



		o.Normal = lerp( i.Normal, o.Normal, NormalScale );



		float fresnel = pow( 1.0 - dot( ( o.Normal ), camdir ), 5 );

	

		o.Opacity = 1;

		o.Roughness = Roughness;

		o.Metalness = Metalness;

		o.AmbientOcclusion = AmbientOcclusion;



		if ( g_bReflection )

        {

			float2 distortion = o.Normal.xy;



            float2 vPositionSs = i.ScreenPosition.xy;

			float2 uv = i.ScreenUv; 

			uv += distortion * 0.1;

			float3 col = g_ReflectionTexture.Sample(g_ReflectionTexture_sampler, uv).rgb;



			o.Emission.rgb += col * fresnel;

        }



	}

	public float4 Composite( float4 shaded, SurfaceOutput m, SurfaceInput i )
	{
		float3 camdir = normalize( i.Camera - ( ( i.Position - i.Camera ) + i.Camera ) );
		float fresnel = pow( 1.0 - dot( ( m.Normal ), camdir ), 5 );
		float4 outCol = shaded;


		if ( g_bRefraction )

		{

			float colorSplit = 1;

			float2 uv = i.ScreenUv; 

			uv += -m.Normal.xy * Refraction * 0.1 * RefractionNormalScale;



           	float3 col = g_RefractionTexture.SampleLevel( g_RefractionTexture_sampler, uv, 0 ).rgb;

			outCol.rgb = lerp( outCol.rgb, col, (1-fresnel) * Translucency );

		}



		return outCol;

	}
}
