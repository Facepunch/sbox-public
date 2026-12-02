// A material written as a surface: colour, normal map, roughness-metalness-occlusion, the job of simple.shader.
// Compiled by Sandbox.ShaderCompiler into the engine's forward, depth and alpha-tested depth passes; the same material as
// a .shader is engine/Tests/Borealis.Vulkan.Test/Content/shaders/surface_test_rock.shader (the tests'), and as a raw module
// rock_raw.shader.
import sbox.surface.v1;

public struct Rock : ISurface
{
	[Group( "Color" ), Srgb, Opacity] Texture2D Color;
	[Group( "Normal" )] Texture2D Normal;
	[Group( "Roughness" )] Texture2D Rma;
	[Group( "Color" )] float3 Tint = float3( 1, 1, 1 );
	[Group( "Roughness" ), Range( 0, 2 )] float RoughnessScale = 1;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float3 rma = i.Sample( Rma, i.Uv ).rgb;
		float2 n = i.Sample( Normal, i.Uv ).xy * 2 - 1;

		o.Albedo = color.rgb * Tint * i.VertexTint.rgb;
		o.Opacity = color.a;
		o.Roughness = saturate( rma.r * RoughnessScale );
		o.Metalness = rma.g;
		o.AmbientOcclusion = rma.b;
		o.Normal = i.ToWorld( float3( n, sqrt( saturate( 1 - dot( n, n ) ) ) ) );
	}
}
