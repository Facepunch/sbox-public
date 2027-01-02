// terrain_preview: a surface, the whole shader for Borealis.Vulkan (docs/reference/borealis-slang-materials.md).
import sbox.surface.v1;

[Hide]
public struct TerrainPreview : ISurface
{
	[Attribute( "BCR" )] Texture2D g_tBCR;
	[Attribute( "NHO" )] Texture2D g_tNHO;
	[Attribute( "UVScale" )] float g_flUVScale = 1.0;
	[Attribute( "NormalStrength" )] float g_flNormalStrength = 1.0;
	[Attribute( "Metalness" )] float g_flMetalness = 0.0;

	[Group( "Fog", 300 )] bool FogEnabled = true;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{

        float2 uv = i.Uv * g_flUVScale;



        float4 bcr = g_tBCR.Sample( g_MaterialFiltering, uv );

        float4 nho = g_tNHO.Sample( g_MaterialFiltering, uv );



        // Matches how terrain.shader unpacks a terrain material

        float3 normal = ComputeNormalFromRGTexture( nho.rg );

        normal.z *= g_flNormalStrength; // 1 / strength: flattening z steepens both slopes

        normal = normalize( normal );






        o.Albedo = SrgbGammaToLinear( bcr.rgb );

        o.Normal = TransformNormal( normal, i.Normal, i.TangentU, i.TangentV );

        o.Roughness = bcr.a;

        o.Metalness = g_flMetalness;

        o.AmbientOcclusion = nho.a;


	}
}
