// Legacy textures use sRGB except for FurNoise, which stores noise in its linear red channel.
// Packed materials store fur noise in albedo alpha.
import sbox.surface.v1;


public struct FurVaryings
{
	public float4 Color : COLOR0;
}

[AlphaTest, Stream( Stream.Color ), ShaderFlag( "AnimatesVertices" ), ShaderFlag( "alphatest" )]
public struct Fur : ISurface
{
	// common_samplers.fxc's g_sBilinearWrap, for the wind's noise
	[Sampler( Filter.Bilinear, Address.Wrap )] SamplerState FurBilinearWrap;

	typealias Varyings = FurVaryings;

	// ShaderCompatibility supplies F_NEW_TEXTURE_PACKING for existing materials.
	[Source( "F_NEW_TEXTURE_PACKING" )] bool NewTexturePacking;
	[Group( "Rendering" ), Feature( "F_RENDER_BACKFACES" ), TwoSided] bool RenderBackfaces;

	[Group( "Material" ), Srgb, When( "NewTexturePacking" ), InputWith( "BaseColor", "Material, 10/10", "None; Default( 1 )" ), InputWith( "FurNoise", "Fur, 20/10", "None; _fur; Default( 0.5 )" ),
		Pack( "RGB: BaseColor; A: PreserveCoverage( FurNoise )", "BC7" )] Texture2D BaseColor;   // Both packings read albedo from RGB.
	[Group( "Material" ), When( "NewTexturePacking" ), InputWith( "Normal", "Material, 10/20", "" ), Pack( "RGB: Normal", "DXT5" )] Texture2D Normal;
	[Group( "Material" ), When( "NewTexturePacking" ), InputWith( "Roughness", "Material, 10/30", "None" ), InputWith( "Metalness", "Material, 10/40", "None; Default( 0 )" ),
		InputWith( "AO", "Material, 10/50", "None; _ao; Default( 1 )" ), Pack( "R: Roughness; G: Metalness; B: AO", "DXT5" )] Texture2D RMA;

	// Legacy masks and normals use sRGB views.
	Texture2D FurNoise;
	[Srgb, Source( "g_tNormal" )] Texture2D LegacyNormal;
	[Srgb] Texture2D Roughness;
	[Srgb] Texture2D Metalness;
	[Srgb] Texture2D AO;

	[Group( "Material, 10/51" ), Range( 0, 1 )] float AOAmount = 0;
	[Group( "Material, 10/52" ), Range( 0, 1 )] float NoiseAOAmount = 0;

	[Group( "Fur, 20/20" ), Range( 0, 64 )] float NoiseTiling = 1;
	[Group( "Fur, 20/21" ), Range( 0, 1 )] float NoiseAlbedoMultiply = 0;
	[Group( "Fur, 20/22" ), Range( 0, 1 )] float MinClipFudge = 0.01;

	[Group( "Rim Lighting, 30/10" ), Color] float3 RimColour = float3( 0.25, 0.25, 0.25 );
	[Group( "Rim Lighting, 30/20" ), Range( 0, 10 )] float RimPower = 0.84;
	[Group( "Rim Lighting, 30/30" ), Range( 0.01, 1 )] float RimFudge = 0.01;
	[Group( "Rim Lighting, 30/40" )] bool UseGeometryNormals = true;

	[Group( "Wind Displacement, 80/10" ), Range( 0, 100 )] float WindFreq = 0.36;
	[Group( "Wind Displacement, 80/10" ), Range( 0, 10 )] float WindNoise = 0.36;
	[Group( "Wind Displacement, 80/30" ), Range( 0, 100 )] float Wind = 0.36;

	// Convert exported sRGB vertex colours before interpolation. Alpha stays linear.
	[Group( "Vertex Colors, 70/10" )] bool SrgbToLinearColorSpace = false;

	// The alpha test's cutoff and edge strength, handed to the output in Evaluate
	[Group( "Translucent" ), Range( 0.01, 0.99 )] float AlphaTestReference = 0.5;
	[Group( "Translucent" ), Range( 0, 1 )] float AntiAliasedEdgeStrength = 1;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	// The mesh's colour, made linear where the material says, and the strands moved by the wind's noise by its red
	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		if ( SrgbToLinearColorSpace ) values.Color.rgb = SrgbGammaToLinear( values.Color.rgb );
		float2 noiseUv = v.Uv * WindFreq + v.Time * 0.025 * WindNoise;
		float noise = v.BlueNoise.SampleLevel( FurBilinearWrap, noiseUv, 0 ).r;
		v.Position += values.Color.r * noise * Wind;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float2 scaledUv = i.Uv * NoiseTiling;

		float fur;
		float3 albedo = i.Sample( BaseColor, i.Uv ).rgb;
		float3 normal;
		float3 rma;
		if ( NewTexturePacking )
		{
			fur = i.Sample( BaseColor, scaledUv ).a;
			normal = i.Sample( Normal, i.Uv ).rgb;
			rma = i.Sample( RMA, i.Uv ).rgb;
		}
		else
		{
			fur = i.Sample( FurNoise, scaledUv ).r;
			normal = i.Sample( LegacyNormal, i.Uv ).rgb;
			rma = float3( i.Sample( Roughness, i.Uv ).r, i.Sample( Metalness, i.Uv ).r, i.Sample( AO, i.Uv ).r );
		}

		rma.b = lerp( 1, rma.b, AOAmount );
		rma.b = lerp( rma.b, rma.b * fur, NoiseAOAmount );

		float3 n = TransformNormal( DecodeNormal( normal ), i.Normal, i.TangentU, i.TangentV );

		float3 fresnelNormal = UseGeometryNormals ? i.Normal : n;
		float fresnel = pow( 1.0 - dot( fresnelNormal, i.View ), RimPower );
		float3 rim = RimColour * saturate( fresnel / RimFudge );

		albedo = lerp( albedo, albedo * fur, NoiseAlbedoMultiply );
		albedo += rim;
		albedo *= i.VertexTint.rgb;

		o.Albedo = albedo;
		o.Normal = n;
		o.Roughness = rma.r;
		o.Metalness = rma.g;
		o.AmbientOcclusion = rma.b;

		// The strands: the noise against the mesh's red channel
		float clipFudge = fur * ( 1 - MinClipFudge ) + MinClipFudge;
		o.Opacity = saturate( clipFudge - i.Varyings.Color.r + 0.5 );
		o.AlphaTestReference = AlphaTestReference;
		o.AntiAliasedEdgeStrength = AntiAliasedEdgeStrength;
	}
}
