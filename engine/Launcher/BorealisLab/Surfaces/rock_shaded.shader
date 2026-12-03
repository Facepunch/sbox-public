// rock.shader shading itself (Shade): its material lit through the engine's lighting and fogged as the standard
// shading model does. Drawn against rock.shader, it must draw the same.
import sbox.surface.v1;

public struct RockShaded : ISurface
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

	public float4 Shade<L : ISurfaceLighting>( SurfaceInput i, L lighting, inout SurfaceOutput o )
	{
		Evaluate( i, o );
		o = lighting.ApplyDecals( o );
		float3 color = lighting.LightMaterial( o ).Color( o );
		if ( lighting.FogEnabled() ) color = lighting.VolumetricFog( lighting.Fog( color ) );
		return float4( color, o.Opacity );
	}
}
